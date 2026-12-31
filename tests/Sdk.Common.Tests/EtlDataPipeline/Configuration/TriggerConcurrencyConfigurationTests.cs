using System.Text.Json;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Sdk.Common.Tests.EtlDataPipeline.Configuration;

/// <summary>
///     The <c>concurrency</c> setting of a trigger: how it is written, and what is refused at deployment.
/// </summary>
public class TriggerConcurrencyConfigurationTests
{
    private readonly PipelineRunPolicyResolver _resolver = new(new OptInPipelineRunDefaultPolicy());

    [Fact]
    public void NotSet_RunsInParallel()
    {
        Assert.Equal(PipelineRunPolicy.Parallel, _resolver.Resolve(new FromPipelineDataEventNodeConfiguration()));
        Assert.Equal(PipelineRunPolicy.Parallel, _resolver.Resolve(new ScheduledTrigger { AllowConcurrentExecution = true }));
    }

    [Fact]
    public async Task Yaml_AllSettings()
    {
        var policy = await ResolveYamlAsync("""
                                            type: FromPipelineDataEvent@1
                                                concurrency:
                                                  group: ' billing-send '
                                                  whenBusy: Wait
                                                  maxWait: 00:15:00
                                            """);

        Assert.Equal(new PipelineRunPolicy(PipelineRunMode.Wait, "billing-send", TimeSpan.FromMinutes(15)), policy);
    }

    [Fact]
    public async Task Yaml_WithoutWhenBusy_IsRefusedNamingTheThreeValues()
    {
        var error = await Assert.ThrowsAsync<PipelineExecutionException>(() => ResolveYamlAsync("""
            type: FromPipelineDataEvent@1
                concurrency:
                  group: billing
            """));

        Assert.Contains("FromPipelineDataEvent@1", error.Message);
        Assert.Contains("Reject, Wait and Coalesce", error.Message);
    }

    [Fact]
    public async Task Yaml_UnknownWhenBusy_IsRefused()
    {
        await Assert.ThrowsAsync<PipelineSerializationException>(() => ResolveYamlAsync("""
            type: FromPipelineDataEvent@1
                concurrency:
                  whenBusy: Queue
            """));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyGroup_IsRefused(string group)
    {
        var error = Assert.Throws<PipelineExecutionException>(() => Resolve<FromPipelineDataEventNodeConfiguration>(
            new TriggerConcurrencyConfiguration { WhenBusy = PipelineRunBusyBehavior.Reject, Group = group }));

        Assert.Contains("concurrency.group", error.Message);
    }

    [Fact]
    public void ValueOutsideTheEnum_IsRefused()
    {
        Assert.Throws<PipelineExecutionException>(() => Resolve<FromPipelineDataEventNodeConfiguration>(
            new TriggerConcurrencyConfiguration { WhenBusy = (PipelineRunBusyBehavior)7 }));
    }

    [Fact]
    public void AllowConcurrentExecution_TogetherWithTheSetting_IsRefused()
    {
        var trigger = new ScheduledTrigger
        {
            AllowConcurrentExecution = true,
            Concurrency = new TriggerConcurrencyConfiguration { WhenBusy = PipelineRunBusyBehavior.Wait }
        };

        var error = Assert.Throws<PipelineExecutionException>(() => _resolver.Resolve(trigger));

        Assert.Contains("allowConcurrentExecution", error.Message);
        trigger.AllowConcurrentExecution = false;
        Assert.Equal(PipelineRunMode.Wait, _resolver.Resolve(trigger).Mode);
    }

    [Theory]
    [InlineData(PipelineRunBusyBehavior.Reject)]
    [InlineData(PipelineRunBusyBehavior.Wait)]
    [InlineData(PipelineRunBusyBehavior.Coalesce)]
    public void TriggerThatDoesNotSupportTheSetting_IsRefusedWithACodeAndItsName(PipelineRunBusyBehavior whenBusy)
    {
        var error = Assert.Throws<PipelineExecutionException>(() =>
            Resolve<UnsupportedTrigger>(new TriggerConcurrencyConfiguration { WhenBusy = whenBusy }));

        Assert.StartsWith(PipelineRunPolicyResolver.NotSupportedErrorCode, error.Message);
        Assert.Contains("TestUnsupported@1", error.Message);
        Assert.Contains("the test says so", error.Message);
        Assert.Equal(PipelineRunPolicy.Parallel, _resolver.Resolve(new UnsupportedTrigger()));
    }

    /// <summary>
    ///     The controller masks each line of the definition that a deployment error repeats.
    /// </summary>
    [Fact]
    public void Error_RepeatsNoLineOfTheDefinition()
    {
        string[] lines = ["whenBusy: Coalesce", "whenBusy: Reject", "whenBusy: Wait", "allowConcurrentExecution: true", "maxWait: 00:00:05"];
        Func<PipelineRunPolicy>[] refused =
        [
            () => Resolve<FromPipelineDataEventNodeConfiguration>(new TriggerConcurrencyConfiguration
                { WhenBusy = PipelineRunBusyBehavior.Coalesce }),
            () => Resolve<FromPipelineDataEventNodeConfiguration>(new TriggerConcurrencyConfiguration
                { WhenBusy = PipelineRunBusyBehavior.Reject, MaxWait = TimeSpan.FromSeconds(5) }),
            () => _resolver.Resolve(new ScheduledTrigger
            {
                AllowConcurrentExecution = true,
                Concurrency = new TriggerConcurrencyConfiguration { WhenBusy = PipelineRunBusyBehavior.Wait }
            })
        ];

        Assert.All(refused, resolve =>
        {
            var error = Assert.Throws<PipelineExecutionException>(() => resolve());
            Assert.All(lines, line => Assert.DoesNotContain(line, error.Message));
        });
    }

    [Fact]
    public async Task Yaml_NothingBelowTheSetting_CountsAsNotSet()
    {
        Assert.Equal(PipelineRunPolicy.Parallel, await ResolveYamlAsync("""
            type: FromPipelineDataEvent@1
                concurrency:
            """));
    }

    [Fact]
    public void Coalesce_OnlyOnAScheduledTrigger()
    {
        var setting = new TriggerConcurrencyConfiguration { WhenBusy = PipelineRunBusyBehavior.Coalesce };

        Assert.Equal(PipelineRunMode.Coalesce, Resolve<ScheduledTrigger>(setting).Mode);
        Assert.Throws<PipelineExecutionException>(() => Resolve<FromPipelineDataEventNodeConfiguration>(setting));
        Assert.Throws<PipelineExecutionException>(() => Resolve<FromExecutePipelineCommandNodeConfiguration>(setting));
        Assert.Throws<PipelineExecutionException>(() => Resolve<FromHttpRequestNodeConfiguration2>(setting));
    }

    [Fact]
    public void MaxWait_DefaultAndBoundsPerTrigger()
    {
        AssertBounds<FromHttpRequestNodeConfiguration2>(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        AssertBounds<FromExecutePipelineCommandNodeConfiguration>(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        AssertBounds<FromPipelineDataEventNodeConfiguration>(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        AssertBounds<ScheduledTrigger>(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
    }

    [Theory]
    [InlineData(PipelineRunBusyBehavior.Reject)]
    [InlineData(PipelineRunBusyBehavior.Coalesce)]
    public void MaxWait_WithoutWait_IsRefused(PipelineRunBusyBehavior whenBusy)
    {
        var error = Assert.Throws<PipelineExecutionException>(() => Resolve<ScheduledTrigger>(
            new TriggerConcurrencyConfiguration { WhenBusy = whenBusy, MaxWait = TimeSpan.FromSeconds(5) }));

        Assert.Contains("'Wait' as 'concurrency.whenBusy'", error.Message);
    }

    [Fact]
    public void Schema_DescribesTheSettingOnEveryTrigger()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline();
        using var provider = services.BuildServiceProvider();

        var triggers = provider.GetRequiredService<INodeSchemaRegistry>().GetAllDescriptors()
            .Where(d => d.IsTrigger).ToList();

        Assert.NotEmpty(triggers);
        foreach (var trigger in triggers)
        {
            using var schema = JsonDocument.Parse(trigger.ConfigurationSchemaJson);
            var text = schema.RootElement.GetRawText();
            Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("concurrency", out _), trigger.NodeName);
            Assert.Contains("whenBusy", text);
            Assert.Contains("maxWait", text);
            Assert.Contains("COALESCE", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void AssertBounds<TTrigger>(TimeSpan defaultWait, TimeSpan maximum)
        where TTrigger : TriggerNodeConfiguration, new()
    {
        Assert.Equal(defaultWait, Resolve(null).MaxWait);
        Assert.Equal(maximum, Resolve(maximum).MaxWait);
        foreach (var refused in new[] { maximum + TimeSpan.FromTicks(1), TimeSpan.Zero, TimeSpan.FromSeconds(-1) })
        {
            var error = Assert.Throws<PipelineExecutionException>(() => Resolve(refused));
            Assert.Contains("concurrency.maxWait", error.Message);
        }

        return;

        PipelineRunPolicy Resolve(TimeSpan? maxWait)
        {
            return Resolve<TTrigger>(new TriggerConcurrencyConfiguration
                { WhenBusy = PipelineRunBusyBehavior.Wait, MaxWait = maxWait });
        }
    }

    private PipelineRunPolicy Resolve<TTrigger>(TriggerConcurrencyConfiguration setting)
        where TTrigger : TriggerNodeConfiguration, new()
    {
        return _resolver.Resolve(new TTrigger { Concurrency = setting });
    }

    private async Task<PipelineRunPolicy> ResolveYamlAsync(string trigger)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline();
        await using var provider = services.BuildServiceProvider();
        var root = await provider.GetRequiredService<IPipelineConfigurationSerializer>()
            .DeserializeAsync($"triggers:\n  - {trigger.ReplaceLineEndings("\n")}\ntransformations: []\n");
        return _resolver.Resolve(Assert.Single(root.Triggers!));
    }

    [NodeName("TestUnsupported", 1)]
    [NodeConcurrencyNotSupported("the test says so")]
    private sealed record UnsupportedTrigger : TriggerNodeConfiguration;

    [NodeName("TestSchedule", 1)]
    [NodeRunStartKind(PipelineRunStartKind.Scheduled)]
    private sealed record ScheduledTrigger : TriggerNodeConfiguration, IAllowConcurrentExecutionConfiguration
    {
        public bool AllowConcurrentExecution { get; set; }
    }
}
