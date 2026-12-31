using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     Keeps the runs of this process apart, one instance per process.
/// </summary>
/// <remarks>
///     Two lists under one lock: the active runs, and the waiting starts in the order they arrived. A start may go when
///     no active run and no earlier waiting start shares a key with it. So nobody overtakes, and a start that needs two
///     keys (pipeline and group) takes both in one step: no run ever holds one key while it waits for another.
/// </remarks>
internal sealed class PipelineRunGuard(ILogger<PipelineRunGuard> logger, TimeProvider? timeProvider = null)
    : IPipelineRunGuard
{
    /// <summary>
    ///     After this time, and again after each further one, a guarded run that still holds its slot is logged.
    /// </summary>
    internal static readonly TimeSpan HoldWarningInterval = TimeSpan.FromMinutes(15);

    private readonly Lock _sync = new();
    private readonly List<Slot> _active = [];
    private readonly List<Waiter> _waiting = [];
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<IPipelineRunSlot> AcquireAsync(PipelineRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        Waiter waiter;
        lock (_sync)
        {
            var keys = RunKey.Of(request);
            if (request.Policy.Mode == PipelineRunMode.Parallel)
            {
                return Activate(request, keys);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw PipelineRunRefusedException.WaitCancelled(request);
            }

            if (!IsBlocked(keys, _waiting.Count))
            {
                return Activate(request, keys);
            }

            ThrowIfNested(request, keys);
            switch (request.Policy.Mode)
            {
                case PipelineRunMode.Reject:
                    throw PipelineRunRefusedException.Active(request, FindActive(keys)?.Info);
                case PipelineRunMode.Coalesce:
                    NoteFollowUp(request, keys);
                    throw new PipelineRunCoalescedException(request, FindActive(keys)?.Info);
            }

            waiter = new Waiter(request, keys);
            _waiting.Add(waiter);
        }

        var remaining = request.Policy.MaxWait - request.Waited;
        try
        {
            return await waiter.Granted.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            lock (_sync)
            {
                if (!_waiting.Remove(waiter))
                {
                    // Granted at the same moment: the slot is taken, and the caller has to use or release it.
                    return waiter.Granted.Task.Result;
                }

                // Starts behind this one may have waited for it only.
                GrantWaiting();
                throw e is TimeoutException
                    ? PipelineRunRefusedException.WaitTimeout(request, FindActive(waiter.Keys)?.Info)
                    : PipelineRunRefusedException.WaitCancelled(request);
            }
        }
    }

    private void NoteFollowUp(PipelineRunRequest request, RunKey[] keys)
    {
        if (request.FollowUp == null)
        {
            throw new ArgumentException("A start that coalesces needs a follow-up run.", nameof(request));
        }

        // One noted run per pipeline: it stands for every start that arrives until it begins.
        if (!_waiting.Any(w => w.Request.Policy.Mode == PipelineRunMode.Coalesce && w.Keys[0] == keys[0]))
        {
            _waiting.Add(new Waiter(request, keys));
        }
    }

    private void ThrowIfNested(PipelineRunRequest request, RunKey[] keys)
    {
        if (request.CallingPipeline == null)
        {
            return;
        }

        var caller = RunKey.OfPipeline(request.TenantId, request.CallingPipeline.Value);
        if (FindInTheWay(keys, _waiting.Count, caller) is { } callingRun)
        {
            throw PipelineRunRefusedException.Nested(request, callingRun.Info);
        }
    }

    /// <summary>
    ///     An active run of <paramref name="pipeline" /> that a start with these keys would wait for, directly or behind
    ///     one of the first <paramref name="waitingBefore" /> waiting starts.
    /// </summary>
    private Slot? FindInTheWay(RunKey[] keys, int waitingBefore, RunKey pipeline)
    {
        var direct = _active.FirstOrDefault(s => s.Keys[0] == pipeline && s.Keys.Any(keys.Contains));
        for (var i = 0; direct == null && i < waitingBefore; i++)
        {
            if (_waiting[i].Keys.Any(keys.Contains))
            {
                direct = FindInTheWay(_waiting[i].Keys, i, pipeline);
            }
        }

        return direct;
    }

    /// <summary>
    ///     Whether an active run or one of the first <paramref name="waitingBefore" /> waiting starts shares a key.
    /// </summary>
    private bool IsBlocked(RunKey[] keys, int waitingBefore)
    {
        return FindActive(keys) != null || _waiting.Take(waitingBefore).Any(w => w.Keys.Any(keys.Contains));
    }

    private Slot? FindActive(RunKey[] keys)
    {
        return _active.FirstOrDefault(s => s.Keys.Any(keys.Contains));
    }

    private Slot Activate(PipelineRunRequest request, RunKey[] keys)
    {
        var slot = new Slot(this, request, keys, _timeProvider.GetUtcNow().UtcDateTime);
        _active.Add(slot);
        if (request.Policy.Mode != PipelineRunMode.Parallel)
        {
            slot.HoldWarning = _timeProvider.CreateTimer(_ => WarnAboutHold(slot), null, HoldWarningInterval,
                HoldWarningInterval);
        }

        return slot;
    }

    private void Release(Slot slot)
    {
        lock (_sync)
        {
            if (!_active.Remove(slot))
            {
                return;
            }

            slot.HoldWarning?.Dispose();
            GrantWaiting();
        }
    }

    private void GrantWaiting()
    {
        for (var i = 0; i < _waiting.Count;)
        {
            var waiter = _waiting[i];
            if (IsBlocked(waiter.Keys, i))
            {
                i++;
                continue;
            }

            _waiting.RemoveAt(i);
            var slot = Activate(waiter.Request, waiter.Keys);
            if (waiter.Request.Policy.Mode == PipelineRunMode.Coalesce)
            {
                // On another thread: this one holds the lock and belongs to the run that has just ended.
                _ = Task.Run(() => RunFollowUpAsync(waiter.Request, slot));
            }
            else
            {
                waiter.Granted.SetResult(slot);
            }
        }
    }

    private async Task RunFollowUpAsync(PipelineRunRequest request, Slot slot)
    {
        try
        {
            await request.FollowUp!(slot).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            slot.Dispose();
            logger.LogError(e, "[{TenantId}] The follow-up run {PipelineExecutionId} of pipeline {PipelineRtEntityId} failed",
                request.TenantId, request.PipelineExecutionId, request.PipelineRtEntityId);
        }
    }

    private void WarnAboutHold(Slot slot)
    {
        logger.LogWarning(
            "[{TenantId}] Run {PipelineExecutionId} of pipeline {PipelineRtEntityId} is active since {StartedAt:O} and still keeps other runs of {Scope} from starting; only its end or a restart of the adapter changes that",
            slot.Info.TenantId, slot.Info.PipelineExecutionId, slot.Info.PipelineRtEntityId, slot.Info.StartedAt,
            slot.Info.Group == null ? "the pipeline" : $"the pipeline and of group '{slot.Info.Group}'");
    }

    private sealed class Waiter(PipelineRunRequest request, RunKey[] keys)
    {
        public PipelineRunRequest Request { get; } = request;
        public RunKey[] Keys { get; } = keys;

        public TaskCompletionSource<IPipelineRunSlot> Granted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Slot(PipelineRunGuard guard, PipelineRunRequest request, RunKey[] keys, DateTime startedAt)
        : IPipelineRunSlot
    {
        public RunKey[] Keys { get; } = keys;
        public ITimer? HoldWarning { get; set; }

        public PipelineRunInfo Info { get; } = new(request.TenantId, request.PipelineRtEntityId,
            request.PipelineExecutionId, startedAt, request.Policy.Group);

        public void Dispose()
        {
            guard.Release(this);
        }
    }

    /// <summary>
    ///     What a run occupies: always its pipeline, and its group when the policy names one.
    /// </summary>
    private readonly record struct RunKey(string TenantId, bool IsGroup, string Name)
    {
        public static RunKey OfPipeline(string tenantId, RtEntityId pipeline)
        {
            return new RunKey(tenantId.NormalizeString(), false, pipeline.RtId.ToString());
        }

        /// <summary>
        ///     The pipeline first, then the group.
        /// </summary>
        public static RunKey[] Of(PipelineRunRequest request)
        {
            var pipeline = OfPipeline(request.TenantId, request.PipelineRtEntityId);
            return request.Policy.Group == null
                ? [pipeline]
                : [pipeline, new RunKey(pipeline.TenantId, true, request.Policy.Group.Trim().ToLowerInvariant())];
        }
    }
}
