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

public class TakeNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    private const string TenItems = """{ "items": [ 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 ] }""";

    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();

    private (IDataContext, INodeContext) Prepare(string json, NodeConfiguration config)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), _logger, dataContext);
        return (dataContext, root.RegisterChildNode("Take", 0, config, dataContext));
    }

    private async Task<IDataContext> RunAsync(string json, TakeNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();
        await new TakeNode(fn).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private async Task<(Exception Exception, INodeContext NodeContext)> FailAsync(string json,
        TakeNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();
        var exception = await Record.ExceptionAsync(() => new TakeNode(fn).ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(fn).MustNotHaveHappened();
        return (Assert.IsAssignableFrom<Exception>(exception), nodeContext);
    }

    private static TakeNodeConfiguration Config(int? count = null, int? skip = null, string? countPath = null,
        string? skipPath = null) =>
        new() { Path = "$.items", TargetPath = "$.taken", Count = count, Skip = skip, CountPath = countPath, SkipPath = skipPath };

    private static int[] Taken(IDataContext ctx) =>
        ctx.Get<JsonArray>("$.taken")!.Select(i => i!.GetValue<int>()).ToArray();

    [Fact]
    public async Task FirstN_KeepsTheFirstItemsInInputOrder()
    {
        var ctx = await RunAsync(TenItems, Config(count: 3));

        Assert.Equal([1, 2, 3], Taken(ctx));
    }

    [Fact]
    public async Task FirstN_OfObjects_KeepsWholeItems()
    {
        const string json = """{ "items": [ { "id": "c" }, { "id": "a" }, { "id": "b" } ] }""";

        var ctx = await RunAsync(json, Config(count: 2));

        Assert.Equal(["c", "a"], ctx.Get<JsonArray>("$.taken")!.Select(i => i!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Skip_TwoThenCountThree_GivesItemsThreeToFive()
    {
        var ctx = await RunAsync(TenItems, Config(count: 3, skip: 2));

        Assert.Equal([3, 4, 5], Taken(ctx));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(25)]
    public async Task Skip_BeyondTheLength_GivesEmptyArray(int skip)
    {
        var ctx = await RunAsync(TenItems, Config(count: 3, skip: skip));

        Assert.Empty(Taken(ctx));
    }

    [Fact]
    public async Task FromData_CountPathAndSkipPath_TakePrecedenceOverStaticValues()
    {
        const string json = """{ "items": [ 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 ], "n": 2, "s": 4 }""";

        var ctx = await RunAsync(json, Config(count: 9, skip: 0, countPath: "$.n", skipPath: "$.s"));

        Assert.Equal([5, 6], Taken(ctx));
    }

    [Fact]
    public async Task FromData_CountPathWithoutStaticCount_IsEnough()
    {
        const string json = """{ "items": [ 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 ], "n": 4 }""";

        var ctx = await RunAsync(json, Config(countPath: "$.n"));

        Assert.Equal([1, 2, 3, 4], Taken(ctx));
    }

    [Theory]
    [InlineData("\"3\"")]
    [InlineData("2.5")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[3]")]
    public async Task FromData_InvalidCountValue_FailsNamingNodeAndPath(string value)
    {
        var json = $$"""{ "items": [ 1, 2, 3 ], "n": {{value}} }""";

        var (exception, nodeContext) = await FailAsync(json, Config(countPath: "$.n"));

        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains("$.n", exception.Message);
    }

    [Fact]
    public async Task FromData_MissingSkipValue_FailsNamingNodeAndPath()
    {
        var (exception, nodeContext) = await FailAsync(TenItems, Config(count: 3, skipPath: "$.nope"));

        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains("$.nope", exception.Message);
    }

    [Fact]
    public async Task FromData_IntegralNumberWithFraction_IsAccepted()
    {
        const string json = """{ "items": [ 1, 2, 3, 4 ], "n": 2.0 }""";

        var ctx = await RunAsync(json, Config(countPath: "$.n"));

        Assert.Equal([1, 2], Taken(ctx));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task Bounds_CountZeroOrLess_GivesEmptyArray(int count)
    {
        var ctx = await RunAsync(TenItems, Config(count: count));

        Assert.Equal(DataKind.Array, ctx.GetKind("$.taken"));
        Assert.Empty(Taken(ctx));
    }

    [Fact]
    public async Task Bounds_CountLargerThanTheList_GivesTheWholeList()
    {
        var ctx = await RunAsync(TenItems, Config(count: 50));

        Assert.Equal(Enumerable.Range(1, 10), Taken(ctx));
    }

    [Fact]
    public async Task Bounds_CountLargerThanTheRemainingList_GivesTheRemainingList()
    {
        var ctx = await RunAsync(TenItems, Config(count: 50, skip: 7));

        Assert.Equal([8, 9, 10], Taken(ctx));
    }

    [Fact]
    public async Task EmptyArray_GivesEmptyArray()
    {
        var ctx = await RunAsync("""{ "items": [] }""", Config(count: 3));

        Assert.Equal(DataKind.Array, ctx.GetKind("$.taken"));
        Assert.Empty(Taken(ctx));
    }

    [Theory]
    [InlineData("""{ "other": 1 }""")]
    [InlineData("""{ "items": null }""")]
    public async Task MissingOrNullArray_LeavesTargetUnchanged_AndContinues(string json)
    {
        var ctx = await RunAsync(json, Config(count: 3));

        Assert.Equal(DataKind.Undefined, ctx.GetKind("$.taken"));
    }

    [Theory]
    [InlineData("""{ "items": "text" }""")]
    [InlineData("""{ "items": 5 }""")]
    [InlineData("""{ "items": { "a": 1 } }""")]
    public async Task NonArrayValue_FailsTheNode_NamingTheNodePath(string json)
    {
        var (exception, nodeContext) = await FailAsync(json, Config(count: 3));

        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
    }

    [Fact]
    public async Task NeitherCountNorCountPath_FailsWithConfigurationError_NamingTheNodePath()
    {
        var (exception, nodeContext) = await FailAsync(TenItems, Config(skip: 1));

        Assert.IsType<PipelineConfigurationException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
    }

    [Fact]
    public async Task SourceArray_IsLeftUntouched()
    {
        var ctx = await RunAsync(TenItems, Config(count: 2));

        Assert.Equal(10, ctx.Get<JsonArray>("$.items")!.Count);
    }
}
