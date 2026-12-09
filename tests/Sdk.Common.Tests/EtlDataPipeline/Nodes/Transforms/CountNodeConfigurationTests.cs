using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms.Aggregations;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Count@1 outside the node itself: the YAML definition and the pipeline schema a deployment is validated against.
/// </summary>
public class CountNodeConfigurationTests
{
    private static string Pipeline(string countNode) =>
        $$"""
          { "transformations": [
              { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
              {{countNode}} ] }
          """;

    [Fact]
    public async Task Yaml_PathAndTargetPath_AreDeserialized()
    {
        const string yaml = """
                            transformations:
                              - type: Count@1
                                path: $.items
                                targetPath: $.itemCount
                            """;

        var root = await new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<CountNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal("$.items", config.Path);
        Assert.Equal("$.itemCount", config.TargetPath);
    }

    [Fact]
    public async Task Yaml_WithoutTargetPath_LeavesTargetPathUnset_InsteadOfTheInheritedRoot()
    {
        const string yaml = """
                            transformations:
                              - type: Count@1
                                path: $.items
                            """;

        var root = await new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<CountNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Null(config.TargetPath);
    }

    [Theory]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": "$.itemCount" }""")]
    [InlineData("""{ "type": "Count@1", "targetPath": "$.itemCount" }""")]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": "$" }""")]
    public void Schema_ValidCountNode_IsAccepted(string countNode)
    {
        Assert.Empty(PipelineSchemaValidation.Validate(Pipeline(countNode)));
    }

    [Theory]
    [InlineData("""{ "type": "Count@1", "path": "$.items" }""")]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": "" }""")]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": "  " }""")]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": null }""")]
    [InlineData("""{ "type": "Count@1", "path": "$.items", "targetPath": "$.itemCount", "filter": "$.x" }""")]
    public void Schema_WithoutTargetPathOrWithUnknownProperty_IsRejected_WithTheNodePath(string countNode)
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(countNode));

        Assert.Contains(errors, e => e.StartsWith("/transformations/1"));
    }
}
