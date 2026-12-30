using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;

/// <summary>
///     Runs the buffer flushes of the <c>BufferData</c> nodes of an adapter.
/// </summary>
/// <remarks>
///     One flush schedule per buffer key (AB#11771): every <c>BufferData</c> pipeline gets its own entry, and all
///     due entries run on every tick. Scheduling a key again replaces only that key's action and interval and keeps
///     its last execution time, so re-registrations, configuration updates and debug toggles of one pipeline never
///     remove another pipeline's flush.
/// </remarks>
internal interface IBufferScheduler
{
    /// <summary>
    ///     Adds the flush of <paramref name="bufferKey" />, or replaces its action and interval when the key is
    ///     scheduled already (the time of its last execution is kept).
    /// </summary>
    void ScheduleOrReplace(string bufferKey, Func<Task> action, TimeSpan delay);

    Task StopAsync();
    Task StartAsync(CancellationToken cancellationToken);
}

internal class BufferScheduler(ILogger<BufferScheduler> logger, TimeProvider? timeProvider = null) : IBufferScheduler
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, ExecutionItem> _tasks = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private volatile bool _shouldStop;

    public void ScheduleOrReplace(string bufferKey, Func<Task> action, TimeSpan delay)
    {
        ArgumentException.ThrowIfNullOrEmpty(bufferKey);
        ArgumentNullException.ThrowIfNull(action);

        lock (_lock)
        {
            if (_tasks.TryGetValue(bufferKey, out var existing))
            {
                if (existing.Delay != delay)
                {
                    logger.LogInformation(
                        "Rescheduling buffer flush of '{BufferKey}'. Delay: {OldDelay} -> {Delay}.", bufferKey,
                        existing.Delay, delay);
                }

                existing.Action = action;
                existing.Delay = delay;
                return;
            }

            _tasks[bufferKey] = new ExecutionItem(action, delay);
            logger.LogInformation(
                "Scheduling buffer flush of '{BufferKey}'. Delay: {Delay}. {TaskCount} buffer flushes scheduled.",
                bufferKey, delay, _tasks.Count);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var t = new Thread(Start) { Name = "BufferScheduler" };
        t.Start(cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _shouldStop = true;
        return Task.CompletedTask;
    }

    private void Start(object? cancellationToken)
    {
        if (cancellationToken is not CancellationToken token)
        {
            logger.LogWarning("Got not cancellation token -> dont start.");
            return;
        }

        _shouldStop = false;
        while (!_shouldStop && !token.IsCancellationRequested)
        {
            RunDueTask();
            Thread.Sleep(1_000);
        }
    }

    /// <summary>
    ///     Runs every scheduled flush whose interval has elapsed, one after the other, in key order.
    /// </summary>
    internal void RunDueTask()
    {
        List<(string BufferKey, Func<Task> Action)> due;
        lock (_lock)
        {
            var now = _timeProvider.GetUtcNow();
            due = _tasks.Where(x => now - x.Value.LastExecution >= x.Value.Delay)
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => (x.Key, x.Value.Action))
                .ToList();
        }

        foreach (var (bufferKey, action) in due)
        {
            HandleRetrieveFromBuffer(bufferKey, action);
        }
    }

    private void HandleRetrieveFromBuffer(string bufferKey, Func<Task> action)
    {
        try
        {
            logger.LogInformation("Running buffer retrieval task of '{BufferKey}'.", bufferKey);
            action().ConfigureAwait(false).GetAwaiter().GetResult();
            CompleteRun(bufferKey);
        }
        catch (PipelineFailedOnPurposeException)
        {
            CompleteRun(bufferKey);
        }
        catch (Exception ex)
        {
            // The run is retried on the next tick; the flushes of other keys are not affected.
            logger.LogError(ex, "Failed to run the buffer retrieval task of '{BufferKey}'.", bufferKey);
        }
    }

    private void CompleteRun(string bufferKey)
    {
        lock (_lock)
        {
            if (_tasks.TryGetValue(bufferKey, out var item))
            {
                item.LastExecution = _timeProvider.GetUtcNow();
            }
        }
    }

    // Every access happens under _lock.
    private sealed class ExecutionItem(Func<Task> action, TimeSpan delay)
    {
        public Func<Task> Action { get; set; } = action;
        public TimeSpan Delay { get; set; } = delay;
        public DateTimeOffset LastExecution { get; set; } = DateTimeOffset.MinValue;
    }
}

/// <summary>
/// </summary>
internal class BufferSchedulerHostedService(IBufferScheduler scheduler) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        return scheduler.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return scheduler.StopAsync();
    }
}
