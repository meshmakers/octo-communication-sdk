using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
/// The message bus of an edge adapter starts in the background, so that an unreachable broker does not hold the start
/// of its pipelines; with the offline start off the start waits for the bus as before.
/// </summary>
public class AdapterEventHubStarterTests
{
    private readonly IEventHubControl _eventHubControl = A.Fake<IEventHubControl>();
    private readonly TaskCompletionSource _busStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken _startToken;

    public AdapterEventHubStarterTests()
    {
        A.CallTo(() => _eventHubControl.StartAsync(A<CancellationToken>._))
            .ReturnsLazily((CancellationToken token) =>
            {
                _startToken = token;
                return _busStarted.Task.WaitAsync(token);
            });
    }

    private AdapterEventHubStarter CreateStarter(bool offlineStart)
    {
        return new AdapterEventHubStarter(_eventHubControl,
            Options.Create(new AdapterOptions { OfflineStartEnabled = offlineStart }),
            NullLogger<AdapterEventHubStarter>.Instance);
    }

    [Fact]
    public async Task SwitchOff_StartWaitsForTheBus()
    {
        var starter = CreateStarter(offlineStart: false);

        var start = starter.StartAsync(TestContext.Current.CancellationToken);

        Assert.False(start.IsCompleted);
        _busStarted.SetResult();
        await start;
        Assert.Null(starter.BackgroundStart);
    }

    [Fact]
    public async Task OfflineStart_StartReturnsWhileTheBrokerIsUnreachable()
    {
        var starter = CreateStarter(offlineStart: true);

        var start = starter.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(start.IsCompletedSuccessfully);
        await WaitUntilAsync(() => _startToken.CanBeCanceled);
        Assert.False(starter.BackgroundStart!.IsCompleted);

        _busStarted.SetResult();
        await starter.BackgroundStart!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OfflineStart_StopCancelsAPendingStartAndStopsTheBus()
    {
        var starter = CreateStarter(offlineStart: true);
        await starter.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => _startToken.CanBeCanceled);

        await starter.StopAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(_startToken.IsCancellationRequested);
        A.CallTo(() => _eventHubControl.StopAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task OfflineStart_AFailedBusStartDoesNotThrow()
    {
        var starter = CreateStarter(offlineStart: true);
        _busStarted.SetException(new InvalidOperationException("broker unreachable"));

        await starter.StartAsync(TestContext.Current.CancellationToken);

        await starter.BackgroundStart!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(starter.BackgroundStart!.IsCompletedSuccessfully);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached within 10 seconds");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
