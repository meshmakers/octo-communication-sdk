using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Sdk.Common.Tests.Services;

/// <summary>
///     The guard that keeps runs apart. All waits are on a clock that only the test moves.
/// </summary>
public class PipelineRunGuardTests
{
    private const string Tenant = "tenant";

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);
    private static readonly RtEntityId PipelineA = NewPipeline();
    private static readonly RtEntityId PipelineB = NewPipeline();
    private static readonly RtEntityId PipelineC = NewPipeline();

    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _warnings = [];
    private readonly PipelineRunGuard _guard;

    public PipelineRunGuardTests()
    {
        _guard = new PipelineRunGuard(new WarningLogger(_warnings), _clock);
    }

    [Fact]
    public async Task Parallel_RunsOfOnePipelineOverlap()
    {
        using var first = await Start(PipelineA, PipelineRunMode.Parallel);
        using var second = await Start(PipelineA, PipelineRunMode.Parallel);
    }

    [Theory]
    [InlineData(PipelineRunMode.Reject)]
    [InlineData(PipelineRunMode.Parallel)]
    public async Task Reject_RunIsActive_IsRefusedNamingIt(PipelineRunMode activeMode)
    {
        using var active = await Start(PipelineA, activeMode);

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineA, PipelineRunMode.Reject));

        Assert.Equal(PipelineRunRefusal.Active, refusal.Refusal);
        Assert.Equal("PIPELINE_RUN_ACTIVE", refusal.ErrorCode);
        Assert.Equal(active.Info, refusal.ActiveRun);
        Assert.StartsWith("PIPELINE_RUN_ACTIVE: ", refusal.Message);
        Assert.Contains(PipelineA.ToString()!, refusal.Message);
        Assert.Contains(active.Info.PipelineExecutionId.ToString(), refusal.Message);
        Assert.Contains(active.Info.StartedAt.ToString("O"), refusal.Message);
    }

    [Fact]
    public async Task Reject_RunHasEnded_Starts()
    {
        (await Start(PipelineA, PipelineRunMode.Reject)).Dispose();
        using var next = await Start(PipelineA, PipelineRunMode.Reject);
    }

    [Fact]
    public async Task Wait_StartsInTheOrderOfArrivalOneAfterTheOther()
    {
        var active = await Start(PipelineA, PipelineRunMode.Wait);
        var second = Start(PipelineA, PipelineRunMode.Wait);
        var third = Start(PipelineA, PipelineRunMode.Wait);
        Assert.False(second.IsCompleted || third.IsCompleted);

        active.Dispose();
        var secondSlot = await Soon(second);
        Assert.False(third.IsCompleted);

        secondSlot.Dispose();
        (await Soon(third)).Dispose();
    }

    [Fact]
    public async Task Wait_LongestWaitIsOver_IsRefusedAndNeverStarts()
    {
        var active = await Start(PipelineA, PipelineRunMode.Wait);
        var waiting = Start(PipelineA, PipelineRunMode.Wait);

        _clock.Advance(MaxWait - TimeSpan.FromSeconds(1));
        Assert.False(waiting.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(1));

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(waiting));
        Assert.Equal("PIPELINE_RUN_WAIT_TIMEOUT", refusal.ErrorCode);
        Assert.Equal(active.Info, refusal.ActiveRun);
        active.Dispose();
        using var next = await Start(PipelineA, PipelineRunMode.Reject);
    }

    [Fact]
    public async Task Wait_IsCancelled_IsRefusedAndTheNextOneMovesUp()
    {
        using var cancellation = new CancellationTokenSource();
        var active = await Start(PipelineA, PipelineRunMode.Wait);
        var cancelled = _guard.AcquireAsync(Request(PipelineA, PipelineRunMode.Wait), cancellation.Token);
        var next = Start(PipelineA, PipelineRunMode.Wait);

        await cancellation.CancelAsync();

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(cancelled));
        Assert.Equal("PIPELINE_RUN_WAIT_CANCELLED", refusal.ErrorCode);
        Assert.False(next.IsCompleted);
        active.Dispose();
        (await Soon(next)).Dispose();
    }

    [Fact]
    public async Task Wait_StartThatOnlyWaitedBehindARefusedOne_StartsAtOnce()
    {
        using var cancellation = new CancellationTokenSource();
        using var active = await Start(PipelineA, PipelineRunMode.Wait, "one");
        // Waits for the group and keeps the pipeline B busy for the start behind it.
        var waiting = _guard.AcquireAsync(Request(PipelineB, PipelineRunMode.Wait, "one"), cancellation.Token);
        var behind = Start(PipelineB, PipelineRunMode.Wait);
        Assert.False(behind.IsCompleted);

        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(waiting));
        (await Soon(behind)).Dispose();
    }

    [Theory]
    [InlineData(PipelineRunMode.Reject)]
    [InlineData(PipelineRunMode.Wait)]
    public async Task CancelledBeforeTheStart_DoesNotStartAlthoughNothingIsActive(PipelineRunMode mode)
    {
        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            _guard.AcquireAsync(Request(PipelineA, mode), new CancellationToken(true)));

        Assert.Equal(PipelineRunRefusal.WaitCancelled, refusal.Refusal);
        using var next = await Start(PipelineA, PipelineRunMode.Reject);
    }

    [Fact]
    public async Task NewStart_NeverOvertakesAWaitingOne()
    {
        // Pipeline B is not active, it only waits. A new start of B must not slip in before it.
        var active = await Start(PipelineA, PipelineRunMode.Wait, "one");
        var waiting = Start(PipelineB, PipelineRunMode.Wait, "one");

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineB, PipelineRunMode.Reject));
        Assert.Null(refusal.ActiveRun);
        var later = Start(PipelineB, PipelineRunMode.Wait);
        Assert.False(later.IsCompleted);

        active.Dispose();
        var waitingSlot = await Soon(waiting);
        Assert.False(later.IsCompleted);
        waitingSlot.Dispose();
        (await Soon(later)).Dispose();
    }

    [Fact]
    public async Task WaitingStart_DoesNotHoldUpAnUnrelatedOne()
    {
        using var active = await Start(PipelineA, PipelineRunMode.Wait, "one");
        var waiting = Start(PipelineB, PipelineRunMode.Wait, "one");

        using var unrelated = await Start(PipelineC, PipelineRunMode.Reject, "two");
        Assert.False(waiting.IsCompleted);
    }

    [Theory]
    [InlineData("billing", "billing")]
    [InlineData("billing", "  BILLING ")]
    public async Task Group_KeepsDifferentPipelinesApart(string first, string second)
    {
        using var active = await Start(PipelineA, PipelineRunMode.Reject, first);

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineB, PipelineRunMode.Reject, second));
        using var otherGroup = await Start(PipelineB, PipelineRunMode.Reject, "other");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task RunOfAGroup_AlsoKeepsOtherGuardedRunsOfItsPipelineFromStarting(string? group)
    {
        using var active = await Start(PipelineA, PipelineRunMode.Reject, "billing");

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineA, PipelineRunMode.Reject, group));
    }

    [Fact]
    public async Task GroupNamedLikeAPipeline_DoesNotMeanThePipeline()
    {
        using var active = await Start(PipelineA, PipelineRunMode.Reject);
        using var other = await Start(PipelineB, PipelineRunMode.Reject, PipelineA.RtId.ToString());
    }

    [Fact]
    public async Task Tenants_NeverAffectEachOther()
    {
        using var active = await Start(PipelineA, PipelineRunMode.Reject, "billing");
        using var other = await Start(PipelineA, PipelineRunMode.Reject, "billing", "other-tenant");

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            Start(PipelineA, PipelineRunMode.Reject, "billing", "TENANT"));
    }

    [Fact]
    public async Task HeldSlot_NeverExpiresAndIsLogged()
    {
        using var active = await Start(PipelineA, PipelineRunMode.Reject, "billing");

        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(PipelineRunGuard.HoldWarningInterval);
        }

        Assert.Equal(4, _warnings.Count);
        Assert.Contains(active.Info.PipelineExecutionId.ToString(), _warnings[0]);
        _clock.Advance(TimeSpan.FromDays(30));
        await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineB, PipelineRunMode.Reject, "billing"));
    }

    [Fact]
    public async Task ReleasedSlot_IsNotLoggedAnyMore_AndASecondReleaseFreesNothing()
    {
        var first = await Start(PipelineA, PipelineRunMode.Reject);
        first.Dispose();
        using var second = await Start(PipelineA, PipelineRunMode.Reject);
        first.Dispose();

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Start(PipelineA, PipelineRunMode.Reject));
        second.Dispose();
        _clock.Advance(PipelineRunGuard.HoldWarningInterval);
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task Nested_CallerHoldsTheGroup_IsRefusedAtOnce()
    {
        using var caller = await Start(PipelineA, PipelineRunMode.Wait, "billing");

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            _guard.AcquireAsync(Request(PipelineB, PipelineRunMode.Wait, "billing") with { CallingPipeline = PipelineA }, TestContext.Current.CancellationToken));

        Assert.Equal("PIPELINE_RUN_NESTED", refusal.ErrorCode);
        Assert.Equal(caller.Info, refusal.ActiveRun);
    }

    [Fact]
    public async Task Nested_WouldWaitBehindAStartThatWaitsForTheCaller_IsRefusedAtOnce()
    {
        using var caller = await Start(PipelineA, PipelineRunMode.Wait, "billing");
        var waitsForCaller = Start(PipelineB, PipelineRunMode.Wait, "billing");

        // Shares nothing with the caller, only the pipeline B with the waiting start.
        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            _guard.AcquireAsync(Request(PipelineB, PipelineRunMode.Wait) with { CallingPipeline = PipelineA }, TestContext.Current.CancellationToken));

        Assert.Equal(PipelineRunRefusal.Nested, refusal.Refusal);
        Assert.False(waitsForCaller.IsCompleted);
    }

    [Fact]
    public async Task Nested_SomebodyElseIsActive_Waits()
    {
        using var caller = await Start(PipelineA, PipelineRunMode.Wait);
        var active = await Start(PipelineC, PipelineRunMode.Wait, "billing");
        var nested = _guard.AcquireAsync(Request(PipelineB, PipelineRunMode.Wait, "billing") with { CallingPipeline = PipelineA }, TestContext.Current.CancellationToken);
        Assert.False(nested.IsCompleted);

        active.Dispose();
        (await Soon(nested)).Dispose();
    }

    [Fact]
    public async Task Coalesce_ManyStartsDuringARun_OneFollowUpRunAfterIt()
    {
        var followUps = new List<IPipelineRunSlot>();
        var started = new SemaphoreSlim(0);
        var active = await Start(PipelineA, PipelineRunMode.Parallel);
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<PipelineRunCoalescedException>(Tick);
        }

        Assert.Empty(followUps);
        active.Dispose();
        await Soon(started.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Single(followUps);

        // A start during the follow-up run was not covered by it.
        await Assert.ThrowsAsync<PipelineRunCoalescedException>(Tick);
        followUps[0].Dispose();
        await Soon(started.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, followUps.Count);
        followUps[1].Dispose();
        using var idle = await Start(PipelineA, PipelineRunMode.Reject);
        return;

        Task<IPipelineRunSlot> Tick()
        {
            return _guard.AcquireAsync(Request(PipelineA, PipelineRunMode.Coalesce) with
            {
                FollowUp = slot =>
                {
                    followUps.Add(slot);
                    started.Release();
                    return Task.CompletedTask;
                }
            }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Coalesce_NothingIsActive_StartsItself()
    {
        using var slot = await _guard.AcquireAsync(Request(PipelineA, PipelineRunMode.Coalesce), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Coalesce_FollowUpRunFails_FreesTheSlot()
    {
        var active = await Start(PipelineA, PipelineRunMode.Wait);
        await Assert.ThrowsAsync<PipelineRunCoalescedException>(() => _guard.AcquireAsync(
            Request(PipelineA, PipelineRunMode.Coalesce) with { FollowUp = _ => throw new InvalidOperationException("no") }, TestContext.Current.CancellationToken));
        var next = Start(PipelineA, PipelineRunMode.Wait);

        active.Dispose();

        (await Soon(next)).Dispose();
    }

    [Fact]
    public async Task CrossingGroups_ManyStartsAtOnce_AllRunWithoutOverlapAndWithoutDeadlock()
    {
        // Every start needs its pipeline and a group, in all combinations. Taking the two keys one after the other would
        // deadlock here: A waits for "two" while it holds "one", B the other way round.
        RtEntityId[] pipelines = [PipelineA, PipelineB, PipelineC];
        string?[] groups = ["one", "two", "three", null];
        var running = new Dictionary<string, int>();
        var overlaps = 0;
        var guard = new PipelineRunGuard(new WarningLogger(_warnings));

        var runs = Enumerable.Range(0, 600).Select(i => Task.Run(async () =>
        {
            var pipeline = pipelines[i % pipelines.Length];
            var group = groups[i / 3 % groups.Length];
            using var slot = await guard.AcquireAsync(Request(pipeline, PipelineRunMode.Wait, group),
                TestContext.Current.CancellationToken);
            string[] keys = group == null ? [pipeline.RtId.ToString()] : [pipeline.RtId.ToString(), group];
            Count(keys, 1);
            await Task.Yield();
            Count(keys, -1);
        })).ToArray();

        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(0, overlaps);
        return;

        void Count(string[] keys, int change)
        {
            lock (running)
            {
                foreach (var key in keys)
                {
                    running[key] = running.GetValueOrDefault(key) + change;
                    overlaps += running[key] > 1 ? 1 : 0;
                }
            }
        }
    }

    private Task<IPipelineRunSlot> Start(RtEntityId pipeline, PipelineRunMode mode, string? group = null,
        string tenant = Tenant)
    {
        return _guard.AcquireAsync(Request(pipeline, mode, group, tenant), TestContext.Current.CancellationToken);
    }

    private static PipelineRunRequest Request(RtEntityId pipeline, PipelineRunMode mode, string? group = null,
        string tenant = Tenant)
    {
        return new PipelineRunRequest(tenant, pipeline, Guid.NewGuid(), new PipelineRunPolicy(mode, group, MaxWait));
    }

    private static RtEntityId NewPipeline()
    {
        return new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    }

    private static Task<T> Soon<T>(Task<T> task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static Task Soon(Task task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private sealed class WarningLogger(List<string> warnings) : ILogger<PipelineRunGuard>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                warnings.Add(formatter(state, exception));
            }
        }
    }
}
