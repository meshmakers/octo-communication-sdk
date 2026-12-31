using System.Globalization;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     Why a run did not start.
/// </summary>
public enum PipelineRunRefusal
{
    /// <summary>
    ///     A run it must not overlap with is active or waiting.
    /// </summary>
    Active = 0,

    /// <summary>
    ///     Its longest wait is over.
    /// </summary>
    WaitTimeout = 1,

    /// <summary>
    ///     It would wait for a run that waits for it.
    /// </summary>
    Nested = 2,

    /// <summary>
    ///     Its wait was ended from outside, for example by a new deployment of the pipeline.
    /// </summary>
    WaitCancelled = 3,

    /// <summary>
    ///     The pipeline was deployed again or removed while the start waited, and its trigger is not part of it any more.
    /// </summary>
    TriggerGone = 4
}

/// <summary>
///     A pipeline was not started because of its <c>concurrency</c> setting. Nothing of the run was executed. The message
///     starts with <see cref="ErrorCode" />.
/// </summary>
public class PipelineRunRefusedException : PipelineExecutionException
{
    /// <summary>
    ///     Error code of <see cref="PipelineRunRefusal.Active" />.
    /// </summary>
    public const string ActiveErrorCode = "PIPELINE_RUN_ACTIVE";

    /// <summary>
    ///     Error code of <see cref="PipelineRunRefusal.WaitTimeout" />.
    /// </summary>
    public const string WaitTimeoutErrorCode = "PIPELINE_RUN_WAIT_TIMEOUT";

    /// <summary>
    ///     Error code of <see cref="PipelineRunRefusal.Nested" />.
    /// </summary>
    public const string NestedErrorCode = "PIPELINE_RUN_NESTED";

    /// <summary>
    ///     Error code of <see cref="PipelineRunRefusal.WaitCancelled" />. The caller can safely start again.
    /// </summary>
    public const string WaitCancelledErrorCode = "PIPELINE_RUN_WAIT_CANCELLED";

    /// <summary>
    ///     Error code of <see cref="PipelineRunRefusal.TriggerGone" />.
    /// </summary>
    public const string TriggerGoneErrorCode = "PIPELINE_RUN_TRIGGER_GONE";

    private PipelineRunRefusedException(PipelineRunRefusal refusal, string errorCode, string message,
        PipelineRunInfo? activeRun) : base($"{errorCode}: {message}")
    {
        Refusal = refusal;
        ErrorCode = errorCode;
        ActiveRun = activeRun;
    }

    /// <summary>
    ///     Why the run did not start.
    /// </summary>
    public PipelineRunRefusal Refusal { get; }

    /// <summary>
    ///     Machine-readable reason.
    /// </summary>
    public string ErrorCode { get; }

    /// <summary>
    ///     The active run that is in the way, null when only waiting starts are.
    /// </summary>
    public PipelineRunInfo? ActiveRun { get; }

    internal static PipelineRunRefusedException Active(PipelineRunRequest request, PipelineRunInfo? activeRun)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.Active, ActiveErrorCode,
            $"{Pipeline(request)} was not started, {Describe(activeRun)}", activeRun);
    }

    internal static PipelineRunRefusedException WaitTimeout(PipelineRunRequest request, PipelineRunInfo? activeRun)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.WaitTimeout, WaitTimeoutErrorCode,
            $"{Pipeline(request)} was not started within its longest wait of {request.Policy.MaxWait:c}, {Describe(activeRun)}",
            activeRun);
    }

    internal static PipelineRunRefusedException Nested(PipelineRunRequest request, PipelineRunInfo activeRun)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.Nested, NestedErrorCode,
            $"{Pipeline(request)} was not started: its caller waits for the result, and the start would have to wait for the caller; {Describe(activeRun)}",
            activeRun);
    }

    internal static PipelineRunRefusedException WaitCancelled(PipelineRunRequest request)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.WaitCancelled, WaitCancelledErrorCode,
            $"{Pipeline(request)} was not started: its wait was ended, because the pipeline is deployed again, the adapter stops or the caller has gone. Nothing was executed, it can be started again",
            null);
    }

    internal static PipelineRunRefusedException TriggerGone(PipelineRunRequest request)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.TriggerGone, TriggerGoneErrorCode,
            $"{Pipeline(request)} was not started: while the start waited, the pipeline was deployed again or removed, and it no longer has the trigger the start came from. Nothing was executed",
            null);
    }

    internal static PipelineRunRefusedException NotRegisteredAgain(PipelineRunRequest request)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.TriggerGone, TriggerGoneErrorCode,
            $"{Pipeline(request)} was not started: while the start waited, the pipeline was removed, or its new deployment failed. Nothing was executed",
            null);
    }

    internal static PipelineRunRefusedException WaitTimeoutDuringUpdate(PipelineRunRequest request)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.WaitTimeout, WaitTimeoutErrorCode,
            $"{Pipeline(request)} was not started within its longest wait of {request.Policy.MaxWait:c}, its new deployment has not ended yet",
            null);
    }

    internal static PipelineRunRefusedException UpdateTimeout(PipelineRunRequest request)
    {
        return new PipelineRunRefusedException(PipelineRunRefusal.WaitTimeout, WaitTimeoutErrorCode,
            $"{Pipeline(request)} was not started: it is being deployed again, and that has not ended in time. Nothing was executed",
            null);
    }

    private static string Pipeline(PipelineRunRequest request)
    {
        return $"[{request.TenantId}] Pipeline '{request.PipelineRtEntityId}'";
    }

    private static string Describe(PipelineRunInfo? run)
    {
        if (run == null)
        {
            return "an earlier start is waiting";
        }

        var group = run.Group == null ? string.Empty : $" of group '{run.Group}'";
        return string.Create(CultureInfo.InvariantCulture,
            $"run '{run.PipelineExecutionId}' of pipeline '{run.PipelineRtEntityId}'{group} is active since {run.StartedAt:O}");
    }
}

/// <summary>
///     A start became part of a follow-up run that begins when the active run has ended. Not a failure: the trigger
///     acknowledges its start.
/// </summary>
public class PipelineRunCoalescedException : PipelineExecutionException
{
    internal PipelineRunCoalescedException(PipelineRunRequest request, PipelineRunInfo? activeRun) : base(
        $"[{request.TenantId}] The start of pipeline '{request.PipelineRtEntityId}' is covered by one run after the active one")
    {
        ActiveRun = activeRun;
    }

    /// <summary>
    ///     The active run, null when only waiting starts are in the way.
    /// </summary>
    public PipelineRunInfo? ActiveRun { get; }
}
