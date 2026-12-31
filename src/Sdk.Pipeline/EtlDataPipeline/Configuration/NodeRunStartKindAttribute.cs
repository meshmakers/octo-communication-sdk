namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
///     Declares on a trigger's configuration record how its runs come about. It decides how long a start may wait and
///     whether starts may be coalesced (see <see cref="TriggerConcurrencyConfiguration" />). A trigger without the
///     attribute is <see cref="PipelineRunStartKind.Event" />.
/// </summary>
/// <param name="kind">How the runs come about</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NodeRunStartKindAttribute(PipelineRunStartKind kind) : Attribute
{
    /// <summary>
    ///     How the runs come about.
    /// </summary>
    public PipelineRunStartKind Kind { get; } = kind;
}

/// <summary>
///     How a run comes about.
/// </summary>
public enum PipelineRunStartKind
{
    /// <summary>
    ///     Something happened, nobody waits for the run.
    /// </summary>
    Event = 0,

    /// <summary>
    ///     An HTTP caller waits for the response.
    /// </summary>
    HttpRequest = 1,

    /// <summary>
    ///     A person or an API waits for the start.
    /// </summary>
    Manual = 2,

    /// <summary>
    ///     A schedule is due. The start carries no input, so several of them can become one.
    /// </summary>
    Scheduled = 3
}
