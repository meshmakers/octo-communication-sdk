using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

public class SortNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();

    private (IDataContext, INodeContext) Prepare(string json, NodeConfiguration config)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), _logger, dataContext);
        return (dataContext, root.RegisterChildNode("Sort", 0, config, dataContext));
    }

    private async Task<IDataContext> RunAsync(string json, SortNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();
        await new SortNode(fn).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private static SortNodeConfiguration Config(params SortKey[] keys) =>
        new() { Path = "$.items", TargetPath = "$.sorted", Keys = keys.ToList() };

    private static SortKey Key(string keyPath, SortDirection? direction = null) =>
        new() { KeyPath = keyPath, Direction = direction };

    private static List<string?> Ids(IDataContext ctx) =>
        ctx.Get<JsonArray>("$.sorted")!.Select(i => i!["id"]?.GetValue<string>()).ToList();

    [Fact]
    public async Task SingleKey_Descending_OrdersByValueDescending()
    {
        const string json = """{ "items": [ { "id": "a", "value": 3 }, { "id": "b", "value": 10 }, { "id": "c", "value": 7 } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.value", SortDirection.Descending)));

        Assert.Equal(["b", "c", "a"], Ids(ctx));
    }

    [Fact]
    public async Task SingleKey_WithoutDirection_OrdersAscending()
    {
        const string json = """{ "items": [ { "id": "a", "value": 3 }, { "id": "b", "value": 10 }, { "id": "c", "value": 7 } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.value")));

        Assert.Equal(["a", "c", "b"], Ids(ctx));
    }

    [Fact]
    public async Task SeveralKeys_SecondKeyOrdersEqualFirstKeys_EachWithItsOwnDirection()
    {
        const string json = """
        { "items": [
            { "id": "a", "group": "x", "value": 1 }, { "id": "b", "group": "y", "value": 5 },
            { "id": "c", "group": "x", "value": 9 }, { "id": "d", "group": "y", "value": 2 } ] }
        """;

        var ctx = await RunAsync(json,
            Config(Key("$.group", SortDirection.Ascending), Key("$.value", SortDirection.Descending)));

        Assert.Equal(["c", "a", "b", "d"], Ids(ctx));
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task Stable_ItemsWithEqualKeys_KeepTheirInputOrder(SortDirection direction)
    {
        const string json = """
        { "items": [
            { "id": "1", "k": 5 }, { "id": "2", "k": 5 }, { "id": "3", "k": 5 },
            { "id": "4", "k": 5 }, { "id": "5", "k": 5 }, { "id": "6", "k": 5 } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k", direction)));

        Assert.Equal(["1", "2", "3", "4", "5", "6"], Ids(ctx));
    }

    [Fact]
    public async Task Stable_DuplicatesBetweenOtherValues_KeepTheirInputOrder()
    {
        const string json = """
        { "items": [
            { "id": "b1", "k": 2 }, { "id": "a1", "k": 1 }, { "id": "b2", "k": 2 },
            { "id": "a2", "k": 1 }, { "id": "b3", "k": 2 } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k", SortDirection.Descending)));

        Assert.Equal(["b1", "b2", "b3", "a1", "a2"], Ids(ctx));
    }

    [Fact]
    public async Task Types_NumbersCompareNumerically_NotAsText()
    {
        const string json = """{ "items": [ { "id": "ten", "k": 10 }, { "id": "nine", "k": 9 }, { "id": "minus", "k": -2 }, { "id": "half", "k": 1.5 }, { "id": "big", "k": 100000000000 } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["minus", "half", "nine", "ten", "big"], Ids(ctx));
    }

    [Fact]
    public async Task Types_NumbersBeyondDoublePrecision_StillCompareNumerically()
    {
        const string json = """{ "items": [ { "id": "big+1", "k": 9007199254740993 }, { "id": "big", "k": 9007199254740992 }, { "id": "tenth+", "k": 0.10000000000000001 }, { "id": "tenth", "k": 0.1 } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["tenth", "tenth+", "big", "big+1"], Ids(ctx));
    }

    [Fact]
    public async Task Types_NumbersBelowDecimalPrecision_StillCompareNumerically()
    {
        const string json = """{ "items": [ { "id": "tiny", "k": 1e-29 }, { "id": "zero", "k": 0 }, { "id": "-tiny", "k": -1e-29 } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["-tiny", "zero", "tiny"], Ids(ctx));
    }

    [Fact]
    public async Task Types_StringsCompareOrdinal_CultureIndependent()
    {
        const string json = """{ "items": [ { "id": "a", "k": "a" }, { "id": "Z", "k": "Z" }, { "id": "ae", "k": "ä" }, { "id": "z", "k": "z" }, { "id": "B", "k": "B" } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["B", "Z", "a", "z", "ae"], Ids(ctx));
    }

    [Fact]
    public async Task Types_IsoDateTimeStrings_CompareChronologically_AcrossOffsets()
    {
        const string json = """
        { "items": [
            { "id": "nine-utc", "k": "2024-01-01T09:00:00Z" },
            { "id": "eight-utc", "k": "2024-01-01T10:00:00+02:00" },
            { "id": "next-year", "k": "2025-01-01T00:00:00Z" },
            { "id": "ten-utc", "k": "2024-01-01T10:00:00.5Z" } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["eight-utc", "nine-utc", "ten-utc", "next-year"], Ids(ctx));
    }

    [Fact]
    public async Task Types_DateValues_CompareChronologically()
    {
        const string json = """{ "items": [ { "id": "feb", "k": "2024-02-01" }, { "id": "dec", "k": "2023-12-31" }, { "id": "jan", "k": "2024-01-15" } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k", SortDirection.Descending)));

        Assert.Equal(["feb", "jan", "dec"], Ids(ctx));
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task NullAndMissingKeys_ComeLast_InBothDirections_WithoutException(SortDirection direction)
    {
        const string json = """
        { "items": [ { "id": "null", "k": null }, { "id": "one", "k": 1 }, { "id": "missing" }, { "id": "two", "k": 2 } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k", direction)));

        var ids = Ids(ctx);
        Assert.Equal(["null", "missing"], ids.Skip(2));
        Assert.Equal(direction == SortDirection.Ascending ? ["one", "two"] : ["two", "one"], ids.Take(2));
    }

    [Fact]
    public async Task MixedTypes_Ascending_AreGroupedInTheDocumentedTypeOrder()
    {
        const string json = """
        { "items": [
            { "id": "bool", "k": true }, { "id": "date", "k": "2024-01-01T00:00:00Z" }, { "id": "array", "k": [1] },
            { "id": "missing" }, { "id": "string", "k": "text" }, { "id": "object", "k": { "a": 1 } },
            { "id": "number", "k": 42 } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["number", "string", "object", "array", "bool", "date", "missing"], Ids(ctx));
    }

    [Fact]
    public async Task MixedTypes_Descending_ReverseTheTypeOrder_MissingStaysLast()
    {
        const string json = """
        { "items": [
            { "id": "bool", "k": true }, { "id": "date", "k": "2024-01-01T00:00:00Z" }, { "id": "array", "k": [1] },
            { "id": "missing" }, { "id": "string", "k": "text" }, { "id": "object", "k": { "a": 1 } },
            { "id": "number", "k": 42 } ] }
        """;

        var ctx = await RunAsync(json, Config(Key("$.k", SortDirection.Descending)));

        Assert.Equal(["date", "bool", "array", "object", "string", "number", "missing"], Ids(ctx));
    }

    [Fact]
    public async Task Booleans_FalseBeforeTrue()
    {
        const string json = """{ "items": [ { "id": "t", "k": true }, { "id": "f", "k": false } ] }""";

        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(["f", "t"], Ids(ctx));
    }

    [Fact]
    public async Task ArrayOfSimpleValues_DollarIsTheItemItself()
    {
        var ctx = await RunAsync("""{ "items": [ 3, 1, 2 ] }""", Config(Key("$", SortDirection.Descending)));

        Assert.Equal([3, 2, 1], ctx.Get<JsonArray>("$.sorted")!.Select(i => i!.GetValue<int>()));
    }

    [Fact]
    public async Task Target_SamePathAsSource_SortsInPlace()
    {
        var config = Config(Key("$")) with { TargetPath = "$.items" };

        var ctx = await RunAsync("""{ "items": [ "c", "a", "b" ] }""", config);

        Assert.Equal(["a", "b", "c"], ctx.Get<JsonArray>("$.items")!.Select(i => i!.GetValue<string>()));
    }

    [Fact]
    public async Task EmptyArray_GivesEmptyArray()
    {
        var ctx = await RunAsync("""{ "items": [] }""", Config(Key("$.k")));

        Assert.Equal(DataKind.Array, ctx.GetKind("$.sorted"));
        Assert.Empty(ctx.Get<JsonArray>("$.sorted")!);
    }

    [Theory]
    [InlineData("""{ "other": 1 }""")]
    [InlineData("""{ "items": null }""")]
    public async Task MissingOrNullArray_LeavesTargetUnchanged_AndContinues(string json)
    {
        var ctx = await RunAsync(json, Config(Key("$.k")));

        Assert.Equal(DataKind.Undefined, ctx.GetKind("$.sorted"));
    }

    [Theory]
    [InlineData("""{ "items": "text" }""")]
    [InlineData("""{ "items": 5 }""")]
    [InlineData("""{ "items": { "k": 1 } }""")]
    [InlineData("""{ "items": true }""")]
    public async Task NonArrayValue_FailsTheNode_NamingTheNodePath(string json)
    {
        var (dataContext, nodeContext) = Prepare(json, Config(Key("$.k")));
        var fn = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => new SortNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        A.CallTo(fn).MustNotHaveHappened();
    }

    [Fact]
    public async Task SourceArray_IsLeftUntouched_WhenTargetDiffers()
    {
        var ctx = await RunAsync("""{ "items": [ 2, 1 ] }""", Config(Key("$")));

        Assert.Equal([2, 1], ctx.Get<JsonArray>("$.items")!.Select(i => i!.GetValue<int>()));
    }

    [Fact]
    public async Task WithoutKeys_FailsWithConfigurationError_NamingTheNodePath()
    {
        var (dataContext, nodeContext) = Prepare("""{ "items": [ 1 ] }""", Config());

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(
            () => new SortNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyKeyPath_FailsWithConfigurationError_NamingTheNodePath(string keyPath)
    {
        var (dataContext, nodeContext) = Prepare("""{ "items": [ 1 ] }""", Config(Key(keyPath)));
        var fn = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(
            () => new SortNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        A.CallTo(fn).MustNotHaveHappened();
    }

    [Fact]
    public async Task UnknownDirection_FailsWithConfigurationError_NamingTheNodePath()
    {
        var (dataContext, nodeContext) = Prepare("""{ "items": [ 1 ] }""", Config(Key("$", (SortDirection)99)));
        var fn = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineConfigurationException>(
            () => new SortNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        A.CallTo(fn).MustNotHaveHappened();
    }
}
