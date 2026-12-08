using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.IntegrationTests.Fixtures;

namespace Sdk.Common.IntegrationTests.EtlDataPipeline;

/// <summary>
/// Sort@1, Take@1 and Count@1 together: the "top N with count" pipeline without ExecuteCSharp.
/// </summary>
[Trait("Category", "Integration")]
public class TopNWithCountPipelineTests(IntegrationTestFixture fixture) : IClassFixture<IntegrationTestFixture>
{
    private const string TopNWithCountYaml = """
                                             transformations:
                                               - type: Sort@1
                                                 path: $.items
                                                 targetPath: $.ranked
                                                 keys:
                                                   - keyPath: $.value
                                                     direction: Descending
                                               - type: Take@1
                                                 path: $.ranked
                                                 targetPath: $.top
                                                 count: 50
                                               - type: Count@1
                                                 path: $.top
                                                 targetPath: $.topCount
                                             """;

    [Fact]
    public async Task TwoHundredItems_SortedDescending_Top50_AndTheirCount()
    {
        var values = Enumerable.Range(1, 200).ToArray();
        new Random(4711).Shuffle(values);
        var input = new JsonObject
        {
            ["items"] = new JsonArray(values
                .Select(v => (JsonNode)new JsonObject { ["id"] = $"item-{v}", ["value"] = v })
                .ToArray())
        };

        var definition = await fixture.ServiceProvider.GetRequiredService<IPipelineConfigurationSerializer>()
            .DeserializeAsync(TopNWithCountYaml);
        var result = await fixture.CreateOrchestrator()
            .ExecutePipelineAsync(definition, fixture.CreateContext(), value: input);

        var output = Assert.IsType<JsonObject>(result);
        var top = output["top"]!.AsArray();
        Assert.Equal(50, top.Count);
        Assert.Equal(Enumerable.Range(151, 50).Reverse(), top.Select(i => i!["value"]!.GetValue<int>()));
        Assert.Equal(top.Select(i => $"item-{i!["value"]!.GetValue<int>()}"), top.Select(i => i!["id"]!.GetValue<string>()));
        Assert.Equal("50", output["topCount"]!.ToJsonString());
        Assert.Equal(200, output["items"]!.AsArray().Count);
    }
}
