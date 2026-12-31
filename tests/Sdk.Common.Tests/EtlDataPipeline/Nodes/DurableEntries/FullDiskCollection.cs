namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     The full-disk tests keep the processor and the disk busy, so they run alone: next to them, tests that measure
///     time would fail.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FullDiskCollection
{
    public const string Name = "FullDisk";
}
