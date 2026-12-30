using System.Text.Json;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Trigger <c>FromHttpRequest@2</c>: publishes the configured route through <see cref="IHttpRouteService" /> and
///     runs the pipeline for every request on it. Who may call, what is audited, how a host's exceptions are answered
///     and whether the route is dry-runnable are decided by the host's <see cref="IHttpRouteCallerCheck" />,
///     <see cref="IHttpRouteAudit" />, <see cref="IHttpRouteErrorMapper" /> and
///     <see cref="IHttpTriggerDryRunEndpoints" />.
/// </summary>
[NodeConfiguration(typeof(FromHttpRequestNodeConfiguration2))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class FromHttpRequestNode2(
    ILogger<FromHttpRequestNode2> logger,
    IHttpRouteService httpRouteService,
    IHttpRouteAudit audit,
    IHttpRouteErrorMapper errorMapper,
    IHttpTriggerDryRunEndpoints dryRunEndpoints)
    : ITriggerPipelineNode
{
    private HttpRouteHandle? _routeHandle;
    private IAsyncDisposable? _dryRunEndpoint;

    public async Task StartAsync(ITriggerContext context)
    {
        var c = context.NodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>();

        var routeOptions = new HttpRouteOptions(c.Path, c.Method, async (input, caller) =>
        {
            try
            {
                // The raw token travels on the execution options, not in `input`: a node acting as the caller
                // against another service needs it, while the data root is echoed back and persistable.
                var result = await context.ExecuteAsync(
                    new ExecutePipelineOptions(DateTime.UtcNow)
                    {
                        VerifiedPrincipal = caller.Principal,
                        CallerAccessToken = caller.RawAccessToken,
                        RefusalIsAnswered = true,
                        StartCancellation = caller.RequestAborted,
                        IsSameTrigger = t => t is FromHttpRequestNodeConfiguration2 other && IsSameRoute(c, other)
                    }, input);
                return result == null ? null : JsonSerializer.SerializeToNode(result, SystemTextJsonOptions.Default);
            }
            catch (PipelineRunRefusedException)
            {
                // Not a failed run. The route service answers it.
                throw;
            }
            catch (Exception e)
            {
                if (errorMapper.TryMap(e) is { } mapped)
                {
                    return mapped;
                }

                logger.LogPipelineRunFailure(e, "Failed to execute pipeline");

                // The route service turns it into the error body.
                throw;
            }
        }, c.AllowAnonymous, c.RequiredRoles, receivesCredentialHeaders: false, parsesJsonMediaTypes: true);
        _routeHandle = httpRouteService.CreateRoute(routeOptions);

        // The dry run of this route arrives on its own address, never as a real execution.
        _dryRunEndpoint = dryRunEndpoints.Register(context, c);

        await audit.RouteRegisteredAsync(context.TenantId, routeOptions);
    }

    /// <summary>
    ///     Whether a waiting request may run with a new definition. It was let in by the access rules of the old one, so these
    ///     have to be the same.
    /// </summary>
    private static bool IsSameRoute(FromHttpRequestNodeConfiguration2 old, FromHttpRequestNodeConfiguration2 other)
    {
        return old.Method == other.Method && string.Equals(old.Path, other.Path, StringComparison.OrdinalIgnoreCase) &&
               old.AllowAnonymous == other.AllowAnonymous &&
               old.RequiredRoles.Order().SequenceEqual(other.RequiredRoles.Order());
    }

    public async Task StopAsync(ITriggerContext context)
    {
        _routeHandle?.Dispose();
        _routeHandle = null;
        if (_dryRunEndpoint != null)
        {
            await _dryRunEndpoint.DisposeAsync();
            _dryRunEndpoint = null;
        }
    }
}
