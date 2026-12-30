using FakeItEasy;
using LiteDB;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Load;

/// <summary>
///     AB#11771: buffer chunks written before the per-pipeline buffer (no buffer key) survive the upgrade and are
///     handed to their pipeline only when it is the only BufferData pipeline of the adapter.
/// </summary>
public sealed class LegacyBufferChunkClaimTests : IDisposable
{
    private const string Tenant = "edgetenant";
    private static readonly RtEntityId PipelineA = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private static readonly RtEntityId PipelineB = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private static readonly RtEntityId PipelineWithoutBuffer =
        new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

    private readonly string _storagePath =
        Path.Combine(Path.GetTempPath(), "LegacyBufferChunkClaimTests_" + Guid.NewGuid().ToString("N"));

    private EdgeDataBuffer<Dictionary<string, BsonValue>> _buffer;

    public LegacyBufferChunkClaimTests()
    {
        _buffer = OpenBuffer();
    }

    public void Dispose()
    {
        _buffer.Dispose();
        if (Directory.Exists(_storagePath))
        {
            Directory.Delete(_storagePath, true);
        }
    }

    [Fact]
    public void LegacyChunks_AreStoredWithoutBufferKey_AndSurviveARestart()
    {
        WriteLegacyChunks();

        // restart: a new buffer instance over the same folder
        _buffer.Dispose();
        AssertMetadataHasNoBufferKeyField();
        _buffer = OpenBuffer();

        Assert.Equal(2, _buffer.CountLegacyChunks());
    }

    [Fact]
    public void TryClaim_WhenTheFlushingPipelineIsTheOnlyBufferDataPipeline_ClaimsEveryLegacyChunk()
    {
        WriteLegacyChunks();
        var keyA = $"{Tenant}/{PipelineA}";

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, keyA, Context(PipelineA),
            [Registration(PipelineA, withBuffer: true), Registration(PipelineWithoutBuffer, withBuffer: false)],
            NullLogger.Instance);

        Assert.Equal(2, claimed);
        Assert.Equal(0, _buffer.CountLegacyChunks());
        Assert.Equal(["L1", "L2", "L3"], ReadItems(keyA));
    }

    [Fact]
    public void TryClaim_WhenSeveralBufferDataPipelinesAreRegistered_KeepsTheLegacyChunks()
    {
        WriteLegacyChunks();
        var keyA = $"{Tenant}/{PipelineA}";

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, keyA, Context(PipelineA),
            [Registration(PipelineA, withBuffer: true), Registration(PipelineB, withBuffer: true)],
            NullLogger.Instance);

        Assert.Equal(0, claimed);
        Assert.Equal(2, _buffer.CountLegacyChunks());
        Assert.Empty(ReadItems(keyA));
    }

    [Fact]
    public void TryClaim_WhenAnotherPipelineIsTheOnlyBufferDataPipeline_KeepsTheLegacyChunks()
    {
        WriteLegacyChunks();

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, $"{Tenant}/{PipelineB}", Context(PipelineB),
            [Registration(PipelineA, withBuffer: true)], NullLogger.Instance);

        Assert.Equal(0, claimed);
        Assert.Equal(2, _buffer.CountLegacyChunks());
    }

    [Fact]
    public void TryClaim_WithoutPipelineRegistry_KeepsTheLegacyChunks()
    {
        WriteLegacyChunks();

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, $"{Tenant}/{PipelineA}", Context(PipelineA),
            null, NullLogger.Instance);

        Assert.Equal(0, claimed);
        Assert.Equal(2, _buffer.CountLegacyChunks());
    }

    [Fact]
    public void TryClaim_WhenTheBufferHoldsChunksOfAnotherPipeline_KeepsTheLegacyChunks()
    {
        // Kassandra round 1: B's keyed chunk is stored proof that B ran on this adapter, so the legacy chunks may hold
        // B's items even when only A is registered right now.
        WriteLegacyChunks();
        _buffer.AddDataPoint($"{Tenant}/{PipelineB}", Item("B1"));
        var keyA = $"{Tenant}/{PipelineA}";

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, keyA, Context(PipelineA),
            [Registration(PipelineA, withBuffer: true)], NullLogger.Instance);

        Assert.Equal(0, claimed);
        Assert.Equal(2, _buffer.CountLegacyChunks());
        Assert.Empty(ReadItems(keyA));
    }

    [Fact]
    public void TryClaim_WhenTheRegistryIsNotSettled_KeepsTheLegacyChunks()
    {
        WriteLegacyChunks();

        var claimed = LegacyBufferChunkClaim.TryClaim(_buffer, $"{Tenant}/{PipelineA}", Context(PipelineA),
            null, NullLogger.Instance, "a pipeline registration or configuration update is running");

        Assert.Equal(0, claimed);
        Assert.Equal(2, _buffer.CountLegacyChunks());
    }

    [Fact]
    public void ReportOrphanedChunks_CountsOnlyChunksOfKeysWithoutARegisteredBufferDataPipeline()
    {
        _buffer.AddDataPoint($"{Tenant}/{PipelineA}", Item("A1"));
        _buffer.AddDataPoint($"{Tenant}/{PipelineB}", Item("B1"));
        _buffer.AddDataPoint($"{Tenant}/{PipelineWithoutBuffer}", Item("W1"));

        var orphaned = LegacyBufferChunkClaim.ReportOrphanedChunks(_buffer,
            [Registration(PipelineA, withBuffer: true), Registration(PipelineWithoutBuffer, withBuffer: false)],
            NullLogger.Instance);

        // B is not registered, and the pipeline without a BufferData node does not flush its old key either
        Assert.Equal(2, orphaned);
        Assert.Equal(new Dictionary<string, int>
        {
            [$"{Tenant}/{PipelineA}"] = 1,
            [$"{Tenant}/{PipelineB}"] = 1,
            [$"{Tenant}/{PipelineWithoutBuffer}"] = 1
        }, _buffer.CountChunksByKey());
    }

    [Fact]
    public void ContainsBufferNode_FindsBufferDataNestedInChildTransformations()
    {
        var nested = new NodeDefinitionRoot
        {
            Transformations =
            [
                new ForEachNodeConfiguration
                {
                    IterationPath = "$.items",
                    Transformations = [new BufferNodeConfiguration { Path = "$" }]
                }
            ]
        };

        Assert.True(LegacyBufferChunkClaim.ContainsBufferNode(nested));
        Assert.False(LegacyBufferChunkClaim.ContainsBufferNode(new NodeDefinitionRoot { Transformations = [] }));
    }

    private void WriteLegacyChunks()
    {
        // the key-less API writes exactly what SDK versions before AB#11771 wrote: chunks without a BufferKey
        _buffer.AddDataPoint(null, Item("L1"));
        _buffer.AddDataPoint(null, Item("L2"));
        _buffer.TryCloseCurrentChunk(null, true);
        _buffer.AddDataPoint(null, Item("L3")); // stays open, as after a crash or a restart before the flush
    }

    private List<string> ReadItems(string bufferKey)
    {
        var items = new List<string>();
        foreach (var chunk in _buffer.GetClosedChunks(bufferKey))
        {
            using (chunk)
            {
                items.AddRange(chunk.GetDataPoints().Select(x => x.Data["item"].AsString));
            }
        }

        return items;
    }

    private void AssertMetadataHasNoBufferKeyField()
    {
        using var db = new LiteDatabase(Path.Combine(_storagePath, Constants.MetaDataDatabaseName));
        var documents = db.GetCollection(nameof(ChunkMetadata)).FindAll().ToList();
        Assert.NotEmpty(documents);
        Assert.All(documents, d => Assert.False(d.ContainsKey(nameof(ChunkMetadata.BufferKey))));
    }

    private EdgeDataBuffer<Dictionary<string, BsonValue>> OpenBuffer()
    {
        return new EdgeDataBuffer<Dictionary<string, BsonValue>>(NullLoggerFactory.Instance, new LiteDbFileFactory(),
            Options.Create(new EdgeDataBufferConfiguration { StoragePath = _storagePath }));
    }

    private static DataPoint<Dictionary<string, BsonValue>> Item(string item)
    {
        return DataPoint<Dictionary<string, BsonValue>>.CreateNew(new Dictionary<string, BsonValue>
        {
            ["item"] = item
        });
    }

    private static IEtlContext Context(RtEntityId pipeline)
    {
        var etlContext = A.Fake<IEtlContext>();
        A.CallTo(() => etlContext.TenantId).Returns(Tenant);
        A.CallTo(() => etlContext.PipelineRtEntityId).Returns(pipeline);
        return etlContext;
    }

    private static PipelineRegistration Registration(RtEntityId pipeline, bool withBuffer)
    {
        var root = new NodeDefinitionRoot
        {
            Transformations = withBuffer ? [new BufferNodeConfiguration { Path = "$" }] : []
        };
        return new PipelineRegistration(Tenant, OctoObjectId.GenerateNewId(), pipeline, false, root,
            A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
    }
}
