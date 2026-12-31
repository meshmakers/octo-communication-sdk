using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;

/// <summary>
/// Configuration for node FromPipelineDataEvent
/// </summary>
[NodeName("FromPipelineDataEvent", 1)]
public record FromPipelineDataEventNodeConfiguration : TriggerNodeConfiguration;

// AB#5045 — an execution started from a pipeline data event has NO caller identity, on purpose.
//
// Both consumers below build their ExecutePipelineOptions without a VerifiedPrincipal and without a
// CallerAccessToken. The caller identity of the pipeline that raised the event ends at
// ToPipelineDataEvent@1, which records the hand-off on its execution log. This execution therefore
// resolves its own identity through the adapter's PipelineIdentityResolver (AB#5028): the pipeline's
// service account, or the system context on a tenant that has none.
//
// 🔴 Do not "fix" this by carrying the principal or the token across. The sender picks the routing
// key, so forwarding would let whoever may enqueue into the data flow act as whoever last triggered
// the sending pipeline — against a target that never authenticated them. On the pub/sub path the
// message has no bounded lifetime either, so the identity would stay usable for as long as it sits
// in the queue. That is a privilege escalation, not a convenience. FromPipelineDataEventNodeTests
// pins the absence of both values so a well-meant change fails a test rather than shipping.


[NodeConfiguration(typeof(FromPipelineDataEventNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class FromPipelineDataEventNode(
    IEventHubControl eventHubControl,
    IDistributionEventHubService distributionEventHubService,
    PipelineRunPolicyResolver policyResolver,
    IPipelineRunStarter pipelineRunStarter)
    : ITriggerPipelineNode
{
    /// <summary>
    /// An event that waits for its run stays unacknowledged. One at a time, so that the others stay in the durable queue
    /// instead of waiting unacknowledged behind it, past the time the broker allows.
    /// </summary>
    private static readonly RoutedEventConsumerOptions OneAtATime = new() { PrefetchCount = 1, ConcurrentMessageLimit = 1 };

    /// <summary>
    /// How long sending an event back is tried. Together with the retries of the event hub (21 s) below the 30 s an
    /// endpoint gets to stop.
    /// </summary>
    internal static readonly TimeSpan SendBackTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SendBackRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Pause before an event goes back that arrived after the stop began or met no registration, so that it does not circle
    /// at full speed.
    /// </summary>
    private static readonly TimeSpan StoppingPause = TimeSpan.FromMilliseconds(100);

    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<PipelineDataReceived, bool> _notSentBack =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Why the pipeline-data command consumer (AwaitResult callers) stays exclusive (AB#8105, option from AB#8363).
    /// Logged by the event hub at registration (Debug) and listed in the octo-distributedEventHub CLAUDE.md audit table.
    /// </summary>
    internal const string CommandExclusiveByDesignReason =
        "addressed to one pipeline instance (pipelinedatacommand-{tenant}-dataflow-{id}-pipeline-{id}); the sender " +
        "(ToPipelineDataEvent with AwaitResult) uses the classic topology, so a further adapter replica is a hot " +
        "standby; going shared needs one legacy bridge per pipeline and belongs with the sender migration (AB#8105)";

    private EndpointHandle? _endpointHandle;
    private EndpointHandle? _commandEndpointHandle;

    public Task StartAsync(ITriggerContext context)
    {
        // AB#5231: a durable, named queue per target pipeline, consumed through the same overload
        // the cron trigger uses (Durable=true, AutoDelete=false). The former exchange binding gave
        // every process a private auto-delete queue with a Guid suffix — which is gone the moment
        // the workload is scaled to zero, so an event published then reached an exchange with no
        // bound queue and was discarded without an error. Now it waits on the broker; the sender
        // wakes the target (IPipelineDataEventTargetWaker) so somebody comes to consume it.
        var queueName = PipelineDataEventAddresses.QueueName(context.TenantId, context.PipelineRtEntityId.RtId);

        var mode = policyResolver
            .Resolve(context.NodeContext.GetNodeConfiguration<FromPipelineDataEventNodeConfiguration>()).Mode;
        _endpointHandle = mode == PipelineRunMode.Wait
            ? eventHubControl.RegisterRoutedEventConsumer<PipelineDataReceived>(queueName,
                (message, _) => HandleEventAsync(context, message, true), OneAtATime)
            : eventHubControl.RegisterRoutedEventConsumer<PipelineDataReceived>(queueName,
                message => HandleEventAsync(context, message, mode != PipelineRunMode.Parallel));

        // Command consumer (for AwaitResult callers). Exclusive by design (AB#8105): exactly one process owns this
        // pipeline's command address. The address is per pipeline, ToPipelineDataEvent sends with the classic
        // exclusive topology, and a shared registration would need MigratesLegacyCommand — one legacy bridge per
        // pipeline probing the broker every 2 s, for every pipeline of every adapter. Same queue and wire behaviour
        // as before; the declaration only replaces the AB#6909 deprecation warning with a stated decision. The
        // fire-and-forget path above is a durable shared queue already (AB#5231) and is not affected.
        var commandAddress =
            $"pipelinedatacommand-{context.TenantId.ToLower()}-dataflow-{context.DataFlowRtId.ToString()?.ToLower()}-pipeline-{context.PipelineRtEntityId.RtId.ToString()?.ToLower()}";

        _commandEndpointHandle =
            eventHubControl.RegisterCommandConsumer<PipelineDataCommandRequest>(commandAddress,
                async (message, respondToCommand) =>
                {
                    try
                    {
                        JsonNode input = new JsonObject();
                        if (!string.IsNullOrWhiteSpace(message.Value))
                        {
                            input = JsonNode.Parse(message.Value!) ?? new JsonObject();
                        }

                        var result = await context.ExecuteAsync(
                            new ExecutePipelineOptions(message.TransactionStartedDateTime)
                            {
                                ExternalReceivedDateTime = message.ExternalReceivedDateTime,
                                // Not sent back like an event: the queue of the command ends with its endpoint, and
                                // the address of the reply would be lost. The caller is told that nothing ran.
                                StartCancellation = _stopping.Token,
                                RefusalIsAnswered = true,
                                CallingPipeline = message.PipelineRtEntityId
                            }, input);

                        var serializedResult = result != null
                            ? JsonSerializer.Serialize(result, SystemTextJsonOptions.Default)
                            : null;

                        await respondToCommand(new PipelineDataCommandResponse
                        {
                            Success = true, Result = serializedResult
                        });
                    }
                    catch (Exception ex)
                    {
                        await respondToCommand(new PipelineDataCommandResponse
                        {
                            Success = false, ErrorMessage = ex.Message
                        });
                    }
                },
                CommandConsumerOptions.ExclusiveByDesign(CommandExclusiveByDesignReason));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the pipeline for one event and acknowledges it by returning.
    /// </summary>
    private async Task HandleEventAsync(ITriggerContext context, PipelineDataReceived message, bool isGuarded)
    {
        if (message.Value == null)
        {
            context.NodeContext.Warning("Received message with null value");
            return;
        }

        if (_notSentBack.ContainsKey(message))
        {
            // A retry of the event hub after SendBackAsync has failed. The event is reported as not run, so it must not run.
            throw new PipelineExecutionException("The pipeline data event could not be sent back to its queue.");
        }

        var options = new ExecutePipelineOptions(message.TransactionStartedDateTime)
            { ExternalReceivedDateTime = message.ExternalReceivedDateTime };
        if (isGuarded)
        {
            options.StartCancellation = _stopping.Token;
            if (_stopping.IsCancellationRequested)
            {
                await Task.Delay(StoppingPause);
            }
        }

        try
        {
            var input = JsonNode.Parse(message.Value);
            await context.ExecuteAsync(options, input);
        }
        catch (PipelineRunRefusedException ex) when (ex.Refusal == PipelineRunRefusal.WaitCancelled)
        {
            await SendBackAsync(context, options, message);
        }
        catch (PipelineNotRegisteredException)
        {
            // The pipeline is being deployed again or was removed: the event waits in its queue for the next deployment.
            await Task.Delay(StoppingPause);
            await SendBackAsync(context, options, message);
        }
        catch (Exception ex)
        {
            context.NodeContext.PipelineRunFailure(ex, "Pipeline execution failed for pipeline data event");
        }
    }

    /// <summary>
    /// Puts an event that did not run back into its queue, for the endpoint of the new deployment. Returns, and thereby
    /// acknowledges the delivery, only after the broker has confirmed the new message.
    /// </summary>
    /// <remarks>
    /// Throwing the cancellation instead would not bring the event back: the event hub retries every exception in this
    /// process and then moves the event to the error queue. That is what is left when the event cannot be sent back.
    /// </remarks>
    private async Task SendBackAsync(ITriggerContext context, ExecutePipelineOptions options, PipelineDataReceived message)
    {
        var address = PipelineDataEventAddresses.QueueAddress(context.TenantId, context.PipelineRtEntityId.RtId);
        using var timeout = new CancellationTokenSource(SendBackTimeout);
        while (true)
        {
            try
            {
                // Both tasks: the event hub may tie the confirm of the broker to either of them. The limit is applied here
                // as well, because the event hub does not end a send that already waits for the confirm.
                await distributionEventHubService.SendAsync(address, message, timeout.Token).Unwrap()
                    .WaitAsync(timeout.Token);
                context.NodeContext.Info("The pipeline is stopping: a pipeline data event that did not run was sent back to its queue");
                return;
            }
            catch (Exception) when (!timeout.IsCancellationRequested)
            {
                await Task.Delay(SendBackRetryDelay);
            }
            catch (Exception ex)
            {
                _notSentBack.TryAdd(message, true);
                var failure = new PipelineExecutionException(
                    "The pipeline is stopping and a pipeline data event that did not run could not be sent back to its queue: the broker did not confirm it. This start did not run. The event is kept in the error queue; it may still run if the broker has it after all.",
                    ex);
                context.NodeContext.Error(failure, "Pipeline data event not sent back");
                await pipelineRunStarter.ReportNotStartedAsync(context, options, Guid.NewGuid(), failure);
                throw failure;
            }
        }
    }

    public async Task StopAsync(ITriggerContext context)
    {
        // Both stops first, so that no further event is taken, then the end of the waits they would wait for.
        var stops = new[] { _endpointHandle, _commandEndpointHandle }
            .OfType<EndpointHandle>().Select(h => h.DisposeAsync().AsTask()).ToArray();
        await _stopping.CancelAsync();
        await Task.WhenAll(stops);
    }
}
