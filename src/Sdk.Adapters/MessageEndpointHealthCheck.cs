using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Reports an adapter that does not receive messages from the broker.
/// </summary>
/// <remarks>
///     Degraded, never Unhealthy: <c>/healthz/ready</c> keeps answering 200. "Not ready" would let every adapter
///     rollout fail and roll back during a broker outage and would cut off the HTTP triggers, which need no broker.
/// </remarks>
internal sealed class MessageEndpointHealthCheck(MessageEndpointMonitor monitor) : IHealthCheck
{
    public const string Name = "AdapterMessageEndpoints";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(monitor.Problem is { } problem
            ? HealthCheckResult.Degraded($"Adapter does not receive messages: {problem}")
            : HealthCheckResult.Healthy("No receive endpoint of the adapter is down"));
    }
}

/// <summary>
///     Registration of the message endpoint state, the same for every kind of adapter host.
/// </summary>
public static class MessageEndpointMonitoringExtensions
{
    /// <summary>
    ///     Watches whether the adapter receives messages and reports it in the log and as the health check
    ///     <c>AdapterMessageEndpoints</c>.
    /// </summary>
    /// <param name="services">The services of the adapter host.</param>
    public static IServiceCollection AddMessageEndpointMonitoring(this IServiceCollection services)
    {
        services.AddSingleton(provider => new MessageEndpointMonitor(
            provider.GetRequiredService<ILogger<MessageEndpointMonitor>>(),
            new QuietHealthCheckService(provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>())));
        services.AddHostedService(provider => provider.GetRequiredService<MessageEndpointMonitor>());
        services.AddHealthChecks()
            .AddCheck<MessageEndpointHealthCheck>(MessageEndpointHealthCheck.Name, HealthStatus.Degraded, ["ready"]);
        return services;
    }
}
