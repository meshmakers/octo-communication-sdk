using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Sort@1 outside the node itself: the YAML definition and the pipeline schema a deployment is validated against.
/// </summary>
public class SortNodeConfigurationTests
{
    private static IServiceProvider Services() => new DataPipelineFixture().Services.BuildServiceProvider();

    private static string Pipeline(string sortNode) =>
        $$"""
          { "transformations": [
              { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
              {{sortNode}} ] }
          """;

    [Fact]
    public async Task Yaml_KeysAndDirections_AreDeserialized()
    {
        const string yaml = """
                            transformations:
                              - type: Sort@1
                                path: $.items
                                targetPath: $.sorted
                                keys:
                                  - keyPath: $.group
                                  - keyPath: $.value
                                    direction: Descending
                            """;

        var root = await Services().GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<SortNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal("$.items", config.Path);
        Assert.Equal("$.sorted", config.TargetPath);
        Assert.Equal(2, config.Keys.Count);
        Assert.Equal(new SortKey { KeyPath = "$.group" }, config.Keys[0]);
        Assert.Equal(new SortKey { KeyPath = "$.value", Direction = SortDirection.Descending }, config.Keys[1]);
    }

    [Fact]
    public void Schema_ValidSortNode_IsAccepted()
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(
            """{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [ { "keyPath": "$.value", "direction": "Descending" }, { "keyPath": "$.id" } ] }"""));

        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted" }""")]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [] }""")]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [ { "keyPath": "" } ] }""")]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [ { "direction": "Ascending" } ] }""")]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [ { "keyPath": "$.v", "direction": "Upwards" } ] }""")]
    [InlineData("""{ "type": "Sort@1", "path": "$.items", "targetPath": "$.sorted", "keys": [ { "keyPath": "$.v" } ], "order": "Descending" }""")]
    public void Schema_InvalidSortNode_IsRejected_WithTheNodePath(string sortNode)
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(sortNode));

        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.StartsWith("/transformations/1"));
    }

    [Fact]
    public void Schema_NodeWithoutStrictMarker_StillAcceptsUnknownProperties()
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(
            """{ "type": "Distinct@1", "path": "$.items", "targetPath": "$.unique", "order": "Descending" }"""));

        Assert.Empty(errors);
    }
}
