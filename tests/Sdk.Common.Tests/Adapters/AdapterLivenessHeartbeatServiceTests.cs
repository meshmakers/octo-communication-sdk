using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     AB#11759 — the liveness heartbeat file a Kubernetes exec probe checks by age: written at start and then
///     periodically, independent of the hub, removed on stop, registered before every other hosted service.
/// </summary>
public sealed class AdapterLivenessHeartbeatServiceTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly string _workDirectory =
        Path.Combine(Path.GetTempPath(), "adapter-heartbeat-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_workDirectory))
        {
            Directory.Delete(_workDirectory, recursive: true);
        }
    }

    private string HeartbeatPath => Path.Combine(_workDirectory, "nested", "adapter-alive");

    private AdapterLivenessHeartbeatService CreateService(bool enabled = true, TimeSpan? interval = null,
        string? path = null) =>
        new(Options.Create(new AdapterOptions
        {
            LivenessHeartbeatEnabled = enabled,
            LivenessHeartbeatFilePath = path ?? HeartbeatPath,
            LivenessHeartbeatInterval = interval ?? TimeSpan.FromMilliseconds(50)
        }));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        return condition();
    }

    [Fact]
    public void Defaults_AreEnabledTenSecondsAndTheChartPath()
    {
        var options = new AdapterOptions();

        Assert.True(options.LivenessHeartbeatEnabled);
        Assert.Equal(TimeSpan.FromSeconds(10), options.LivenessHeartbeatInterval);
        Assert.Equal("/tmp/adapter-alive", options.LivenessHeartbeatFilePath);
        Assert.Equal("/tmp/adapter-alive", AdapterLivenessHeartbeatService.DefaultHeartbeatFilePath);
    }

    [Fact]
    public void Options_BindFromTheAdapterSection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Adapter:LivenessHeartbeatEnabled"] = "false",
            ["Adapter:LivenessHeartbeatFilePath"] = "/var/run/alive",
            ["Adapter:LivenessHeartbeatInterval"] = "00:00:30"
        }).Build();

        var options = new AdapterOptions();
        configuration.GetSection("Adapter").Bind(options);

        Assert.False(options.LivenessHeartbeatEnabled);
        Assert.Equal("/var/run/alive", options.LivenessHeartbeatFilePath);
        Assert.Equal(TimeSpan.FromSeconds(30), options.LivenessHeartbeatInterval);
    }

    [Fact]
    public async Task Start_WritesTheFileAtOnceAndCreatesItsDirectory()
    {
        using var service = CreateService(interval: TimeSpan.FromHours(1));

        await service.StartAsync(TestContext.Current.CancellationToken);

        // No wait: the first write happens inside StartAsync, so a startup probe sees the file immediately.
        Assert.True(File.Exists(HeartbeatPath));
        Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(HeartbeatPath) < TimeSpan.FromMinutes(1));

        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Running_RefreshesTheModificationTimePeriodically()
    {
        using var service = CreateService();
        await service.StartAsync(TestContext.Current.CancellationToken);

        // Age the file artificially; only a timer write brings its modification time back to now.
        var aged = DateTime.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(HeartbeatPath, aged);

        Assert.True(await WaitUntilAsync(() =>
                File.Exists(HeartbeatPath) && File.GetLastWriteTimeUtc(HeartbeatPath) > aged.AddMinutes(5)),
            "The heartbeat file was not rewritten by the timer.");

        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Stop_RemovesTheFileAndNoLateTimerWriteRecreatesIt()
    {
        using var service = CreateService(interval: TimeSpan.FromMilliseconds(10));
        await service.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(HeartbeatPath));

        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(HeartbeatPath));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(HeartbeatPath));
    }

    [Fact]
    public async Task Disabled_WritesNothingAndLeavesAForeignFileAlone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HeartbeatPath)!);
        await File.WriteAllTextAsync(HeartbeatPath, "foreign", TestContext.Current.CancellationToken);
        var aged = DateTime.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(HeartbeatPath, aged);

        using var service = CreateService(enabled: false, interval: TimeSpan.FromMilliseconds(10));
        await service.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal(aged, File.GetLastWriteTimeUtc(HeartbeatPath), TimeSpan.FromSeconds(1));
        await service.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(HeartbeatPath));
    }

    [Fact]
    public async Task AFailingWrite_DoesNotThrowAndTheServiceStopsCleanly()
    {
        // A directory where the file should be: every write fails.
        var blocked = Path.Combine(_workDirectory, "blocked");
        Directory.CreateDirectory(blocked);

        using var service = CreateService(path: blocked, interval: TimeSpan.FromMilliseconds(10));

        await service.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(blocked));
    }

    [Fact]
    public void ATooSmallInterval_IsRaisedToTheMinimum()
    {
        using var service = CreateService(interval: TimeSpan.Zero);

        Assert.Equal(AdapterLivenessHeartbeatService.MinimumInterval, service.Interval);
    }

    [Fact]
    public void AnEmptyPath_FallsBackToTheDefault()
    {
        using var service = CreateService(path: " ");

        Assert.Equal(AdapterLivenessHeartbeatService.DefaultHeartbeatFilePath, service.HeartbeatFilePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdapterBuilder_RegistersTheHeartbeatBeforeEveryOtherHostedService(bool poolMember)
    {
        var settings = new Dictionary<string, string?>();
        if (poolMember)
        {
            settings[$"{AdapterPoolMemberOptions.SectionName}:AdapterPoolTenantId"] = "accounting";
            settings[$"{AdapterPoolMemberOptions.SectionName}:AdapterPoolRtId"] = "6577051fcc8af55f9e9b4fe0";
        }

        IServiceCollection? captured = null;
        using var host = AdapterBuilder.CreateHostBuilder([],
                configuration => configuration.AddInMemoryCollection(settings),
                (_, services) =>
                {
                    services.AddDataPipeline().RegisterEtlContext<IEtlContext>();
                    services.AddSingleton(A.Fake<IAdapterService>());
                }, null)
            .ConfigureServices((_, services) => captured = services)
            .Build();

        Assert.NotNull(captured);
        var hostedServices = captured
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .ToList();
        Assert.NotEmpty(hostedServices);
        Assert.Equal(typeof(AdapterLivenessHeartbeatService), hostedServices[0].ImplementationType);
        Assert.Single(hostedServices,
            descriptor => descriptor.ImplementationType == typeof(AdapterLivenessHeartbeatService));
    }
}
