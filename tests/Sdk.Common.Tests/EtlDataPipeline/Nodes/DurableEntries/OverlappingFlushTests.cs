using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Two flushes of one buffer key on a healthy disk. The second one finds the chunk files in use on Windows; on
///     Linux the file system lets it open them. Runs alone, because it reads the counter of the whole process.
/// </summary>
[Collection(FullDiskCollection.Name)]
public sealed class OverlappingFlushTests : IDisposable
{
    private const string Key = "key";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("litedb-overlapping-flush-");

    public void Dispose() => _folder.Delete(true);

    [Fact]
    public void HealthyDisk_NoForcedCollection_AndNoWait()
    {
        using var buffer = new EdgeDataBuffer<Dictionary<string, BsonValue>>(NullLoggerFactory.Instance,
            new LiteDbFileFactory(),
            Options.Create(new EdgeDataBufferConfiguration { StoragePath = _folder.FullName }));
        Assert.Equal(1, buffer.AddDataPoint(Key, DataPoint<Dictionary<string, BsonValue>>.CreateNew(
            new Dictionary<string, BsonValue> { ["i"] = 1 })));
        buffer.TryCloseCurrentChunk(Key, true);
        var collections = LeftFileHandles.Shared.Collections;

        var firstFlush = Assert.Single(buffer.GetClosedChunks(Key));
        for (var i = 0; i < 5; i++)
        {
            var failure = Record.Exception(() => Flush(buffer));
            Assert.True(failure == null || LeftFileHandles.IsInUse(failure), $"attempt {i + 1}: {failure}");
        }

        firstFlush.Dispose();

        Assert.Equal(1, Flush(buffer));
        Assert.Equal(collections, LeftFileHandles.Shared.Collections);
    }

    private static int Flush(EdgeDataBuffer<Dictionary<string, BsonValue>> buffer)
    {
        var points = 0;
        foreach (var chunk in buffer.GetClosedChunks(Key))
        {
            using (chunk)
            {
                points += chunk.GetDataPoints().Count();
            }
        }

        return points;
    }
}
