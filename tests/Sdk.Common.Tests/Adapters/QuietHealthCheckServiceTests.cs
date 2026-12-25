using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Xunit;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     The monitor of the adapters samples the event hub's check on a timer; the sample must carry the status and
///     the data of the check and must not write an error line of its own for an unhealthy result.
/// </summary>
public sealed class QuietHealthCheckServiceTests
{
    [Fact]
    public async Task AnUnhealthyCheckIsReadWithItsDataAndWritesNothingToTheLog()
    {
        var log = new List<LogLevel>();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new CollectingProvider(log)));
        services.AddHealthChecks().AddCheck("hub", new FixedCheck(), HealthStatus.Unhealthy, ["ready"]);
        services.AddHealthChecks().AddCheck("other", new FixedCheck(), HealthStatus.Degraded);
        await using var provider = services.BuildServiceProvider();
        var quiet = new QuietHealthCheckService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>());

        var report = await quiet.CheckHealthAsync(r => r.Name == "hub", TestContext.Current.CancellationToken);

        var entry = Assert.Single(report.Entries).Value;
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Not ready", entry.Description);
        Assert.Equal(false, entry.Data["Started"]);
        Assert.Empty(log);

        // The default service logs the same result as an error: the reason for the quiet one.
        var noisy = provider.GetRequiredService<HealthCheckService>();
        await noisy.CheckHealthAsync(r => r.Name == "hub", TestContext.Current.CancellationToken);
        Assert.Contains(LogLevel.Error, log);
    }

    private sealed class FixedCheck : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus, "Not ready",
                data: new Dictionary<string, object> { ["Started"] = false }));
    }

    private sealed class CollectingProvider(List<LogLevel> log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Collector(log);

        public void Dispose()
        {
        }

        private sealed class Collector(List<LogLevel> log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (log)
                {
                    log.Add(logLevel);
                }
            }
        }
    }
}
