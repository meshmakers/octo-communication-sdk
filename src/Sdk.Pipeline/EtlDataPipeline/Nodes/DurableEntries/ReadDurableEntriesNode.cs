using System.Globalization;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Configuration of <c>ReadDurableEntries@1</c>: reads up to <c>maxCount</c> entries of <c>area</c>, oldest first,
///     and writes them to <c>targetPath</c> as an array of <c>{ "key": …, "value": … }</c>.
/// </summary>
[NodeName("ReadDurableEntries", 1)]
[NodeSchemaStrict]
public record ReadDurableEntriesNodeConfiguration : TargetPathNodeConfiguration
{
    /// <summary>
    ///     Default of <see cref="MaxCount" />.
    /// </summary>
    public const int DefaultMaxCount = 100;

    /// <summary>
    ///     Name of the area: a letter or underscore, then letters, digits or underscores (at most 60 characters).
    /// </summary>
    [PropertyGroup("Entry", 0)]
    public required string Area { get; set; }

    /// <summary>
    ///     Maximum number of entries to read, at least 1. Defaults to 100.
    /// </summary>
    [PropertyGroup("Entry", 1)]
    public int? MaxCount { get; set; }
}

/// <summary>
///     Reads up to <c>maxCount</c> entries of <c>area</c> from the adapter's <see cref="IDurableEntryStore" />, in the
///     order they were first written, and writes them to <c>targetPath</c> as an array of
///     <c>{ "key": "…", "value": … }</c> with the configured write modes; an empty area writes an empty array.
///     Reading removes nothing: an entry stays until <c>ConfirmDurableEntry@1</c> confirms it, so entries that a run
///     read but did not confirm are read again by the next run. An invalid area or <c>maxCount</c> fails the node.
/// </summary>
[NodeConfiguration(typeof(ReadDurableEntriesNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class ReadDurableEntriesNode(NodeDelegate next, IDurableEntryStore store, IAdapterTenantScope tenantScope)
    : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<ReadDurableEntriesNodeConfiguration>();
        DurableEntryNodeHelper.EnsureDedicatedAdapter(nodeContext, "ReadDurableEntries@1", tenantScope);
        DurableEntryNodeHelper.ValidateArea(nodeContext, "ReadDurableEntries@1", c.Area);

        var maxCount = c.MaxCount ?? ReadDurableEntriesNodeConfiguration.DefaultMaxCount;
        if (maxCount < 1)
        {
            throw new PipelineConfigurationException(string.Format(CultureInfo.InvariantCulture,
                "[{0}]: ReadDurableEntries@1 needs a maxCount of at least 1, got {1}.", nodeContext.NodePath,
                maxCount));
        }

        var result = new JsonArray();
        foreach (var entry in store.Read(c.Area, maxCount))
        {
            result.Add(new JsonObject { ["key"] = entry.Key, ["value"] = entry.Value });
        }

        dataContext.Set<JsonNode?>(c.TargetPath, result, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }
}
