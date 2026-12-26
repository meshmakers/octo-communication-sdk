using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Load;

public class BufferSchedulerTests
{
    private static readonly TimeSpan BufferTime = TimeSpan.FromMinutes(10);

    private readonly ManualTimeProvider _clock = new();
    private readonly CountingLogger<BufferScheduler> _logger = new();
    private readonly BufferScheduler _scheduler;

    public BufferSchedulerTests()
    {
        _scheduler = new BufferScheduler(_logger, _clock);
    }

    [Fact]
    public void ScheduledRun_WhenThePipelineFailsOnPurpose_RunsAgainOnlyAfterTheBufferTime()
    {
        var runs = 0;
        _scheduler.ScheduleOrReplace("tenant/pipeline", () =>
        {
            runs++;
            throw new PipelineFailedOnPurposeException("Fail@1[1]", "no gap requests sent", null);
        }, BufferTime);

        _scheduler.RunDueTask();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _scheduler.RunDueTask();
        var runsWithinTheBufferTime = runs;
        _clock.Advance(BufferTime);
        _scheduler.RunDueTask();

        Assert.Equal(1, runsWithinTheBufferTime);
        Assert.Equal(2, runs);
        Assert.Equal(0, _logger.ErrorCount);
    }

    [Fact]
    public void ScheduledRun_WhenTheActionCrashes_LogsAnErrorAndRetriesOnTheNextTick()
    {
        var runs = 0;
        _scheduler.ScheduleOrReplace("tenant/pipeline", () =>
        {
            runs++;
            throw new InvalidOperationException("crash");
        }, BufferTime);

        _scheduler.RunDueTask();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _scheduler.RunDueTask();

        Assert.Equal(2, runs);
        Assert.Equal(2, _logger.ErrorCount);
    }

    [Fact]
    public void RunDueTask_WithTwoBufferKeys_RunsBothFlushesOnEveryDueTick()
    {
        // AB#11771: the old scheduler ran only the head of one queue and dropped it once a second entry waited.
        var runsA = 0;
        var runsB = 0;
        _scheduler.ScheduleOrReplace("tenant/a", () => { runsA++; return Task.CompletedTask; }, BufferTime);
        _scheduler.ScheduleOrReplace("tenant/b", () => { runsB++; return Task.CompletedTask; }, BufferTime);

        _scheduler.RunDueTask();
        _clock.Advance(BufferTime);
        _scheduler.RunDueTask();
        _clock.Advance(BufferTime);
        _scheduler.RunDueTask();

        Assert.Equal(3, runsA);
        Assert.Equal(3, runsB);
    }

    [Fact]
    public void ScheduleOrReplace_OfAScheduledKey_ReplacesOnlyThatKeyAndKeepsItsLastExecution()
    {
        var runsA = 0;
        var runsAReplaced = 0;
        var runsB = 0;
        _scheduler.ScheduleOrReplace("tenant/a", () => { runsA++; return Task.CompletedTask; }, BufferTime);
        _scheduler.ScheduleOrReplace("tenant/b", () => { runsB++; return Task.CompletedTask; }, BufferTime);
        _scheduler.RunDueTask();

        // re-registration / configuration update of A: new action, same interval
        _scheduler.ScheduleOrReplace("tenant/a", () => { runsAReplaced++; return Task.CompletedTask; }, BufferTime);
        _scheduler.RunDueTask(); // not due yet: the last execution of A was kept
        _clock.Advance(BufferTime);
        _scheduler.RunDueTask();

        Assert.Equal(1, runsA);
        Assert.Equal(1, runsAReplaced);
        Assert.Equal(2, runsB);
    }

    [Fact]
    public void RunDueTask_WhenOneKeyCrashes_StillRunsTheOtherKeys()
    {
        var runsB = 0;
        _scheduler.ScheduleOrReplace("tenant/a", () => throw new InvalidOperationException("crash"), BufferTime);
        _scheduler.ScheduleOrReplace("tenant/b", () => { runsB++; return Task.CompletedTask; }, BufferTime);

        _scheduler.RunDueTask();

        Assert.Equal(1, runsB);
        Assert.Equal(1, _logger.ErrorCount);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan elapsed) => _utcNow += elapsed;
    }

    private sealed class CountingLogger<T> : ILogger<T>
    {
        public int ErrorCount { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                ErrorCount++;
            }
        }
    }
}
