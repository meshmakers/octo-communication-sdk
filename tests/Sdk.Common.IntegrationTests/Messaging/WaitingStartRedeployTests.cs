using System.Diagnostics;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>
///     Starts that wait for their turn (<c>whenBusy: Wait</c>) while their pipeline is deployed again or the adapter ends.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WaitingStartRedeployTests(RabbitMqFixture broker, ITestOutputHelper output)
    : IClassFixture<RabbitMqFixture>
{
    private const string EventTrigger = "FromPipelineDataEvent";
    private const string ManualTrigger = "FromExecutePipelineCommand";

    private readonly string _prefix = "it" + Guid.NewGuid().ToString("N")[..12];
    private readonly PipelineAdapterHarness.PipelineIds _ids = PipelineAdapterHarness.PipelineIds.New();

    // One run each in the suite; add numbers to repeat them after a change of the bus triggers or the event hub.
    public static TheoryData<int> Repeats => [1];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task SendAsync_ConfirmOfTheBrokerIsHeldBack_DoesNotCompleteBeforeIt(int run)
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        await using var adapter = await StartAdapterAsync(proxy);
        await SendEventAsync(adapter, "warm-up");

        proxy.HoldAnswers();
        // Both tasks, as the trigger awaits them: the event hub may tie the confirm to either.
        var sent = adapter.Hub.SendAsync(QueueAddress, Event("held"), Ct).Unwrap();
        await UntilAsync(async () => (await QueueAsync()).Ready == 2, "the broker has the message");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.False(sent.IsCompleted, $"run {run}: completed without the confirm");

        proxy.ReleaseAnswers();
        await sent.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Redeploy_ConfirmOfTheBrokerIsHeldBack_EventStaysUnacknowledgedUntilIt(int run)
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        await using var adapter = await StartAdapterAsync(proxy);
        var busy = await StartWaitingEventAsync(adapter, "A");
        // Opens the connection for sending, which needs answers of the broker.
        await await adapter.Hub.SendAsync(new Uri("queue:other"), Event("warm-up"), Ct);

        proxy.HoldAnswers();
        var clock = Stopwatch.StartNew();
        var redeploy = adapter.DeployAsync(EventTrigger);
        // Both at once: the new message is in the queue, and the old delivery is still open.
        await UntilAsync(async () => await QueueAsync() == (1, 1), "the event was sent back");
        var held = clock.Elapsed;
        proxy.ReleaseAnswers();
        await redeploy;
        output.WriteLine($"run {run}: confirm held back for {held.TotalSeconds:F1} s, redeploy {clock.Elapsed.TotalSeconds:F1} s, sent back {adapter.Records.SentBack} time(s), failed runs {adapter.Records.Failures.Count}");
        busy.Dispose();
        await UntilQueueIsEmptyAsync();
        Assert.Equal("\"A\"", Assert.Single(adapter.Records.Runs).Value);
        // A confirm that comes too late is the next test.
        Assert.SkipWhen(held > TimeSpan.FromSeconds(4), "The broker was looked at too slowly.");
        Assert.Equal((1, 0), (adapter.Records.SentBack, adapter.Records.Failures.Count));
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Redeploy_ConfirmOfTheBrokerComesTooLate_EventRunsAndAFailedRunIsReported(int run)
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        await using var adapter = await StartAdapterAsync(proxy);
        var busy = await StartWaitingEventAsync(adapter, "A");

        proxy.HoldAnswers();
        var redeploy = adapter.DeployAsync(EventTrigger);
        await Task.Delay(TimeSpan.FromSeconds(8), Ct);
        proxy.ReleaseAnswers();
        await redeploy;
        busy.Dispose();
        await UntilQueueIsEmptyAsync();

        // At least once: nobody knows whether the broker has the event, so it is not dropped anywhere.
        output.WriteLine($"run {run}: runs {adapter.Records.Runs.Count}, failed runs {adapter.Records.Failures.Count}");
        Assert.NotEmpty(adapter.Records.Runs);
        Assert.Contains("may still run", Assert.Single(adapter.Records.Failures));
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Redeploy_BrokerRefusesTheEvent_OneVisibleFailedRunAndTheEventInTheErrorQueue(int run)
    {
        await using var adapter = await StartAdapterAsync();
        var busy = await StartWaitingEventAsync(adapter, "A");
        await SendEventAsync(adapter, "B");
        await broker.RefuseMessagesAsync(await FullQueueNameAsync());
        // The policy has to reach the queue.
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        var duration = await adapter.DeployAsync(EventTrigger);
        output.WriteLine($"run {run}: redeploy {duration.TotalSeconds:F1} s");
        busy.Dispose();

        await UntilAsync(() => Task.FromResult(adapter.Records.Runs.Count == 1), "B runs");
        Assert.Equal("\"B\"", Assert.Single(adapter.Records.Runs).Value);
        Assert.Contains("could not be sent back", Assert.Single(adapter.Records.Failures));
        Assert.Equal((1, 0), (await broker.GetQueuesAsync(_prefix)).Single(q => q.Key.EndsWith("_error")).Value);
        Assert.True(duration < TimeSpan.FromSeconds(30), $"redeploy {duration}");
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task ConnectionIsLostWhileAnEventWaits_NextAdapterRunsIt(int run)
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        await using var dying = await StartAdapterAsync(proxy);
        using var busy = await StartWaitingEventAsync(dying, "A");
        await SendEventAsync(dying, "B");

        proxy.Cut();
        var stop = dying.UndeployAsync();
        await using var next = await StartAdapterAsync();
        await next.DeployAsync(EventTrigger);

        await UntilAsync(() => Task.FromResult(next.Records.Runs.Count == 2), "both events run");
        await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(40), Ct));
        Assert.Equal(["\"A\"", "\"B\""], next.Records.Runs.Select(r => r.Value).Order());
        Assert.Empty(dying.Records.Runs);
        await UntilQueueIsEmptyAsync();
        output.WriteLine($"run {run}: failed runs reported by the dying adapter: {dying.Records.Failures.Count}");
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Undeploy_EventSentBack_IsUnchanged(int run)
    {
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(EventTrigger);
        using var busy = await adapter.OccupyGroupAsync();
        var expected = Event("{\"orderNumber\":4711}") with
        {
            ExternalReceivedDateTime = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc),
            TransactionStartedDateTime = new DateTime(2026, 1, 2, 3, 4, 6, 789, DateTimeKind.Utc)
        };
        await await adapter.Hub.SendAsync(QueueAddress, expected, Ct);
        await UntilAsync(async () => await QueueAsync() == (0, 1), "the event waits");

        await adapter.UndeployAsync();
        var received = new TaskCompletionSource<PipelineDataReceived>();
        await using var reader = adapter.Control.RegisterRoutedEventConsumer<PipelineDataReceived>(QueueName,
            message =>
            {
                received.TrySetResult(message);
                return Task.CompletedTask;
            });

        Assert.Equal(expected, await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        output.WriteLine($"run {run}: sent back {adapter.Records.SentBack} time(s)");
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task ManyRedeploysWhileEventsWait_EachEventRunsOnceAndNoRedeployIsSlower(int run)
    {
        const int redeploys = 20;
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(EventTrigger);
        var idle = TimeSpan.Zero;
        for (var i = 0; i < redeploys; i++)
        {
            await Task.Delay(500, Ct);
            idle += await adapter.DeployAsync(EventTrigger);
        }

        using var busy = await adapter.OccupyGroupAsync();
        await SendEventAsync(adapter, "A");
        await SendEventAsync(adapter, "B");
        var waiting = TimeSpan.Zero;
        var longest = TimeSpan.Zero;
        for (var i = 0; i < redeploys; i++)
        {
            await UntilAsync(async () => await QueueAsync() == (1, 1), "one event waits, one is in the queue");
            var duration = await adapter.DeployAsync(EventTrigger);
            waiting += duration;
            longest = duration > longest ? duration : longest;
        }

        output.WriteLine(
            $"run {run}: {redeploys} redeploys, sent back {adapter.Records.SentBack} time(s), mean without event {idle.TotalMilliseconds / redeploys:F0} ms, with a waiting event {waiting.TotalMilliseconds / redeploys:F0} ms, longest {longest.TotalMilliseconds:F0} ms");
        Assert.Empty(adapter.Records.Runs);
        busy.Dispose();
        await UntilQueueIsEmptyAsync();

        Assert.Equal(["\"A\"", "\"B\""], adapter.Records.Runs.Select(r => r.Value).Order());
        Assert.Empty(adapter.Records.Failures);
        Assert.DoesNotContain((await broker.GetQueuesAsync(_prefix)).Keys, q => q.EndsWith("_error"));
        Assert.True(longest < TimeSpan.FromSeconds(3), $"longest redeploy {longest}");
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Redeploy_CommandOfAWaitingCaller_IsAnsweredAtOnceAndDoesNotRun(int run)
    {
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(EventTrigger);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var busy = await adapter.OccupyGroupAsync();
        var address =
            $"pipelinedatacommand-{PipelineAdapterHarness.TenantId.ToLower()}-dataflow-{_ids.DataFlow}-pipeline-{_ids.Pipeline.RtId}";
        var answer = adapter.Hub.GetCommandResponseAsync<PipelineDataCommandRequest, PipelineDataCommandResponse>(address,
            new PipelineDataCommandRequest
            {
                TenantId = PipelineAdapterHarness.TenantId,
                DataFlowRtId = _ids.DataFlow,
                PipelineRtEntityId = PipelineAdapterHarness.PipelineIds.New().Pipeline,
                Value = "\"A\"",
                TransactionStartedDateTime = DateTime.UtcNow
            }, Ct);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.False(answer.IsCompleted);

        var clock = Stopwatch.StartNew();
        var duration = await adapter.DeployAsync(EventTrigger);
        var response = await answer;
        output.WriteLine(
            $"run {run}: redeploy {duration.TotalMilliseconds:F0} ms, answer after {clock.ElapsedMilliseconds} ms");

        Assert.False(response.Success);
        Assert.StartsWith(PipelineRunRefusedException.WaitCancelledErrorCode + ": ", response.ErrorMessage);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"answer after {clock.Elapsed}");
        busy.Dispose();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Empty(adapter.Records.Runs);
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Redeploy_WaitingManualRun_IsAnsweredAtOnceAndDoesNotRun(int run)
    {
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(ManualTrigger);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var busy = await adapter.OccupyGroupAsync();
        var answer = ExecuteManuallyAsync(adapter);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.False(answer.IsCompleted);

        var clock = Stopwatch.StartNew();
        await adapter.DeployAsync(ManualTrigger);
        var response = await answer;
        output.WriteLine($"run {run}: answer after {clock.ElapsedMilliseconds} ms");

        Assert.False(response.IsSuccessStartingExecution);
        Assert.Equal(PipelineRunRefusedException.WaitCancelledErrorCode, response.ErrorCode);
        busy.Dispose();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Empty(adapter.Records.Runs);
    }

    [Fact]
    public async Task RejectedManualRun_DoesNotStartLaterThroughARetryOfTheBus()
    {
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(ManualTrigger, "Reject");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var busy = await adapter.OccupyGroupAsync();

        var response = await ExecuteManuallyAsync(adapter);
        busy.Dispose();

        Assert.Equal(PipelineRunRefusedException.ActiveErrorCode, response.ErrorCode);
        Assert.Equal(busy.Info.PipelineExecutionId, response.ActiveExecutionId);
        // Longer than the retries of the event hub (1 + 5 + 15 s).
        await Task.Delay(TimeSpan.FromSeconds(25), Ct);
        Assert.Empty(adapter.Records.Runs);
    }

    [Fact]
    public async Task ManyEventsAtOnce_RunOneAfterTheOther_NoneIsLost()
    {
        await using var adapter = await StartAdapterAsync();
        adapter.Records.RunDuration = TimeSpan.FromMilliseconds(200);
        await adapter.DeployAsync(EventTrigger);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => SendEventAsync(adapter, $"E{i}")));

        await UntilAsync(() => Task.FromResult(adapter.Records.Runs.Count == 10), "all events run");
        await UntilQueueIsEmptyAsync();
        Assert.Equal(10, adapter.Records.Runs.Select(r => r.Value).Distinct().Count());
        Assert.Equal(1, adapter.Records.MostActiveAtOnce);
    }

    /// <summary>
    ///     AB#11890: an event that arrived in the moment of a redeploy was acknowledged and never ran.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Wait")]
    public async Task RedeploysWithoutAPauseWhileEventsArrive_EachEventRunsOnce(string? whenBusy)
    {
        await using var adapter = await StartAdapterAsync();
        adapter.Records.RunDuration = TimeSpan.FromMilliseconds(5);
        await adapter.DeployAsync(EventTrigger, whenBusy);
        using var enough = new CancellationTokenSource();
        var sending = SendEventsAsync(adapter, 5000, enough.Token);

        var durations = new List<TimeSpan>();
        for (var i = 0; i < 10; i++)
        {
            durations.Add(await adapter.DeployAsync(EventTrigger, whenBusy));
        }

        await enough.CancelAsync();
        var events = await sending;
        await UntilAsync(async () => adapter.Records.Runs.Count >= events && await QueueAsync() == (0, 0), "all events run");
        output.WriteLine(
            $"{events} events, sent back {adapter.Records.SentBack} time(s), redeploys took {string.Join(", ", durations.Select(d => $"{d.TotalMilliseconds:F0}"))} ms");
        AssertEachRanOnce(adapter, events);
    }

    /// <summary>
    ///     AB#11890: the pipeline is removed while events arrive. What it did not run any more waits for the next deployment.
    /// </summary>
    [Fact]
    public async Task UndeployWhileEventsArrive_TheRestStaysInTheQueueAndRunsOnceAfterTheNextDeployment()
    {
        const int events = 100;
        await using var adapter = await StartAdapterAsync();
        await adapter.DeployAsync(EventTrigger, null);
        var sending = SendEventsAsync(adapter, events, Ct);
        await UntilAsync(() => Task.FromResult(adapter.Records.Runs.Count > 10), "the first events run");

        await adapter.UndeployAsync();
        await sending;
        var ran = adapter.Records.Runs.Count;
        await UntilAsync(async () => await QueueAsync() == (events - ran, 0), "all others are in the queue");
        Assert.InRange(ran, 1, events - 1);

        await adapter.DeployAsync(EventTrigger, null);
        await UntilAsync(async () => adapter.Records.Runs.Count >= events && await QueueAsync() == (0, 0), "all events run");
        output.WriteLine($"{ran} ran before the removal, sent back {adapter.Records.SentBack} time(s)");
        AssertEachRanOnce(adapter, events);
    }

    private async Task<int> SendEventsAsync(PipelineAdapterHarness adapter, int most, CancellationToken enough)
    {
        var sent = 0;
        while (sent < most && !enough.IsCancellationRequested)
        {
            await SendEventAsync(adapter, $"E{sent++}");
            await Task.Delay(10, Ct);
        }

        return sent;
    }

    private static void AssertEachRanOnce(PipelineAdapterHarness adapter, int events)
    {
        Assert.Equal(Enumerable.Range(0, events).Select(i => $"\"E{i}\"").Order(),
            adapter.Records.Runs.Select(r => r.Value).Order());
        Assert.Empty(adapter.Records.Failures);
    }

    private string QueueName =>
        PipelineDataEventAddresses.QueueName(PipelineAdapterHarness.TenantId, _ids.Pipeline.RtId);

    private Uri QueueAddress =>
        PipelineDataEventAddresses.QueueAddress(PipelineAdapterHarness.TenantId, _ids.Pipeline.RtId);

    private Task<PipelineAdapterHarness> StartAdapterAsync(CuttableTcpProxy? proxy = null)
    {
        return PipelineAdapterHarness.StartAsync(proxy == null ? broker.Host : "127.0.0.1", proxy?.Port ?? broker.Port,
            _prefix, _ids);
    }

    /// <summary>
    ///     Deploys the pipeline and lets one event wait behind the returned run.
    /// </summary>
    private async Task<IPipelineRunSlot> StartWaitingEventAsync(PipelineAdapterHarness adapter, string value)
    {
        await adapter.DeployAsync(EventTrigger);
        var busy = await adapter.OccupyGroupAsync();
        await SendEventAsync(adapter, value);
        await UntilAsync(async () => await QueueAsync() == (0, 1), "the event waits");
        return busy;
    }

    private static Task<ExecutePipelineResponse> ExecuteManuallyAsync(PipelineAdapterHarness adapter)
    {
        var address =
            $"{PipelineQueueNames.ExecutePipelineCommand.ToLower()}-{PipelineAdapterHarness.TenantId.ToLower()}-pipeline-{adapter.Ids.Pipeline.RtId}";
        return adapter.Hub.GetCommandResponseAsync<ExecutePipelineRequest, ExecutePipelineResponse>(address,
            new ExecutePipelineRequest(PipelineAdapterHarness.TenantId, null), Ct);
    }

    private async Task SendEventAsync(PipelineAdapterHarness adapter, string value)
    {
        await await adapter.Hub.SendAsync(QueueAddress, Event($"\"{value}\""), Ct);
    }

    private PipelineDataReceived Event(string value)
    {
        return new PipelineDataReceived
        {
            TenantId = PipelineAdapterHarness.TenantId,
            DataFlowRtId = _ids.DataFlow,
            PipelineRtEntityId = _ids.Pipeline,
            Value = value,
            TransactionStartedDateTime = DateTime.UtcNow
        };
    }

    private async Task<string> FullQueueNameAsync()
    {
        return (await broker.GetQueuesAsync(_prefix)).Keys.Single(q => q.EndsWith(QueueName));
    }

    private async Task<(int Ready, int Unacknowledged)> QueueAsync()
    {
        return (await broker.GetQueuesAsync(_prefix)).SingleOrDefault(q => q.Key.EndsWith(QueueName)).Value;
    }

    private Task UntilQueueIsEmptyAsync()
    {
        return UntilAsync(async () => await QueueAsync() == (0, 0), "the queue is empty");
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(40), $"Not reached within 40 s: {what}");
            await Task.Delay(100, Ct);
        }
    }
}
