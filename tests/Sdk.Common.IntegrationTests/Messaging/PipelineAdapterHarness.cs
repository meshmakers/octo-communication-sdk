using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>
///     An adapter process in the test process: event hub, pipeline registry, triggers and run guard are the real ones,
///     only the pipeline itself and the reports to the controller are recorded instead of executed.
/// </summary>
internal sealed class PipelineAdapterHarness : IAsyncDisposable
{
    public const string TenantId = "Test-Tenant";
    private const string Group = "shared";

    private readonly ServiceProvider _provider;
    private int _revision;

    private PipelineAdapterHarness(ServiceProvider provider, Recorder recorder, PipelineIds ids)
    {
        _provider = provider;
        Records = recorder;
        Ids = ids;
        Control = provider.GetRequiredService<IEventHubControl>();
    }

    public Recorder Records { get; }

    public PipelineIds Ids { get; }

    public IEventHubControl Control { get; }

    public IDistributionEventHubService Hub => _provider.GetRequiredService<IDistributionEventHubService>();

    public static async Task<PipelineAdapterHarness> StartAsync(string host, ushort port, string prefix, PipelineIds ids)
    {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(recorder));
        services.AddDistributionEventHubWithOptions(o =>
        {
            o.InstancePrefix = prefix;
            o.BrokerHost = host;
            o.BrokerPort = port;
            o.BrokerUser = RabbitMqFixture.User;
            o.BrokerPassword = RabbitMqFixture.Password;
        }, c =>
        {
            c.AutomaticallyStartBusDuringStartup = false;
            c.UniqueServiceAddress = "adapter_" + Guid.NewGuid().ToString("N");
        });
        services.AddDataPipeline();
        services.AddSingleton<IPipelineRegistryService, PipelineRegistryService>();
        services.AddSingleton<IEtlDataOrchestrator>(recorder);
        services.AddSingleton<IPipelineExecutionReporter>(recorder);
        var harness = new PipelineAdapterHarness(services.BuildServiceProvider(), recorder, ids);
        await harness.Control.StartAsync(TestContext.Current.CancellationToken);
        return harness;
    }

    /// <summary>
    ///     Deploys the pipeline anew, as a changed definition from the controller does.
    /// </summary>
    /// <param name="trigger">The type of its trigger</param>
    /// <param name="whenBusy">Null for a trigger without the concurrency setting</param>
    /// <returns>How long it took</returns>
    public async Task<TimeSpan> DeployAsync(string trigger, string? whenBusy = "Wait")
    {
        var concurrency = whenBusy == null ? "" : $"concurrency: {{ group: {Group}, whenBusy: {whenBusy} }}";
        var definition = $"""
                          triggers:
                            - type: {trigger}@1
                              description: revision {++_revision}
                              {concurrency}
                          transformations: []
                          """;
        var errors = new List<DeploymentUpdateErrorMessageDto>();
        var clock = Stopwatch.StartNew();
        var success = await _provider.GetRequiredService<IPipelineRegistryService>().UpdatePipelinesAsync(TenantId,
            [new PipelineConfigurationDto(Ids.DataFlow, Ids.Pipeline, false, definition, [])], errors);
        Assert.True(success, string.Join(Environment.NewLine, errors.Select(e => e.ErrorMessage)));
        return clock.Elapsed;
    }

    public async Task UndeployAsync()
    {
        await _provider.GetRequiredService<IPipelineRegistryService>().UnregisterPipelineAsync(TenantId, Ids.Pipeline);
    }

    /// <summary>
    ///     A run of another pipeline of the group, which ends when the slot is disposed.
    /// </summary>
    public Task<IPipelineRunSlot> OccupyGroupAsync()
    {
        return _provider.GetRequiredService<IPipelineRunGuard>().AcquireAsync(new PipelineRunRequest(TenantId,
            new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), Guid.NewGuid(),
            new PipelineRunPolicy(PipelineRunMode.Wait, Group, TimeSpan.FromMinutes(1))));
    }

    public async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await Control.StopAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // a handler of the test still runs, or the connection is cut
        }

        await _provider.DisposeAsync();
    }

    internal sealed record PipelineIds(OctoObjectId DataFlow, RtEntityId Pipeline)
    {
        public static PipelineIds New()
        {
            return new PipelineIds(OctoObjectId.GenerateNewId(),
                new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()));
        }
    }

    internal sealed record Run(string? Value, DateTime TransactionStarted, DateTime? ExternalReceived);

    /// <summary>
    ///     What happened in the adapter.
    /// </summary>
    internal sealed class Recorder : IEtlDataOrchestrator, IPipelineExecutionReporter, ILoggerProvider, ILogger
    {
        private int _active;

        public ConcurrentQueue<Run> Runs { get; } = new();
        public ConcurrentQueue<string?> Failures { get; } = new();
        public ConcurrentQueue<string> Lines { get; } = new();
        public TimeSpan RunDuration { get; set; }
        public int MostActiveAtOnce { get; private set; }

        public int SentBack => Lines.Count(l => l.Contains("was sent back to its queue"));

        public async Task<object?> ExecutePipelineAsync<TEtlContext>(NodeDefinitionRoot nodeDefinitionRoot,
            TEtlContext etlContext, IPipelineDebugger? pipelineDebugger = null, object? value = null,
            IPipelineExecutionMode? executionMode = null) where TEtlContext : class, IEtlContext
        {
            MostActiveAtOnce = Math.Max(MostActiveAtOnce, Interlocked.Increment(ref _active));
            Runs.Enqueue(new Run((value as JsonNode)?.ToJsonString(), etlContext.TransactionStartedDateTime,
                etlContext.ExternalReceivedDateTime));
            await Task.Delay(RunDuration);
            Interlocked.Decrement(ref _active);
            return "done";
        }

        public Task ReportExecutionStartAsync(RtEntityId pipelineRtEntityId, Guid executionId,
            PipelineTriggerType triggerType, DateTime startedAt, string? inputData = null) => Task.CompletedTask;

        public Task ReportExecutionEndAsync(Guid executionId, PipelineExecutionStatus status, DateTime completedAt,
            int durationMs, string? errorMessage = null, string? outputData = null)
        {
            if (status == PipelineExecutionStatus.Failed)
            {
                Failures.Enqueue(errorMessage);
            }

            return Task.CompletedTask;
        }

        public Task ReportPipelineStatusAsync(RtEntityId pipelineRtEntityId, string message, bool isError,
            DateTime timestampUtc) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetInterruptedExecutionIdsAsync() =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<int> FailOrphanedExecutionsAsync(DateTime processStartUtc) => Task.FromResult(0);

        public Task ReportInterruptedExecutionResultAsync(Guid executionId, PipelineExecutionStatus status,
            DateTime completedAt, int durationMs, string? errorMessage = null, string? outputData = null) =>
            Task.CompletedTask;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");

        public void Dispose()
        {
        }
    }
}
