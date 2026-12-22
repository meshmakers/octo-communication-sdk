using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     Starts a run once the <c>concurrency</c> setting of its trigger allows it. Every implementation of
///     <see cref="ITriggerContext" /> starts its runs through it.
/// </summary>
public interface IPipelineRunStarter
{
    /// <summary>
    ///     Applies the setting and starts the run.
    /// </summary>
    /// <param name="context">The context of the trigger</param>
    /// <param name="options">The options of the start</param>
    /// <param name="startRun">
    ///     Starts the run with the given execution id and returns as soon as it runs. It owns the slot from then on: the task
    ///     of the run disposes it as its last step, so that nobody sees the run ended while it still holds its slot. If it
    ///     throws, the slot is released here.
    /// </param>
    /// <returns>The execution id</returns>
    /// <exception cref="PipelineRunRefusedException">The run was not started</exception>
    /// <exception cref="PipelineRunCoalescedException">The start is covered by one run after the active one</exception>
    Task<Guid> StartAsync(ITriggerContext context, ExecutePipelineOptions options,
        Func<Guid, IPipelineRunSlot, Task> startRun);

    /// <summary>
    ///     Reports a start that never became a run as a failed execution, so that it is visible.
    /// </summary>
    /// <param name="context">The context of the trigger</param>
    /// <param name="options">The options of the start</param>
    /// <param name="pipelineExecutionId">The execution id of the start</param>
    /// <param name="reason">Why it did not run</param>
    Task ReportNotStartedAsync(ITriggerContext context, ExecutePipelineOptions options, Guid pipelineExecutionId,
        Exception reason);
}

/// <inheritdoc />
internal sealed class PipelineRunStarter(
    IServiceProvider serviceProvider,
    IPipelineRunGuard guard,
    PipelineRunPolicyResolver policyResolver,
    ILogger<PipelineRunStarter> logger,
    TimeProvider? timeProvider = null) : IPipelineRunStarter
{
    /// <summary>
    ///     How long a guarded start looks for the registration of its pipeline. A new deployment removes it before it stops
    ///     the old triggers, and adds it after it started the new ones.
    /// </summary>
    internal static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan RegistrationPollInterval = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Guid> StartAsync(ITriggerContext context, ExecutePipelineOptions options,
        Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        var pipelineExecutionId = Guid.NewGuid();

        // A dry run changes nothing, so it neither waits nor keeps others waiting.
        if (options.IsDryRun)
        {
            await startRun(pipelineExecutionId, NoSlot.For(context, pipelineExecutionId)).ConfigureAwait(false);
            return pipelineExecutionId;
        }

        var policy = policyResolver.Resolve(context.NodeContext.GetNodeConfiguration<ITriggerNodeConfiguration>());
        var request = new PipelineRunRequest(context.TenantId, context.PipelineRtEntityId, pipelineExecutionId, policy)
        {
            CallingPipeline = options.CallingPipeline
        };
        request = request with
        {
            FollowUp = slot => RunFollowUpAsync(context, options, request, slot, startRun)
        };

        try
        {
            var slot = await guard.AcquireAsync(request, options.StartCancellation).ConfigureAwait(false);
            await StartInSlotAsync(context, options, request, slot, startRun, options.StartCancellation)
                .ConfigureAwait(false);
        }
        catch (PipelineRunRefusedException e) when (e.Refusal != PipelineRunRefusal.WaitCancelled &&
                                                    !options.RefusalIsAnswered)
        {
            await ReportNotStartedAsync(context, options, pipelineExecutionId, e).ConfigureAwait(false);
            throw;
        }

        return pipelineExecutionId;
    }

    private async Task RunFollowUpAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, IPipelineRunSlot slot, Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        try
        {
            // The trigger that noted the run may be gone after a new deployment; the noted run still takes place.
            await StartInSlotAsync(context, options, request, slot, startRun, CancellationToken.None)
                .ConfigureAwait(false);
            // Nobody else waits for this run, and its end has to be reported.
            await context.EndExecutePipelineAsync(request.PipelineExecutionId).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            context.NodeContext.PipelineRunFailure(e, "[{TenantId}] Follow-up run {PipelineExecutionId} failed",
                context.TenantId, request.PipelineExecutionId);
        }
    }

    private async Task StartInSlotAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, IPipelineRunSlot slot, Func<Guid, IPipelineRunSlot, Task> startRun,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request.Policy.Mode != PipelineRunMode.Parallel)
            {
                await WaitForRegistrationAsync(context, options, request, cancellationToken).ConfigureAwait(false);
            }

            await startRun(request.PipelineExecutionId, slot).ConfigureAwait(false);
        }
        catch
        {
            slot.Dispose();
            throw;
        }
    }

    private async Task WaitForRegistrationAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, CancellationToken cancellationToken)
    {
        var registry = serviceProvider.GetRequiredService<IPipelineRegistryService>();
        var startedAt = _timeProvider.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (!registry.TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out _))
            {
                if (_timeProvider.GetElapsedTime(startedAt) >= RegistrationTimeout)
                {
                    var notFound =
                        PipelineExecutionException.PipelineNotFound(context.TenantId, context.PipelineRtEntityId);
                    if (!options.RefusalIsAnswered)
                    {
                        await ReportNotStartedAsync(context, options, request.PipelineExecutionId, notFound)
                            .ConfigureAwait(false);
                    }

                    throw notFound;
                }

                await Task.Delay(RegistrationPollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw PipelineRunRefusedException.WaitCancelled(request);
        }
    }

    public async Task ReportNotStartedAsync(ITriggerContext context, ExecutePipelineOptions options,
        Guid pipelineExecutionId, Exception reason)
    {
        logger.LogWarning("[{TenantId}] Start {PipelineExecutionId} of pipeline {PipelineRtEntityId} did not run: {Reason}",
            context.TenantId, pipelineExecutionId, context.PipelineRtEntityId, reason.Message);

        if (serviceProvider.GetService<IPipelineExecutionReporter>() is not { } reporter)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await reporter.ReportExecutionStartAsync(context.PipelineRtEntityId, pipelineExecutionId, options.TriggerType,
            now, options.InputData).ConfigureAwait(false);
        await reporter.ReportExecutionEndAsync(pipelineExecutionId, PipelineExecutionStatus.Failed, now, 0,
            reason.Message, null, PipelineExecutionFailureKinds.Of(reason)).ConfigureAwait(false);
    }

    private sealed class NoSlot(PipelineRunInfo info) : IPipelineRunSlot
    {
        public PipelineRunInfo Info { get; } = info;

        public static NoSlot For(ITriggerContext context, Guid pipelineExecutionId)
        {
            return new NoSlot(new PipelineRunInfo(context.TenantId, context.PipelineRtEntityId, pipelineExecutionId,
                DateTime.UtcNow, null));
        }

        public void Dispose()
        {
        }
    }
}
