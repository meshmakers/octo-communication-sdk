// Arguments: <scenario> <memory | folder on a small volume of its own> <failed writes, for buffer and store>.
// Scenarios: buffer, store: the disk runs full while they work; buffer-first, store-first: it is full or almost full
// at the first start; buffer-again, store-again: it runs full again and again, also while a database is opened again;
// buffer-close: it is full or almost full when a flush closes a chunk; store-limit: like store-first, with the real time between two garbage collections; buffer-parallel: it runs full again
// and again under parallel writes and flushes.
// No scenario forces a garbage collection between the full disk and the first write that works again.
// Exit code 0: the store went on after the full disk and lost nothing; 1: a check failed; any other: it crashed.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using LiteDB;
using LiteDbFullDiskProbe;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Options;

if (args[0].StartsWith("mapping-"))
{
    return FirstMapping.Run(args[0], args[1]);
}

const string key = "tenant/pipeline";
var logger = new LastErrorLogger();
var folder = args[1] == "memory" ? "" : args[1];
IStorage storage = folder == "" ? new MemoryStorage() : new DiskStorage(folder);
var failedWrites = int.Parse(args[2]);
var large = new string('x', 100_000);

int[] almostFull = [0, 1, 2, 3, 4, 6, 8, 12, 16, 24, 40, 64];
var leftHandles = LeftFileHandles.Shared;
if (args[0] != "store-limit")
{
    leftHandles.Delay = TimeSpan.FromMilliseconds(200);
}

switch (args[0])
{
    case "buffer":
        RunBuffer();
        break;
    case "store":
        RunStore();
        break;
    case "buffer-first":
        Array.ForEach(almostFull, FirstStartOfBuffer);
        break;
    case "store-first":
        Array.ForEach(almostFull, FirstStartOfStore);
        break;
    case "store-limit":
        FirstStartOfStore(1);
        break;
    case "buffer-again":
        RunBufferAgain();
        break;
    case "store-again":
        RunStoreAgain();
        break;
    case "buffer-close":
        for (var freePages = 0; freePages <= 60; freePages++)
        {
            CloseChunkOnFullDisk(freePages);
        }

        break;
    case "buffer-parallel":
        RunParallel();
        break;
    default:
        throw new ArgumentException($"unknown scenario '{args[0]}'");
}

RunFinalizers();
Console.WriteLine($"PROBE done, {leftHandles.Collections} collections closed files");
return 0;

void RunBuffer()
{
    var buffer = OpenBuffer();
    Check(OnThread(() => buffer.AddDataPoint(key, Point("before"))) == 1, "write before the full disk");

    storage.Fill();
    OnThread(() => FailWrites(() => buffer.AddDataPoint(key, Point(large)) == 0));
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

EdgeDataBuffer<Dictionary<string, BsonValue>> OpenBuffer() => new(logger, storage.Factory,
    Options.Create(new EdgeDataBufferConfiguration { StoragePath = folder }));

DataPoint<Dictionary<string, BsonValue>> Point(string text) =>
    DataPoint<Dictionary<string, BsonValue>>.CreateNew(new Dictionary<string, BsonValue> { ["text"] = text });

// What the scheduled flush of a BufferData node does.
List<string> Flush(EdgeDataBuffer<Dictionary<string, BsonValue>> buffer, bool delete)
{
    var texts = new List<string>();
    FlushTo(buffer, key, delete, texts.Add);
    return texts;
}

void FlushTo(EdgeDataBuffer<Dictionary<string, BsonValue>> buffer, string bufferKey, bool delete, Action<string> send)
{
    buffer.TryCloseCurrentChunk(bufferKey, true);
    foreach (var chunk in buffer.GetClosedChunks(bufferKey))
    {
        using (chunk)
        {
            foreach (var point in chunk.GetDataPoints())
            {
                send(point.Data["text"].AsString);
            }

            buffer.MarkAsSent(chunk);
            if (delete)
            {
                buffer.DeleteChunk(chunk);
            }
        }
    }
}

void FirstStartOfBuffer(int freePages)
{
    storage.Reset();
    storage.Fill(freePages);
    EdgeDataBuffer<Dictionary<string, BsonValue>>? buffer = null;
    var stored = new List<string>();
    for (var i = 0; i < 12; i++)
    {
        var text = i + new string('x', i % 3 == 0 ? 30_000 : 200);
        OnThread(() => Record(() =>
        {
            buffer ??= OpenBuffer();
            if (buffer.AddDataPoint(key, Point(text)) > 0)
            {
                stored.Add(text);
            }
        }));
    }

    Check(freePages > 0 || stored.Count == 0, "a first start on a full disk stores nothing");
    storage.Free();
    Recover($"first start with {freePages} pages", () => Add(() => buffer ??= OpenBuffer(), "after"));
    stored.Add("after");
    Check(!stored.Except(OnThread(() => Flush(buffer!, false))).Any(), $"nothing is lost with {freePages} pages");
    buffer!.Dispose();

    var reopened = OpenBuffer();
    Check(!stored.Except(OnThread(() => Flush(reopened, false))).Any(),
        $"nothing is lost with {freePages} pages after the buffer was opened again");
    reopened.Dispose();
    RunFinalizers();
}

void FirstStartOfStore(int freePages)
{
    storage.Reset();
    storage.Fill(freePages);
    var store = storage.OpenStore();
    var stored = new List<string>();
    for (var i = 0; i < 12; i++)
    {
        Put(i + new string('x', i % 3 == 0 ? 30_000 : 200));
    }

    Check(freePages > 0 || stored.Count == 0, "a first start on a full disk stores nothing");
    storage.Free();
    Recover($"first start with {freePages} pages", () => Put("after"));
    Check(!stored.Except(Read()).Any(), $"nothing is lost with {freePages} pages");
    store.Dispose();

    store = storage.OpenStore();
    Check(!stored.Except(Read()).Any(), $"nothing is lost with {freePages} pages after the store was opened again");
    store.Dispose();
    RunFinalizers();

    Exception? Put(string text) => OnThread(() => Record(() =>
    {
        store.Put("entries", $"{text[..2]}-{text.Length}", JsonValue.Create(text));
        stored.Add(text);
    }));

    List<string> Read() => OnThread(() =>
        store.Read("entries", 100).Select(entry => entry.Value!.GetValue<string>()).ToList());
}

// Every round leaves other pages free, so the disk is full in the write, in its log or in the opening after it.
void RunBufferAgain()
{
    var buffer = OpenBuffer();
    var stored = new List<string>();
    for (var round = 0; round < 40; round++)
    {
        storage.Fill(round % 9);
        for (var i = 0; i < 4; i++)
        {
            Write($"{round}-{i}", i == 1 ? 30_000 : 200);
        }

        storage.Free();
        Recover($"round {round}", () => Write($"{round}-after", 10));
    }

    Check(!stored.Except(OnThread(() => Flush(buffer, false))).Any(), "nothing is lost");
    buffer.Dispose();

    Exception? Write(string id, int size)
    {
        var text = id + new string('x', size);
        var failure = Add(() => buffer, text);
        if (failure == null)
        {
            stored.Add(text);
        }

        return failure;
    }
}

// A write fails and leaves a handle, the file is opened again and works. Later a flush closes the chunk while the disk is
// full: LiteDB fails in the dispose of the database then, tells nobody, and can leave a file with a cut last page.
void CloseChunkOnFullDisk(int freePages)
{
    storage.Reset();
    var buffer = OpenBuffer();
    var stored = new List<string>();
    Write("first");
    buffer.Dispose();

    // From here on the chunk is read from its data file, not only from its log.
    buffer = OpenBuffer();
    storage.Fill();
    Check(Add(() => buffer, large) != null, "a write on the full disk stores nothing");
    storage.Free();
    Recover($"write before the close with {freePages} pages", () => Write("second"));
    for (var i = 0; i < 5; i++)
    {
        Check(Write(i.ToString()) == null, "write after the file was opened again");
    }

    storage.Fill(freePages);
    OnThread(() => Record(() => buffer.TryCloseCurrentChunk(key, true)));
    storage.Free();

    var sent = new List<string>();
    Recover($"chunk closed with {freePages} pages", () => OnThread(() => Record(() =>
    {
        sent.Clear();
        FlushTo(buffer, key, false, sent.Add);
    })));
    Check(sent.SequenceEqual(stored), $"nothing is lost when a chunk is closed with {freePages} pages");
    buffer.Dispose();

    Exception? Write(string id)
    {
        var text = id + new string('x', 20_000);
        var failure = Add(() => buffer, text);
        if (failure == null)
        {
            stored.Add(text);
        }

        return failure;
    }
}

void RunStoreAgain()
{
    var store = storage.OpenStore();
    var stored = new List<string>();
    for (var round = 0; round < 40; round++)
    {
        storage.Fill(round % 9);
        for (var i = 0; i < 4; i++)
        {
            Write($"{round}-{i}", i == 1 ? 30_000 : 200);
        }

        storage.Free();
        Recover($"round {round}", () => Write($"{round}-after", 10));
    }

    Check(!stored.Except(OnThread(() => store.Read("entries", 1000).Select(entry => entry.Key).ToList())).Any(),
        "nothing is lost");
    store.Dispose();

    Exception? Write(string id, int size)
    {
        var failure = OnThread(() => Record(() => store.Put("entries", id, JsonValue.Create(new string('x', size)))));
        if (failure == null)
        {
            stored.Add(id);
        }

        return failure;
    }
}

// The buffer logs a failed write and returns 0; only a chunk that cannot be opened is thrown.
Exception? Add(Func<EdgeDataBuffer<Dictionary<string, BsonValue>>> buffer, string text) => OnThread(() =>
{
    var count = 0;
    logger.LastError = null;
    return Record(() => count = buffer().AddDataPoint(key, Point(text))) ??
           (count > 0 ? null : logger.LastError ?? new InvalidOperationException("the point was not stored"));
});

// The time from "space is back" to the first write that works: at once, or when the time between two garbage collections
// is over. It tries only these two times: every failed open allocates so much that about 20 of them bring a garbage
// collection of their own, which a quiet adapter does not get.
void Recover(string what, Func<Exception?> write)
{
    var time = Stopwatch.StartNew();
    var first = write();
    if (first == null)
    {
        Check(time.Elapsed < TimeSpan.FromSeconds(2), $"{what}: the first write took {time.Elapsed}");
        return;
    }

    Thread.Sleep(leftHandles.Delay + TimeSpan.FromMilliseconds(50));
    var second = write();
    Check(second == null, $"{what}: no write works after {time.Elapsed}, {leftHandles.Collections} collections" +
                          $"{Environment.NewLine}first: {first}{Environment.NewLine}second: {second}");
    Console.WriteLine($"PROBE {what}: the first write worked after {time.ElapsedMilliseconds} ms ({first.Message})");
}

// Writers and flushes of two pipelines while the databases are given up and opened again under them.
void RunParallel()
{
    var buffer = OpenBuffer();
    string[] keys = ["tenant/one", "tenant/two"];
    var stored = new ConcurrentDictionary<string, bool>();
    var sent = new ConcurrentDictionary<string, bool>();
    var rejected = 0;
    var isDone = false;
    var time = Stopwatch.StartNew();

    var writers = Enumerable.Range(0, 4).Select(writer => Start(() =>
    {
        var bufferKey = keys[writer % 2];
        for (var i = 0; i < 150 || (Volatile.Read(ref rejected) < 20 && time.Elapsed < TimeSpan.FromMinutes(1)); i++)
        {
            var text = $"{bufferKey}|{writer}|{i}|" + new string('x', i % 5 == 0 ? 20_000 : 300);
            var isStored = false;
            Record(() => isStored = buffer.AddDataPoint(bufferKey, Point(text)) > 0);
            if (isStored)
            {
                stored[text] = true;
            }
            else
            {
                Interlocked.Increment(ref rejected);
            }
        }
    })).ToList();
    var flushes = keys.Select(bufferKey => Start(() =>
    {
        while (!Volatile.Read(ref isDone))
        {
            Record(() => FlushTo(buffer, bufferKey, true, text => Send(bufferKey, text)));
            Thread.Sleep(3);
        }
    })).ToList();
    var disk = Start(() =>
    {
        var random = new Random(1);
        while (!Volatile.Read(ref isDone))
        {
            storage.Fill(random.Next(40));
            Thread.Sleep(random.Next(1, 6));
            storage.Free();
            Thread.Sleep(random.Next(1, 6));
        }
    });

    writers.ForEach(thread => thread.Join());
    Volatile.Write(ref isDone, true);
    flushes.ForEach(thread => thread.Join());
    disk.Join();

    foreach (var bufferKey in keys)
    {
        Recover("last flush", () => OnThread(() =>
            Record(() => FlushTo(buffer, bufferKey, true, text => Send(bufferKey, text)))));
    }

    buffer.Dispose();
    var lost = stored.Keys.Count(text => !sent.ContainsKey(text));
    Console.WriteLine($"PROBE parallel: {stored.Count} stored, {rejected} rejected, {sent.Count} sent, {lost} lost");
    Check(rejected >= 20, "the disk was full during the writes");
    Check(lost == 0, "every stored point is sent");
    Check(leftHandles.RememberedFiles <= 1 + keys.Length,
        $"deleted chunks are forgotten, only the metadata and the open chunks can be left: {leftHandles.RememberedFiles}");

    void Send(string bufferKey, string text)
    {
        Check(text.StartsWith(bufferKey + "|"), "a flush sends only the points of its own key");
        sent[text] = true;
    }

    static Thread Start(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        return thread;
    }
}

void RunStore()
{
    var store = storage.OpenStore();
    OnThread(() => Put("before", 1));

    storage.Fill();
    OnThread(() => FailWrites(() =>
    {
        store.Put("entries", "large", JsonValue.Create(large));
        return false;
    }));
    Check(OnThread(() => store.TryGet("entries", "before", out _)), "read on the full disk");
    storage.Free();

    var time = Stopwatch.StartNew();
    OnThread(() => Put("after", 2));
    RunFinalizers();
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

// All on one living thread, as on a thread pool: what LiteDB keeps per thread must not pile up either.
bool FailWrites(Func<bool> writeFails)
{
    if (failedWrites == 1)
    {
        // Without the measurement: its garbage collection would close what LiteDB leaves open.
        var isRejected = true;
        Record(() => isRejected = writeFails());
        Check(isRejected, "a write on the full disk stores nothing");
        return true;
    }

    var warmUp = Math.Min(10, failedWrites - 1);
    var started = Measure();
    for (var i = 0; i < failedWrites; i++)
    {
        if (i == warmUp)
        {
            started = Measure();
        }

        var failed = true;
        Record(() => failed = writeFails());
        Check(failed, "a write on the full disk stores nothing");
    }

    var ended = Measure();
    var kilobytes = (ended.Memory - started.Memory) / 1024;
    var handles = ended.Handles - started.Handles;
    Console.WriteLine($"PROBE {failedWrites} failed writes: {kilobytes} KB, {handles} handles more");
    Check(kilobytes < 5_000 && handles < 50, "failed writes keep neither memory nor file handles");
    return true;
}

(long Memory, int Handles) Measure()
{
    RunFinalizers();
    using var process = Process.GetCurrentProcess();
    var handles = OperatingSystem.IsLinux() ? Directory.GetFiles("/proc/self/fd").Length : process.HandleCount;
    return (GC.GetTotalMemory(true), handles);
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
