using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     The default audit: log lines with route, method, status and duration only. It never logs a request body,
///     header, token or query value - <see cref="HttpRouteAuditEntry" /> carries none.
/// </summary>
public sealed class LogOnlyHttpRouteAudit(ILogger<LogOnlyHttpRouteAudit> logger) : IHttpRouteAudit
{
    /// <inheritdoc />
    public Task RouteRegisteredAsync(string tenantId, HttpRouteOptions route)
    {
        logger.LogInformation("Route {Method} {Route} registered", route.Method.ToString().ToUpperInvariant(),
            route.Route);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RequestCompletedAsync(HttpRouteAuditEntry entry)
    {
        logger.LogInformation("Route {Method} {Route} answered {StatusCode} in {DurationMs} ms", entry.Method,
            entry.Route, entry.StatusCode, (long)entry.Duration.TotalMilliseconds);
        return Task.CompletedTask;
    }
}
