using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using LiteDB;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Load;

/// <summary>
///     AB#11771: two BufferData pipelines on one adapter. Real edge buffer (LiteDB in a temp folder), real
///     scheduler on a manual clock, real BufferNode and BufferRetrievalNode; only the orchestrator is replaced by
///     one that runs the retrieval node and records which pipeline's flush delivered which item.
/// </summary>
public sealed class BufferPerPipelineTests : IDisposable
{
    private static readonly RtEntityId PipelineA = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private static readonly RtEntityId PipelineB = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

    private readonly string _storagePath =
        Path.Combine(Path.GetTempPath(), "BufferPerPipelineTests_" + Guid.NewGuid().ToString("N"));

    private readonly ManualTimeProvider _clock = new();
    private readonly EdgeDataBuffer<Dictionary<string, BsonValue>> _buffer;
    private readonly BufferScheduler _scheduler;
    private readonly RecordingOrchestrator _orchestrator;
    private readonly ServiceProvider _services;

    public BufferPerPipelineTests()
    {
        var options = Options.Create(new EdgeDataBufferConfiguration { StoragePath = _storagePath });
        _buffer = new EdgeDataBuffer<Dictionary<string, BsonValue>>(NullLoggerFactory.Instance,
            new LiteDbFileFactory(), options);
        _scheduler = new BufferScheduler(NullLogger<BufferScheduler>.Instance, _clock);

        var services = new ServiceCollection();
        services.AddSingleton<IBufferScheduler>(_scheduler);
        _services = services.BuildServiceProvider();

        _orchestrator = new RecordingOrchestrator(_buffer, _services);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _services.Dispose();
        if (Directory.Exists(_storagePath))
        {
            Directory.Delete(_storagePath, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoPipelines_InAnyRegistrationOrder_EachFlushDeliversOnlyItsOwnItems(bool aFirst)
    {
        var a = CreateContext(PipelineA);
        var b = CreateContext(PipelineB);

        if (aFirst)
        {
            await RunAsync(a, "A1");
            await RunAsync(b, "B1");
        }
        else
        {
            await RunAsync(b, "B1");
            await RunAsync(a, "A1");
        }

        FlushAll();

        AssertDelivered(PipelineA, "A1");
        AssertDelivered(PipelineB, "B1");

        // and again on the next interval: both flushes keep running
        await RunAsync(a, "A2");
        await RunAsync(b, "B2");
        _clock.Advance(TimeSpan.FromMinutes(1));
        _scheduler.RunDueTask();

        AssertDelivered(PipelineA, "A1", "A2");
        AssertDelivered(PipelineB, "B1", "B2");
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    public async Task ReRegistrationOrDebugToggle_OfOnePipeline_KeepsBothFlushingWithoutLoss(string reRegistered)
    {
        var a = CreateContext(PipelineA);
        var b = CreateContext(PipelineB);
        await RunAsync(a, "A1");
        await RunAsync(b, "B1");

        // Re-registration (deploy, configuration update or SetPipelineDebug) creates a new ETL context for the
        // pipeline; items buffered before it must still be delivered, by the same pipeline.
        if (reRegistered == "A")
        {
            a = CreateContext(PipelineA);
        }
        else
        {
            b = CreateContext(PipelineB);
        }

        await RunAsync(a, "A2");
        await RunAsync(b, "B2");

        FlushAll();

        AssertDelivered(PipelineA, "A1", "A2");
        AssertDelivered(PipelineB, "B1", "B2");
    }

    [Fact]
    public async Task ConfigurationUpdate_OfOnePipeline_ChangesOnlyItsOwnFlushInterval()
    {
        var a = CreateContext(PipelineA);
        var b = CreateContext(PipelineB);
        await RunAsync(a, "A1", "00:01:00");
        await RunAsync(b, "B1", "00:01:00");
        FlushAll();

        // B is redeployed with a longer buffer time
        b = CreateContext(PipelineB);
        await RunAsync(a, "A2", "00:01:00");
        await RunAsync(b, "B2", "00:05:00");

        _clock.Advance(TimeSpan.FromMinutes(1));
        _scheduler.RunDueTask();

        AssertDelivered(PipelineA, "A1", "A2");
        AssertDelivered(PipelineB, "B1");

        _clock.Advance(TimeSpan.FromMinutes(4));
        _scheduler.RunDueTask();

        AssertDelivered(PipelineB, "B1", "B2");
        AssertDelivered(PipelineA, "A1", "A2");
    }

    private void FlushAll()
    {
        // two ticks a minute apart: enough for every due flush, whatever the scheduler runs per tick
        _clock.Advance(TimeSpan.FromMinutes(1));
        _scheduler.RunDueTask();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _scheduler.RunDueTask();
    }

    private void AssertDelivered(RtEntityId pipeline, params string[] expected)
    {
        var delivered = _orchestrator.Delivered
            .Where(x => x.Pipeline == pipeline)
            .Select(x => x.Item)
            .ToList();
        Assert.Equal(expected, delivered);
    }

    private async Task RunAsync(IEtlContext etlContext, string item, string bufferTime = "00:01:00")
    {
        var config = new BufferNodeConfiguration
        {
            Path = "$",
            BufferTime = bufferTime,
            Transformations = []
        };

        var data = new JsonObject { ["item"] = item, ["source"] = etlContext.PipelineRtEntityId.ToString() };
        var dataContext = new DataContextImpl(JsonDocument.Parse(data.ToJsonString()));
        var root = NodeContext.CreateRootNodeContext(_services, A.Fake<IPipelineLogger>(), dataContext);
        var nodeContext = root.RegisterChildNode("BufferData", 0, config, dataContext);

        var node = new BufferNode((_, _) => Task.CompletedTask, _buffer, etlContext, _orchestrator);
        await node.ProcessObjectAsync(dataContext, nodeContext);
    }

    private static IEtlContext CreateContext(RtEntityId pipeline)
    {
        var etlContext = A.Fake<IEtlContext>();
        A.CallTo(() => etlContext.TenantId).Returns("edgetenant");
        A.CallTo(() => etlContext.PipelineRtEntityId).Returns(pipeline);
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        return etlContext;
    }

    /// <summary>
    ///     Stands in for EtlDataOrchestrator: runs the BufferRetrievalNode of the flush definition and records, per
    ///     item, the pipeline whose flush delivered it (in production: the pipeline whose ToPipelineDataEvent sends it).
    /// </summary>
    private sealed class RecordingOrchestrator(
        IEdgeDataBuffer<Dictionary<string, BsonValue>> buffer,
        IServiceProvider services) : IEtlDataOrchestrator
    {
        public List<(RtEntityId Pipeline, string Item)> Delivered { get; } = [];

        public async Task<object?> ExecutePipelineAsync<TEtlContext>(NodeDefinitionRoot nodeDefinitionRoot,
            TEtlContext etlContext, IPipelineDebugger? pipelineDebugger = null, object? value = null,
            IPipelineExecutionMode? executionMode = null) where TEtlContext : class, IEtlContext
        {
            var retrievalConfig = nodeDefinitionRoot.Transformations!.OfType<BufferRetrievalNodeConfiguration>()
                .Single();
            var dataContext = new DataContextImpl(JsonDocument.Parse("{}"));
            var root = NodeContext.CreateRootNodeContext(services, A.Fake<IPipelineLogger>(), dataContext);
            var nodeContext = root.RegisterChildNode("BufferRetrievalNode", 0, retrievalConfig, dataContext);

            var retrieval = new BufferRetrievalNode((dc, _) =>
            {
                foreach (var row in dc.Get<JsonNode>("$")!.AsArray())
                {
                    Delivered.Add((etlContext.PipelineRtEntityId, row!["item"]!.GetValue<string>()));
                }

                return Task.CompletedTask;
            }, buffer);

            await retrieval.ProcessObjectAsync(dataContext, nodeContext);
            return null;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan elapsed) => _utcNow += elapsed;
    }
}
