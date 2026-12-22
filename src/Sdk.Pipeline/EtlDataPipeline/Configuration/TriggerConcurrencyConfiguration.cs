namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
///     Keeps the runs of a pipeline, or of a named group of pipelines, apart. Opt-in: without it a trigger starts its
///     runs as if the setting did not exist.
/// </summary>
public record TriggerConcurrencyConfiguration
{
    /// <summary>
    ///     Name shared by pipelines of the tenant whose runs must not overlap, across data flows. Upper and lower case and
    ///     surrounding spaces make no difference. Without it the setting covers the pipeline itself.
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    ///     What a start does while a run it must not overlap with is active: Reject, Wait or Coalesce. Required.
    /// </summary>
    // Nullable, so that a missing value is a deployment error instead of the first member.
    public PipelineRunBusyBehavior? WhenBusy { get; set; }

    /// <summary>
    ///     The longest wait, only with Wait. Default and upper bound depend on the trigger: 30 seconds for an HTTP
    ///     request, 20 seconds for a manual run, otherwise 10 minutes with an upper bound of 20 minutes.
    /// </summary>
    public TimeSpan? MaxWait { get; set; }
}

/// <summary>
///     What a start does while a run it must not overlap with is active.
/// </summary>
public enum PipelineRunBusyBehavior
{
    /// <summary>
    ///     The start is refused.
    /// </summary>
    Reject = 0,

    /// <summary>
    ///     The run starts after the active one, or is refused when the longest wait is over.
    /// </summary>
    Wait = 1,

    /// <summary>
    ///     All starts during an active run become one run after it. Only for scheduled triggers.
    /// </summary>
    Coalesce = 2
}
