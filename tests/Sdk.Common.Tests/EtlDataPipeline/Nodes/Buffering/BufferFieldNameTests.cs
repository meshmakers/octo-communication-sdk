using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using LiteDB;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Buffering;

using Data = Dictionary<string, BsonValue>;

/// <summary>
///     AB#11916: the field name <c>_type</c> has no meaning for the edge buffer. Real <c>BufferData</c> node, real buffer
///     files and the real node that flushes them.
/// </summary>
public sealed class BufferFieldNameTests : IDisposable
{
    private static readonly string[] ClosedItems =
    [
        """{"item":"closed 1"}""",
        """{"item":"closed 2","_type":"sensor","long":5000000000,"none":null,"nested":{"_type":"x","list":[1,2.5]}}""",
        """{"item":"closed 3","_TYPE":""}"""
    ];

    private static readonly string[] OpenItems = ["""{"item":"open 1","_Type":"sensor"}"""];

    private readonly string _folder = Directory.CreateTempSubdirectory("buffer-field-name-").FullName;
    private readonly IEtlContext _context = A.Fake<IEtlContext>();

    private readonly ServiceProvider _services =
        new ServiceCollection().AddSingleton(A.Fake<IBufferScheduler>()).BuildServiceProvider();

    public BufferFieldNameTests()
    {
        A.CallTo(() => _context.TenantId).Returns("tenant");
        A.CallTo(() => _context.PipelineRtEntityId)
            .Returns(new RtEntityId("System.Communication/Pipeline", new OctoObjectId("65d5c447b420da3fb12381bc")));
    }

    private string Key => BufferNode.GetBufferKey(_context);

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("_type", "sensor")]
    [InlineData("_Type", "sensor")]
    [InlineData("_TYPE", "sensor")]
    [InlineData("_type", "")]
    public async Task TextFieldNamedType_IsDeliveredUnchanged_WithTheOtherPointsOfItsChunk(string name, string value)
    {
        string[] items =
        [
            """{"item":"before"}""",
            new JsonObject
            {
                ["item"] = "X", [name] = value, ["none"] = null,
                ["nested"] = new JsonObject { [name] = value, ["list"] = new JsonArray(1, 2.5, true, null) }
            }.ToJsonString(),
            """{"item":"after"}"""
        ];
        using var buffer = OpenBuffer();
        foreach (var item in items)
        {
            await BufferAsync(buffer, item);
        }

        AssertSame(items, await FlushAsync(buffer));
        Assert.Empty(await FlushAsync(buffer));
    }

    [Fact]
    public async Task LargeChunkWithATextFieldNamedType_DeliversEveryPointOnce()
    {
        var points = Enumerable.Range(1, 2200).Select(number =>
        {
            var data = new Data { ["number"] = number };
            if (number == 1100)
            {
                data["_type"] = "sensor";
            }

            return DataPoint<Data>.CreateNew(data);
        }).ToList();
        using var buffer = OpenBuffer();
        Assert.Equal(2200, buffer.GetOrCreateOpenChunk(Key).AddDataPoints(points));

        var delivered = new List<JsonNode?>();
        for (var flush = 0; flush < 3; flush++)
        {
            delivered.AddRange(await FlushAsync(buffer));
        }

        Assert.Equal(Enumerable.Range(1, 2200), delivered.Select(x => x!["number"]!.GetValue<int>()));
        Assert.Equal("sensor", delivered[1099]!["_type"]!.GetValue<string>());
    }

    /// <summary>
    ///     The files in <c>TestData/EdgeBufferTypeField</c> were written before the change: a closed chunk, which that
    ///     version could not send, and an open one.
    /// </summary>
    [Fact]
    public async Task ChunksWrittenBeforeTheChange_AreDelivered()
    {
        OldBufferFiles.CopyTo(_folder, "EdgeBufferTypeField");
        using var buffer = OpenBuffer();
        Assert.Equal(2, buffer.CountChunksByKey()[Key]);
        const string added = """{"item":"new"}""";
        await BufferAsync(buffer, added);

        AssertSame([.. ClosedItems, .. OpenItems, added], await FlushAsync(buffer));
        Assert.Empty(await FlushAsync(buffer));
    }

    private EdgeDataBuffer<Data> OpenBuffer() => new(NullLoggerFactory.Instance, new LiteDbFileFactory(),
        Options.Create(new EdgeDataBufferConfiguration { StoragePath = _folder }));

    private async Task BufferAsync(EdgeDataBuffer<Data> buffer, string json)
    {
        var (data, node) = CreateContext("BufferData", new BufferNodeConfiguration { Path = "$" }, json);
        await new BufferNode((_, _) => Task.CompletedTask, buffer, _context, A.Fake<IEtlDataOrchestrator>())
            .ProcessObjectAsync(data, node);
    }

    private async Task<List<JsonNode?>> FlushAsync(EdgeDataBuffer<Data> buffer)
    {
        var delivered = new List<JsonNode?>();
        var (data, node) = CreateContext("BufferRetrievalNode",
            new BufferRetrievalNodeConfiguration { BufferKey = Key }, "{}");
        await new BufferRetrievalNode((context, _) =>
        {
            delivered.AddRange(context.Get<JsonNode>("$")!.AsArray().Select(x => x?.DeepClone()));
            return Task.CompletedTask;
        }, buffer).ProcessObjectAsync(data, node);
        return delivered;
    }

    private (DataContextImpl Data, INodeContext Node) CreateContext(string name, NodeConfiguration configuration,
        string json)
    {
        var data = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(_services, A.Fake<IPipelineLogger>(), data);
        return (data, root.RegisterChildNode(name, 0, configuration, data));
    }

    private static void AssertSame(IEnumerable<string> expected, IEnumerable<JsonNode?> actual)
    {
        Assert.Equal(expected, actual.Select(x => x!.ToJsonString()));
    }
}
