using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

namespace LiteDbFullDiskProbe;

using Data = Dictionary<string, BsonValue>;
using Buffer = EdgeDataBuffer<Dictionary<string, BsonValue>>;

/// <summary>
///     What a second thread stores while the first thread still maps the type. The mapping is made once per process, so
///     every scenario needs a process of its own. It is held open before one member (members before it are already
///     mapped), so nothing depends on luck. The hold works in the mapper of the buffer and in LiteDB's shared one, so
///     a scenario fails for its lost data, not for a hold that is never reached, when the buffer uses the shared one.
///     Arguments: scenario, member at which the mapping is held.
/// </summary>
internal static class FirstMapping
{
    internal static readonly ManualResetEventSlim Reached = new();
    internal static readonly ManualResetEventSlim Release = new();
    private static readonly List<string> Problems = [];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static int Run(string scenario, string member)
    {
        var folder = Directory.CreateTempSubdirectory("litedb-first-mapping-").FullName;
        try
        {
            switch (scenario)
            {
                // Two buffers in one process, as test classes that run in parallel have them.
                case "mapping-two-buffers":
                    Hold(typeof(DataPoint<Data>), member);
                    Overlap(Open(folder, "one"), Open(folder, "two"));
                    break;
                // One buffer, two pipelines: what an adapter has.
                case "mapping-one-buffer":
                    Hold(typeof(DataPoint<Data>), member);
                    var shared = Open(folder, "one");
                    Overlap(shared, shared);
                    break;
                case "mapping-metadata":
                    Hold(typeof(ChunkMetadata), member);
                    Overlap(Open(folder, "one"), Open(folder, "two"));
                    break;
                // The host of an edge adapter after a restart, eight pipelines at once.
                case "mapping-adapter":
                    AdapterAfterRestart.Run(folder, member);
                    break;
                case "mapping-durable":
                    Durable(folder);
                    break;
                default:
                    throw new ArgumentException($"unknown scenario '{scenario}'");
            }
        }
        finally
        {
            Release.Set();
        }

        var inSharedMapper = string.Join(", ", TypesInSharedMapper());
        Check(inSharedMapper == "", $"nothing is mapped in the mapper LiteDB shares with other code: [{inSharedMapper}]");
        foreach (var problem in Problems)
        {
            Say("PROBLEM " + problem);
        }

        return Problems.Count == 0 ? 0 : 1;
    }

    private static Type? HeldType { get; set; }
    private static string? HeldMember { get; set; }

    internal static void Hold(Type type, string member)
    {
        HeldType = type;
        HeldMember = member;
        EdgeBufferMapping.BeforeMember = HoldAtMember;
        BsonMapper.Global.ResolveMember = (mapped, info, _) => HoldAtMember(mapped, info);
    }

    /// <summary>Called for every type that is mapped, on the thread that maps it.</summary>
    internal static Action<Type>? OnMapping { get; set; }

    private static void HoldAtMember(Type type, MemberInfo info)
    {
        OnMapping?.Invoke(type);
        if (type == HeldType && info.Name == HeldMember && !Reached.IsSet)
        {
            Say($"mapping of {type.Name} held before member {info.Name}");
            Reached.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
        }
    }

    private static void Overlap(Lazy<Buffer> one, Lazy<Buffer> two)
    {
        var first = Task.Run(() => Say("first: add F1 -> " + Add(one, "first", "F1")));
        if (!Reached.Wait(TimeSpan.FromSeconds(20)))
        {
            throw new InvalidOperationException("the mapping was never held: the scenario proves nothing");
        }

        var second = Task.Run(() => Say("second: add S1 while the mapping is held -> " + Add(two, "second", "S1")));
        var waited = !second.Wait(TimeSpan.FromSeconds(3));
        Check(waited, "the second thread waits for the mapping");
        Release.Set();
        Task.WaitAll(first, second);

        foreach (var text in new[] { "S2", "S3", "S4" })
        {
            Say($"second: add {text} -> {Add(two, "second", text)}");
        }

        Say("second: flush 1 " + Flush(two, "second", ["S1", "S2", "S3", "S4"]));
        Say($"second: add S5 into the next chunk -> {Add(two, "second", "S5")}");
        Say("second: flush 2 " + Flush(two, "second", ["S5"]));
        Say("first: flush " + Flush(one, "first", ["F1"]));
        ReadAgainAndDispose(one);
        if (!ReferenceEquals(one, two))
        {
            ReadAgainAndDispose(two);
        }
    }

    private static void ReadAgainAndDispose(Lazy<Buffer> lazy)
    {
        var buffer = lazy.Value;
        foreach (var key in new[] { "first", "second" })
        {
            var left = buffer.GetClosedChunks(key).ToList();
            foreach (var chunk in left)
            {
                var file = ((ChunkedDataBuffer<Data>)chunk).Metadata.FileName;
                chunk.Dispose();
                Say($"left for '{key}', raw: {Raw(file)}");
            }
        }

        buffer.Dispose();
    }

    private static void Durable(string folder)
    {
        using var store = new LiteDbDurableEntryStore(Options.Create(new DurableEntryStoreOptions
        {
            FilePath = Path.Combine(folder, "durable.db")
        }));
        store.CheckWritable();
        store.PutMany([new DurableEntry("area", "k1", JsonNode.Parse("""{"a":[1,{"b":2}]}""")),
            new DurableEntry("area", "k2", null)]);
        Check(store.TryGet("area", "k1", out var value) && value!.ToJsonString() == """{"a":[1,{"b":2}]}""", "durable read");
        Check(store.Read("area", 10).Count == 2 && store.Confirm("area", "k1"), "durable read and confirm");
    }

    // Opened by the first thread that uses it, as the services of an adapter do it: the buffer maps its types then.
    private static Lazy<Buffer> Open(string folder, string name) => new(() => new Buffer(new ConsoleLogger(name),
        new LiteDbFileFactory(),
        Options.Create(new EdgeDataBufferConfiguration { StoragePath = Path.Combine(folder, name) })));

    private static DataPoint<Data> Point(string text) => DataPoint<Data>.CreateNew(new Data { ["text"] = text });

    private static string Add(Lazy<Buffer> buffer, string key, string text)
    {
        try
        {
            var count = buffer.Value.AddDataPoint(key, Point(text));
            if (count == 0)
            {
                Problem($"{text} was not stored (only logged)");
            }

            return count.ToString();
        }
        catch (Exception e)
        {
            Problem($"{text}: {e.GetType().Name}: {e.Message}");
            return e.GetType().Name;
        }
    }

    // As BufferRetrievalNode does it: a chunk that fails stays, one that was sent is deleted.
    private static string Flush(Lazy<Buffer> lazy, string key, string[] expected)
    {
        var sent = new List<string>();
        try
        {
            var buffer = lazy.Value;
            buffer.TryCloseCurrentChunk(key, true);
            foreach (var chunk in buffer.GetClosedChunks(key).ToList())
            {
                try
                {
                    var texts = chunk.GetDataPoints().Select(x => x.Data["text"].AsString).ToList();
                    sent.AddRange(texts);
                    buffer.MarkAsSent(chunk);
                    buffer.DeleteChunk(chunk);
                }
                catch (Exception e)
                {
                    Say($"flush of a chunk failed: {e.GetType().Name}: {e.Message}");
                }
                finally
                {
                    chunk.Dispose();
                }
            }
        }
        catch (Exception e)
        {
            Say($"flush failed: {e.GetType().Name}: {e.Message}");
        }

        if (!sent.SequenceEqual(expected))
        {
            Problem($"flush of '{key}' sent [{string.Join(",", sent)}], expected [{string.Join(",", expected)}]");
        }

        return $"[{string.Join(",", sent)}]";
    }

    internal static void LeaveClosedChunk(string folder, string key)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"old-{Guid.NewGuid():N}.omedb");
        using (var chunk = new LiteDatabase(file))
        {
            chunk.GetCollection("data", BsonAutoId.Int32).Insert(new BsonDocument
            {
                ["Data"] = new BsonDocument { ["text"] = "old" }, ["BufferedAt"] = DateTime.UtcNow
            });
        }

        using var metadata = new LiteDatabase(Path.Combine(folder, Constants.MetaDataDatabaseName));
        metadata.GetCollection(nameof(ChunkMetadata)).Insert(new BsonDocument
        {
            ["_id"] = Guid.NewGuid(), ["CreatedAt"] = DateTime.UtcNow, ["FileName"] = file,
            ["State"] = nameof(ChunkedDataBufferState.Closed), ["DataCount"] = 1, ["BufferKey"] = key
        });
    }

    private static string Raw(string file)
    {
        using var database = new LiteDatabase(file);
        return string.Join(" ", database.GetCollection("data").FindAll().Select(x => x.ToString()));
    }

    private static IEnumerable<string> TypesInSharedMapper()
    {
        var field = typeof(BsonMapper).GetField("_entities", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((IDictionary)field.GetValue(BsonMapper.Global)!).Keys.Cast<Type>().Select(x => x.Name);
    }

    internal static void Check(bool ok, string what)
    {
        Say((ok ? "ok: " : "NOT: ") + what);
        if (!ok)
        {
            Problem(what);
        }
    }

    private static void Problem(string text)
    {
        lock (Problems)
        {
            Problems.Add(text);
        }
    }

    internal static void Say(string text)
    {
        lock (Clock)
        {
            Console.WriteLine($"{Clock.ElapsedMilliseconds,6} {text}");
        }
    }

    private sealed class ConsoleLogger(string name) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Say($"{name} log {logLevel}: {formatter(state, exception)} {exception?.GetType().Name} {exception?.Message}");
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
