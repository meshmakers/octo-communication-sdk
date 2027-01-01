using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Buffering;

using Data = Dictionary<string, BsonValue>;

/// <summary>
///     The mapper of the edge buffer keeps the format of LiteDB's shared mapper, which wrote the files before. That no
///     thread sees half a mapping of its own types is tested in <c>LiteDbFirstMappingTests</c>, in processes of their own.
/// </summary>
public sealed class EdgeBufferMapperTests : IDisposable
{
    private const string Key = "tenant/pipeline";
    private readonly string _folder = Directory.CreateTempSubdirectory("edge-buffer-mapper-").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, true);
    }

    /// <summary>
    ///     The files in <c>TestData/EdgeBuffer</c> were written by <c>EdgeDataBuffer</c> while it still used the shared
    ///     mapper: one closed and one open chunk with two data points each.
    /// </summary>
    [Fact]
    public void FilesOfTheSharedMapper_AreReadAndContinued()
    {
        OldBufferFiles.CopyTo(_folder, "EdgeBuffer");

        using var buffer = OpenBuffer();
        Assert.Equal(2, buffer.CountChunksByKey()[Key]);
        Assert.Equal(3, buffer.AddDataPoint(Key, DataPoint<Data>.CreateNew(new Data { ["text"] = "new" })));
        var points = Flush(buffer);

        Assert.Equal(["closed 1", "closed 2", "open 1", "open 2", "new"], points.Select(x => x.Data["text"].AsString));
        Assert.Equal([1, 2, 1, 2, 3], points.Select(x => x.Id));
        Assert.All(points.Take(4), point =>
        {
            Assert.Equal(new BsonValue(5_000_000_000L), point.Data["long"]);
            Assert.Equal(BsonType.Double, point.Data["double"].Type);
            Assert.True(point.Data["bool"].AsBoolean);
            Assert.Null(point.Data["null"]);
            Assert.Equal("two", point.Data["nested"]["list"][1].AsString);
            Assert.InRange(point.BufferedAt, new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        });
    }

    [Fact]
    public void Documents_AreTheSameAsOfTheSharedMapper()
    {
        var time = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.FromHours(1));
        var point = new DataPoint<Data>
        {
            Id = 7, BufferedAt = time,
            Data = new Data
            {
                ["text"] = " a ", ["empty"] = "", ["null"] = BsonValue.Null, ["missing"] = null!, ["number"] = 1.0,
                ["_type"] = "sensor", ["_id"] = 1, ["nested"] = new BsonDocument { ["_type"] = "x" }
            }
        };
        var metadata = new ChunkMetadata
        {
            Id = Guid.NewGuid(), FileName = "chunk.omedb", CreatedAt = time, ClosedAt = time, DataCount = 3,
            State = ChunkedDataBufferState.Closed, BufferKey = Key
        };

        AssertSameDocument(point);
        AssertSameDocument(metadata);
        Assert.Equal(["_id", "Data", "BufferedAt"], EdgeBufferMapper<Data>.Instance.ToDocument(point).Keys);
    }

    /// <summary>What <c>BufferData</c> stores: every kind of JSON value, and every kind of value LiteDB knows.</summary>
    [Fact]
    public void EveryKindOfValue_IsStoredWithTheTypesMappedUpFront()
    {
        const string json = """
            {"object":{"_type":"x","a":{"b":[{"c":null}]}},"emptyObject":{},"array":[1,[2.5,"x"],{"d":true},null],"emptyArray":[],
             "integer":1,"long":5000000000,"double":1.0,"text":" t ","emptyText":"","date":"2026-12-31T12:00:00Z",
             "true":true,"false":false,"null":null}
            """;
        BsonValue[] values =
        [
            1, 2L, 1.5, 2.5m, "text", true, DateTime.UnixEpoch, Guid.Empty, ObjectId.Empty, new byte[] { 1 },
            BsonValue.MinValue, BsonValue.MaxValue, new BsonDocument(), new BsonArray()
        ];
        var late = new ConcurrentBag<Type>();
        EdgeBufferMapping.BeforeMember = (type, _) => late.Add(type);
        try
        {
            using var buffer = OpenBuffer();
            buffer.AddDataPoint(Key, DataPoint<Data>.CreateNew(LiteDbBsonConverter.ToDictionary(JsonNode.Parse(json))));
            buffer.AddDataPoint(Key, DataPoint<Data>.CreateNew(new Data()));
            buffer.AddDataPoint(Key, DataPoint<Data>.CreateNew(
                values.Index().ToDictionary(x => "v" + x.Index, x => x.Item)));

            var points = Flush(buffer);

            Assert.Equal(3, points.Count);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), LiteDbBsonConverter.FromDictionary(points[0].Data)));
            Assert.Empty(points[1].Data);
            Assert.Equal(values.Select(x => x.Type), points[2].Data.Values.Select(x => x.Type));
        }
        finally
        {
            EdgeBufferMapping.BeforeMember = null;
        }

        Assert.Empty(late.Except([typeof(ChunkMetadata), typeof(DataPoint<Data>), typeof(Data)]));
    }

    /// <summary>A class the type of the buffer does not name is mapped late, but no second thread sees it incomplete.</summary>
    [Fact]
    public async Task ClassInsideTheData_UsedByTwoThreadsAtOnce_IsStoredCompletely()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        EdgeBufferMapping.BeforeMember = (type, member) =>
        {
            if (type == typeof(Late) && member.Name == nameof(Late.Second) && !reached.IsSet)
            {
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };
        try
        {
            var first = Task.Run(Store, cancellationToken);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(20), cancellationToken), "the mapping was held");
            var second = Task.Run(Store, cancellationToken);
            await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
            release.Set();

            foreach (var document in await Task.WhenAll(first, second))
            {
                Assert.Equal("a", document["Data"]["First"].AsString);
                Assert.Equal("b", document["Data"]["Second"].AsString);
            }
        }
        finally
        {
            release.Set();
            EdgeBufferMapping.BeforeMember = null;
        }

        static BsonDocument Store() => EdgeBufferMapper<object>.Instance.ToDocument(
            new DataPoint<object> { Data = new Late { First = "a", Second = "b" } });
    }

    [Fact]
    public void NameOfATypeInADocument_IsNotUsed()
    {
        var mapper = EdgeBufferMapper<object>.Instance;
        var document = mapper.ToDocument(new DataPoint<object> { Data = new Named { Text = "a" } });
        Assert.True(document["Data"]["_type"].IsString);

        Assert.Throws<LiteException>(() => mapper.ToObject<DataPoint<object>>(document));
    }

    private static void AssertSameDocument<T>(T item)
    {
        Assert.Equal(BsonMapper.Global.ToDocument(item).ToString(),
            EdgeBufferMapper<Data>.Instance.ToDocument(item).ToString());
    }

    private EdgeDataBuffer<Data> OpenBuffer() => new(NullLoggerFactory.Instance, new LiteDbFileFactory(),
        Options.Create(new EdgeDataBufferConfiguration { StoragePath = _folder }));

    private static List<DataPoint<Data>> Flush(EdgeDataBuffer<Data> buffer)
    {
        buffer.TryCloseCurrentChunk(Key, true);
        var points = new List<DataPoint<Data>>();
        foreach (var chunk in buffer.GetClosedChunks(Key))
        {
            using (chunk)
            {
                points.AddRange(chunk.GetDataPoints());
            }
        }

        return points;
    }

    /// <summary>
    ///     Only for <see cref="ClassInsideTheData_UsedByTwoThreadsAtOnce_IsStoredCompletely" />: the mapper keeps a mapping
    ///     for the whole process, so a test that uses this class before leaves that one nothing to hold.
    /// </summary>
    public sealed class Late
    {
        public string? First { get; init; }
        public string? Second { get; init; }
    }

    public sealed class Named
    {
        public string? Text { get; init; }
    }
}
