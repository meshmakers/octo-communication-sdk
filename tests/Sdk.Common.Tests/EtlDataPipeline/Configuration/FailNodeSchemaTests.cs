using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.Serialization;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NJsonSchema;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Configuration;

/// <summary>
/// Validates pipeline definitions against the adapter's composite pipeline schema the way the controller does
/// (YAML to JSON, NJsonSchema). NJsonSchema does not enforce the "type" const that tells the node schemas of the
/// composite oneOf apart, so every definition is checked against the schema of the node it names.
/// </summary>
public class FailNodeSchemaTests
{
    private static readonly Lazy<JsonObject> CompositeSchema = new(() =>
    {
        var serviceProvider = new DataPipelineFixture().Services.BuildServiceProvider();
        var schemaJson = serviceProvider.GetRequiredService<IPipelineSchemaGenerator>().GenerateSchema();
        return JsonNode.Parse(schemaJson)!.AsObject();
    });

    private static IReadOnlyList<string> Validate(string nodeType, string pipelineYaml)
    {
        var schema = CompositeSchema.Value.DeepClone().AsObject();
        var nodeSchemas = schema["$defs"]!["TransformationNode"]!["oneOf"]!.AsArray();
        var nodeSchema = nodeSchemas.Single(candidate =>
            candidate!["properties"]!["type"]!["const"]!.GetValue<string>() == nodeType)!.DeepClone();
        schema["$defs"]!["TransformationNode"] = nodeSchema;

        var validator = JsonSchema.FromJsonAsync(schema.ToJsonString()).GetAwaiter().GetResult();
        var pipelineJson = YamlToJsonConverter.ToJsonNodeAutoDetect(pipelineYaml)!.ToJsonString();
        return validator.Validate(pipelineJson).Select(error => error.ToString()).ToList();
    }

    [Theory]
    [InlineData("message: no gap requests sent")]
    [InlineData("messagePath: $.reason")]
    [InlineData("message: no gap requests sent\n    code: GAP_SEND_FAILED\n    conditionPath: $.sendFailed\n    description: stop")]
    public void ValidConfiguration_IsAccepted(string failProperties)
    {
        var errors = Validate("Fail@1", $"""
                                         transformations:
                                           - type: Fail@1
                                             {failProperties}
                                         """);

        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Theory]
    [InlineData("code: GAP_SEND_FAILED")]
    [InlineData("message: ''")]
    [InlineData("message: '   '")]
    [InlineData("messagePath: '   '")]
    [InlineData("message: null")]
    [InlineData("messagePath: null")]
    [InlineData("message: no gap requests sent\n    messagePath: $.reason")]
    [InlineData("message: no gap requests sent\n    unknownProperty: 1")]
    public void InvalidConfiguration_IsRejectedWithTheNodePath(string failProperties)
    {
        var errors = Validate("Fail@1", $"""
                                         transformations:
                                           - type: Fail@1
                                             message: valid
                                           - type: Fail@1
                                             {failProperties}
                                         """);

        Assert.NotEmpty(errors);
        Assert.All(errors, error => Assert.Contains("#/transformations[1]", error));
    }

    [Fact]
    public void Description_NamesBothMessageSources()
    {
        var nodeSchemas = CompositeSchema.Value["$defs"]!["TransformationNode"]!["oneOf"]!.AsArray();
        var failNodeSchema = nodeSchemas.Single(candidate =>
            candidate!["properties"]!["type"]!["const"]!.GetValue<string>() == "Fail@1")!;

        var description = failNodeSchema["description"]!.GetValue<string>();

        Assert.Contains("Exactly one of message and messagePath is set", description);
    }

    [Fact]
    public void OnlyNodesMarkedStrict_RejectUnknownProperties_OtherNodesStayLenient()
    {
        var nodeSchemas = CompositeSchema.Value["$defs"]!["TransformationNode"]!["oneOf"]!.AsArray();
        var strictNodeTypes = nodeSchemas
            .Where(nodeSchema => nodeSchema!["additionalProperties"] is JsonValue additionalProperties
                                 && additionalProperties.TryGetValue<bool>(out var allowsAdditional)
                                 && !allowsAdditional)
            .Select(nodeSchema => nodeSchema!["properties"]!["type"]!["const"]!.GetValue<string>())
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["ConfirmDurableEntry@1", "Count@1", "Fail@1", "Gunzip@1", "Gzip@1", "ReadDurableEntries@1", "Sort@1", "Take@1"], strictNodeTypes);
    }
}
