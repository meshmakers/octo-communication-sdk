using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.Services;

/// <summary>
///     How long a pipeline run waits for its execution reports while the hub connection is being established against a
///     peer that accepts the connection and never answers. Uses the real hub client, because the delay comes from the
///     connection lock inside SignalR.
/// </summary>
public sealed class ExecutionReportDelayTests(ITestOutputHelper output)
{
    private const string TenantId = "test-tenant";

    [Fact]
    public async Task WithTheOfflineStart_ARunIsNotDelayedByAHubThatDoesNotAnswer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var hub = await UnansweredHub.ConnectAsync(cancellationToken);
        // The reporter an adapter gets with the offline start switched on.
        using var reporter = new BackgroundPipelineExecutionReporter(
            new AdapterPipelineExecutionReporter(hub.Client, NullLogger<AdapterPipelineExecutionReporter>.Instance),
            NullLogger<BackgroundPipelineExecutionReporter>.Instance);

        var elapsed = await MeasureRunAsync(reporter);

        output.WriteLine($"MEASURED run with an unanswered hub: start {elapsed.Start.TotalMilliseconds:F0} ms, " +
                         $"end {elapsed.End.TotalMilliseconds:F0} ms");
        Assert.True(elapsed.Start + elapsed.End < TimeSpan.FromSeconds(1),
            $"The run took {elapsed.Start.TotalMilliseconds:F0} ms to start and {elapsed.End.TotalMilliseconds:F0} ms to end");
    }

    private static async Task<(TimeSpan Start, TimeSpan End)> MeasureRunAsync(IPipelineExecutionReporter reporter)
    {
        var context = CreateTriggerContext(reporter);

        var stopwatch = Stopwatch.StartNew();
        var executionId = await context.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));
        var start = stopwatch.Elapsed;
        await context.EndExecutePipelineAsync(executionId);
        return (start, stopwatch.Elapsed - start);
    }

    private static AdapterTriggerContext CreateTriggerContext(IPipelineExecutionReporter reporter)
    {
        var registry = A.Fake<IPipelineRegistryService>();
        var orchestrator = A.Fake<IEtlDataOrchestrator>();
        var contextCreator = A.Fake<IContextCreatorService>();
        var etlContext = A.Fake<IEtlContext>();
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        A.CallTo(() => contextCreator.CreateEtlContext<IEtlContext>(A<PipelineRegistration>._,
            A<ExecutePipelineOptions>._, A<Guid>._)).Returns(Task.FromResult(etlContext));
        A.CallTo(() => orchestrator.ExecutePipelineAsync(A<NodeDefinitionRoot>._, A<IEtlContext>._, null, A<object?>._))
            .Returns(Task.FromResult<object?>("result"));

        var pipelineId = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
        var dataFlowId = OctoObjectId.GenerateNewId();
        var globalConfiguration = A.Fake<IGlobalConfiguration>();
        PipelineRegistration? registration = new(TenantId, dataFlowId, pipelineId, false,
            new NodeDefinitionRoot { Transformations = new List<NodeConfiguration>() }, globalConfiguration,
            new Dictionary<string, object?>());
        A.CallTo(() => registry.TryGetPipelineRegistration(TenantId, pipelineId, out registration!)).Returns(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPipelineRunGuard();
        services.AddSingleton(registry);
        services.AddSingleton(orchestrator);
        services.AddSingleton(contextCreator);
        services.AddSingleton(reporter);
        return new AdapterTriggerContext(services.BuildServiceProvider(), TenantId, dataFlowId, pipelineId,
            A.Fake<INodeContext>(), globalConfiguration);
    }

    /// <summary>A hub client in the middle of a connection attempt to a listener that never answers.</summary>
    private sealed class UnansweredHub : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private Task _connecting = Task.CompletedTask;
        private TcpClient? _accepted;

        public AdapterHubClient Client { get; private set; } = null!;

        public static async Task<UnansweredHub> ConnectAsync(CancellationToken cancellationToken)
        {
            var hub = new UnansweredHub();
            hub._listener.Start();
            var port = ((IPEndPoint)hub._listener.LocalEndpoint).Port;
            hub.Client = new AdapterHubClient(
                Options.Create(new AdapterHubClientOptions
                {
                    TenantId = TenantId,
                    AdapterRtId = OctoObjectId.GenerateNewId().ToString(),
                    AdapterCkTypeId = "System.Communication/Adapter",
                    EndpointUri = $"http://127.0.0.1:{port}/"
                }),
                NullLogger<AdapterHubClient>.Instance, new ServiceClientAccessToken(), A.Fake<IAdapterHubCallbacks>());
            hub._connecting = Task.Run(() => hub.Client.StartAsync(_ => Task.CompletedTask, hub._stop.Token),
                cancellationToken);

            // Once the listener has the connection the attempt is under way and holds the connection lock.
            hub._accepted = await hub._listener.AcceptTcpClientAsync(cancellationToken);
            return hub;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _accepted?.Dispose();
            _listener.Stop();
            try
            {
                await _connecting;
            }
            catch (OperationCanceledException)
            {
                // The connection loop ends on the stop.
            }

            await Client.StopAsync();
            _stop.Dispose();
        }
    }
}
