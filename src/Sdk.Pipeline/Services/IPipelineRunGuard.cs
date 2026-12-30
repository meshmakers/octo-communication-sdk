using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     The one place where a start of a pipeline is checked against the runs that are active in this process.
/// </summary>
/// <remarks>
///     Every run is registered, also one without the <c>concurrency</c> setting: it never waits and is never refused, but
///     starts with the setting see it. A slot is released by the end of the run and by nothing else; it has no expiry,
///     because an expired slot would allow the overlap the guard exists to prevent.
/// </remarks>
public interface IPipelineRunGuard
{
    /// <summary>
    ///     Takes the slot of a run, according to the policy of the request at once, after a wait, or not at all.
    /// </summary>
    /// <param name="request">The run that is about to start</param>
    /// <param name="cancellationToken">Ends the wait; the start then leaves the waiting line without running</param>
    /// <returns>The slot, to be disposed when the run ends</returns>
    /// <exception cref="PipelineRunRefusedException">The run must not start</exception>
    /// <exception cref="PipelineRunCoalescedException">The start is covered by a follow-up run the guard starts later</exception>
    Task<IPipelineRunSlot> AcquireAsync(PipelineRunRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
///     The right of one run to be active. Disposing it releases it; a second release has no effect.
/// </summary>
public interface IPipelineRunSlot : IDisposable
{
    /// <summary>
    ///     The run that holds the slot.
    /// </summary>
    PipelineRunInfo Info { get; }
}

/// <summary>
///     What a start does when a run it must not overlap with is active or waiting.
/// </summary>
public enum PipelineRunMode
{
    /// <summary>
    ///     It starts anyway.
    /// </summary>
    Parallel = 0,

    /// <summary>
    ///     It is refused.
    /// </summary>
    Reject = 1,

    /// <summary>
    ///     It waits for its turn.
    /// </summary>
    Wait = 2,

    /// <summary>
    ///     It becomes part of one follow-up run.
    /// </summary>
    Coalesce = 3
}

/// <summary>
///     The resolved concurrency rule of a trigger.
/// </summary>
/// <param name="Mode">What happens when busy</param>
/// <param name="Group">The group shared with other pipelines of the tenant, null for the pipeline alone</param>
/// <param name="MaxWait">The longest wait of <see cref="PipelineRunMode.Wait" /></param>
public sealed record PipelineRunPolicy(PipelineRunMode Mode, string? Group = null, TimeSpan MaxWait = default)
{
    /// <summary>
    ///     Never waits, is never refused.
    /// </summary>
    public static PipelineRunPolicy Parallel { get; } = new(PipelineRunMode.Parallel);
}

/// <summary>
///     A run that is about to start.
/// </summary>
/// <param name="TenantId">Tenant of the pipeline</param>
/// <param name="PipelineRtEntityId">The pipeline</param>
/// <param name="PipelineExecutionId">The execution id the run gets</param>
/// <param name="Policy">The rule of its trigger</param>
public sealed record PipelineRunRequest(
    string TenantId,
    RtEntityId PipelineRtEntityId,
    Guid PipelineExecutionId,
    PipelineRunPolicy Policy)
{
    /// <summary>
    ///     The pipeline whose run waits for the result of this one, null when no run does.
    /// </summary>
    public RtEntityId? CallingPipeline { get; init; }

    /// <summary>
    ///     How long the start has waited already, under earlier settings of its trigger. Counts towards
    ///     <see cref="PipelineRunPolicy.MaxWait" />.
    /// </summary>
    public TimeSpan Waited { get; init; }

    /// <summary>
    ///     Starts the follow-up run of <see cref="PipelineRunMode.Coalesce" /> and owns the slot it gets.
    /// </summary>
    public Func<IPipelineRunSlot, Task>? FollowUp { get; init; }
}

/// <summary>
///     A run that holds a slot.
/// </summary>
/// <param name="TenantId">Tenant of the pipeline</param>
/// <param name="PipelineRtEntityId">The pipeline</param>
/// <param name="PipelineExecutionId">The execution</param>
/// <param name="StartedAt">When it got the slot (UTC)</param>
/// <param name="Group">Its group, if any</param>
public sealed record PipelineRunInfo(
    string TenantId,
    RtEntityId PipelineRtEntityId,
    Guid PipelineExecutionId,
    DateTime StartedAt,
    string? Group);
