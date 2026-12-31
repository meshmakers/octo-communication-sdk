namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
///     Implemented by a trigger configuration that has the older opt-out <c>allowConcurrentExecution</c>. Together with
///     <see cref="TriggerNodeConfiguration.Concurrency" /> it is a contradiction and refused at deployment.
/// </summary>
public interface IAllowConcurrentExecutionConfiguration
{
    /// <summary>
    ///     Whether runs of this trigger may overlap.
    /// </summary>
    bool AllowConcurrentExecution { get; }
}
