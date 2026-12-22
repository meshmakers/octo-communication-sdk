#if NET10_0_OR_GREATER
using System.Text.Json.Nodes;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;

/// <summary>
/// Configuration for node FromExecutePipelineCommand
/// </summary>
// AB#4924: Interactive. This is the Studio "Execute" button and the ExecutePipeline API — a
// person is watching. It travels over the bus, but the class describes who is WAITING for
// the result, not how the command arrived.
[NodeName("FromExecutePipelineCommand", 1)]
[NodeExecutionClass(PipelineExecutionClass.Interactive)]
[NodeRunStartKind(PipelineRunStartKind.Manual)]
public record FromExecutePipelineCommandNodeConfiguration : TriggerNodeConfiguration;

/// <summary>
/// Trigger node that listens for pipeline execution commands via the distribution event hub.
/// This enables manual pipeline execution from the Studio or API.
/// </summary>
[NodeConfiguration(typeof(FromExecutePipelineCommandNodeConfiguration))]
public class FromExecutePipelineCommandNode(IEventHubControl eventHubControl)
    : ITriggerPipelineNode
{
    /// <summary>
    /// Why the execute-pipeline command consumer stays exclusive (AB#8105, option from AB#8363). Logged by the
    /// event hub at registration (Debug) and listed in the octo-distributedEventHub CLAUDE.md audit table.
    /// </summary>
    internal const string ExclusiveByDesignReason =
        "addressed to one pipeline instance (execute-pipeline-{tenant}-pipeline-{pipelineRtId}); the sender " +
        "(communication-controller TriggerManagementService) uses the classic topology, so a further adapter " +
        "replica is a hot standby; going shared needs one legacy bridge per pipeline and belongs with the sender " +
        "migration (AB#8105)";

    private readonly CancellationTokenSource _stopping = new();
    private EndpointHandle? _endpointHandle;

    /// <inheritdoc />
    public Task StartAsync(ITriggerContext context)
    {
        // The endpoint is keyed by the PIPELINE rtId, not the DataFlow rtId. Keying by DataFlow made
        // two FromExecutePipelineCommand pipelines in the same DataFlow register the same receive
        // endpoint ("A receive endpoint with the same key was already added"), so only the first
        // deployed. ExecutePipeline always targets a specific pipeline, so the pipeline id is the
        // correct scope. Must stay in sync with TriggerManagementService.StartExecutePipelineAsync.
        var address =
            $"{PipelineQueueNames.ExecutePipelineCommand.ToLower()}-{context.TenantId.ToLower()}-pipeline-{context.PipelineRtEntityId.RtId.ToString()?.ToLower()}";

        // Exclusive by design (AB#8105): exactly one process owns this pipeline's execute address. The address is
        // per pipeline, the sender keeps the classic exclusive topology, and a shared registration would need
        // MigratesLegacyCommand — one legacy bridge per pipeline probing the broker every 2 s, for every pipeline
        // of every adapter. Same queue and wire behaviour as before; the declaration only replaces the AB#6909
        // deprecation warning with a stated decision.
        _endpointHandle = eventHubControl.RegisterCommandConsumer<ExecutePipelineRequest>(address,
            async (message, responseFunc) =>
            {
                try
                {
                    context.NodeContext.Info("Received command executing pipeline");

                    JsonNode input = new JsonObject();
                    if (!string.IsNullOrWhiteSpace(message.PipelineInput))
                    {
                        input = JsonNode.Parse(message.PipelineInput) ?? new JsonObject();
                    }

                    var startDateTime = DateTime.UtcNow;
                    var executeOptions = new ExecutePipelineOptions(startDateTime)
                    {
                        IsDryRun = message.IsDryRun,
                        // AB#7459: transport-only marker of a CK method invocation. Copied
                        // unconditionally — NOT through ExecuteCommandCallerCarryThrough, which only
                        // writes on UseResolvedCaller — so it is independent of the CallerBindingMode and
                        // of the caller outcome (also when the caller is dropped or the pipeline rejects).
                        MethodInvocation = message.MethodInvocation,
                        StartCancellation = _stopping.Token,
                        RefusalIsAnswered = true
                    };

                    // AB#5126: the invoker already holds a token, so carry it through onto the
                    // execution as the caller (there is nothing to resolve against the directory
                    // for a manual invocation) and enforce the trigger's three-state binding policy.
                    var callerBinding = context.NodeContext
                        .GetNodeConfiguration<FromExecutePipelineCommandNodeConfiguration>().CallerBinding;
                    var outcome = ExecuteCommandCallerCarryThrough.Apply(message, callerBinding, executeOptions);
                    if (outcome == CallerBindingOutcome.Reject)
                    {
                        // binding required, but the request carried no invoker — refuse, never run as
                        // the service account (AB#5126). Reported back on the command response.
                        context.NodeContext.Warning(
                            "[{TenantId}] Rejecting manual execution of '{PipelineId}': caller binding is required but no invoker was carried",
                            message.TenantId, context.PipelineRtEntityId);
                        await responseFunc(new ExecutePipelineResponse(false,
                            "Caller binding is required for this pipeline, but the execution request carried no invoker.",
                            null, null));
                        return;
                    }

                    var pipelineExecutionId = await context.StartExecutePipelineAsync(executeOptions, input);
                    await responseFunc(new ExecutePipelineResponse(true, null, pipelineExecutionId, startDateTime));

                    // AB#4279: Do not hold the RabbitMQ delivery ack open for the whole pipeline run.
                    // A run exceeding the broker consumer_timeout (default 30 min) would tear down the
                    // channel and drop this auto-delete queue, silently losing the execution. The pipeline
                    // already runs as a detached background task and its final state (incl. Failed) is
                    // reported out-of-band via IPipelineExecutionReporter, so completion is awaited here
                    // decoupled from the bus handler — which now acks as soon as execution has started.
                    _ = CompleteExecutionDetachedAsync(context, pipelineExecutionId, message.TenantId);
                }
                catch (PipelineRunRefusedException ex)
                {
                    // Answered and acknowledged. A rethrow would make the event hub retry the command, and the refused
                    // run would start seconds later although its caller was told that it does not.
                    context.NodeContext.Warning("[{TenantId}] {Refusal}", message.TenantId, ex.Message);
                    await responseFunc(new ExecutePipelineResponse(false, ex.Message, null, null)
                    {
                        ErrorCode = ex.ErrorCode,
                        ActiveExecutionId = ex.ActiveRun?.PipelineExecutionId
                    });
                }
                catch (Exception ex)
                {
                    await responseFunc(new ExecutePipelineResponse(false, ex.Message, null, null));

                    context.NodeContext.Error(ex, "[{TenantId}] Error processing pipeline: '{PipelineId}'",
                        message.TenantId, context.PipelineRtEntityId);
                    throw;
                }
            },
            CommandConsumerOptions.ExclusiveByDesign(ExclusiveByDesignReason));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Awaits the running pipeline execution and reports its end state, decoupled from the bus
    /// consumer so a long-running pipeline (AB#4279) does not hold the RabbitMQ delivery ack open
    /// past the broker consumer_timeout. Exceptions are already surfaced as a Failed execution by
    /// <see cref="ITriggerContext.EndExecutePipelineAsync" />; they are logged and swallowed here so
    /// they never fault the (already-acked) consumer.
    /// </summary>
    private static async Task CompleteExecutionDetachedAsync(ITriggerContext context, Guid pipelineExecutionId,
        string tenantId)
    {
        try
        {
            await context.EndExecutePipelineAsync(pipelineExecutionId);
        }
        catch (Exception ex)
        {
            context.NodeContext.PipelineRunFailure(ex,
                "[{TenantId}] Pipeline execution '{PipelineExecutionId}' failed after detached completion",
                tenantId, pipelineExecutionId);
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(ITriggerContext context)
    {
        if (_endpointHandle != null)
        {
            // The stop first, so that no further command arrives, then the end of the waits it would wait for.
            var stop = _endpointHandle.DisposeAsync().AsTask();
            await _stopping.CancelAsync();
            await stop;
        }
    }
}
#endif
