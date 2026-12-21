using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
/// Starts and stops the message bus of an adapter. With <see cref="AdapterOptions.OfflineStartEnabled" /> the
/// bus starts in the background: the bus waits in its start until the broker is reachable, and an edge adapter has to
/// start its pipelines without it. With the switch off the start waits for the bus, as before.
/// </summary>
public sealed class AdapterEventHubStarter(
    IEventHubControl eventHubControl,
    IOptions<AdapterOptions> adapterOptions,
    ILogger<AdapterEventHubStarter> logger)
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _backgroundStartCancellation;
    private Task? _backgroundStart;

    /// <summary>
    /// The background start of the bus while one runs or ran; null when the bus was started in the foreground.
    /// </summary>
    internal Task? BackgroundStart
    {
        get
        {
            lock (_lock)
            {
                return _backgroundStart;
            }
        }
    }

    /// <summary>
    /// Starts the bus. With the offline start on it returns at once and the bus connects in the background;
    /// otherwise it returns when the bus is started.
    /// </summary>
    /// <param name="cancellationToken">Cancels the start; also the background start</param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!adapterOptions.Value.OfflineStartEnabled)
        {
            return eventHubControl.StartAsync(cancellationToken);
        }

        lock (_lock)
        {
            if (_backgroundStart is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            _backgroundStartCancellation?.Dispose();
            _backgroundStartCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _backgroundStartCancellation.Token;
            logger.LogInformation("Starting the message bus in the background (offline start is on)");
            _backgroundStart = Task.Run(() => StartInBackgroundAsync(token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the bus. A background start that still waits for the broker is cancelled first.
    /// </summary>
    /// <param name="cancellationToken">Cancels the stop</param>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? backgroundStart;
        CancellationTokenSource? cancellation;
        lock (_lock)
        {
            backgroundStart = _backgroundStart;
            cancellation = _backgroundStartCancellation;
            _backgroundStart = null;
            _backgroundStartCancellation = null;
        }

        if (cancellation != null)
        {
            await cancellation.CancelAsync();
            if (backgroundStart != null)
            {
                // Never throws: StartInBackgroundAsync catches everything.
                await backgroundStart.WaitAsync(cancellationToken);
            }

            cancellation.Dispose();
        }

        await eventHubControl.StopAsync(cancellationToken);
    }

    private async Task StartInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            await eventHubControl.StartAsync(cancellationToken);
            logger.LogInformation("Message bus started");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Background start of the message bus cancelled");
        }
        catch (Exception e)
        {
            // The pipelines keep running; only triggers and nodes that use the bus are without it.
            logger.LogError(e, "The message bus did not start; pipelines that use the bus do not work until the adapter restarts");
        }
    }
}
