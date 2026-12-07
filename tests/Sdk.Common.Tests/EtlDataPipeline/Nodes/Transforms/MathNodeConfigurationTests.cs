using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Math@1 roundingMode (AB#10644) outside the node itself: the YAML definition and the pipeline schema a deployment
/// is validated against.
/// </summary>
public class MathNodeConfigurationTests
{
    private static string Pipeline(string mathNode) =>
        $$"""
          { "transformations": [
              { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
              {{mathNode}} ] }
          """;

    // YAML takes the enum member names (as for operation: Round); the generated schema lists the constant-case names.
    [Theory]
    [InlineData("HalfUp", MathRoundingModeDto.HalfUp)]
    [InlineData("ToEven", MathRoundingModeDto.ToEven)]
    public async Task Yaml_RoundingMode_IsDeserialized(string yamlValue, MathRoundingModeDto expected)
    {
        var yaml = $"""
                    transformations:
                      - type: Math@1
                        path: $.values[*]
                        itemPath: $.amount
                        itemTargetPath: $.rounded
                        operation: Round
                        decimalPlaces: 2
                        roundingMode: {yamlValue}
                    """;

        var root = await new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<MathNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal(expected, config.RoundingMode);
        Assert.Equal(2, config.DecimalPlaces);
    }

    [Fact]
    public async Task Yaml_WithoutRoundingMode_DefaultsToToEven()
    {
        const string yaml = """
                            transformations:
                              - type: Math@1
                                path: $.values[*]
                                itemPath: $.amount
                                itemTargetPath: $.rounded
                                operation: Round
                                decimalPlaces: 2
                            """;

        var root = await new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var config = Assert.IsType<MathNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal(MathRoundingModeDto.ToEven, config.RoundingMode);
    }

    [Theory]
    [InlineData("""{ "type": "Math@1", "path": "$.v[*]", "itemPath": "$.a", "itemTargetPath": "$.r", "operation": "Round", "decimalPlaces": 2 }""")]
    [InlineData("""{ "type": "Math@1", "path": "$.v[*]", "itemPath": "$.a", "itemTargetPath": "$.r", "operation": "Round", "decimalPlaces": 2, "roundingMode": "HALF_UP" }""")]
    [InlineData("""{ "type": "Math@1", "path": "$.v[*]", "itemPath": "$.a", "itemTargetPath": "$.r", "operation": "Round", "decimalPlaces": 2, "roundingMode": "TO_EVEN" }""")]
    public void Schema_RoundingModeOptionalWithBothValues_IsAccepted(string mathNode)
    {
        Assert.Empty(PipelineSchemaValidation.Validate(Pipeline(mathNode)));
    }

    [Fact]
    public void Schema_UnknownRoundingMode_IsRejected_WithTheNodePath()
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(
            """{ "type": "Math@1", "path": "$.v[*]", "itemPath": "$.a", "itemTargetPath": "$.r", "operation": "Round", "roundingMode": "Bankers" }"""));

        Assert.Contains(errors, e => e.StartsWith("/transformations/1"));
    }
}
