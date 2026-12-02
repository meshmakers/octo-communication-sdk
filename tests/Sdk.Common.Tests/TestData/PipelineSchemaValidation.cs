using System.Text.Json;
using Json.Schema;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.TestData;

/// <summary>
/// Validates a pipeline definition against the pipeline schema the SDK generates for an adapter, with a JSON Schema
/// 2020-12 validator (JsonSchema.Net, as the platform's pipeline validation uses it). Each finding is
/// <c>&lt;instance location&gt;: &lt;keyword&gt;: &lt;message&gt;</c>.
/// </summary>
internal static class PipelineSchemaValidation
{
    public static IReadOnlyList<string> Validate(string pipelineJson)
    {
        var schemaJson = new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineSchemaGenerator>().GenerateSchema();
        var schema = JsonSchema.FromText(schemaJson, new BuildOptions { SchemaRegistry = new SchemaRegistry() });

        using var definition = JsonDocument.Parse(pipelineJson);
        var evaluation = schema.Evaluate(definition.RootElement,
            new EvaluationOptions { OutputFormat = OutputFormat.List });

        var findings = new List<string>();
        if (evaluation.IsValid || evaluation.Details == null)
        {
            return findings;
        }

        foreach (var detail in evaluation.Details)
        {
            if (detail.Errors == null) continue;
            foreach (var (keyword, message) in detail.Errors)
            {
                findings.Add($"{detail.InstanceLocation}: {keyword}: {message}");
            }
        }

        return findings;
    }
}
