using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
///     An adapter with the real HTTP trigger, route table, pipeline registry and run guard. A run lasts until the test ends
///     it.
/// </summary>
internal sealed class WaitingHttpHost : IEtlDataOrchestrator, IAsyncDisposable
{
    private readonly RtEntityId _pipeline = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private readonly OctoObjectId _dataFlow = OctoObjectId.GenerateNewId();
    private readonly ServiceProvider _provider;
    private readonly Lock _sync = new();
    private readonly Dictionary<NodeDefinitionRoot, int> _revisions = new(ReferenceEqualityComparer.Instance);
    private int _revision;

    private WaitingHttpHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<AdapterOptions>(o => o.DedicatedTenantId = HttpTriggerTestSupport.TenantId);
        services.AddSingleton(A.Fake<IEventHubControl>());
        services.AddSingleton(A.Fake<IDistributionEventHubService>());
        services.AddSingleton<IHttpRouteCallerCheck>(new AllowAllCallerCheck());
        services.AddDataPipeline().AddHttpRequestTrigger();
        services.AddSingleton<IPipelineRegistryService, PipelineRegistryService>();
        services.AddSingleton<IEtlDataOrchestrator>(this);
        _provider = services.BuildServiceProvider();
    }

    /// <summary>
    ///     The runs in the order they started.
    /// </summary>
    public List<Run> Runs { get; } = [];

    public static async Task<WaitingHttpHost> StartAsync(string definition)
    {
        var host = new WaitingHttpHost();
        await host.DeployAsync(definition);
        return host;
    }

    /// <summary>
    ///     Deploys the pipeline, again if it is there already. The revision tells the definitions apart.
    /// </summary>
    public async Task DeployAsync(string definition)
    {
        var errors = new List<DeploymentUpdateErrorMessageDto>();
        var success = await _provider.GetRequiredService<IPipelineRegistryService>().UpdatePipelinesAsync(
            HttpTriggerTestSupport.TenantId,
            [new PipelineConfigurationDto(_dataFlow, _pipeline, false, $"# {++_revision}\n{definition}", [])], errors);
        Assert.True(success, string.Join(Environment.NewLine, errors.Select(e => e.ErrorMessage)));
        Assert.True(_provider.GetRequiredService<IPipelineRegistryService>()
            .TryGetPipelineRegistration(HttpTriggerTestSupport.TenantId, _pipeline, out var registration));
        lock (_sync)
        {
            _revisions[registration.NodeDefinitionRoot] = _revision;
        }
    }

    public Task<(int Status, JsonNode Body)> CallAsync()
    {
        return SendAsync(CancellationToken.None);
    }

    /// <summary>
    ///     A call of a caller who goes away when <paramref name="caller" /> is cancelled.
    /// </summary>
    public Task<(int Status, JsonNode Body)> CallAsAsync(CancellationTokenSource caller)
    {
        return SendAsync(caller.Token);
    }

    private async Task<(int Status, JsonNode Body)> SendAsync(CancellationToken requestAborted)
    {
        await Task.Yield();
        var context = HttpTriggerTestSupport.Request("POST", $"/{HttpTriggerTestSupport.TenantId}/webhook");
        context.RequestAborted = requestAborted;
        Assert.True(await _provider.GetRequiredService<IHttpRouteService>().SendRequestAsync(context));
        var body = await HttpTriggerTestSupport.ReadBodyAsync(context);
        return (context.Response.StatusCode, body.Length == 0 ? new JsonObject() : JsonNode.Parse(body)!);
    }

    public async Task UntilRunsAsync(int count)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            lock (_sync)
            {
                if (Runs.Count >= count)
                {
                    return;
                }
            }

            await Task.Delay(20, limit.Token);
        }
    }

    public async Task<object?> ExecutePipelineAsync<TEtlContext>(NodeDefinitionRoot nodeDefinitionRoot,
        TEtlContext etlContext, IPipelineDebugger? pipelineDebugger = null, object? value = null,
        IPipelineExecutionMode? executionMode = null) where TEtlContext : class, IEtlContext
    {
        // The revision is known only after the deployment has returned; a waiting call can run a moment earlier.
        int revision;
        while (!TryGetRevision(nodeDefinitionRoot, out revision))
        {
            await Task.Delay(5);
        }

        var run = new Run(etlContext.PipelineExecutionId, revision,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_sync)
        {
            Runs.Add(run);
        }

        await run.End.Task;
        return null;
    }

    private bool TryGetRevision(NodeDefinitionRoot definition, out int revision)
    {
        lock (_sync)
        {
            return _revisions.TryGetValue(definition, out revision);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
    }

    internal sealed record Run(Guid ExecutionId, int Revision, TaskCompletionSource End);
}
