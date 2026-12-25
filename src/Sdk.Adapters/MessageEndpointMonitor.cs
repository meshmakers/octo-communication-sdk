using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Knows whether the adapter receives messages from the broker, and says so once when it does not.
/// </summary>
/// <remarks>
///     <para>
///         The registration at the communication controller says nothing about this: an adapter whose
///         receive endpoints are down stays registered and connected, while no trigger and no
///         execute-pipeline command arrives.
///     </para>
///     <para>
///         The source is the health check of the event hub itself (<c>masstransit-bus</c>, the name the check keeps for
///         compatibility, AB#11755), not the list of endpoints that gave up: an event hub that is started again while
///         the broker is unreachable has endpoints that do not receive without reporting a fault.
///     </para>
///     <para>
///         It only observes. Reconnecting is the job of the event hub, and restarting the process would
///         turn one broker outage into a restart of every adapter.
///     </para>
/// </remarks>
internal sealed class MessageEndpointMonitor(ILogger<MessageEndpointMonitor> logger, HealthCheckService healthChecks)
    : BackgroundService
{
    /// <summary>The name of the event hub's health check.</summary>
    internal const string HubCheckName = "masstransit-bus";

    /// <summary>What one sample of the event hub says: it is started or not (a hub that is not started is not judged), and why it does not receive.</summary>
    internal readonly record struct HubSample(bool Started, string? Problem)
    {
        public static HubSample NotStarted => new(false, null);

        public static HubSample Receiving => new(true, null);

        public static HubSample Down(string problem) => new(true, problem);
    }

    private readonly Lock _lock = new();
    private DateTime? _notReceivingSinceUtc;
    private string? _problem;
    private string? _startFailure;

    /// <summary>How often the event hub is sampled.</summary>
    internal TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a start or a reconnect may take before it counts as a problem.</summary>
    internal TimeSpan GracePeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Why the adapter does not receive messages, or <c>null</c> while it does or is not meant to.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                return _problem;
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            Evaluate(DateTime.UtcNow, await SampleAsync(stoppingToken));
            try
            {
                await Task.Delay(CheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Reads the health check of the event hub. Never throws: an exception here would stop the host.</summary>
    internal async Task<HubSample> SampleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var report = await healthChecks.CheckHealthAsync(r => r.Name == HubCheckName, cancellationToken)
                .ConfigureAwait(false);
            if (!report.Entries.TryGetValue(HubCheckName, out var entry))
            {
                // No event hub in this host: nothing to judge.
                return HubSample.NotStarted;
            }

            // A start that failed is a problem (the broker refused the login, a part of the hub did not start), also
            // while the hub reports itself as not started; a hub that was never started is no problem.
            if (entry.Data.TryGetValue("StartFailed", out var startFailed) && startFailed is true)
            {
                var error = entry.Data.TryGetValue("StartError", out var message) ? message?.ToString() : null;
                var failure = $"the event hub could not be started ({error ?? entry.Description})";
                lock (_lock)
                {
                    _startFailure = failure;
                }

                return HubSample.Down(failure);
            }

            if (entry.Data.TryGetValue("Started", out var started) && started is false)
            {
                // The hub forgets a failed start when it is stopped, and the adapter stops it after every failed start
                // before it tries again: the failure stays a problem until the hub reports itself as started.
                lock (_lock)
                {
                    return _startFailure != null ? HubSample.Down(_startFailure) : HubSample.NotStarted;
                }
            }

            lock (_lock)
            {
                _startFailure = null;
            }

            return entry.Status == HealthStatus.Healthy
                ? HubSample.Receiving
                : HubSample.Down(Describe(entry) ?? "the event hub is not healthy");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HubSample.NotStarted;
        }
        catch (Exception e)
        {
            return HubSample.Down($"the state of the event hub cannot be read ({e.GetBaseException().Message})");
        }
    }

    /// <summary>Takes one sample into account. Internal so that the decision can be tested without a timer.</summary>
    internal void Evaluate(DateTime utcNow, HubSample sample)
    {
        var reason = sample.Started ? sample.Problem : null;

        string? reported = null;
        TimeSpan? recoveredAfter = null;
        lock (_lock)
        {
            if (reason == null)
            {
                if (_problem != null && sample.Started)
                {
                    recoveredAfter = utcNow - _notReceivingSinceUtc;
                }

                _problem = null;
                _notReceivingSinceUtc = null;
            }
            else
            {
                _notReceivingSinceUtc ??= utcNow;
                if (utcNow - _notReceivingSinceUtc >= GracePeriod)
                {
                    reported = _problem == null ? reason : null;
                    _problem = reason;
                }
            }
        }

        if (reported != null)
        {
            // Once per outage. Alerts match the text in front of the reason: keep it.
            logger.LogError("Adapter does not receive messages: {Reason}", reported);
        }
        else if (recoveredAfter != null)
        {
            logger.LogInformation("Adapter receives messages again after {Duration}", recoveredAfter);
        }
    }

    /// <summary>Why the event hub does not receive: the endpoints that are down, or the description of the check.</summary>
    private static string? Describe(HealthReportEntry entry)
    {
        var total = 0;
        var down = new List<string>();
        if (entry.Data.TryGetValue("Endpoints", out var endpoints) && endpoints != null)
        {
            // The shape is the contract with Refinery Studio: address -> { Status, Description }.
            foreach (var endpoint in JsonSerializer.SerializeToElement(endpoints).EnumerateObject())
            {
                total++;
                var status = endpoint.Value.TryGetProperty("Status", out var value) ? value.GetString() : null;
                if (status != "Healthy")
                {
                    down.Add(GetEndpointName(endpoint.Name));
                }
            }
        }

        down.Sort(StringComparer.Ordinal);
        return down.Count == 0
            ? entry.Description
            : $"{down.Count} of {total} receive endpoints are down: {string.Join(", ", down)}";
    }

    /// <summary>The queue name of an endpoint address: its last path segment, without host and options.</summary>
    private static string GetEndpointName(string address)
    {
        var path = address.Split('?')[0];
        return path[(path.LastIndexOf('/') + 1)..];
    }
}
