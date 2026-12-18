using System.Net;
using System.Net.Sockets;
using FakeItEasy;
using MassTransit;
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

    private readonly IBusControl _bus = A.Fake<IBusControl>();
    private readonly RecordingLogger _logger = new();
    private readonly MessageEndpointMonitor _monitor;

    public MessageEndpointMonitorTests()
    {
        _monitor = new MessageEndpointMonitor(_logger);
        SetBusHealth(BusHealthStatus.Healthy);
    }

    [Fact]
    public async Task AnAdapterThatNeverStartsItsBusIsHealthy()
    {
        SetBusHealth(BusHealthStatus.Unhealthy);

        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task ReceivingEndpointsAreHealthy()
    {
        await StartBusAsync();

        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task EndpointsThatAreDownAreDegradedAndNamed()
    {
        await StartBusAsync();
        SetBusHealth(BusHealthStatus.Degraded,
            ("rabbitmq://broker/pipeline-trigger?durable=true", BusHealthStatus.Unhealthy),
            ("rabbitmq://broker/execute-pipeline?temporary=true", BusHealthStatus.Degraded),
            ("rabbitmq://broker/still-receiving", BusHealthStatus.Healthy));

        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        var result = await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("2 of 3 receive endpoints are down: execute-pipeline, pipeline-trigger", result.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AShortInterruptionIsNotReported()
    {
        await StartBusAsync();
        SetBusHealth(BusHealthStatus.Unhealthy);
        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod - TimeSpan.FromSeconds(1));
        SetBusHealth(BusHealthStatus.Healthy);
        _monitor.Evaluate(AfterGracePeriod);

        // The next interruption gets a grace period of its own.
        SetBusHealth(BusHealthStatus.Unhealthy);
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromSeconds(5));

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AnOutageIsLoggedOnceAndItsEndToo()
    {
        await StartBusAsync();
        SetBusHealth(BusHealthStatus.Unhealthy);
        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromMinutes(1));

        var error = Assert.Single(_logger.Lines);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.StartsWith("Adapter does not receive messages: ", error.Message, StringComparison.Ordinal);

        SetBusHealth(BusHealthStatus.Healthy);
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromMinutes(2));

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Equal((LogLevel.Information, "Adapter receives messages again after 00:02:30"), _logger.Lines[^1]);
    }

    /// <summary>MassTransit stops the bus itself when its start fails; in either order it stays a problem.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedStartIsReported(bool stopIsReportedFirst)
    {
        var refused = new InvalidOperationException("ACCESS_REFUSED");
        await _monitor.PreStart(_bus);
        if (stopIsReportedFirst)
        {
            await _monitor.PostStop(_bus);
        }

        await _monitor.StartFaulted(_bus, refused);
        if (!stopIsReportedFirst)
        {
            await _monitor.PostStop(_bus);
        }

        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        var result = await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("ACCESS_REFUSED", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoppedBusIsNoProblem()
    {
        await StartBusAsync();
        SetBusHealth(BusHealthStatus.Unhealthy);
        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        await _monitor.PostStop(_bus);
        _monitor.Evaluate(AfterGracePeriod + TimeSpan.FromSeconds(5));

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
        Assert.Single(_logger.Lines);
    }

    [Fact]
    public async Task ABusWhoseStateCannotBeReadIsReportedAndDoesNotThrow()
    {
        await StartBusAsync();
        A.CallTo(() => _bus.CheckHealth()).Throws(new ObjectDisposedException("bus"));

        _monitor.Evaluate(Start);
        _monitor.Evaluate(AfterGracePeriod);

        Assert.Equal(HealthStatus.Degraded, (await CheckAsync()).Status);
    }

    /// <summary>The real bus against a closed port: registration, observer and bus health work together.</summary>
    [Fact]
    public async Task ARealBusWithoutABrokerIsReportedThroughTheReadyCheck()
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

        monitor.Evaluate(Start);
        Assert.Equal(HealthStatus.Healthy, (await CheckReadyAsync()).Status);

        using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        startTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            provider.GetRequiredService<IEventHubControl>().StartAsync(startTimeout.Token));
        monitor.Evaluate(Start);

        var report = await CheckReadyAsync();
        Assert.Equal(HealthStatus.Degraded, report.Status);
        Assert.Equal(HealthStatus.Degraded, report.Entries["AdapterMessageEndpoints"].Status);

        Task<HealthReport> CheckReadyAsync() => healthChecks.CheckHealthAsync(
            registration => registration.Tags.Contains("ready"), TestContext.Current.CancellationToken);
    }

    private static ushort GetClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task StartBusAsync()
    {
        await _monitor.PreStart(_bus);
        await _monitor.PostStart(_bus, Task.FromResult(A.Fake<BusReady>()));
    }

    private void SetBusHealth(BusHealthStatus status, params (string Address, BusHealthStatus Status)[] endpoints)
    {
        var results = endpoints.ToDictionary(e => e.Address, e => e.Status switch
        {
            BusHealthStatus.Healthy => EndpointHealthResult.Healthy(A.Fake<IReceiveEndpoint>(), "ready"),
            BusHealthStatus.Degraded => EndpointHealthResult.Degraded(A.Fake<IReceiveEndpoint>(), "stopped"),
            _ => EndpointHealthResult.Unhealthy(A.Fake<IReceiveEndpoint>(), "faulted", new InvalidOperationException("down"))
        });
        var health = status switch
        {
            BusHealthStatus.Healthy => BusHealthResult.Healthy("Ready", results),
            BusHealthStatus.Degraded => BusHealthResult.Degraded("Degraded Endpoints", new InvalidOperationException("down"), results),
            _ => BusHealthResult.Unhealthy("Not ready: not started", new InvalidOperationException("down"), results)
        };
        A.CallTo(() => _bus.CheckHealth()).Returns(health);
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
