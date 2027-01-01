using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using LiteDB;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LiteDbFullDiskProbe;

/// <summary>
///     The services of a real adapter host (<c>AdapterBuilder.CreateHostBuilder</c>), chunks on disk from an
///     earlier process, eight pipelines with <c>BufferData</c> at once, the real flush thread and the durable store,
///     while the first mapping is held open for several ticks of the flush thread.
/// </summary>
internal static class AdapterAfterRestart
{
    private const int Pipelines = 8;
    private const string TenantId = "edgetenant";
    private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Delivered = new();

    public static void Run(string folder, string member)
    {
        var ids = Enumerable.Range(0, Pipelines)
            .Select(_ => new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId())).ToList();
        var storage = Path.Combine(folder, "buffer");
        foreach (var id in ids)
        {
            FirstMapping.LeaveClosedChunk(storage, $"{TenantId}/{id}");
        }

        FirstMapping.Hold(typeof(DataPoint<Dictionary<string, BsonValue>>), member);
        using var host = BuildHost(folder, storage);
        var services = host.Services;

        var mappings = new ConcurrentDictionary<(Type Type, int Thread), bool>();
        FirstMapping.OnMapping = type => mappings[(type, Environment.CurrentManagedThreadId)] = true;

        var scheduler = services.GetRequiredService<IBufferScheduler>();
        scheduler.StartAsync(CancellationToken.None).Wait();

        var first = ids.Select(id => Execute(services, id, "1")).ToArray();
        if (!FirstMapping.Reached.Wait(TimeSpan.FromSeconds(20)))
        {
            throw new InvalidOperationException("the mapping was never held: the scenario proves nothing");
        }

        // The durable store works on, and the pipelines are registered again (new context, new definition).
        var store = services.GetRequiredService<IDurableEntryStore>();
        var durable = Task.Run(() =>
        {
            store.Put("area", "key", JsonNode.Parse("""{"a":1}"""));
            return store.TryGet("area", "key", out _);
        });
        var again = ids.Select(id => Execute(services, id, "2")).ToArray();
        FirstMapping.Check(durable.Wait(TimeSpan.FromSeconds(10)) && durable.Result,
            "the durable store does not wait for the mapping");
        Thread.Sleep(3500);
        FirstMapping.Check(first.Concat(again).All(x => !x.IsCompleted) && Delivered.IsEmpty,
            "no pipeline and no flush got past the held mapping");

        FirstMapping.Release.Set();
        Task.WaitAll(first);
        Task.WaitAll(again);
        Task.WaitAll(ids.Select(id => Execute(services, id, "3")).ToArray());

        string[] expected = ["1", "2", "3", "old"];
        SpinWait.SpinUntil(() => ids.All(id => Items(id).Count >= expected.Length), TimeSpan.FromSeconds(20));
        scheduler.StopAsync().Wait();
        Thread.Sleep(1500);
        foreach (var id in ids)
        {
            var items = Items(id);
            FirstMapping.Check(items.SequenceEqual(expected), $"{id.RtId}: delivered [{string.Join(",", items)}]");
        }

        foreach (var type in new[] { typeof(DataPoint<Dictionary<string, BsonValue>>), typeof(ChunkMetadata) })
        {
            FirstMapping.Check(mappings.Keys.Count(x => x.Type == type) == 1, $"{type.Name} is mapped by one thread");
        }

        // One instance for every execution scope, whoever asks.
        using var scope = services.CreateScope();
        FirstMapping.Check(
            ReferenceEquals(services.GetRequiredService<IEdgeDataBuffer<Dictionary<string, BsonValue>>>(),
                scope.ServiceProvider.GetService<IEdgeDataBuffer<Dictionary<string, BsonValue>>>()),
            "one buffer for every scope");
    }

    private static List<string> Items(RtEntityId id) =>
        Delivered.TryGetValue(id.ToString(), out var items) ? items.Order(StringComparer.Ordinal).ToList() : [];

    private static Task Execute(IServiceProvider services, RtEntityId id, string text)
    {
        // A thread of its own: the lock of the buffer blocks, and the thread pool must not delay the others.
        return Task.Factory.StartNew(() =>
        {
            var definition = new NodeDefinitionRoot
            {
                Transformations =
                [
                    new BufferNodeConfiguration
                    {
                        Path = "$", BufferTime = "00:00:01", Transformations = [new DeliverNodeConfiguration()]
                    }
                ]
            };
            IEtlContext context = new DefaultEtlContext(TenantId, OctoObjectId.GenerateNewId(), Guid.NewGuid(), id,
                DateTime.UtcNow, null, null!, new Dictionary<string, object?>());
            services.GetRequiredService<IEtlDataOrchestrator>()
                .ExecutePipelineAsync(definition, context, value: new JsonObject { ["text"] = text })
                .GetAwaiter().GetResult();
        }, TaskCreationOptions.LongRunning);
    }

    private static IHost BuildHost(string folder, string storage)
    {
        const string nowhere = "https://127.0.0.1:9/";
        Action<IConfigurationBuilder> configure = configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Adapter:DedicatedTenantId"] = TenantId,
                ["Adapter:AdapterRtId"] = OctoObjectId.GenerateNewId().ToString(),
                ["Adapter:AdapterCkTypeId"] = "System.Communication/Adapter",
                ["Adapter:CommunicationControllerServicesUri"] = nowhere,
                ["Adapter:AssetRepositoryServicesUri"] = nowhere,
                ["Adapter:IssuerUri"] = nowhere,
                ["Adapter:ClientId"] = "probe",
                ["Adapter:ClientSecret"] = "placeholder",
                ["Adapter:BrokerHost"] = "127.0.0.1",
                ["Adapter:BrokerPort"] = "9",
                ["Adapter:MetricsSamplingEnabled"] = "false",
                ["EdgeDataBuffer:StoragePath"] = storage,
                ["DurableEntryStore:FilePath"] = Path.Combine(folder, "durable-entries.db")
            });
        Action<HostBuilderContext, IServiceCollection> register = (_, services) =>
            services.AddDataPipeline().RegisterNode<DeliverNode>().RegisterEtlContext<IEtlContext>();

        // Internal in Sdk.Adapters, which does not show its internals to this program.
        var create = typeof(AdapterBuilder).GetMethod("CreateHostBuilder", BindingFlags.Static | BindingFlags.NonPublic)!;
        return ((IHostBuilder)create.Invoke(null, [Array.Empty<string>(), configure, register, null])!).Build();
    }

    internal static void Deliver(string pipeline, IEnumerable<string> texts)
    {
        var items = Delivered.GetOrAdd(pipeline, _ => new ConcurrentQueue<string>());
        foreach (var text in texts)
        {
            items.Enqueue(text);
        }
    }
}

[NodeName("DeliverForProbe", 1)]
internal record DeliverNodeConfiguration : NodeConfiguration;

/// <summary>The end of a flush: records what the pipeline sends.</summary>
[NodeConfiguration(typeof(DeliverNodeConfiguration))]
internal sealed class DeliverNode(NodeDelegate next, IEtlContext context) : IPipelineNode
{
    public Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        AdapterAfterRestart.Deliver(context.PipelineRtEntityId.ToString(),
            dataContext.Get<JsonArray>("$")!.Select(x => x!["text"]!.GetValue<string>()));
        return next(dataContext, nodeContext);
    }
}
