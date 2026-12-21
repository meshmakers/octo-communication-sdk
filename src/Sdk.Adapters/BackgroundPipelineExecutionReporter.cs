using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Sends the reports of a pipeline run in the background, in the order they were made, so that a run never waits for
///     the hub connection. The SignalR client holds its connection lock for a whole connection attempt, and a send waits
///     for that lock.
/// </summary>
/// <remarks>
///     <para>
///         The queue is bounded. When it is full, the oldest status line goes first, then the oldest start report, and an
///         end report only when the queue holds nothing else: an end report closes an execution the controller may already
///         show as running.
///     </para>
///     <para>
///         The calls around a (re)connect (interrupted and orphaned executions) are not part of a run and pass through.
///     </para>
/// </remarks>
internal sealed class BackgroundPipelineExecutionReporter : IPipelineExecutionReporter, IDisposable
{
    internal const int DefaultCapacity = 1000;
    internal static readonly TimeSpan DropLogInterval = TimeSpan.FromMinutes(5);

    private readonly IPipelineExecutionReporter _inner;
    private readonly ILogger<BackgroundPipelineExecutionReporter> _logger;
    private readonly int _capacity;
    private readonly TimeProvider _timeProvider;

    private readonly object _gate = new();
    private readonly LinkedList<Report> _queue = new();
    private bool _isDisposed;
    private bool _isSending;
    private TaskCompletionSource? _idle;
    private long _droppedTotal;
    private long _droppedSinceLog;
    private DateTimeOffset _dropLogSuppressedUntil = DateTimeOffset.MinValue;

    public BackgroundPipelineExecutionReporter(IPipelineExecutionReporter inner,
        ILogger<BackgroundPipelineExecutionReporter> logger, int capacity = DefaultCapacity,
        TimeProvider? timeProvider = null)
    {
        _inner = inner;
        _logger = logger;
        _capacity = capacity;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Reports dropped because the queue was full, since the process started.</summary>
    internal long DroppedCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedTotal;
            }
        }
    }

    /// <inheritdoc />
    public Task ReportExecutionStartAsync(RtEntityId pipelineRtEntityId, Guid executionId,
        PipelineTriggerType triggerType, DateTime startedAt, string? inputData = null)
    {
        Enqueue(ReportKind.Start, () =>
            _inner.ReportExecutionStartAsync(pipelineRtEntityId, executionId, triggerType, startedAt, inputData));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReportExecutionEndAsync(Guid executionId, PipelineExecutionStatus status, DateTime completedAt,
        int durationMs, string? errorMessage = null, string? outputData = null) =>
        ReportExecutionEndAsync(executionId, status, completedAt, durationMs, errorMessage, outputData, null);

    /// <inheritdoc />
    public Task ReportExecutionEndAsync(Guid executionId, PipelineExecutionStatus status, DateTime completedAt,
        int durationMs, string? errorMessage, string? outputData, PipelineExecutionFailureKind? failureKind)
    {
        Enqueue(ReportKind.End, () =>
            _inner.ReportExecutionEndAsync(executionId, status, completedAt, durationMs, errorMessage, outputData,
                failureKind));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReportPipelineStatusAsync(RtEntityId pipelineRtEntityId, string message, bool isError,
        DateTime timestampUtc)
    {
        Enqueue(ReportKind.Status, () =>
            _inner.ReportPipelineStatusAsync(pipelineRtEntityId, message, isError, timestampUtc));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetInterruptedExecutionIdsAsync() => _inner.GetInterruptedExecutionIdsAsync();

    /// <inheritdoc />
    public Task<int> FailOrphanedExecutionsAsync(DateTime processStartUtc) =>
        _inner.FailOrphanedExecutionsAsync(processStartUtc);

    /// <inheritdoc />
    public Task ReportInterruptedExecutionResultAsync(Guid executionId, PipelineExecutionStatus status,
        DateTime completedAt, int durationMs, string? errorMessage = null, string? outputData = null) =>
        _inner.ReportInterruptedExecutionResultAsync(executionId, status, completedAt, durationMs, errorMessage,
            outputData);

    /// <summary>
    ///     Waits until every queued report was handed to the hub connection, at most <paramref name="timeout" />. The queue
    ///     stays usable, because a stopped adapter can start again in the same process.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        Task idle;
        lock (_gate)
        {
            if (!_isSending)
            {
                return;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idle = _idle.Task;
        }

        try
        {
            await idle.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            int waiting;
            lock (_gate)
            {
                waiting = _queue.Count;
            }

            _logger.LogWarning(
                "Execution reports were not all sent within {Timeout} while the adapter stops; one is being sent and {Waiting} still wait. They are lost when the process ends",
                timeout, waiting);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
            _queue.Clear();
        }
    }

    private void Enqueue(ReportKind kind, Func<Task> send)
    {
        var droppedToLog = 0L;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            var isAccepted = true;
            if (_queue.Count >= _capacity)
            {
                droppedToLog = CountDrop();
                isAccepted = TryMakeRoomFor(kind);
            }

            if (isAccepted)
            {
                _queue.AddLast(new Report(kind, send));
                if (!_isSending)
                {
                    _isSending = true;
                    _ = Task.Run(SendQueuedAsync);
                }
            }
        }

        if (droppedToLog > 0)
        {
            _logger.LogWarning(
                "The queue of execution reports is full ({Capacity}); {Dropped} report(s) dropped since the last message. Further drops are not logged for {Interval}",
                _capacity, droppedToLog, DropLogInterval);
        }
    }

    /// <summary>
    ///     Removes the least valuable report, the oldest of its kind. False when every queued report is more valuable than
    ///     the new one, which is then the one to drop.
    /// </summary>
    private bool TryMakeRoomFor(ReportKind newKind)
    {
        for (var kind = ReportKind.Status; kind <= newKind; kind++)
        {
            for (var node = _queue.First; node != null; node = node.Next)
            {
                if (node.Value.Kind == kind)
                {
                    _queue.Remove(node);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Counts a drop. Returns the number to log, or 0 while logging is suppressed.</summary>
    private long CountDrop()
    {
        _droppedTotal++;
        _droppedSinceLog++;
        var now = _timeProvider.GetUtcNow();
        if (now < _dropLogSuppressedUntil)
        {
            return 0;
        }

        var dropped = _droppedSinceLog;
        _droppedSinceLog = 0;
        _dropLogSuppressedUntil = now + DropLogInterval;
        return dropped;
    }

    private async Task SendQueuedAsync()
    {
        while (true)
        {
            Report report;
            lock (_gate)
            {
                if (_queue.First == null)
                {
                    _isSending = false;
                    _idle?.TrySetResult();
                    _idle = null;
                    return;
                }

                report = _queue.First.Value;
                _queue.RemoveFirst();
            }

            try
            {
                await report.Send();
            }
            catch (Exception e)
            {
                // The wrapped reporter logs and swallows its failures; one that does not must not end the queue.
                _logger.LogWarning(e, "Sending a queued execution report failed");
            }
        }
    }

    /// <summary>In the order in which a full queue gives them up.</summary>
    private enum ReportKind
    {
        Status,
        Start,
        End
    }

    private sealed record Report(ReportKind Kind, Func<Task> Send);
}
