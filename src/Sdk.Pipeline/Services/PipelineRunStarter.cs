using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     Starts a run whose turn it is, see <see cref="IPipelineRunStarter.StartAsync" />.
/// </summary>
/// <param name="pipelineExecutionId">The execution id of the run</param>
/// <param name="slot">What the run occupies until its end</param>
/// <param name="registration">The registration to run with; null for a dry run, which takes the current one</param>
public delegate Task PipelineRunStart(Guid pipelineExecutionId, IPipelineRunSlot slot, PipelineRegistration? registration);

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
    ///     throws, the slot is released here. The run gets the registration it has to use, and must not look for it again: the
    ///     next update may have begun.
    /// </param>
    /// <returns>The execution id</returns>
    /// <exception cref="PipelineRunRefusedException">The run was not started</exception>
    /// <exception cref="PipelineRunCoalescedException">The start is covered by one run after the active one</exception>
    Task<Guid> StartAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunStart startRun);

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
    ///     How long a guarded start looks for the registration of its pipeline after the last update of the registry has
    ///     ended. An update removes all changed pipelines and stops their triggers, which waits for active runs, before it
    ///     registers the first of them again. That time does not count.
    /// </summary>
    internal static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     How long an update may keep a noted follow-up run back, which has no longest wait of its own. An update that hangs
    ///     must not keep the group for ever.
    /// </summary>
    internal static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(20);

    internal static readonly TimeSpan RegistrationPollInterval = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Guid> StartAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunStart startRun)
    {
        var pipelineExecutionId = Guid.NewGuid();

        // A dry run changes nothing, so it neither waits nor keeps others waiting.
        if (options.IsDryRun)
        {
            await startRun(pipelineExecutionId, NoSlot.For(context, pipelineExecutionId), null).ConfigureAwait(false);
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
        PipelineRunPolicy policy, long startedAt, PipelineRunStart startRun)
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
                next = await TryStartAsync(context, options, request, startedAt, startRun).ConfigureAwait(false);
            }
        }
        catch (PipelineRunRefusedException e) when (!options.RefusalIsAnswered &&
                                                    (e.Refusal != PipelineRunRefusal.WaitCancelled ||
                                                     !options.StartCancellation.CanBeCanceled))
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
        PipelineRunRequest request, long startedAt, PipelineRunStart startRun)
    {
        if (options.IsSameTrigger == null || request.Policy.Mode == PipelineRunMode.Parallel)
        {
            if (request.Policy.Mode == PipelineRunMode.Parallel || options.StartCancellation.CanBeCanceled)
            {
                await AcquireAndStartAsync(context, options, request, startedAt, startRun, options.StartCancellation)
                    .ConfigureAwait(false);
            }
            else
            {
                await StartUnlessDeployedAgainAsync(context, options, request, startedAt, startRun).ConfigureAwait(false);
            }

            return null;
        }

        var (slot, changed) = await AcquireAcrossDeploymentsAsync(context, options, request, startedAt)
            .ConfigureAwait(false);
        if (slot == null)
        {
            return changed;
        }

        return await StartUnlessChangedAsync(context, options, request, startedAt, slot, startRun).ConfigureAwait(false);
    }

    private async Task AcquireAndStartAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, long startedAt, PipelineRunStart startRun,
        CancellationToken cancellationToken)
    {
        var slot = await guard.AcquireAsync(request, cancellationToken).ConfigureAwait(false);
        await StartInSlotAsync(context, options, request, startedAt, slot, startRun, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     For a trigger that does not care for its waiting starts: ends the wait when the triggers of its deployment stop,
    ///     and at once when they have begun to stop before. Otherwise the start would run the new definition with the input
    ///     of a trigger that is no longer there.
    /// </summary>
    private async Task StartUnlessDeployedAgainAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, long startedAt, PipelineRunStart startRun)
    {
        using var ended = new CancellationTokenSource();
        var ending = CancelWhenTriggersStopAsync(context, ended);
        try
        {
            await AcquireAndStartAsync(context, options, request, startedAt, startRun, ended.Token).ConfigureAwait(false);
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            await ending.ConfigureAwait(false);
        }
    }

    private async Task CancelWhenTriggersStopAsync(ITriggerContext context, CancellationTokenSource ended)
    {
        try
        {
            var stopping = (context as TriggerContext)?.TriggersStopping ??
                           await FindTriggersStoppingAsync(context, ended.Token).ConfigureAwait(false);
            await stopping.WaitAsync(ended.Token).ConfigureAwait(false);
            await ended.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The start is through.
        }
    }

    /// <summary>
    ///     For a context that does not know its registration: takes the one that is registered now.
    /// </summary>
    private async Task<Task> FindTriggersStoppingAsync(ITriggerContext context, CancellationToken cancellationToken)
    {
        var registry = serviceProvider.GetRequiredService<IPipelineRegistryService>();
        PipelineRegistration? registration;
        // A new trigger can start a run just before its pipeline is registered.
        while (!registry.TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out registration))
        {
            await Task.Delay(RegistrationPollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        return registration.TriggersStopping;
    }

    /// <summary>
    ///     Starts the run whose turn it is, unless a new deployment came in the last moment.
    /// </summary>
    /// <returns>Null when the run started, or the changed settings; the slot is released then</returns>
    private async Task<PipelineRunPolicy?> StartUnlessChangedAsync(ITriggerContext context,
        ExecutePipelineOptions options, PipelineRunRequest request, long startedAt, IPipelineRunSlot slot,
        PipelineRunStart startRun)
    {
        try
        {
            var registration =
                await WaitForRegistrationAsync(context, options, request, startedAt, options.StartCancellation)
                    .ConfigureAwait(false);
            var current = GetCurrentPolicy(registration, options, request);
            if (current != request.Policy)
            {
                slot.Dispose();
                return current;
            }

            await startRun(request.PipelineExecutionId, slot, registration).ConfigureAwait(false);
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
        ITriggerContext context, ExecutePipelineOptions options, PipelineRunRequest request, long startedAt)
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

                using var looking = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
                var registering = WaitForRegistrationAsync(context, options, request, startedAt, looking.Token);
                if (await Task.WhenAny(registering, acquiring).ConfigureAwait(false) == acquiring)
                {
                    // Its turn has come, or its longest wait is over: do not look any longer.
                    await looking.CancelAsync().ConfigureAwait(false);
                    await ((Task)registering).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    break;
                }

                registration = await registering.ConfigureAwait(false);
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
        PipelineRunRequest request, long startedAt, IPipelineRunSlot slot, PipelineRunStart startRun)
    {
        try
        {
            if (await StartFollowUpAsync(context, options, request, startedAt, slot, startRun)
                    .ConfigureAwait(false) is { } changed)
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
        PipelineRunRequest request, long startedAt, IPipelineRunSlot slot, PipelineRunStart startRun)
    {
        try
        {
            if (options.IsSameTrigger == null)
            {
                await StartInSlotAsync(context, options, request, startedAt, slot, startRun, CancellationToken.None)
                    .ConfigureAwait(false);
                return null;
            }

            return await StartUnlessChangedAsync(context, options, request, startedAt, slot, startRun)
                .ConfigureAwait(false);
        }
        catch (PipelineRunRefusedException e)
        {
            await ReportNotStartedAsync(context, options, request.PipelineExecutionId, e).ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartInSlotAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, long startedAt, IPipelineRunSlot slot,
        PipelineRunStart startRun, CancellationToken cancellationToken)
    {
        try
        {
            var registration = request.Policy.Mode == PipelineRunMode.Parallel
                ? GetRegistration(context)
                : await WaitForRegistrationAsync(context, options, request, startedAt, cancellationToken)
                    .ConfigureAwait(false);
            await startRun(request.PipelineExecutionId, slot, registration).ConfigureAwait(false);
        }
        catch
        {
            slot.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Without the setting a start takes what is registered now, also during an update. Its own exception tells the
    ///     trigger that nothing ran.
    /// </summary>
    private PipelineRegistration GetRegistration(ITriggerContext context)
    {
        return serviceProvider.GetRequiredService<IPipelineRegistryService>()
            .TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out var registration)
            ? registration
            : throw new PipelineNotRegisteredException(context.TenantId, context.PipelineRtEntityId);
    }

    /// <summary>
    ///     Waits until the pipeline is registered and no update changes it, and returns the registration to start with. During
    ///     an update the old registration may still be there and the new one may still come: the start waits as long as its
    ///     longest wait allows, a noted follow-up run for <see cref="UpdateTimeout" />.
    /// </summary>
    private async Task<PipelineRegistration> WaitForRegistrationAsync(ITriggerContext context, ExecutePipelineOptions options,
        PipelineRunRequest request, long startedAt, CancellationToken cancellationToken)
    {
        var registry = serviceProvider.GetRequiredService<IPipelineRegistryService>();
        var lookingSince = _timeProvider.GetTimestamp();
        var updatedAt = lookingSince;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PipelineRegistration? registration;
            while (!TryGetRegistration(registry, context, options, out registration))
            {
                if (request.Policy.Mode == PipelineRunMode.Wait &&
                    _timeProvider.GetElapsedTime(startedAt) >= request.Policy.MaxWait)
                {
                    throw PipelineRunRefusedException.WaitTimeoutDuringUpdate(request);
                }

                if (request.Policy.Mode != PipelineRunMode.Reject && registry.IsUpdating &&
                    _timeProvider.GetElapsedTime(lookingSince) < UpdateTimeout)
                {
                    updatedAt = _timeProvider.GetTimestamp();
                }

                if (_timeProvider.GetElapsedTime(updatedAt) >= RegistrationTimeout)
                {
                    if (registry.IsUpdating)
                    {
                        throw PipelineRunRefusedException.UpdateTimeout(request);
                    }

                    if (options.IsSameTrigger != null)
                    {
                        throw PipelineRunRefusedException.NotRegisteredAgain(request);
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

    /// <summary>
    ///     A start whose caller waits for its result takes the registration that is there, also during an update: it belongs to
    ///     a run that works already, and the update may wait for the end of that run.
    /// </summary>
    private static bool TryGetRegistration(IPipelineRegistryService registry, ITriggerContext context,
        ExecutePipelineOptions options, [NotNullWhen(true)] out PipelineRegistration? registration)
    {
        return options.CallingPipeline != null
            ? registry.TryGetPipelineRegistration(context.TenantId, context.PipelineRtEntityId, out registration)
            : registry.TryGetRegistrationForStart(context.TenantId, context.PipelineRtEntityId, out registration);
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
