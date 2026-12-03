using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Load;

public class BufferSchedulerTests
{
    [Fact]
    public async Task ScheduledRun_WhenThePipelineFailsOnPurpose_WaitsForTheDelayAndLogsNoError()
    {
        var logger = new CountingLogger<BufferScheduler>();
        var scheduler = new BufferScheduler(logger);
        using var cancellation = new CancellationTokenSource();

        var runs = 0;
        scheduler.ScheduleOrReplace(() =>
        {
            Interlocked.Increment(ref runs);
            throw new PipelineFailedOnPurposeException("Fail@1[1]", "no gap requests sent", null);
        }, TimeSpan.FromHours(1));

        await scheduler.StartAsync(cancellation.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(2_500), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.Equal(0, logger.ErrorCount);
    }

    [Fact]
    public async Task ScheduledRun_WhenTheActionCrashes_LogsAnError()
    {
        var logger = new CountingLogger<BufferScheduler>();
        var scheduler = new BufferScheduler(logger);
        using var cancellation = new CancellationTokenSource();

        scheduler.ScheduleOrReplace(() => throw new InvalidOperationException("crash"), TimeSpan.FromHours(1));

        await scheduler.StartAsync(cancellation.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        Assert.True(logger.ErrorCount >= 1);
    }

    private sealed class CountingLogger<T> : ILogger<T>
    {
        private int _errors;
        public int ErrorCount => Volatile.Read(ref _errors);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Interlocked.Increment(ref _errors);
            }
        }
    }
}
