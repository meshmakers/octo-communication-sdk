using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
/// Options for executing a pipeline
/// </summary>
public class ExecutePipelineOptions(DateTime transactionStartedDateTime)
{
    /// <summary>
    /// Gets or sets the date and time when the transaction started
    /// </summary>
    public DateTime TransactionStartedDateTime { get; } = transactionStartedDateTime;

    /// <summary>
    /// Gets or sets the date and time when the transaction started
    /// </summary>
    public DateTime? ExternalReceivedDateTime { get; set; }

    /// <summary>
    /// Gets or sets the trigger type that initiated this execution
    /// </summary>
    public PipelineTriggerType TriggerType { get; set; } = PipelineTriggerType.Event;

    /// <summary>
    /// Gets or sets optional input data for debugging (will be truncated if too long)
    /// </summary>
    public string? InputData { get; set; }

    /// <summary>
    /// When true, the orchestrator runs the pipeline with
    /// <c>IPipelineExecutionMode.IsDryRun=true</c> so retrofitted Load nodes
    /// suppress their real sink and record a "would-have-written" intent on
    /// the debug stream (M4-B.2). Default false preserves classic semantics.
    /// </summary>
    public bool IsDryRun { get; set; }

    /// <summary>
    /// Gets or sets the authenticated caller of the trigger, verified by the trigger's own
    /// authorization (AB#4975). Null for anonymous and internal triggers.
    /// </summary>
    public VerifiedPrincipal? VerifiedPrincipal { get; set; }

    /// <summary>
    /// Gets or sets the <b>raw access token</b> the caller presented to the trigger, for nodes that
    /// have to act as the caller against another service — the delegation ("on-behalf-of") grant
    /// needs it as <c>subject_token</c> (AB#5026 / AB#5031). Null for anonymous and internal
    /// triggers, and for triggers that do not carry a credential.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Deliberately NOT on <see cref="VerifiedPrincipal" />.</b> That record is a slim,
    ///         token-free value object precisely because the trigger writes a projection of it into
    ///         the pipeline data root, which is echoed back in the HTTP response, persistable by
    ///         <c>SetPipelineExecutionResult@1</c> and visible in the Studio debug panel. Putting a
    ///         bearer token on it would leak the caller's credential into every one of those places.
    ///     </para>
    ///     <para>
    ///         <b>Deliberately NOT in the data context either</b>, for the same reason, and
    ///         deliberately not in <c>IEtlContext.Properties</c>: that dictionary is the pipeline
    ///         registration's own dictionary and is therefore shared across <b>all runs</b> of the
    ///         pipeline — one user's token would still be sitting there for the next user's request.
    ///         This property is a per-execution side channel: it travels from the trigger to the ETL
    ///         context of exactly this execution and nowhere else.
    ///     </para>
    /// </remarks>
    public string? CallerAccessToken { get; set; }

    /// <summary>
    /// Gets or sets the <b>effective trust</b> of the verified caller (AB#5126) — the
    /// <c>min(enrollment, message)</c> the trigger's directory resolution produced, or
    /// <see cref="CallerTrustLevel.None" /> for an anonymous / unresolved sender. Carried onto the
    /// ETL context so a node can demand a minimum before it acts as the caller.
    /// </summary>
    public CallerTrustLevel CallerTrust { get; set; } = CallerTrustLevel.None;

    /// <summary>
    /// Gets or sets the marker that tells the executor this run was started by the invocation of a
    /// Construction Kit method (AB#7459, Feature AB#6884 F3.7). Null for every run that was not started
    /// by a method invocation.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Transport-only side channel.</b> It travels from the trigger to the ETL context of exactly
    ///         this execution and is consumed by the mesh adapter's generic-create guard, which lets the
    ///         replacing method's own pipeline run insert entities of a type whose method
    ///         <c>replacesGenericCreate</c>. It is neither a credential nor a proof; nodes must not treat it
    ///         as an identity.
    ///     </para>
    ///     <para>
    ///         <b>Independent of the caller binding.</b> <c>FromExecutePipelineCommand</c> copies it from
    ///         the request unconditionally — for every <c>CallerBindingMode</c> and whatever the caller
    ///         resolution outcome — and does <b>not</b> route it through
    ///         <c>ExecuteCommandCallerCarryThrough</c>. Like <see cref="CallerAccessToken" /> it is not part
    ///         of the data context and not of <c>IEtlContext.Properties</c> (shared across all runs).
    ///     </para>
    /// </remarks>
    public ExecutePipelineMethodInvocation? MethodInvocation { get; set; }

    /// <summary>
    /// Ends the wait of a start that waits for its turn, see <see cref="IPipelineRunGuard" />. The start is then refused
    /// with <see cref="PipelineRunRefusal.WaitCancelled" /> and the trigger that set the token deals with it. A run that
    /// has started is not affected, and neither is a start without the <c>concurrency</c> setting. A trigger that sets
    /// neither this token nor <see cref="IsSameTrigger" /> does not care for its waiting starts: they end when its pipeline
    /// is deployed again, and are reported as failed executions.
    /// </summary>
    public CancellationToken StartCancellation { get; set; }

    /// <summary>
    /// Set by a trigger whose waiting start keeps its place when the pipeline is deployed again. Tells whether a trigger of
    /// the new definition is the one the start came from; the start then runs with the new definition and its
    /// <c>concurrency</c> setting. Without a match it is refused with <see cref="PipelineRunRefusal.TriggerGone" />. Null
    /// when the trigger ends its waiting starts itself, see <see cref="StartCancellation" />.
    /// </summary>
    public Func<ITriggerNodeConfiguration, bool>? IsSameTrigger { get; set; }

    /// <summary>
    /// The pipeline whose run waits for the result of this one, null when no run does. A start that would wait for a run
    /// which waits for it is refused at once.
    /// </summary>
    public RtEntityId? CallingPipeline { get; set; }

    /// <summary>
    /// Whether the trigger tells its caller when the start is refused. If not (default), a refused start is reported as
    /// a failed execution, so that it is not lost silently.
    /// </summary>
    public bool RefusalIsAnswered { get; set; }
}
