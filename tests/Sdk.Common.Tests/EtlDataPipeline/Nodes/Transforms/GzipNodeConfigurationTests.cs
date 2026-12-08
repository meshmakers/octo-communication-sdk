using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Gzip@1 and Gunzip@1 outside the node itself: YAML definitions, the pipeline schema a deployment is validated
/// against, and the verify-before-store pattern built from standard nodes only.
/// </summary>
public class GzipNodeConfigurationTests
{
    private static IServiceProvider Services() => new DataPipelineFixture().Services.BuildServiceProvider();

    private static string Pipeline(string node) =>
        $$"""
          { "transformations": [
              { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
              {{node}} ] }
          """;

    [Fact]
    public async Task Yaml_AllOptions_AreDeserialized()
    {
        const string yaml = """
                            transformations:
                              - type: Gzip@1
                                valuePath: $.xml
                                targetPath: $.xmlGz
                                encoding: Utf16
                                compressionLevel: SmallestSize
                                inputType: String
                              - type: Gunzip@1
                                valuePath: $.xmlGz
                                targetPath: $.check
                                outputType: Bytes
                                encoding: Latin1
                                maxOutputBytes: 1048576
                            """;

        var root = await Services().GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var gzip = Assert.IsType<GzipNodeConfiguration>(root.Transformations!.First());
        Assert.Equal("$.xml", gzip.ValuePath);
        Assert.Equal("$.xmlGz", gzip.TargetPath);
        Assert.Equal(GzipTextEncoding.Utf16, gzip.Encoding);
        Assert.Equal(GzipCompressionLevel.SmallestSize, gzip.CompressionLevel);
        Assert.Equal(GzipValueType.String, gzip.InputType);

        var gunzip = Assert.IsType<GunzipNodeConfiguration>(root.Transformations!.Last());
        Assert.Equal("$.xmlGz", gunzip.ValuePath);
        Assert.Equal(GzipValueType.Bytes, gunzip.OutputType);
        Assert.Equal(GzipTextEncoding.Latin1, gunzip.Encoding);
        Assert.Equal(1048576, gunzip.MaxOutputBytes);
    }

    [Fact]
    public async Task Yaml_OptionsLeftOut_StayNull_SoTheDefaultsApply()
    {
        const string yaml = """
                            transformations:
                              - type: Gunzip@1
                                valuePath: $.xmlGz
                                targetPath: $.xml
                                maxOutputBytes:
                            """;

        var root = await Services().GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);

        var gunzip = Assert.IsType<GunzipNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Null(gunzip.MaxOutputBytes);
        Assert.Null(gunzip.OutputType);
        Assert.Null(gunzip.Encoding);
    }

    [Theory]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml", "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "value": "text", "targetPath": "$.zip", "compressionLevel": "Fastest", "encoding": "Utf8", "inputType": "String" }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml" }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "outputType": "Bytes", "maxOutputBytes": 1024 }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.a.b", "maxOutputBytes": 536870912 }""")]
    public void Schema_ValidNode_IsAccepted(string node)
    {
        Assert.Empty(PipelineSchemaValidation.Validate(Pipeline(node)));
    }

    [Theory]
    [InlineData("""{ "type": "Gzip@1", "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "value": "text", "valuePath": "$.xml", "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "", "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "  ", "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "value": null, "targetPath": "$.zip" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml", "targetPath": "$.zip", "compressionLevel": "Maximum" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml", "targetPath": "$.zip", "encoding": "utf-7" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml", "targetPath": "$.zip", "level": "Fastest" }""")]
    [InlineData("""{ "type": "Gunzip@1", "targetPath": "$.xml" }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "maxOutputBytes": 0 }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "maxOutputBytes": -5 }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "outputType": "Json" }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "maxSize": 10 }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$.xml", "maxOutputBytes": 536870913 }""")]
    [InlineData("""{ "type": "Gunzip@1", "valuePath": "$.zip", "targetPath": "$" }""")]
    [InlineData("""{ "type": "Gzip@1", "valuePath": "$.xml", "targetPath": "   " }""")]
    public void Schema_InvalidNode_IsRejected_WithTheNodePath(string node)
    {
        var errors = PipelineSchemaValidation.Validate(Pipeline(node));

        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.StartsWith("/transformations/1"));
    }

    /// <summary>
    /// The communication controller compiles every schema pattern with <see cref="RegexOptions.NonBacktracking"/>;
    /// a pattern it cannot compile (a lookaround) makes the whole adapter schema unusable for every deployment.
    /// </summary>
    [Fact]
    public void Schema_PatternsOfBothNodes_CompileWithNonBacktracking()
    {
        var schema = JsonNode.Parse(new DataPipelineFixture().Services.BuildServiceProvider()
            .GetRequiredService<IPipelineSchemaGenerator>().GenerateSchema())!;
        var nodeSchemas = schema["$defs"]!["TransformationNode"]!["oneOf"]!.AsArray()
            .Where(n => n!["properties"]!["type"]!["const"]!.GetValue<string>() is "Gzip@1" or "Gunzip@1")
            .ToList();
        Assert.Equal(2, nodeSchemas.Count);

        var patterns = nodeSchemas.SelectMany(n => Patterns(n!)).ToList();
        Assert.NotEmpty(patterns);
        foreach (var pattern in patterns)
        {
            _ = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        }
    }

    private static IEnumerable<string> Patterns(JsonNode node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => p.Key == "pattern" && p.Value is JsonValue v
            ? [v.GetValue<string>()]
            : p.Value is null ? [] : Patterns(p.Value)),
        JsonArray array => array.Where(i => i is not null).SelectMany(i => Patterns(i!)),
        _ => []
    };

    // ---- verify before store -------------------------------------------------------------------------------------

    /// <summary>
    /// The example pipeline of the documentation: compress, decompress into a second path, compare with If@1 and
    /// fail with Fail@1 on a mismatch; the store step (here Test@1) runs only after the check.
    /// </summary>
    private const string VerifyBeforeStoreYaml = """
                                                 transformations:
                                                   - type: Gzip@1
                                                     valuePath: $.xml
                                                     targetPath: $.xmlGz
                                                   - type: Gunzip@1
                                                     valuePath: $.xmlGz
                                                     targetPath: $.xmlCheck
                                                   {0}
                                                   - type: If@1
                                                     path: $.xmlCheck
                                                     operator: NotEquals
                                                     valuePath: $.xml
                                                     transformations:
                                                       - type: Fail@1
                                                         code: COMPRESSION_VERIFY_FAILED
                                                         message: Compressed payload does not restore to the original
                                                   - type: Test@1
                                                     targetPath: $.stored
                                                 """;

    private static async Task<(Exception? Exception, ITestCounter Store)> RunVerifyBeforeStoreAsync(string xml,
        string tamperStep)
    {
        var store = A.Fake<ITestCounter>();
        var fixture = new DataPipelineFixture();
        fixture.Services.Replace(ServiceDescriptor.Singleton(A.Fake<IPipelineLogger>()));
        fixture.Services.AddSingleton(store);
        var services = fixture.Services.BuildServiceProvider();

        var yaml = VerifyBeforeStoreYaml.Replace("{0}", tamperStep);
        var pipeline = await services.GetRequiredService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);
        var orchestrator = new EtlDataOrchestrator(services, services.GetRequiredService<INodeLookupService>());
        var etlContext = new DefaultEtlContext("test-tenant", OctoObjectId.GenerateNewId(), Guid.NewGuid(),
            new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), DateTime.UtcNow, null,
            new GlobalConfiguration(new List<ConfigurationDto>()), new Dictionary<string, object?>());

        var exception = await Record.ExceptionAsync(() =>
            orchestrator.ExecutePipelineAsync(pipeline, etlContext, value: new { xml }));
        return (exception, store);
    }

    [Fact]
    public async Task VerifyBeforeStore_RoundTripMatches_Stores()
    {
        var (exception, store) = await RunVerifyBeforeStoreAsync(
            "<?xml version=\"1.0\"?><Message><Note>Größe für Übergabe</Note></Message>", "");

        Assert.Null(exception);
        A.CallTo(() => store.GetNext()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task VerifyBeforeStore_Mismatch_FailsTheRun_AndDoesNotStore()
    {
        const string tamper = """
                              - type: SetPrimitiveValue@1
                                  targetPath: $.xmlCheck
                                  value: tampered
                                  valueType: String
                              """;

        var (exception, store) = await RunVerifyBeforeStoreAsync("<Message>original</Message>", tamper);

        Assert.NotNull(exception);
        Assert.Contains("COMPRESSION_VERIFY_FAILED: Compressed payload does not restore to the original",
            exception!.Message);
        A.CallTo(() => store.GetNext()).MustNotHaveHappened();
    }
}
