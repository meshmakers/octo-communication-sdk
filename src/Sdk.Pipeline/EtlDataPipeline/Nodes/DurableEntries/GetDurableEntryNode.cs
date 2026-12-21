using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Configuration of <c>GetDurableEntry@1</c>: reads the durable entry under the key at <c>keyPath</c> in
///     <c>area</c> and writes its value to <c>targetPath</c>.
/// </summary>
[NodeName("GetDurableEntry", 1)]
public record GetDurableEntryNodeConfiguration : TargetPathNodeConfiguration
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
///     Reads the entry under the key at <c>keyPath</c> in <c>area</c> from the adapter's
///     <see cref="IDurableEntryStore" /> and writes its value to <c>targetPath</c> with the configured write modes.
///     A missing entry writes JSON <c>null</c> to <c>targetPath</c> (the same as an entry stored as null), so a
///     following <c>If@1</c> can test for it. A missing or invalid key and an invalid area fail the node.
/// </summary>
[NodeConfiguration(typeof(GetDurableEntryNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class GetDurableEntryNode(NodeDelegate next, IDurableEntryStore store, IAdapterTenantScope tenantScope)
    : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GetDurableEntryNodeConfiguration>();
        DurableEntryNodeHelper.EnsureDedicatedAdapter(nodeContext, "GetDurableEntry@1", tenantScope);
        DurableEntryNodeHelper.ValidateArea(nodeContext, "GetDurableEntry@1", c.Area);
        var key = DurableEntryNodeHelper.ReadKey(dataContext, nodeContext, "GetDurableEntry@1", c.KeyPath);

        store.TryGet(c.Area, key, out var value);

        dataContext.Set<JsonNode?>(c.TargetPath, value, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }
}
