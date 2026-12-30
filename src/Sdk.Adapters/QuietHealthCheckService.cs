using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Runs registered health checks without writing to the log. The adapter monitor samples the health check of the
///     event hub on a timer; through the default <see cref="HealthCheckService" /> every sample of a hub that is not
///     started (or whose broker is down) would be an error line of its own, next to the one the monitor writes once.
/// </summary>
internal sealed class QuietHealthCheckService(IServiceScopeFactory scopeFactory, IOptions<HealthCheckServiceOptions> options)
    : HealthCheckService
{
    /// <inheritdoc />
    public override async Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate,
        CancellationToken cancellationToken = default)
    {
        var registrations = options.Value.Registrations.Where(r => predicate == null || predicate(r)).ToArray();
        var entries = new Dictionary<string, HealthReportEntry>(StringComparer.OrdinalIgnoreCase);
        var total = Stopwatch.StartNew();
        using var scope = scopeFactory.CreateScope();
        foreach (var registration in registrations)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                var check = registration.Factory(scope.ServiceProvider);
                var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration },
                    cancellationToken).ConfigureAwait(false);
                entries[registration.Name] = new HealthReportEntry(result.Status, result.Description, timer.Elapsed,
                    result.Exception, result.Data, registration.Tags);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                entries[registration.Name] = new HealthReportEntry(registration.FailureStatus, e.Message, timer.Elapsed,
                    e, new Dictionary<string, object>(), registration.Tags);
            }
        }

        return new HealthReport(entries, total.Elapsed);
    }
}
