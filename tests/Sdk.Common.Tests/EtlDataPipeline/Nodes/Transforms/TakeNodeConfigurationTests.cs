using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Take@1 outside the node itself: the YAML definition and the pipeline schema a deployment is validated against.
/// </summary>
public class TakeNodeConfigurationTests
{
    private static string Pipeline(string takeNode) =>
        $$"""
          { "transformations": [
              { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
              {{takeNode}} ] }
          """;

    [Fact]
    public async Task Yaml_CountSkipAndPaths_AreDeserialized()
    {
        const string yaml = """
                            transformations:
                              - type: Take@1
                                path: $.items
                                targetPath: $.top
                                count: 50
                                countPath: $.n
                                skip: 10
                                skipPath: $.s
                            """;

        var root = await new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<TakeNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal(50, config.Count);
        Assert.Equal("$.n", config.CountPath);
        Assert.Equal(10, config.Skip);
        Assert.Equal("$.s", config.SkipPath);
    }

    [Theory]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "count": 3 }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "countPath": "$.n", "skip": 2 }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "count": 0, "skipPath": "$.s" }""")]
    public void Schema_ValidTakeNode_IsAccepted(string takeNode)
    {
        Assert.Empty(PipelineSchemaValidation.Validate(Pipeline(takeNode)));
    }

    [Theory]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top" }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "skip": 2 }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "countPath": "" }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "count": null }""")]
    [InlineData("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "count": 3, "limit": 5 }""")]
    public void Schema_InvalidTakeNode_IsRejected_WithTheNodePath(string takeNode)
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(takeNode));

        Assert.Contains(errors, e => e.StartsWith("/transformations/1"));
    }

    private static string InSwitch(string caseNode, string defaultNode) =>
        $$"""
          { "type": "Switch@1", "path": "$.kind",
            "cases": [ { "value": "a", "transformations": [ {{caseNode}} ] } ],
            "default": [ {{defaultNode}} ] }
          """;

    private const string ValidTake = """{ "type": "Take@1", "path": "$.items", "targetPath": "$.top", "count": 3 }""";
    private const string TakeWithoutCount = """{ "type": "Take@1", "path": "$.items", "targetPath": "$.top" }""";

    [Fact]
    public void Schema_ValidTakeNodeInsideSwitchCaseAndDefault_IsAccepted()
    {
        Assert.Empty(PipelineSchemaValidation.Validate(Pipeline(InSwitch(ValidTake, ValidTake))));
    }

    [Fact]
    public void Schema_InvalidTakeNodeInsideSwitchCase_IsRejected_WithTheNestedNodePath()
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(InSwitch(TakeWithoutCount, ValidTake)));

        Assert.Contains(errors, e => e.StartsWith("/transformations/1/cases/0/transformations/0"));
    }

    [Fact]
    public void Schema_InvalidTakeNodeInsideSwitchDefault_IsRejected_WithTheNestedNodePath()
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(InSwitch(ValidTake, TakeWithoutCount)));

        Assert.Contains(errors, e => e.StartsWith("/transformations/1/default/0"));
    }
}
