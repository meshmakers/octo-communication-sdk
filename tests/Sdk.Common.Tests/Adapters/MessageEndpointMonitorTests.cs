using System.Net;
using System.Net.Sockets;
using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     An adapter that is registered at the controller but receives no messages must not look healthy, and a
///     broker outage must not make it unready.
/// </summary>
public sealed class MessageEndpointMonitorTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AfterGracePeriod = Start + TimeSpan.FromSeconds(30);

    private readonly HealthCheckService _hubHealth = A.Fake<HealthCheckService>();
    private readonly RecordingLogger _logger = new();
    private readonly MessageEndpointMonitor _monitor;

    public MessageEndpointMonitorTests()
    {
        _monitor = new MessageEndpointMonitor(_logger, _hubHealth);
    }

    [Fact]
    public async Task AnAdapterThatNeverStartsItsEventHubIsHealthy()
    {
        _monitor.Evaluate(Start, MessageEndpointMonitor.HubSample.NotStarted);
        _monitor.Evaluate(AfterGracePeriod, MessageEndpointMonitor.HubSample.NotStarted);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task ReceivingEndpointsAreHealthy()
    {
        _monitor.Evaluate(Start, MessageEndpointMonitor.HubSample.Receiving);
        _monitor.Evaluate(AfterGracePeriod, MessageEndpointMonitor.HubSample.Receiving);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AShortInterruptionIsNotReported()
    {
        var down = MessageEndpointMonitor.HubSample.Down("down");
        _monitor.Evaluate(Start, down);
        _monitor.Evaluate(AfterGracePeriod - TimeSpan.FromSeconds(1), down);
        _monitor.Evaluate(AfterGracePeriod, MessageEndpointMonitor.HubSample.Receiving);

        // The next interruption gets a grace period of its own.
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromSeconds(5), down);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AnOutageIsLoggedOnceAndItsEndToo()
    {
        var down = MessageEndpointMonitor.HubSample.Down("down");
        _monitor.Evaluate(Start, down);
        _monitor.Evaluate(AfterGracePeriod, down);
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromMinutes(1), down);

        var error = Assert.Single(_logger.Lines);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.StartsWith("Adapter does not receive messages: ", error.Message, StringComparison.Ordinal);
        Assert.Equal(HealthStatus.Degraded, (await CheckAsync()).Status);

        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromMinutes(2), MessageEndpointMonitor.HubSample.Receiving);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Equal((LogLevel.Information, "Adapter receives messages again after 00:02:30"), _logger.Lines[^1]);
    }

    [Fact]
    public async Task AStoppedEventHubIsNoProblem()
    {
        var down = MessageEndpointMonitor.HubSample.Down("down");
        _monitor.Evaluate(Start, down);
        _monitor.Evaluate(AfterGracePeriod, down);

        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromSeconds(5), MessageEndpointMonitor.HubSample.NotStarted);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Single(_logger.Lines);
    }

    [Fact]
    public async Task TheEndpointsThatAreDownAreNamed()
    {
        var endpoints = new Dictionary<string, object>
        {
            ["rabbitmq://broker/pipeline-trigger"] = new { Status = "Unhealthy", Description = "faulted" },
            ["rabbitmq://broker/execute-pipeline"] = new { Status = "Unhealthy", Description = "stopped" },
            ["rabbitmq://broker/still-receiving"] = new { Status = "Healthy", Description = "ready" }
        };
        SetHubCheck(HealthStatus.Unhealthy, "Receive endpoints are down", endpoints);

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.True(sample.Started);
        Assert.Equal("2 of 3 receive endpoints are down: execute-pipeline, pipeline-trigger", sample.Problem);
    }

    [Fact]
    public async Task AFailedStartIsReported_AlsoWhileTheHubSaysItIsNotStarted()
    {
        SetHubCheck(HealthStatus.Unhealthy, "Not ready: starting the event hub failed", new Dictionary<string, object>(),
            started: false, startError: "InvalidOperationException: ACCESS_REFUSED");

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.True(sample.Started);
        Assert.Contains("ACCESS_REFUSED", sample.Problem, StringComparison.Ordinal);
        _monitor.Evaluate(Start, sample);
        _monitor.Evaluate(AfterGracePeriod, sample);
        var result = await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("ACCESS_REFUSED", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedStartStaysAProblem_WhenTheHubIsStoppedAfterwards()
    {
        // The adapter stops the hub after every failed start; the hub forgets the failure with the stop.
        SetHubCheck(HealthStatus.Unhealthy, "Not ready: starting the event hub failed", new Dictionary<string, object>(),
            started: false, startError: "InvalidOperationException: ACCESS_REFUSED");
        _monitor.Evaluate(Start, await _monitor.SampleAsync(TestContext.Current.CancellationToken));

        SetHubCheck(HealthStatus.Unhealthy, "Not ready: the event hub is not started", new Dictionary<string, object>(),
            started: false);
        var afterStop = await _monitor.SampleAsync(TestContext.Current.CancellationToken);
        _monitor.Evaluate(AfterGracePeriod, afterStop);

        Assert.True(afterStop.Started);
        Assert.Contains("ACCESS_REFUSED", afterStop.Problem, StringComparison.Ordinal);
        var result = await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("ACCESS_REFUSED", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedStartIsForgotten_WhenTheHubStartsLater()
    {
        SetHubCheck(HealthStatus.Unhealthy, "Not ready: starting the event hub failed", new Dictionary<string, object>(),
            started: false, startError: "InvalidOperationException: ACCESS_REFUSED");
        await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        SetHubCheck(HealthStatus.Healthy, null, new Dictionary<string, object>());
        Assert.Equal(MessageEndpointMonitor.HubSample.Receiving,
            await _monitor.SampleAsync(TestContext.Current.CancellationToken));

        SetHubCheck(HealthStatus.Unhealthy, "Not ready: the event hub is not started", new Dictionary<string, object>(),
            started: false);
        Assert.False((await _monitor.SampleAsync(TestContext.Current.CancellationToken)).Started);
    }

    [Fact]
    public async Task AHealthyHubIsReceiving()
    {
        SetHubCheck(HealthStatus.Healthy, null, new Dictionary<string, object>());

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(MessageEndpointMonitor.HubSample.Receiving, sample);
    }

    [Fact]
    public async Task AHubThatIsNotStartedIsNotJudged()
    {
        SetHubCheck(HealthStatus.Unhealthy, "Not ready: the event hub is not started", new Dictionary<string, object>(),
            started: false);

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.False(sample.Started);
    }

    [Fact]
    public async Task AnAdapterWithoutAnEventHubIsNotJudged()
    {
        A.CallTo(() => _hubHealth.CheckHealthAsync(A<Func<HealthCheckRegistration, bool>>._, A<CancellationToken>._))
            .Returns(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.False(sample.Started);
    }

    [Fact]
    public async Task AHealthCheckThatCannotBeReadIsReportedAndDoesNotThrow()
    {
        A.CallTo(() => _hubHealth.CheckHealthAsync(A<Func<HealthCheckRegistration, bool>>._, A<CancellationToken>._))
            .Throws(new ObjectDisposedException("health"));

        var sample = await _monitor.SampleAsync(TestContext.Current.CancellationToken);

        Assert.True(sample.Started);
        Assert.NotNull(sample.Problem);
    }

    /// <summary>The real event hub against a closed port: registration, hub check and monitor work together.</summary>
    [Fact]
    public async Task ARealEventHubWithoutABrokerIsReportedThroughTheReadyCheck()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDistributionEventHubWithOptions(options =>
        {
            options.InstancePrefix = "test";
            options.BrokerHost = "127.0.0.1";
            options.BrokerPort = GetClosedPort();
            options.BrokerUser = "unused";
            options.BrokerPassword = "unused";
        }, configuration =>
        {
            configuration.AutomaticallyStartBusDuringStartup = false;
            configuration.UniqueServiceAddress = "adapter_test";
        });
        services.AddMessageEndpointMonitoring();
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<MessageEndpointMonitor>();
        monitor.GracePeriod = TimeSpan.Zero;
        var healthChecks = provider.GetRequiredService<HealthCheckService>();

        // Not started: nothing to judge.
        monitor.Evaluate(Start, await monitor.SampleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HealthStatus.Healthy, (await CheckReadyAsync()).Status);

        using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        startTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await provider.GetRequiredService<IEventHubControl>().StartAsync(startTimeout.Token);
        }
        catch (Exception)
        {
            // The hub keeps trying; the monitor reports what it sees.
        }

        try
        {
            monitor.Evaluate(Start, await monitor.SampleAsync(TestContext.Current.CancellationToken));
            var started = await monitor.SampleAsync(TestContext.Current.CancellationToken);
            if (started.Started)
            {
                Assert.Equal(HealthStatus.Degraded, (await CheckReadyAsync()).Status);
            }
        }
        finally
        {
            // The hub keeps connecting to the closed port; stop it, so that no connection attempt outlives the test
            // (a retry loop that survives it holds on to the process: a later GC.WaitForPendingFinalizers hung).
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await provider.GetRequiredService<IEventHubControl>().StopAsync(stopTimeout.Token);
            }
            catch (Exception)
            {
                // Nothing to stop, or stopping gave up: the provider is disposed next.
            }
        }

        Task<HealthReport> CheckReadyAsync() => healthChecks.CheckHealthAsync(
            registration => registration.Tags.Contains("ready"), TestContext.Current.CancellationToken);
    }

    private static ushort GetClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void SetHubCheck(HealthStatus status, string? description, Dictionary<string, object> endpoints,
        bool started = true, string? startError = null)
    {
        var data = new Dictionary<string, object> { ["Endpoints"] = endpoints, ["Started"] = started };
        if (startError != null)
        {
            data["StartFailed"] = true;
            data["StartError"] = startError;
        }

        var entry = new HealthReportEntry(status, description, TimeSpan.Zero, null, data);
        A.CallTo(() => _hubHealth.CheckHealthAsync(A<Func<HealthCheckRegistration, bool>>._, A<CancellationToken>._))
            .Returns(new HealthReport(
                new Dictionary<string, HealthReportEntry> { [MessageEndpointMonitor.HubCheckName] = entry },
                TimeSpan.Zero));
    }

    private Task<HealthCheckResult> CheckAsync() =>
        new MessageEndpointHealthCheck(_monitor).CheckHealthAsync(new HealthCheckContext(),
            TestContext.Current.CancellationToken);

    private sealed class RecordingLogger : ILogger<MessageEndpointMonitor>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
