using System.Text;
using System.Text.Json.Nodes;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

public sealed class LiteDbDurableEntryStoreTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "LiteDbDurableEntryStoreTests_" + Guid.NewGuid().ToString("N"));

    private readonly List<LiteDbDurableEntryStore> _stores = [];

    private string FilePath => Path.Combine(_tempDirectory, "nested", "durable-entries.db");

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    private LiteDbDurableEntryStore CreateStore(string? filePath = null)
    {
        var store = new LiteDbDurableEntryStore(
            Options.Create(new DurableEntryStoreOptions { FilePath = filePath ?? FilePath }));
        _stores.Add(store);
        return store;
    }

    [Fact]
    public void Put_ThenTryGet_ReturnsTheValue_AndCreatesTheFolder()
    {
        var store = CreateStore();
        var value = JsonNode.Parse("""{ "amount": 12.5, "count": 3, "name": "a", "tags": [ "x", 1, true, null ], "nested": { "ok": false } }""");

        store.Put("entries", "k-1", value);

        Assert.True(File.Exists(FilePath));
        Assert.True(store.TryGet("entries", "k-1", out var read));
        Assert.Equal(value!.ToJsonString(), read!.ToJsonString());
    }

    [Fact]
    public void Entry_SurvivesANewStoreInstance_OnTheSameFile()
    {
        var first = CreateStore();
        first.Put("entries", "k-1", JsonNode.Parse("""{ "count": 3, "name": "kept" }"""));
        first.Dispose();

        var second = CreateStore();

        Assert.True(second.TryGet("entries", "k-1", out var read));
        Assert.Equal("""{"count":3,"name":"kept"}""", read!.ToJsonString());
    }

    [Theory]
    [InlineData("_type")]
    [InlineData("_Type")]
    [InlineData("_TYPE")]
    public void TextFieldNamedType_IsReadBackUnchanged(string name)
    {
        var json = new JsonObject
        {
            ["item"] = "X", [name] = "sensor",
            ["nested"] = new JsonObject { [name] = "" }, ["list"] = new JsonArray(new JsonObject { [name] = "sensor" })
        }.ToJsonString();
        var first = CreateStore();
        first.Put("entries", "k-1", JsonNode.Parse(json));
        first.Dispose();

        var second = CreateStore();

        Assert.True(second.TryGet("entries", "k-1", out var read));
        Assert.Equal(json, read!.ToJsonString());
        Assert.Equal(json, Assert.Single(second.Read("entries", 10)).Value!.ToJsonString());
    }

    [Fact]
    public void Put_SameKeyTwice_ReplacesTheEntry()
    {
        var store = CreateStore();

        store.Put("entries", "k-1", JsonValue.Create("first"));
        store.Put("entries", "k-1", JsonValue.Create("second"));

        Assert.True(store.TryGet("entries", "k-1", out var read));
        Assert.Equal("second", read!.GetValue<string>());
    }

    [Fact]
    public void TryGet_MissingKey_ReturnsFalseAndNull()
    {
        var store = CreateStore();
        store.Put("entries", "k-1", JsonValue.Create(1));

        Assert.False(store.TryGet("entries", "other", out var read));
        Assert.Null(read);
        Assert.False(store.TryGet("unknownArea", "k-1", out _));
    }

    [Fact]
    public void Put_NullValue_IsStoredAsAnExistingEntry()
    {
        var store = CreateStore();

        store.Put("entries", "k-1", null);

        Assert.True(store.TryGet("entries", "k-1", out var read));
        Assert.Null(read);
    }

    [Fact]
    public void Areas_KeepTheirEntriesApart()
    {
        var store = CreateStore();

        // Values as a pipeline hands them over: parsed JSON, not CLR-backed JsonValue.Create(...) numbers.
        store.Put("first", "k", JsonNode.Parse("1"));
        store.Put("second", "k", JsonNode.Parse("2"));

        Assert.True(store.TryGet("first", "k", out var first));
        Assert.True(store.TryGet("second", "k", out var second));
        Assert.Equal(1, first!.GetValue<long>());
        Assert.Equal(2, second!.GetValue<long>());
    }

    [Fact]
    public void Put_DocumentAboveTheLiteDbSizeLimit_Throws_AndKeepsThePreviousEntry()
    {
        var store = CreateStore();
        store.Put("entries", "k-1", JsonValue.Create("small"));

        var tooLarge = JsonValue.Create(new string('x', 20 * 1024 * 1024));

        Assert.Throws<LiteException>(() => store.Put("entries", "k-1", tooLarge));
        Assert.True(store.TryGet("entries", "k-1", out var read));
        Assert.Equal("small", read!.GetValue<string>());
    }

    [Fact]
    public void Put_FileThatCannotBeOpened_Throws()
    {
        // The configured file path is an existing directory: opening the database fails, and the
        // failure reaches the caller of Put instead of being logged and swallowed.
        Directory.CreateDirectory(FilePath);
        var store = CreateStore();

        Assert.ThrowsAny<Exception>(() => store.Put("entries", "k-1", JsonValue.Create(1)));
    }

    [Fact]
    public void FailedFirstOpen_IsTriedAgain_AndTheStoreRecovers()
    {
        // The first open fails (volume not mounted yet, file still locked by the previous process); a later open
        // succeeds. The failure must not be cached: the store and its readiness check recover without a restart.
        var opens = 0;
        var store = CreateStore(() =>
        {
            opens++;
            if (opens == 1)
            {
                throw new IOException("The volume is not mounted yet.");
            }

            return new LiteDatabase(new MemoryStream());
        });

        Assert.Throws<IOException>(() => store.CheckWritable());

        store.CheckWritable();
        store.Put("entries", "k-1", JsonNode.Parse("1"));

        Assert.True(store.TryGet("entries", "k-1", out var value));
        Assert.Equal(1, value!.GetValue<long>());
        Assert.Equal(2, opens);
    }

    [Fact]
    public void Put_FileThatCannotBeOpened_SucceedsOnceTheFileCanBeOpened()
    {
        // Real file: the path is a directory first, so the open fails; once the directory is gone the next call opens
        // the file and writes.
        Directory.CreateDirectory(FilePath);
        var store = CreateStore();
        Assert.ThrowsAny<Exception>(() => store.Put("entries", "k-1", JsonValue.Create(1)));

        Directory.Delete(FilePath);
        store.Put("entries", "k-1", JsonNode.Parse("2"));

        Assert.True(store.TryGet("entries", "k-1", out var value));
        Assert.Equal(2, value!.GetValue<long>());
    }

    [Fact]
    public void Put_AfterDispose_Throws()
    {
        var store = CreateStore();
        store.Dispose();

        Assert.Throws<ObjectDisposedException>(() => store.Put("entries", "k-1", JsonValue.Create(1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1starts-with-digit")]
    [InlineData("has space")]
    [InlineData("$system")]
    [InlineData("dash-ed")]
    public void InvalidArea_ThrowsArgumentException(string area)
    {
        var store = CreateStore();

        Assert.Throws<ArgumentException>(() => store.Put(area, "k", JsonValue.Create(1)));
        Assert.Throws<ArgumentException>(() => store.TryGet(area, "k", out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void InvalidKey_ThrowsArgumentException(string key)
    {
        var store = CreateStore();

        Assert.Throws<ArgumentException>(() => store.Put("entries", key, JsonValue.Create(1)));
    }

    [Fact]
    public void EmptyFilePath_IsRefused()
    {
        Assert.Throws<ArgumentException>(() =>
            new LiteDbDurableEntryStore(Options.Create(new DurableEntryStoreOptions { FilePath = " " })));
    }

    [Fact]
    public void DefaultFilePath_EndsWithTheDefaultFileName()
    {
        Assert.EndsWith(DurableEntryStoreOptions.DefaultFileName, new DurableEntryStoreOptions().FilePath);
    }

    [Fact]
    public void AddDataPipeline_RegistersOneStore_WithTheConfiguredFile()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline();
        services.Configure<DurableEntryStoreOptions>(o => o.FilePath = FilePath);

        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IDurableEntryStore>();

        Assert.IsType<LiteDbDurableEntryStore>(store);
        Assert.Same(store, provider.GetRequiredService<IDurableEntryStore>());
        store.Put("entries", "k-1", JsonValue.Create(1));
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void PutMany_WritesSeveralAreasInOneTransaction()
    {
        var store = CreateStore();

        store.PutMany([
            new DurableEntry("outbox", "o-1", JsonValue.Create("sent later")),
            new DurableEntry("state", "counter", JsonNode.Parse("7"))
        ]);

        Assert.True(store.TryGet("outbox", "o-1", out var outbox));
        Assert.Equal("sent later", outbox!.GetValue<string>());
        Assert.True(store.TryGet("state", "counter", out var counter));
        Assert.Equal(7, counter!.GetValue<long>());
    }

    [Fact]
    public void PutMany_FailingSecondWrite_RollsBackTheFirst()
    {
        var store = CreateStore();
        var tooLarge = JsonValue.Create(new string('x', 20 * 1024 * 1024));

        Assert.Throws<LiteException>(() => store.PutMany([
            new DurableEntry("outbox", "o-1", JsonValue.Create("first")),
            new DurableEntry("state", "counter", tooLarge)
        ]));

        Assert.False(store.TryGet("outbox", "o-1", out _));
        Assert.False(store.TryGet("state", "counter", out _));
    }

    [Fact]
    public void PutMany_InvalidAreaInTheList_WritesNothing()
    {
        var store = CreateStore();

        Assert.Throws<ArgumentException>(() => store.PutMany([
            new DurableEntry("outbox", "o-1", JsonValue.Create(1)),
            new DurableEntry("bad area", "o-2", JsonValue.Create(2))
        ]));

        Assert.False(store.TryGet("outbox", "o-1", out _));
    }

    [Fact]
    public void Read_ReturnsTheOldestEntriesFirst_UpToMaxCount_AndRemovesNothing()
    {
        var store = CreateStore();
        store.Put("outbox", "c", JsonNode.Parse("1"));
        store.Put("outbox", "a", JsonNode.Parse("2"));
        store.Put("outbox", "b", JsonNode.Parse("3"));
        store.Put("outbox", "c", JsonNode.Parse("4"));

        var firstTwo = store.Read("outbox", 2);
        var all = store.Read("outbox", 10);

        Assert.Equal(["c", "a"], firstTwo.Select(e => e.Key));
        Assert.Equal(["c", "a", "b"], all.Select(e => e.Key));
        Assert.Equal(4, all[0].Value!.GetValue<long>());
        Assert.All(all, e => Assert.Equal("outbox", e.Area));
    }

    [Fact]
    public void Read_EmptyArea_ReturnsAnEmptyList()
    {
        Assert.Empty(CreateStore().Read("outbox", 5));
    }

    [Fact]
    public void Read_MaxCountBelowOne_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateStore().Read("outbox", 0));
    }

    [Fact]
    public void Confirm_DeletesOnlyThatEntry_AndAnUnconfirmedEntrySurvivesARestart()
    {
        var first = CreateStore();
        first.Put("outbox", "o-1", JsonValue.Create(1));
        first.Put("outbox", "o-2", JsonValue.Create(2));

        Assert.True(first.Confirm("outbox", "o-1"));
        Assert.False(first.Confirm("outbox", "o-1"));
        first.Dispose();

        var second = CreateStore();
        var left = second.Read("outbox", 10);

        Assert.Equal(["o-2"], left.Select(e => e.Key));
    }

    [Fact]
    public void CheckWritable_WritesTheFile_AndTheProbeAreaStaysReserved()
    {
        var store = CreateStore();

        store.CheckWritable();

        Assert.True(File.Exists(FilePath));
        Assert.Throws<ArgumentException>(() => store.Read(LiteDbDurableEntryStore.ProbeArea, 10));
        Assert.Throws<ArgumentException>(() =>
            store.Put(LiteDbDurableEntryStore.ProbeArea, "k", JsonValue.Create(1)));
    }

    [Fact]
    public void Put_IsCheckpointedIntoTheDataFile_BeforeItReturns()
    {
        var data = new FailingStream();
        var log = new FailingStream();
        var store = CreateStore(() => new LiteDatabase(data, null, log));

        store.Put("entries", "k-1", JsonValue.Create("marker-0f3c9a"));

        Assert.Contains("marker-0f3c9a", Encoding.UTF8.GetString(data.ToArray()));
    }

    [Fact]
    public void Put_OnAFullDisk_ThrowsAnIOException()
    {
        var data = new FailingStream();
        var log = new FailingStream();
        var store = CreateStore(() => new LiteDatabase(data, null, log));
        store.Put("entries", "k-1", JsonValue.Create(1));

        data.IsFull = true;
        log.IsFull = true;

        var thrown = Assert.ThrowsAny<Exception>(() =>
            store.Put("entries", "k-2", JsonValue.Create(new string('y', 64 * 1024))));
        Assert.True(ChainContainsIoException(thrown), thrown.ToString());
    }

    /// <summary>A reader never sees the database another thread gives up: any exception in a reader fails the test.</summary>
    [Fact]
    public async Task ReadersAndWriters_KeepWorking_WhileFailedWritesReopenTheDatabase()
    {
        var data = new FailingStream();
        var log = new FailingStream();
        var store = CreateStore(() => new LiteDatabase(data, null, log));
        store.Put("entries", "kept", JsonValue.Create(1L));
        var written = 0;
        var failed = 0;
        var writersDone = false;

        var writers = Enumerable.Range(0, 3).Select(writer => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                try
                {
                    store.Put($"writer{writer}", $"k{i}", JsonValue.Create(new string('y', 20_000)));
                    Interlocked.Increment(ref written);
                }
                catch (IOException)
                {
                    Interlocked.Increment(ref failed);
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref writersDone))
            {
                Assert.True(store.TryGet("entries", "kept", out var value));
                Assert.Equal(1, value!.GetValue<long>());
                Assert.Single(store.Read("entries", 10));
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        var disk = Task.Run(async () =>
        {
            while (!Volatile.Read(ref writersDone))
            {
                data.IsFull = log.IsFull = !log.IsFull;
                await Task.Delay(2, TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            await Task.WhenAll(writers);
        }
        finally
        {
            Volatile.Write(ref writersDone, true);
        }

        await Task.WhenAll([.. readers, disk]);
        data.IsFull = log.IsFull = false;

        Assert.True(written > 0 && failed > 0, $"{written} written, {failed} failed");
        Assert.True(Enumerable.Range(0, 3).Sum(writer => store.Read($"writer{writer}", 1000).Count) >= written);
    }

    [Fact]
    public void CheckWritable_OnAFullDisk_Throws()
    {
        var data = new FailingStream();
        var log = new FailingStream();
        var store = CreateStore(() => new LiteDatabase(data, null, log));
        store.CheckWritable();

        data.IsFull = true;
        log.IsFull = true;

        var thrown = Assert.ThrowsAny<Exception>(() => store.CheckWritable());
        Assert.True(ChainContainsIoException(thrown), thrown.ToString());
    }

    private LiteDbDurableEntryStore CreateStore(Func<LiteDatabase> open)
    {
        var store = new LiteDbDurableEntryStore(open);
        _stores.Add(store);
        return store;
    }

    private static bool ChainContainsIoException(Exception? e)
    {
        for (; e != null; e = e.InnerException)
        {
            if (e is IOException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     A memory stream that refuses every write once <see cref="IsFull" /> is set, as a full disk does.
    /// </summary>
    private sealed class FailingStream : MemoryStream
    {
        public bool IsFull { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfFull();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ThrowIfFull();
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            ThrowIfFull();
            base.WriteByte(value);
        }

        public override void SetLength(long value)
        {
            if (value > Length)
            {
                ThrowIfFull();
            }

            base.SetLength(value);
        }

        // LiteDB closes its streams with the database; what they hold stays, as it does in a file.
        protected override void Dispose(bool disposing)
        {
        }

        private void ThrowIfFull()
        {
            if (IsFull)
            {
                throw new IOException("No space left on device");
            }
        }
    }
}
