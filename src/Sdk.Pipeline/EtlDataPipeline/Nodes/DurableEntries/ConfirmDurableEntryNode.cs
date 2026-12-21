using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Configuration of <c>ConfirmDurableEntry@1</c>: confirms (deletes) the durable entry under the key at
///     <c>keyPath</c> in <c>area</c>.
/// </summary>
[NodeName("ConfirmDurableEntry", 1)]
[NodeSchemaStrict]
public record ConfirmDurableEntryNodeConfiguration : NodeConfiguration
{
    /// <summary>
    ///     Name of the area: a letter or underscore, then letters, digits or underscores (at most 60 characters).
    /// </summary>
    [PropertyGroup("Entry", 0)]
    public required string Area { get; set; }

    /// <summary>
    ///     Path of the key in the data context: a non-empty string or a number.
    /// </summary>
    [PropertyGroup("Entry", 1, "jsonpath")]
    public required string KeyPath { get; set; }
}

/// <summary>
///     Confirms the entry under the key at <c>keyPath</c> in <c>area</c> of the adapter's
///     <see cref="IDurableEntryStore" />: the entry is deleted. This is the only way an entry leaves the store, so a
///     pipeline confirms an entry only after its own work with it succeeded. An entry that is already gone is not an
///     error (a confirmation can be repeated). A missing or invalid key, an invalid area and a failed write fail the
///     node; the data context is passed on unchanged.
/// </summary>
[NodeConfiguration(typeof(ConfirmDurableEntryNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class ConfirmDurableEntryNode(NodeDelegate next, IDurableEntryStore store, IAdapterTenantScope tenantScope)
    : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<ConfirmDurableEntryNodeConfiguration>();
        DurableEntryNodeHelper.EnsureDedicatedAdapter(nodeContext, "ConfirmDurableEntry@1", tenantScope);
        DurableEntryNodeHelper.ValidateArea(nodeContext, "ConfirmDurableEntry@1", c.Area);
        var key = DurableEntryNodeHelper.ReadKey(dataContext, nodeContext, "ConfirmDurableEntry@1", c.KeyPath);

        store.Confirm(c.Area, key);

        await next(dataContext, nodeContext);
    }
}
