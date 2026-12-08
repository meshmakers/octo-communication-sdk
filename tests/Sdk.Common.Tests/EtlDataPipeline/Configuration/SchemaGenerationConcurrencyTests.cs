using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Namotion.Reflection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Configuration;

/// <summary>
/// Runs in isolation: the tests clear Namotion.Reflection's static XML docs cache, which every schema generation in
/// the process shares.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SchemaGenerationCollection
{
    public const string Name = "SchemaGeneration";
}

/// <summary>
/// Two pipeline schema generations at the same time corrupted Namotion.Reflection's static XML docs cache
/// (in-place <c>&lt;inheritdoc /&gt;</c> resolution without a lock), and one thread spun forever in
/// <c>XContainer.RemoveNode</c>. These tests generate the schema on many threads at once, each with its own registry,
/// with a cold XML docs cache in every round, and fail on a timeout instead of hanging.
/// </summary>
[Collection(SchemaGenerationCollection.Name)]
public class SchemaGenerationConcurrencyTests
{
    private const int Threads = 8;
    private const int Rounds = 10;
    private static readonly TimeSpan RoundTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public void GenerateSchema_OnParallelThreadsWithAColdXmlDocsCache_FinishesAndYieldsTheSameSchema()
    {
        ClearXmlDocsCaches();
        var expected = CreateGenerator().GenerateSchema();

        for (var round = 0; round < Rounds; round++)
        {
            ClearXmlDocsCaches();
            var generators = Enumerable.Range(0, Threads).Select(_ => CreateGenerator()).ToArray();
            var results = new string?[Threads];
            var errors = new Exception?[Threads];
            using var start = new Barrier(Threads);

            // Dedicated background threads: a thread that spins forever (the failure this test pins) must not keep
            // the test host alive or block a thread pool thread.
            var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
            {
                try
                {
                    start.SignalAndWait();
                    results[i] = generators[i].GenerateSchema();
                }
                catch (Exception ex)
                {
                    errors[i] = ex;
                }
            }) { IsBackground = true, Name = $"schema-generation-{i}" }).ToArray();

            foreach (var thread in threads) thread.Start();

            var deadline = DateTime.UtcNow + RoundTimeout;
            foreach (var thread in threads)
            {
                var remaining = deadline - DateTime.UtcNow;
                Assert.True(remaining > TimeSpan.Zero && thread.Join(remaining),
                    $"Round {round}: schema generation on thread {thread.Name} did not finish within " +
                    $"{RoundTimeout.TotalSeconds} s (concurrent NJsonSchema/Namotion XML docs access).");
            }

            for (var i = 0; i < Threads; i++)
            {
                Assert.Null(errors[i]);
                Assert.Equal(expected, results[i]);
            }
        }
    }

    [Fact]
    public void SdkSources_GenerateSchemasOnlyThroughTheGate()
    {
        var srcRoot = FindSourceRoot();
        var gateFile = Path.Combine(srcRoot, "Sdk.Pipeline", "EtlDataPipeline", "Configuration",
            "NJsonSchemaGenerationGate.cs");
        Assert.True(File.Exists(gateFile), $"Gate not found at {gateFile}.");

        var offenders = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file) && file != gateFile)
            .Where(file =>
            {
                var text = File.ReadAllText(file);
                return text.Contains("JsonSchema.FromType", StringComparison.Ordinal) ||
                       text.Contains("new JsonSchemaGenerator(", StringComparison.Ordinal);
            })
            .Select(file => Path.GetRelativePath(srcRoot, file))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Generate JSON schemas only through NJsonSchemaGenerationGate.FromType. Direct calls in: " +
            string.Join(", ", offenders));
    }

    private static IPipelineSchemaGenerator CreateGenerator() =>
        new DataPipelineFixture().Services.BuildServiceProvider().GetRequiredService<IPipelineSchemaGenerator>();

    private static void ClearXmlDocsCaches()
    {
        XmlDocs.ClearCache();
        CachedType.ClearCache();
    }

    private static bool IsBuildOutput(string file) =>
        file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
        file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string FindSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Octo.CommunicationSdk.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src");
    }
}
