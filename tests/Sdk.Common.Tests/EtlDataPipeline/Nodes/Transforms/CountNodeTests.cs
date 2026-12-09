using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms.Aggregations;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

public class CountNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();

    private (IDataContext, INodeContext) Prepare(string json, NodeConfiguration config)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), _logger, dataContext);
        return (dataContext, root.RegisterChildNode("Count", 0, config, dataContext));
    }

    private async Task<IDataContext> RunAsync(string json, CountNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();
        await new CountNode(fn).ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private async Task<(Exception Exception, INodeContext NodeContext)> FailAsync(string json,
        CountNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();
        var exception = await Record.ExceptionAsync(() => new CountNode(fn).ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(fn).MustNotHaveHappened();
        return (Assert.IsAssignableFrom<Exception>(exception), nodeContext);
    }

    private static CountNodeConfiguration Config(string targetPath = "$.itemCount") =>
        new() { Path = "$.items", TargetPath = targetPath };

    private static string RawTarget(IDataContext ctx) => ctx.Get<JsonNode>("$.itemCount")!.ToJsonString();

    [Fact]
    public async Task Count_SevenItems_WritesTheIntegerSeven_WithoutFraction()
    {
        const string json = """{ "items": [ "a", 2, { "x": 1 }, [ 1, 2 ], null, true, 7.5 ] }""";

        var ctx = await RunAsync(json, Config());

        Assert.Equal(DataKind.Number, ctx.GetKind("$.itemCount"));
        Assert.Equal("7", RawTarget(ctx));
    }

    [Fact]
    public async Task Count_ItemsOfObjects_AreCountedNotTheirProperties()
    {
        const string json = """{ "items": [ { "a": 1, "b": 2, "c": 3 }, { "a": 4 } ] }""";

        var ctx = await RunAsync(json, Config());

        Assert.Equal("2", RawTarget(ctx));
    }

    [Theory]
    [InlineData("""{ "items": [] }""")]
    [InlineData("""{ "other": [ 1, 2, 3 ] }""")]
    [InlineData("""{ "items": null }""")]
    public async Task EmptyMissingOrNull_GivesZero(string json)
    {
        var ctx = await RunAsync(json, Config());

        Assert.Equal(DataKind.Number, ctx.GetKind("$.itemCount"));
        Assert.Equal("0", RawTarget(ctx));
    }

    [Theory]
    [InlineData("""{ "items": { "a": 1 } }""")]
    [InlineData("""{ "items": "seven" }""")]
    [InlineData("""{ "items": 7 }""")]
    [InlineData("""{ "items": true }""")]
    public async Task NotAnArray_FailsTheNode_NamingTheNodePath_AndWritesNothing(string json)
    {
        var (dataContext, nodeContext) = Prepare(json, Config());
        var fn = A.Fake<NodeDelegate>();

        var exception = await Record.ExceptionAsync(() => new CountNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains("$.items", exception.Message);
        Assert.Equal(DataKind.Undefined, dataContext.GetKind("$.itemCount"));
        A.CallTo(fn).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task EmptyTargetPath_FailsWithConfigurationError_NamingTheNodePath(string targetPath)
    {
        var (exception, nodeContext) = await FailAsync("""{ "items": [ 1 ] }""", Config(targetPath));

        Assert.IsType<PipelineConfigurationException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
    }

    [Fact]
    public async Task OmittedTargetPath_FailsWithConfigurationError_InsteadOfReplacingTheDocument()
    {
        var (exception, nodeContext) =
            await FailAsync("""{ "items": [ 1, 2 ] }""", new CountNodeConfiguration { Path = "$.items" });

        Assert.IsType<PipelineConfigurationException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
    }

    [Fact]
    public async Task ExplicitRootTargetPath_IsAllowed_AndWritesTheCountAtTheRoot()
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2 ] }""", Config("$"));

        Assert.Equal(DataKind.Number, ctx.GetKind("$"));
        Assert.Equal("2", ctx.Get<JsonNode>("$")!.ToJsonString());
    }

    [Fact]
    public async Task SourceArray_IsLeftUntouched()
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2, 3 ] }""", Config());

        Assert.Equal("[1,2,3]", ctx.Get<JsonNode>("$.items")!.ToJsonString());
    }
}
