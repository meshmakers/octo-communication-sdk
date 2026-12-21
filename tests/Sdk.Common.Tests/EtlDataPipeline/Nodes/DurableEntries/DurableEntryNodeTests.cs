using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

public sealed class DurableEntryNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>, IDisposable
{
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();

    private readonly IAdapterTenantScope _dedicated = A.Fake<IAdapterTenantScope>();

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "DurableEntryNodeTests_" + Guid.NewGuid().ToString("N"));

    private LiteDbDurableEntryStore? _store;

    private LiteDbDurableEntryStore Store => _store ??= new LiteDbDurableEntryStore(
        Options.Create(new DurableEntryStoreOptions { FilePath = Path.Combine(_tempDirectory, "entries.db") }));

    public void Dispose()
    {
        _store?.Dispose();
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    private (IDataContext, INodeContext) Prepare(string json, NodeConfiguration config, string name)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), _logger, dataContext);
        return (dataContext, root.RegisterChildNode(name, 0, config, dataContext));
    }

    private async Task<IDataContext> PutAsync(string json, PutDurableEntryNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config, "PutDurableEntry");
        var next = A.Fake<NodeDelegate>();
        await new PutDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private async Task<IDataContext> GetAsync(string json, GetDurableEntryNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config, "GetDurableEntry");
        var next = A.Fake<NodeDelegate>();
        await new GetDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private static PutDurableEntryNodeConfiguration PutConfig(string area = "entries") =>
        new() { Area = area, KeyPath = "$.id", Path = "$.entry" };

    private static GetDurableEntryNodeConfiguration GetConfig(string area = "entries") =>
        new() { Area = area, KeyPath = "$.id", TargetPath = "$.stored" };

    [Fact]
    public async Task Put_ThenGet_WritesTheStoredValueToTheTargetPath()
    {
        var putContext = await PutAsync("""{ "id": "e-1", "entry": { "amount": 12.5, "lines": [ 1, 2 ] } }""",
            PutConfig());

        Assert.Equal("""{"amount":12.5,"lines":[1,2]}""", putContext.Get<JsonNode>("$.entry")!.ToJsonString());

        var ctx = await GetAsync("""{ "id": "e-1" }""", GetConfig());

        Assert.Equal("""{"amount":12.5,"lines":[1,2]}""", ctx.Get<JsonNode>("$.stored")!.ToJsonString());
    }

    [Fact]
    public async Task Get_MissingKey_WritesNullToTheTargetPath()
    {
        var ctx = await GetAsync("""{ "id": "never-written" }""", GetConfig());

        Assert.Equal(DataKind.Null, ctx.GetKind("$.stored"));
    }

    [Fact]
    public async Task NumberKey_IsUsedInItsJsonTextForm()
    {
        await PutAsync("""{ "id": 42, "entry": "by number" }""", PutConfig());

        Assert.True(Store.TryGet("entries", "42", out var stored));
        Assert.Equal("by number", stored!.GetValue<string>());

        var ctx = await GetAsync("""{ "id": 42 }""", GetConfig());
        Assert.Equal("by number", ctx.Get<string>("$.stored"));
    }

    [Theory]
    [InlineData("""{ "entry": 1 }""")]
    [InlineData("""{ "id": null, "entry": 1 }""")]
    [InlineData("""{ "id": "", "entry": 1 }""")]
    [InlineData("""{ "id": { "a": 1 }, "entry": 1 }""")]
    public async Task Put_WithoutAUsableKey_FailsTheNode_NamingTheNodePath(string json)
    {
        var (dataContext, nodeContext) = Prepare(json, PutConfig(), "PutDurableEntry");
        var next = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(() =>
            new PutDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains("$.id", exception.Message);
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Put_WithoutAValue_FailsTheNode_AndStoresNothing()
    {
        var (dataContext, nodeContext) = Prepare("""{ "id": "e-1" }""", PutConfig(), "PutDurableEntry");
        var next = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(() =>
            new PutDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("$.entry", exception.Message);
        Assert.False(Store.TryGet("entries", "e-1", out _));
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Put_NullValue_IsStored_AndGetWritesNull()
    {
        await PutAsync("""{ "id": "e-1", "entry": null }""", PutConfig());

        Assert.True(Store.TryGet("entries", "e-1", out _));
        var ctx = await GetAsync("""{ "id": "e-1" }""", GetConfig());
        Assert.Equal(DataKind.Null, ctx.GetKind("$.stored"));
    }

    [Fact]
    public async Task Get_WithoutAKey_FailsTheNode()
    {
        var (dataContext, nodeContext) = Prepare("{}", GetConfig(), "GetDurableEntry");
        var next = A.Fake<NodeDelegate>();

        await Assert.ThrowsAsync<PipelineExecutionException>(() =>
            new GetDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task InvalidArea_FailsTheNode_WithAConfigurationError()
    {
        var (dataContext, nodeContext) = Prepare("""{ "id": "e-1", "entry": 1 }""", PutConfig("bad area"),
            "PutDurableEntry");
        var next = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(() =>
            new PutDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Put_FailedWrite_FailsTheNode()
    {
        var store = A.Fake<IDurableEntryStore>();
        A.CallTo(() => store.Put(A<string>._, A<string>._, A<JsonNode?>._))
            .Throws(new IOException("disk full"));
        var (dataContext, nodeContext) = Prepare("""{ "id": "e-1", "entry": 1 }""", PutConfig(), "PutDurableEntry");
        var next = A.Fake<NodeDelegate>();

        await Assert.ThrowsAsync<IOException>(() =>
            new PutDurableEntryNode(next, store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(next).MustNotHaveHappened();
    }

    public static TheoryData<string> DurableNodes => new() { "Put", "Get", "Read", "Confirm" };

    [Theory]
    [MemberData(nameof(DurableNodes))]
    public async Task OnAPoolMember_TheNodeRefusesToRun_AndTouchesNoEntry(string node)
    {
        // A pool member runs pipelines of several tenants one lease at a time; the store has no tenant in its keys,
        // so a tenant could otherwise read or confirm the entries of another tenant that uses the same area name.
        var poolMember = A.Fake<IAdapterTenantScope>();
        A.CallTo(() => poolMember.IsPoolMember).Returns(true);
        A.CallTo(() => poolMember.HasTenant).Returns(true);
        A.CallTo(() => poolMember.TenantId).Returns("tenant-b");
        var store = A.Fake<IDurableEntryStore>();
        var next = A.Fake<NodeDelegate>();
        const string json = """{ "id": "e-1", "entry": 1 }""";

        var (dataContext, nodeContext, run) = node switch
        {
            "Put" => Make(PutConfig("outbox"), "PutDurableEntry",
                (d, c) => new PutDurableEntryNode(next, store, poolMember).ProcessObjectAsync(d, c)),
            "Get" => Make(GetConfig("outbox"), "GetDurableEntry",
                (d, c) => new GetDurableEntryNode(next, store, poolMember).ProcessObjectAsync(d, c)),
            "Read" => Make(new ReadDurableEntriesNodeConfiguration { Area = "outbox", TargetPath = "$.pending" },
                "ReadDurableEntries",
                (d, c) => new ReadDurableEntriesNode(next, store, poolMember).ProcessObjectAsync(d, c)),
            _ => Make(new ConfirmDurableEntryNodeConfiguration { Area = "outbox", KeyPath = "$.id" },
                "ConfirmDurableEntry",
                (d, c) => new ConfirmDurableEntryNode(next, store, poolMember).ProcessObjectAsync(d, c))
        };

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(() => run(dataContext, nodeContext));

        Assert.Contains("dedicated adapter", exception.Message);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Empty(Fake.GetCalls(store));
        A.CallTo(next).MustNotHaveHappened();

        (IDataContext, INodeContext, Func<IDataContext, INodeContext, Task>) Make(NodeConfiguration config,
            string name, Func<IDataContext, INodeContext, Task> body)
        {
            var (d, c) = Prepare(json, config, name);
            return (d, c, body);
        }
    }

    [Fact]
    public void Nodes_AreRegisteredByAddDataPipeline()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline();

        services.Configure<DurableEntryStoreOptions>(o => o.FilePath = Path.Combine(_tempDirectory, "di.db"));

        using var provider = services.BuildServiceProvider();
        var lookup = provider.GetRequiredService<INodeLookupService>();
        var next = A.Fake<NodeDelegate>();

        Assert.True(lookup.TryGetNodeConfigurationQualifiedName(typeof(PutDurableEntryNodeConfiguration), out var putName));
        Assert.True(lookup.TryGetNodeConfigurationQualifiedName(typeof(GetDurableEntryNodeConfiguration), out var getName));
        Assert.True(lookup.TryCreateInstance(provider, putName, next, out var putNode));
        Assert.True(lookup.TryCreateInstance(provider, getName, next, out var getNode));
        Assert.IsType<PutDurableEntryNode>(putNode);
        Assert.IsType<GetDurableEntryNode>(getNode);

        Assert.True(lookup.TryGetNodeConfigurationQualifiedName(typeof(ReadDurableEntriesNodeConfiguration), out var readName));
        Assert.True(lookup.TryGetNodeConfigurationQualifiedName(typeof(ConfirmDurableEntryNodeConfiguration), out var confirmName));
        Assert.True(lookup.TryCreateInstance(provider, readName, next, out var readNode));
        Assert.True(lookup.TryCreateInstance(provider, confirmName, next, out var confirmNode));
        Assert.IsType<ReadDurableEntriesNode>(readNode);
        Assert.IsType<ConfirmDurableEntryNode>(confirmNode);
    }

    private async Task<IDataContext> ReadAsync(string json, ReadDurableEntriesNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config, "ReadDurableEntries");
        var next = A.Fake<NodeDelegate>();
        await new ReadDurableEntriesNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private async Task ConfirmAsync(string json, ConfirmDurableEntryNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config, "ConfirmDurableEntry");
        var next = A.Fake<NodeDelegate>();
        await new ConfirmDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Read_WritesTheOldestEntriesAsKeyValueArray_AndConfirmRemovesOnlyTheConfirmedOne()
    {
        Store.Put("outbox", "o-1", JsonNode.Parse("""{ "n": 1 }"""));
        Store.Put("outbox", "o-2", JsonNode.Parse("""{ "n": 2 }"""));
        Store.Put("outbox", "o-3", JsonNode.Parse("""{ "n": 3 }"""));

        var ctx = await ReadAsync("{}",
            new ReadDurableEntriesNodeConfiguration { Area = "outbox", MaxCount = 2, TargetPath = "$.pending" });

        Assert.Equal("""[{"key":"o-1","value":{"n":1}},{"key":"o-2","value":{"n":2}}]""",
            ctx.Get<JsonNode>("$.pending")!.ToJsonString());

        await ConfirmAsync("""{ "id": "o-1" }""",
            new ConfirmDurableEntryNodeConfiguration { Area = "outbox", KeyPath = "$.id" });

        Assert.Equal(["o-2", "o-3"], Store.Read("outbox", 10).Select(e => e.Key));
    }

    [Fact]
    public async Task Read_WithoutMaxCount_UsesTheDefault_AndAnEmptyAreaWritesAnEmptyArray()
    {
        var ctx = await ReadAsync("{}", new ReadDurableEntriesNodeConfiguration { Area = "outbox", TargetPath = "$.pending" });

        Assert.Equal("[]", ctx.Get<JsonNode>("$.pending")!.ToJsonString());
        Assert.Equal(100, ReadDurableEntriesNodeConfiguration.DefaultMaxCount);
    }

    [Fact]
    public async Task Read_MaxCountBelowOne_FailsTheNode_WithAConfigurationError()
    {
        var config = new ReadDurableEntriesNodeConfiguration { Area = "outbox", MaxCount = 0, TargetPath = "$.pending" };
        var (dataContext, nodeContext) = Prepare("{}", config, "ReadDurableEntries");
        var next = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(() =>
            new ReadDurableEntriesNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("maxCount", exception.Message);
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Confirm_AnEntryThatIsGone_PassesOn()
    {
        await ConfirmAsync("""{ "id": "never-written" }""",
            new ConfirmDurableEntryNodeConfiguration { Area = "outbox", KeyPath = "$.id" });
    }

    [Fact]
    public async Task Confirm_WithoutAKey_FailsTheNode_AndDeletesNothing()
    {
        Store.Put("outbox", "o-1", JsonValue.Create(1));
        var config = new ConfirmDurableEntryNodeConfiguration { Area = "outbox", KeyPath = "$.id" };
        var (dataContext, nodeContext) = Prepare("{}", config, "ConfirmDurableEntry");
        var next = A.Fake<NodeDelegate>();

        await Assert.ThrowsAsync<PipelineExecutionException>(() =>
            new ConfirmDurableEntryNode(next, Store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Single(Store.Read("outbox", 10));
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Confirm_FailedWrite_FailsTheNode()
    {
        var store = A.Fake<IDurableEntryStore>();
        A.CallTo(() => store.Confirm(A<string>._, A<string>._)).Throws(new IOException("disk full"));
        var config = new ConfirmDurableEntryNodeConfiguration { Area = "outbox", KeyPath = "$.id" };
        var (dataContext, nodeContext) = Prepare("""{ "id": "o-1" }""", config, "ConfirmDurableEntry");
        var next = A.Fake<NodeDelegate>();

        await Assert.ThrowsAsync<IOException>(() =>
            new ConfirmDurableEntryNode(next, store, _dedicated).ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(next).MustNotHaveHappened();
    }
}
