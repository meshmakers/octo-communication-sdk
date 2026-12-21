using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Registers the dry-run endpoint of an HTTP-triggered pipeline. The host registers its own before
///     <see cref="HttpTriggerServiceCollectionExtensions.AddHttpRequestTrigger" />; without one no route is
///     dry-runnable (<see cref="NoHttpTriggerDryRunEndpoints" />).
/// </summary>
public interface IHttpTriggerDryRunEndpoints
{
    /// <summary>
    ///     Registers the dry-run endpoint of the route; disposing the result removes it. <c>null</c> when the route
    ///     gets no endpoint of its own.
    /// </summary>
    IAsyncDisposable? Register(ITriggerContext context, FromHttpRequestNodeConfiguration2 route);
}

/// <summary>
///     No dry run: the default of an adapter that registers none.
/// </summary>
public sealed class NoHttpTriggerDryRunEndpoints : IHttpTriggerDryRunEndpoints
{
    /// <inheritdoc />
    public IAsyncDisposable? Register(ITriggerContext context, FromHttpRequestNodeConfiguration2 route) => null;
}
