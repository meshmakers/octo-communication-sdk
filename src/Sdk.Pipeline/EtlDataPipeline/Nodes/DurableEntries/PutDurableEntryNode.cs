using System.Globalization;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Configuration of <c>PutDurableEntry@1</c>: writes the value at <c>path</c> as a durable entry under the key at
///     <c>keyPath</c> in <c>area</c>.
/// </summary>
[NodeName("PutDurableEntry", 1)]
public record PutDurableEntryNodeConfiguration : PathNodeConfiguration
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
///     Writes the value at <c>path</c> (an object, array or scalar; JSON <c>null</c> is stored as null) into the
///     adapter's <see cref="IDurableEntryStore" /> under the key at <c>keyPath</c> in <c>area</c>, replacing an entry
///     with the same key. A missing value or key, an invalid key or area and a failed write fail the node; the data
///     context is passed on unchanged.
/// </summary>
[NodeConfiguration(typeof(PutDurableEntryNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class PutDurableEntryNode(NodeDelegate next, IDurableEntryStore store, IAdapterTenantScope tenantScope)
    : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<PutDurableEntryNodeConfiguration>();
        DurableEntryNodeHelper.EnsureDedicatedAdapter(nodeContext, "PutDurableEntry@1", tenantScope);
        DurableEntryNodeHelper.ValidateArea(nodeContext, "PutDurableEntry@1", c.Area);
        var key = DurableEntryNodeHelper.ReadKey(dataContext, nodeContext, "PutDurableEntry@1", c.KeyPath);

        if (!dataContext.Exists(c.Path))
        {
            throw new PipelineExecutionException(
                $"[{nodeContext.NodePath}]: PutDurableEntry@1 found no value at path '{c.Path}'.");
        }

        store.Put(c.Area, key, dataContext.Get<JsonNode>(c.Path));

        await next(dataContext, nodeContext);
    }
}

/// <summary>
///     Shared checks of the durable entry nodes.
/// </summary>
internal static class DurableEntryNodeHelper
{
    /// <summary>
    ///     The durable entry store is one file per process with no tenant in its keys, so it serves only a dedicated
    ///     adapter. On a pool member, which runs pipelines of several tenants one lease at a time, the nodes refuse to
    ///     run: tenants would otherwise read and confirm each other's entries.
    /// </summary>
    public static void EnsureDedicatedAdapter(INodeContext nodeContext, string nodeName,
        IAdapterTenantScope tenantScope)
    {
        if (tenantScope.IsPoolMember)
        {
            throw new PipelineConfigurationException(
                $"[{nodeContext.NodePath}]: {nodeName} runs only on a dedicated adapter; this adapter is a pool member "
                + "that serves several tenants, and the durable entry store is not separated by tenant.");
        }
    }

    public static void ValidateArea(INodeContext nodeContext, string nodeName, string area)
    {
        try
        {
            LiteDbDurableEntryStore.ValidateArea(area);
        }
        catch (ArgumentException e)
        {
            throw new PipelineConfigurationException($"[{nodeContext.NodePath}]: {nodeName}: {e.Message}", e);
        }
    }

    /// <summary>
    ///     Reads the key at <paramref name="keyPath" />: a non-empty string, or a number in its JSON text form.
    /// </summary>
    public static string ReadKey(IDataContext dataContext, INodeContext nodeContext, string nodeName, string keyPath)
    {
        var key = dataContext.GetKind(keyPath) switch
        {
            DataKind.String => dataContext.Get<string>(keyPath),
            DataKind.Number => dataContext.Get<JsonNode>(keyPath)?.ToJsonString(),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new PipelineExecutionException(string.Format(CultureInfo.InvariantCulture,
                "[{0}]: {1} needs a non-empty string or a number as key at keyPath '{2}'.",
                nodeContext.NodePath, nodeName, keyPath));
        }

        return key;
    }
}
