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
}
