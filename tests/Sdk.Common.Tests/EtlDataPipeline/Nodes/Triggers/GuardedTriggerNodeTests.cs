using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Triggers;

/// <summary>
///     What the bus triggers do with a start that the <c>concurrency</c> setting does not let through, and that without
///     the setting they consume as before.
/// </summary>
public class GuardedTriggerNodeTests
{
    private static readonly RtEntityId Pipeline = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private static readonly RtEntityId CallingPipeline = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

    private readonly IEventHubControl _control = A.Fake<IEventHubControl>();
    private readonly IDistributionEventHubService _hub = A.Fake<IDistributionEventHubService>();
    private readonly IPipelineRunStarter _starter = A.Fake<IPipelineRunStarter>();
    private readonly ITriggerContext _context = A.Fake<ITriggerContext>();
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly List<ExecutePipelineOptions> _starts = [];

    private Func<PipelineDataReceived, Task>? _defaultConsumer;
    private Func<PipelineDataReceived, RoutedEventDeliveryContext, Task>? _consumer;
    private RoutedEventConsumerOptions? _consumerOptions;
    private ExecuteCommandHandler<PipelineDataCommandRequest>? _command;
    private ExecuteCommandHandler<ExecutePipelineRequest>? _manualCommand;

    public GuardedTriggerNodeTests()
    {
        A.CallTo(() => _context.TenantId).Returns("Tenant");
        A.CallTo(() => _context.PipelineRtEntityId).Returns(Pipeline);
        A.CallTo(() => _context.NodeContext).Returns(_nodeContext);
        A.CallTo(() => _context.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes((ExecutePipelineOptions options, object? _) => _starts.Add(options));
        A.CallTo(() => _context.StartExecutePipelineAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes((ExecutePipelineOptions options, object? _) => _starts.Add(options));
        A.CallTo(() => _control.RegisterRoutedEventConsumer(A<string>._, A<Func<PipelineDataReceived, Task>>._))
            .Invokes((string _, Func<PipelineDataReceived, Task> handler) => _defaultConsumer = handler);
        A.CallTo(() => _control.RegisterRoutedEventConsumer(A<string>._,
                A<Func<PipelineDataReceived, RoutedEventDeliveryContext, Task>>._, A<RoutedEventConsumerOptions>._))
            .Invokes((string _, Func<PipelineDataReceived, RoutedEventDeliveryContext, Task> handler,
                RoutedEventConsumerOptions options) => (_consumer, _consumerOptions) = (handler, options));
        A.CallTo(() => _control.RegisterCommandConsumer(A<string>._,
                A<ExecuteCommandHandler<PipelineDataCommandRequest>>._, A<CommandConsumerOptions>._))
            .Invokes((string _, ExecuteCommandHandler<PipelineDataCommandRequest> handler, CommandConsumerOptions _) =>
                _command = handler);
        A.CallTo(() => _control.RegisterCommandConsumer(A<string>._,
                A<ExecuteCommandHandler<ExecutePipelineRequest>>._, A<CommandConsumerOptions>._))
            .Invokes((string _, ExecuteCommandHandler<ExecutePipelineRequest> handler, CommandConsumerOptions _) =>
                _manualCommand = handler);
    }

    [Fact]
    public async Task Event_WithoutTheSetting_IsConsumedAsBefore()
    {
        await StartEventTriggerAsync(null);

        Assert.Null(_consumer);
        await _defaultConsumer!(Event());
        Assert.False(Assert.Single(_starts).StartCancellation.CanBeCanceled);
    }

    [Fact]
    public async Task Event_Wait_TakesOneAtATime()
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);

        Assert.Null(_defaultConsumer);
        Assert.Equal((1, 1), (_consumerOptions!.PrefetchCount, _consumerOptions.ConcurrentMessageLimit));
        Assert.False(_consumerOptions.CoalescePendingMessages);
    }

    [Fact]
    public async Task Event_Reject_StaysParallelSoThatTheGuardDecides()
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Reject);

        Assert.Null(_consumer);
        Assert.NotNull(_defaultConsumer);
    }

    [Theory]
    [InlineData(PipelineRunRefusal.Active)]
    [InlineData(PipelineRunRefusal.WaitTimeout)]
    public async Task Event_IsRefused_IsAcknowledgedAndNotSentBack(PipelineRunRefusal refusal)
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);
        RefuseEveryStart(refusal);

        await _consumer!(Event(), RoutedEventDeliveryContext.None);

        A.CallTo(_hub).MustNotHaveHappened();
    }

    [Fact]
    public async Task Event_WaitIsCancelled_IsSentBackBeforeItIsAcknowledged()
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);
        RefuseEveryStart(PipelineRunRefusal.WaitCancelled);
        var confirm = new TaskCompletionSource();
        var message = Event();
        A.CallTo(() => _hub.SendAsync(PipelineDataEventAddresses.QueueAddress("Tenant", Pipeline.RtId), message,
            A<CancellationToken?>._)).Returns(Task.FromResult<Task>(confirm.Task));

        var handling = _consumer!(message, RoutedEventDeliveryContext.None);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(handling.IsCompleted);

        confirm.SetResult();
        await handling.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Event_CannotBeSentBack_IsReportedOnceAndNeverAcknowledged()
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);
        RefuseEveryStart(PipelineRunRefusal.WaitCancelled);
        A.CallTo(() => _hub.SendAsync(A<Uri>._, A<PipelineDataReceived>._, A<CancellationToken?>._))
            .Returns(Task.FromResult(Task.FromException(new InvalidOperationException("refused"))));
        var message = Event();

        // The event hub calls the handler again with the same message after an exception.
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<PipelineExecutionException>(() => _consumer!(message, RoutedEventDeliveryContext.None));
        }

        A.CallTo(() => _starter.ReportNotStartedAsync(_context, A<ExecutePipelineOptions>._, A<Guid>._, A<Exception>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    ///     AB#11890: nothing of it ran, so it must not be acknowledged as if it had.
    /// </summary>
    [Fact]
    public async Task Event_WithoutTheSetting_MeetsNoRegistration_IsSentBackBeforeItIsAcknowledged()
    {
        await StartEventTriggerAsync(null);
        FailEveryStart(new PipelineNotRegisteredException("Tenant", Pipeline));
        var confirm = new TaskCompletionSource();
        var message = Event();
        A.CallTo(() => _hub.SendAsync(PipelineDataEventAddresses.QueueAddress("Tenant", Pipeline.RtId), message,
            A<CancellationToken?>._)).Returns(Task.FromResult<Task>(confirm.Task));

        var handling = _defaultConsumer!(message);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(handling.IsCompleted);

        confirm.SetResult();
        await handling.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        A.CallTo(() => _hub.SendAsync(A<Uri>._, A<PipelineDataReceived>._, A<CancellationToken?>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    ///     It ends in the error queue and in the history. A retry of the event hub must not run what was reported as not run.
    /// </summary>
    [Fact]
    public async Task Event_WithoutTheSetting_CannotBeSentBack_IsReportedOnceAndDoesNotRunLater()
    {
        await StartEventTriggerAsync(null);
        FailEveryStart(new PipelineNotRegisteredException("Tenant", Pipeline));
        A.CallTo(() => _hub.SendAsync(A<Uri>._, A<PipelineDataReceived>._, A<CancellationToken?>._))
            .Returns(Task.FromResult(Task.FromException(new InvalidOperationException("refused"))));
        var message = Event();

        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<PipelineExecutionException>(() => _defaultConsumer!(message));
        }

        Assert.Single(_starts);
        A.CallTo(() => _starter.ReportNotStartedAsync(_context, A<ExecutePipelineOptions>._, A<Guid>._, A<Exception>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    ///     Its run began, so sending the event back would run it twice.
    /// </summary>
    [Fact]
    public async Task Event_WithoutTheSetting_RunFails_IsAcknowledgedAndNotSentBack()
    {
        await StartEventTriggerAsync(null);
        FailEveryStart(PipelineExecutionException.PipelineNotFound("Tenant", Pipeline));

        await _defaultConsumer!(Event());

        A.CallTo(_hub).MustNotHaveHappened();
    }

    [Fact]
    public async Task Event_ArrivesAfterTheStop_StartsWithACancelledTokenSoThatItGoesBack()
    {
        var node = await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);
        await node.StopAsync(_context);

        await _consumer!(Event(), RoutedEventDeliveryContext.None);

        Assert.True(Assert.Single(_starts).StartCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task AwaitedCommand_IsRefused_CallerGetsTheCode()
    {
        await StartEventTriggerAsync(PipelineRunBusyBehavior.Wait);
        RefuseEveryStart(PipelineRunRefusal.WaitCancelled);
        PipelineDataCommandResponse? response = null;

        await _command!(new PipelineDataCommandRequest { PipelineRtEntityId = CallingPipeline, Value = "{}" }, r =>
        {
            response = (PipelineDataCommandResponse)r;
            return Task.CompletedTask;
        });

        Assert.False(response!.Success);
        Assert.StartsWith("PIPELINE_RUN_WAIT_CANCELLED: ", response.ErrorMessage);
        A.CallTo(_hub).MustNotHaveHappened();
        var options = Assert.Single(_starts);
        Assert.True(options.RefusalIsAnswered);
        Assert.Equal(CallingPipeline, options.CallingPipeline);
    }

    [Theory]
    [InlineData(PipelineRunRefusal.Active)]
    [InlineData(PipelineRunRefusal.WaitTimeout)]
    [InlineData(PipelineRunRefusal.WaitCancelled)]
    public async Task ManualRun_IsRefused_CallerGetsTheCodeAndTheBusDoesNotRetry(PipelineRunRefusal refusal)
    {
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromExecutePipelineCommandNodeConfiguration>())
            .Returns(new FromExecutePipelineCommandNodeConfiguration());
        await new FromExecutePipelineCommandNode(_control).StartAsync(_context);
        var exception = RefuseEveryStart(refusal);
        ExecutePipelineResponse? response = null;

        // Does not throw: an exception would make the event hub start the refused run again.
        await _manualCommand!(new ExecutePipelineRequest("Tenant", null), r =>
        {
            response = (ExecutePipelineResponse)r;
            return Task.CompletedTask;
        });

        Assert.False(response!.IsSuccessStartingExecution);
        Assert.Equal(exception.ErrorCode, response.ErrorCode);
        Assert.Equal(exception.ActiveRun?.PipelineExecutionId, response.ActiveExecutionId);
        Assert.True(Assert.Single(_starts).RefusalIsAnswered);
    }

    private PipelineRunRefusedException RefuseEveryStart(PipelineRunRefusal refusal)
    {
        var request = new PipelineRunRequest("Tenant", Pipeline, Guid.NewGuid(),
            new PipelineRunPolicy(PipelineRunMode.Wait, null, TimeSpan.FromSeconds(1)));
        var active = new PipelineRunInfo("Tenant", Pipeline, Guid.NewGuid(), DateTime.UtcNow, null);
        var exception = refusal switch
        {
            PipelineRunRefusal.Active => PipelineRunRefusedException.Active(request, active),
            PipelineRunRefusal.WaitTimeout => PipelineRunRefusedException.WaitTimeout(request, active),
            _ => PipelineRunRefusedException.WaitCancelled(request)
        };
        FailEveryStart(exception);
        return exception;
    }

    private void FailEveryStart(Exception exception)
    {
        A.CallTo(() => _context.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes((ExecutePipelineOptions options, object? _) => _starts.Add(options)).ThrowsAsync(exception);
        A.CallTo(() => _context.StartExecutePipelineAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes((ExecutePipelineOptions options, object? _) => _starts.Add(options)).ThrowsAsync(exception);
    }

    private async Task<FromPipelineDataEventNode> StartEventTriggerAsync(PipelineRunBusyBehavior? whenBusy)
    {
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromPipelineDataEventNodeConfiguration>()).Returns(
            new FromPipelineDataEventNodeConfiguration
            {
                Concurrency = whenBusy == null ? null : new TriggerConcurrencyConfiguration { WhenBusy = whenBusy }
            });
        var node = new FromPipelineDataEventNode(_control, _hub,
            new PipelineRunPolicyResolver(new OptInPipelineRunDefaultPolicy()), _starter);
        await node.StartAsync(_context);
        return node;
    }

    private static PipelineDataReceived Event()
    {
        return new PipelineDataReceived { Value = "{}", TransactionStartedDateTime = DateTime.UtcNow };
    }
}
