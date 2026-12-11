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

    private static CountNodeConfiguration WriteConfig(TargetValueWriteModes writeMode,
        ValueKinds valueKind = ValueKinds.Simple, string targetPath = "$.itemCount") =>
        new() { Path = "$.items", TargetPath = targetPath, TargetValueWriteMode = writeMode, TargetValueKind = valueKind };

    [Fact]
    public async Task TargetValueKindArray_WritesTheCountAsAOneItemArray()
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2, 3, 4, 5, 6, 7 ] }""",
            WriteConfig(TargetValueWriteModes.Overwrite, ValueKinds.Array));

        Assert.Equal("[7]", RawTarget(ctx));
    }

    [Theory]
    [InlineData(TargetValueWriteModes.Append)]
    [InlineData(TargetValueWriteModes.Prepend)]
    public async Task AppendOrPrepend_OntoAMissingTarget_WritesAOneItemArray(TargetValueWriteModes writeMode)
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2 ] }""", WriteConfig(writeMode));

        Assert.Equal("[2]", RawTarget(ctx));
    }

    [Theory]
    [InlineData(TargetValueWriteModes.Append)]
    [InlineData(TargetValueWriteModes.Prepend)]
    public async Task AppendOrPrepend_OntoAnExplicitNullTarget_WritesAOneItemArray(TargetValueWriteModes writeMode)
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2 ], "itemCount": null }""", WriteConfig(writeMode));

        Assert.Equal("[2]", RawTarget(ctx));
    }

    [Theory]
    [InlineData("$.itemCount", DocumentModes.Extend)]
    [InlineData("$.itemCount", DocumentModes.Replace)]
    [InlineData("$", DocumentModes.Extend)]
    [InlineData("$", DocumentModes.Replace)]
    public async Task Merge_FailsWithConfigurationError_NamingTheNodePathAndTargetPath_AndLeavesTheDocument(
        string targetPath, DocumentModes documentMode)
    {
        var json = """{ "items": [ 1, 2 ], "itemCount": { "a": 1 } }""";
        var config = WriteConfig(TargetValueWriteModes.Merge, targetPath: targetPath) with { DocumentMode = documentMode };

        var (dataContext, nodeContext) = Prepare(json, config);
        var fn = A.Fake<NodeDelegate>();

        var exception = await Record.ExceptionAsync(() => new CountNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.IsType<PipelineConfigurationException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains($"'{targetPath}'", exception.Message);
        Assert.Contains("Merge", exception.Message);
        Assert.Equal(JsonNode.Parse(json)!.ToJsonString(), dataContext.Get<JsonNode>("$")!.ToJsonString());
        A.CallTo(fn).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(TargetValueWriteModes.Append, "[9,2]")]
    [InlineData(TargetValueWriteModes.Prepend, "[2,9]")]
    public async Task AppendOrPrepend_OntoAnArray_AddsTheCount(TargetValueWriteModes writeMode, string expected)
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2 ], "itemCount": [ 9 ] }""", WriteConfig(writeMode));

        Assert.Equal(expected, RawTarget(ctx));
    }

    [Theory]
    [InlineData(TargetValueWriteModes.Append, "5")]
    [InlineData(TargetValueWriteModes.Prepend, "5")]
    [InlineData(TargetValueWriteModes.Append, "\"five\"")]
    [InlineData(TargetValueWriteModes.Append, "{ \"a\": 1 }")]
    public async Task AppendOrPrepend_OntoANonArray_FailsTheNode_NamingTheNodePath_AndLeavesTheTarget(
        TargetValueWriteModes writeMode, string existing)
    {
        var json = $$"""{ "items": [ 1, 2 ], "itemCount": {{existing}} }""";
        var expected = JsonNode.Parse(existing)!.ToJsonString();

        var (dataContext, nodeContext) = Prepare(json, WriteConfig(writeMode));
        var fn = A.Fake<NodeDelegate>();

        var exception = await Record.ExceptionAsync(() => new CountNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.Contains("$.itemCount", exception.Message);
        Assert.Equal(expected, RawTarget(dataContext));
        A.CallTo(fn).MustNotHaveHappened();
    }

    [Fact]
    public async Task Append_WithDocumentModeReplace_OntoAScalar_WritesAOneItemArrayIntoTheClearedDocument()
    {
        var config = WriteConfig(TargetValueWriteModes.Append) with { DocumentMode = DocumentModes.Replace };

        var ctx = await RunAsync("""{ "items": [ 1, 2 ], "itemCount": 5 }""", config);

        Assert.Equal("[2]", RawTarget(ctx));
        Assert.Equal(DataKind.Undefined, ctx.GetKind("$.items"));
    }

    [Theory]
    [InlineData(TargetValueWriteModes.Append, ValueKinds.Simple)]
    [InlineData(TargetValueWriteModes.Prepend, ValueKinds.Simple)]
    [InlineData(TargetValueWriteModes.Overwrite, ValueKinds.Array)]
    [InlineData(TargetValueWriteModes.Append, ValueKinds.Array)]
    public async Task RootTargetPath_ReplacesTheDocument_WhateverTheWriteSettings(TargetValueWriteModes writeMode,
        ValueKinds valueKind)
    {
        var ctx = await RunAsync("""{ "items": [ 1, 2 ] }""", WriteConfig(writeMode, valueKind, "$"));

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
