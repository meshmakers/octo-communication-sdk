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

        var startedAt = _timeProvider.GetTimestamp();
        var policy = policyResolver.Resolve(context.NodeContext.GetNodeConfiguration<ITriggerNodeConfiguration>());
        await StartUnderAsync(context, options, pipelineExecutionId, policy, startedAt, startRun).ConfigureAwait(false);
        return pipelineExecutionId;
    }

    /// <summary>
    ///     Waits and starts the run under <paramref name="policy" />, or under the settings of each new definition that
    ///     arrives while the start waits.
    /// </summary>
    private async Task StartUnderAsync(ITriggerContext context, ExecutePipelineOptions options, Guid pipelineExecutionId,
        PipelineRunPolicy policy, long startedAt, Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        try
        {
            for (var next = (PipelineRunPolicy?)policy; next != null;)
            {
                var request = new PipelineRunRequest(context.TenantId, context.PipelineRtEntityId, pipelineExecutionId,
                    next)
                {
                    CallingPipeline = options.CallingPipeline,
                    Waited = _timeProvider.GetElapsedTime(startedAt)
                };
                request = request with
                {
                    FollowUp = slot => RunFollowUpAsync(context, options, request, startedAt, slot, startRun)
                };
                next = await TryStartAsync(context, options, request, startRun).ConfigureAwait(false);
            }
        }
        catch (PipelineRunRefusedException e) when (e.Refusal != PipelineRunRefusal.WaitCancelled &&
                                                    !options.RefusalIsAnswered)
        {
            await ReportNotStartedAsync(context, options, pipelineExecutionId, e).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     Waits and starts the run under the settings of <paramref name="request" />.
    /// </summary>
    /// <returns>Null when the run started, or the settings of a new definition the start has to wait under instead</returns>
    private async Task<PipelineRunPolicy?> TryStartAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        if (options.IsSameTrigger == null || request.Policy.Mode == PipelineRunMode.Parallel)
        {
            var ownSlot = await guard.AcquireAsync(request, options.StartCancellation).ConfigureAwait(false);
            await StartInSlotAsync(context, options, request, ownSlot, startRun, options.StartCancellation)
                .ConfigureAwait(false);
            return null;
        }

        var (slot, changed) = await AcquireAcrossDeploymentsAsync(context, options, request).ConfigureAwait(false);
        if (slot == null)
        {
            return changed;
        }

        return await StartUnlessChangedAsync(context, options, request, slot, startRun).ConfigureAwait(false);
    }

    /// <summary>
    ///     Starts the run whose turn it is, unless a new deployment came in the last moment.
    /// </summary>
    /// <returns>Null when the run started, or the changed settings; the slot is released then</returns>
    private async Task<PipelineRunPolicy?> StartUnlessChangedAsync(ITriggerContext context,
        ExecutePipelineOptions options, PipelineRunRequest request, IPipelineRunSlot slot,
        Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        try
        {
            var registration = await WaitForRegistrationAsync(context, options, request, options.StartCancellation)
                .ConfigureAwait(false);
            var current = GetCurrentPolicy(registration, options, request);
            if (current != request.Policy)
            {
                slot.Dispose();
                return current;
            }

            await startRun(request.PipelineExecutionId, slot).ConfigureAwait(false);
            return null;
        }
        catch
        {
            slot.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Waits for the slot and looks at the new definition each time the pipeline is deployed again. The start keeps its
    ///     place unless the settings of its trigger changed.
    /// </summary>
    /// <returns>The slot, or the changed settings</returns>
    private async Task<(IPipelineRunSlot? Slot, PipelineRunPolicy? Changed)> AcquireAcrossDeploymentsAsync(
        ITriggerContext context, ExecutePipelineOptions options, PipelineRunRequest request)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(options.StartCancellation);
        var acquiring = guard.AcquireAsync(request, ended.Token);
        try
        {
            var registry = serviceProvider.GetRequiredService<IPipelineRegistryService>();
            registry.TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out var registration);
            while (!acquiring.IsCompleted)
            {
                // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
                if (registration != null && !registration.TriggersStopping.IsCompleted)
                {
                    await Task.WhenAny(acquiring, registration.TriggersStopping).ConfigureAwait(false);
                    continue;
                }

                registration = await WaitForRegistrationAsync(context, options, request, ended.Token)
                    .ConfigureAwait(false);
                var current = GetCurrentPolicy(registration, options, request);
                if (current != request.Policy)
                {
                    await LeaveLineAsync(acquiring, ended).ConfigureAwait(false);
                    return (null, current);
                }
            }

            return (await acquiring.ConfigureAwait(false), null);
        }
        catch
        {
            await LeaveLineAsync(acquiring, ended).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task LeaveLineAsync(Task<IPipelineRunSlot> acquiring, CancellationTokenSource ended)
    {
        await ended.CancelAsync().ConfigureAwait(false);
        try
        {
            (await acquiring.ConfigureAwait(false)).Dispose();
        }
        catch (PipelineExecutionException)
        {
            // It got no slot.
        }
    }

    private PipelineRunPolicy GetCurrentPolicy(PipelineRegistration registration, ExecutePipelineOptions options,
        PipelineRunRequest request)
    {
        var trigger = registration.NodeDefinitionRoot.Triggers?.OfType<ITriggerNodeConfiguration>()
            .FirstOrDefault(options.IsSameTrigger!);
        return trigger == null
            ? throw PipelineRunRefusedException.TriggerGone(request)
            : policyResolver.Resolve(trigger);
    }

    private async Task RunFollowUpAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, long startedAt, IPipelineRunSlot slot, Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        try
        {
            if (options.IsSameTrigger == null)
            {
                await StartInSlotAsync(context, options, request, slot, startRun, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else if (await StartFollowUpAsync(context, options, request, slot, startRun).ConfigureAwait(false) is
                     { } changed)
            {
                await StartUnderAsync(context, options, request.PipelineExecutionId, changed, startedAt, startRun)
                    .ConfigureAwait(false);
            }

            // Nobody else waits for this run, and its end has to be reported.
            await context.EndExecutePipelineAsync(request.PipelineExecutionId).ConfigureAwait(false);
        }
        catch (PipelineRunCoalescedException)
        {
            // Under the new settings another run is active: noted again.
        }
        catch (Exception e)
        {
            context.NodeContext.PipelineRunFailure(e, "[{TenantId}] Follow-up run {PipelineExecutionId} failed",
                context.TenantId, request.PipelineExecutionId);
        }
    }

    /// <summary>
    ///     As <see cref="StartUnlessChangedAsync" />. Its trigger has long been acknowledged, so a noted run that is refused
    ///     is always reported.
    /// </summary>
    private async Task<PipelineRunPolicy?> StartFollowUpAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, IPipelineRunSlot slot, Func<Guid, IPipelineRunSlot, Task> startRun)
    {
        try
        {
            return await StartUnlessChangedAsync(context, options, request, slot, startRun).ConfigureAwait(false);
        }
        catch (PipelineRunRefusedException e)
        {
            await ReportNotStartedAsync(context, options, request.PipelineExecutionId, e).ConfigureAwait(false);
            throw;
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

    private async Task<PipelineRegistration> WaitForRegistrationAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, CancellationToken cancellationToken)
    {
        var registry = serviceProvider.GetRequiredService<IPipelineRegistryService>();
        var startedAt = _timeProvider.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PipelineRegistration? registration;
            while (!registry.TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out registration!))
            {
                if (_timeProvider.GetElapsedTime(startedAt) >= RegistrationTimeout)
                {
                    if (options.IsSameTrigger != null)
                    {
                        throw PipelineRunRefusedException.TriggerGone(request);
                    }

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

            return registration;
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
