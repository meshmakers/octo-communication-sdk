namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
///     Declares on a trigger's configuration record that the trigger cannot deal with a refused or ended start yet. A
///     deployment that sets <see cref="TriggerNodeConfiguration.Concurrency" /> on it is refused.
/// </summary>
/// <param name="reason">What would go wrong, a part of a sentence for the author of the pipeline</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NodeConcurrencyNotSupportedAttribute(string reason) : Attribute
{
    /// <summary>
    ///     What would go wrong.
    /// </summary>
    public string Reason { get; } = reason;
}
