using MassTransit;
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
///         The source is the health of the bus itself, not the list of endpoints that gave up: a bus that
///         is started again while the broker is unreachable skips its endpoints without reporting a fault.
///     </para>
///     <para>
///         It only observes. Reconnecting is the job of the event hub, and restarting the process would
///         turn one broker outage into a restart of every adapter.
///     </para>
/// </remarks>
internal sealed class MessageEndpointMonitor(ILogger<MessageEndpointMonitor> logger) : BackgroundService, IBusObserver
{
    private enum BusPhase
    {
        Stopped,
        Starting,
        Started,
        StartFailed
    }

    private readonly Lock _lock = new();
    private IBus? _bus;
    private BusPhase _phase = BusPhase.Stopped;
    private string? _startFailure;
    private DateTime? _notReceivingSinceUtc;
    private string? _problem;

    /// <summary>How often the bus is sampled.</summary>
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
            Evaluate(DateTime.UtcNow);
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

    /// <summary>Takes one sample. Internal so that the decision can be tested without a timer.</summary>
    internal void Evaluate(DateTime utcNow)
    {
        IBus? bus;
        BusPhase phase;
        string? startFailure;
        lock (_lock)
        {
            (bus, phase, startFailure) = (_bus, _phase, _startFailure);
        }

        var reason = phase == BusPhase.Stopped ? null : ReadReason(bus, phase, startFailure);

        string? reported = null;
        TimeSpan? recoveredAfter = null;
        lock (_lock)
        {
            if (_phase != phase)
            {
                // Stopped or started while the sample was taken: the next one decides.
                return;
            }

            if (reason == null)
            {
                if (_problem != null && phase != BusPhase.Stopped)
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

    /// <summary>Why the bus does not receive, or <c>null</c>. Never throws: an exception here would stop the host.</summary>
    private static string? ReadReason(IBus? bus, BusPhase phase, string? startFailure)
    {
        if (phase == BusPhase.StartFailed)
        {
            return $"the bus could not be started ({startFailure})";
        }

        if (bus is not IBusControl busControl)
        {
            return null;
        }

        try
        {
            var health = busControl.CheckHealth();
            if (health.Status == BusHealthStatus.Healthy)
            {
                return null;
            }

            var endpoints = health.Endpoints
                .Where(e => e.Value.Status != BusHealthStatus.Healthy)
                .Select(e => GetEndpointName(e.Key))
                .Order(StringComparer.Ordinal)
                .ToList();
            return endpoints.Count == 0
                ? health.Description
                : $"{endpoints.Count} of {health.Endpoints.Count} receive endpoints are down: {string.Join(", ", endpoints)}";
        }
        catch (Exception e)
        {
            return $"the state of the bus cannot be read ({e.GetBaseException().Message})";
        }
    }

    /// <summary>The queue name of an endpoint address: its last path segment, without host and options.</summary>
    private static string GetEndpointName(string address)
    {
        var path = address.Split('?')[0];
        return path[(path.LastIndexOf('/') + 1)..];
    }

    private void SetPhase(IBus bus, BusPhase phase, string? startFailure = null)
    {
        lock (_lock)
        {
            _bus = bus;
            _phase = phase;
            _startFailure = startFailure;
        }
    }

    /// <inheritdoc />
    public void PostCreate(IBus bus)
    {
    }

    /// <inheritdoc />
    public void CreateFaulted(Exception exception)
    {
    }

    /// <inheritdoc />
    public Task PreStart(IBus bus)
    {
        SetPhase(bus, BusPhase.Starting);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task PostStart(IBus bus, Task<BusReady> busReady)
    {
        SetPhase(bus, BusPhase.Started);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartFaulted(IBus bus, Exception exception)
    {
        SetPhase(bus, BusPhase.StartFailed, exception.GetBaseException().Message);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task PreStop(IBus bus) => Task.CompletedTask;

    /// <inheritdoc />
    public Task PostStop(IBus bus) => Stopped();

    /// <inheritdoc />
    public Task StopFaulted(IBus bus, Exception exception) => Stopped();

    /// <summary>
    ///     MassTransit also stops a bus whose start failed. Only the stop of a started bus is a decision of the
    ///     adapter not to receive messages any more.
    /// </summary>
    private Task Stopped()
    {
        lock (_lock)
        {
            if (_phase == BusPhase.Started)
            {
                _phase = BusPhase.Stopped;
            }
        }

        return Task.CompletedTask;
    }
}
