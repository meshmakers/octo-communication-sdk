// Arguments: <buffer|store> <memory | folder on a small volume of its own> <failed writes>.
// Exit code 0: the store went on after the full disk and lost nothing; 1: a check failed; any other: it crashed.

using System.Diagnostics;
using System.Text.Json.Nodes;
using LiteDB;
using LiteDbFullDiskProbe;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

const string key = "tenant/pipeline";
var folder = args[1] == "memory" ? "" : args[1];
IStorage storage = folder == "" ? new MemoryStorage() : new DiskStorage(folder);
var failedWrites = int.Parse(args[2]);
var large = new string('x', 100_000);

if (args[0] == "buffer")
{
    RunBuffer();
}
else
{
    RunStore();
}

RunFinalizers();
Console.WriteLine("PROBE done");
return 0;

void RunBuffer()
{
    var buffer = OpenBuffer();
    Check(OnThread(() => buffer.AddDataPoint(key, Point("before"))) == 1, "write before the full disk");

    storage.Fill();
    var started = Measure();
    for (var i = 0; i < failedWrites; i++)
    {
        var stored = 0;
        OnThread(() => Record(() => stored = buffer.AddDataPoint(key, Point(large))));
        Check(stored == 0, "a write on the full disk stores nothing");
    }

    ReportGrowth(started);
    if (failedWrites > 1)
    {
        Check(OnThread(() => Record(() => buffer.TryCloseCurrentChunk(key, true))) != null,
            "a flush on the full disk fails");
        storage.Free();
        Check(OnThread(() => buffer.AddDataPoint(key, Point("after"))) > 0, "write with space again, before a flush");
    }
    else
    {
        storage.Free();
        Check(OnThread(() => Flush(buffer, false)) is ["before"], "flush with space again");
        RunFinalizers();
        Check(OnThread(() => buffer.AddDataPoint(key, Point("after"))) > 0, "write with space again");
    }

    RunFinalizers();
    Check(OnThread(() => Flush(buffer, false)) is ["before", "after"], "both points are flushed");
    buffer.Dispose();

    var reopened = OpenBuffer();
    Check(OnThread(() => Flush(reopened, true)) is ["before", "after"], "read after the buffer was opened again");
    Check(OnThread(() => Flush(reopened, true)) is [], "nothing left after the chunk was deleted");
    reopened.Dispose();
}

EdgeDataBuffer<Dictionary<string, BsonValue>> OpenBuffer() => new(NullLoggerFactory.Instance, storage.Factory,
    Options.Create(new EdgeDataBufferConfiguration { StoragePath = folder }));

DataPoint<Dictionary<string, BsonValue>> Point(string text) =>
    DataPoint<Dictionary<string, BsonValue>>.CreateNew(new Dictionary<string, BsonValue> { ["text"] = text });

// What the scheduled flush of a BufferData node does.
List<string> Flush(EdgeDataBuffer<Dictionary<string, BsonValue>> buffer, bool delete)
{
    var texts = new List<string>();
    buffer.TryCloseCurrentChunk(key, true);
    foreach (var chunk in buffer.GetClosedChunks(key).ToList())
    {
        texts.AddRange(chunk.GetDataPoints().Select(point => point.Data["text"].AsString));
        buffer.MarkAsSent(chunk);
        if (delete)
        {
            buffer.DeleteChunk(chunk);
        }

        chunk.Dispose();
    }

    return texts;
}

void RunStore()
{
    var store = storage.OpenStore();
    OnThread(() => Put("before", 1));

    storage.Fill();
    var started = Measure();
    for (var i = 0; i < failedWrites; i++)
    {
        Check(OnThread(() => Record(() => store.Put("entries", "large", JsonValue.Create(large)))) != null,
            "a write on the full disk throws");
    }

    ReportGrowth(started);
    Check(OnThread(() => store.TryGet("entries", "before", out _)), "read on the full disk");
    storage.Free();
    RunFinalizers();

    var time = Stopwatch.StartNew();
    OnThread(() => Put("after", 2));
    OnThread(() => Record(store.CheckWritable) is { } e ? throw e : true);
    Check(time.Elapsed < TimeSpan.FromSeconds(30), "a write with space again does not wait for a lock");
    store.Dispose();

    store = storage.OpenStore();
    Check(OnThread(() => store.Read("entries", 10).Select(entry => entry.Key).ToList()) is ["before", "after"],
        "read after the store was opened again");
    store.Dispose();

    bool Put(string entry, int value)
    {
        store.Put("entries", entry, JsonValue.Create(value));
        return true;
    }
}

(long Memory, int Handles) Measure()
{
    RunFinalizers();
    using var process = Process.GetCurrentProcess();
    var handles = OperatingSystem.IsLinux() ? Directory.GetFiles("/proc/self/fd").Length : process.HandleCount;
    return (GC.GetTotalMemory(true), handles);
}

void ReportGrowth((long Memory, int Handles) started)
{
    var (memory, handles) = Measure();
    Console.WriteLine($"PROBE {failedWrites} failed writes: {(memory - started.Memory) / 1024} KB, " +
                      $"{handles - started.Handles} handles more");
}

void RunFinalizers()
{
    for (var i = 0; i < 3; i++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}

Exception? Record(Action action)
{
    try
    {
        action();
        return null;
    }
    catch (Exception e)
    {
        return e;
    }
}

// Pipeline runs come from changing threads, and a LiteDB transaction belongs to its thread.
T OnThread<T>(Func<T> action)
{
    T result = default!;
    Exception? failure = null;
    var thread = new Thread(() => failure = Record(() => result = action()));
    thread.Start();
    thread.Join();
    Check(failure == null, $"an operation threw {failure}");
    return result;
}

void Check(bool condition, string what)
{
    if (!condition)
    {
        Console.WriteLine("PROBE FAILED: " + what);
        Environment.Exit(1);
    }
}
