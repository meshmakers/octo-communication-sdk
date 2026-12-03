using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.JsonPath;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Configuration for sorting the items of an array by one or more keys.
/// </summary>
[NodeName("Sort", 1)]
[NodeSchemaStrict]
public record SortNodeConfiguration : SourceTargetPathNodeConfiguration
{
    /// <summary>
    /// Sort keys in order of priority: the second key orders items whose first key is equal, and so on.
    /// At least one key is required.
    /// </summary>
    [PropertyGroup("Options", 0)]
    [MinLength(1)]
    public required List<SortKey> Keys { get; init; }
}

/// <summary>
/// One sort key of <c>Sort@1</c>.
/// </summary>
public record SortKey
{
    /// <summary>
    /// JSONPath to the key value, relative to the array item; <c>$</c> is the item itself (arrays of
    /// simple values).
    /// </summary>
    [MinLength(1)]
    public required string KeyPath { get; init; }

    /// <summary>
    /// Sort direction of this key: <c>Ascending</c> (default) or <c>Descending</c>.
    /// </summary>
    public SortDirection? Direction { get; init; }
}

/// <summary>
/// Sort direction of a <c>Sort@1</c> key.
/// </summary>
public enum SortDirection
{
    /// <summary>Smallest value first.</summary>
    Ascending = 0,

    /// <summary>Largest value first.</summary>
    Descending = 1
}

/// <summary>
/// Sorts the items of an array by one or more keys (stable: items with equal keys keep their input
/// order). Numbers compare numerically, strings ordinal, ISO 8601 date-time strings chronologically.
/// Values of different types are ordered by type: numbers, strings, objects, arrays, booleans,
/// date-times (reversed for a descending key). Null and missing keys come last in both directions.
/// A missing or null array leaves the target untouched; any other non-array value fails the node.
/// </summary>
[NodeConfiguration(typeof(SortNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class SortNode(NodeDelegate next) : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<SortNodeConfiguration>();
        var keys = Validate(c, nodeContext);

        var kind = dataContext.GetKind(c.Path);
        if (kind is DataKind.Undefined or DataKind.Null)
        {
            await next(dataContext, nodeContext);
            return;
        }

        if (kind != DataKind.Array)
        {
            throw PipelineExecutionException.PathMustBeArray(nodeContext.NodePath, nameof(c.Path), c.Path);
        }

        var sourceArray = dataContext.Get<JsonArray>(c.Path) ?? new JsonArray();
        var items = sourceArray.Select(i => i?.DeepClone()).ToList();
        var sortValues = items
            .Select(item => keys.Select(k => SortValue.From(JsonNodePath.Select(item, k.KeyPath))).ToArray())
            .ToArray();
        var directions = keys.Select(k => k.Direction ?? SortDirection.Ascending).ToArray();

        var resultArray = new JsonArray();
        foreach (var index in Enumerable.Range(0, items.Count)
                     .OrderBy(i => i, new IndexComparer(sortValues, directions)))
        {
            resultArray.Add(items[index]);
        }

        dataContext.Set(c.TargetPath, resultArray, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }

    private static List<SortKey> Validate(SortNodeConfiguration c, INodeContext nodeContext)
    {
        if (c.Keys is not { Count: > 0 })
        {
            throw new PipelineConfigurationException(
                $"[{nodeContext.NodePath}]: Sort@1 needs at least one entry in 'keys'.");
        }

        foreach (var key in c.Keys)
        {
            if (key is null || string.IsNullOrWhiteSpace(key.KeyPath))
            {
                throw new PipelineConfigurationException(
                    $"[{nodeContext.NodePath}]: Sort@1 needs a 'keyPath' for every key.");
            }

            if (key.Direction is { } direction && !Enum.IsDefined(direction))
            {
                throw new PipelineConfigurationException(
                    $"[{nodeContext.NodePath}]: Sort@1 'direction' must be Ascending or Descending.");
            }
        }

        return c.Keys;
    }

    private sealed class IndexComparer(SortValue[][] values, SortDirection[] directions) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            for (var k = 0; k < directions.Length; k++)
            {
                var result = SortValue.Compare(values[x][k], values[y][k], directions[k]);
                if (result != 0)
                {
                    return result;
                }
            }

            return 0;
        }
    }

    private enum TypeRank
    {
        Number = 0,
        String = 1,
        Object = 2,
        Array = 3,
        Boolean = 4,
        DateTime = 5,
        Missing = 6
    }

    private readonly record struct SortValue(TypeRank Rank, decimal? Decimal, double Double, string? Text, long Ticks)
    {
        public static SortValue From(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    return new SortValue(TypeRank.Missing, null, 0, null, 0);
                case JsonObject:
                    return new SortValue(TypeRank.Object, null, 0, null, 0);
                case JsonArray:
                    return new SortValue(TypeRank.Array, null, 0, null, 0);
            }

            var element = node is JsonValue jv && jv.TryGetValue<JsonElement>(out var e)
                ? e
                : JsonSerializer.SerializeToElement(node);

            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    return new SortValue(TypeRank.Number,
                        element.TryGetDecimal(out var d) ? d : null, element.GetDouble(), null, 0);
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return new SortValue(TypeRank.Boolean, null, 0, null, element.GetBoolean() ? 1 : 0);
                case JsonValueKind.String:
                    return TryGetUtcTicks(element, out var ticks)
                        ? new SortValue(TypeRank.DateTime, null, 0, null, ticks)
                        : new SortValue(TypeRank.String, null, 0, element.GetString(), 0);
                default:
                    return new SortValue(TypeRank.Missing, null, 0, null, 0);
            }
        }

        private static bool TryGetUtcTicks(JsonElement element, out long ticks)
        {
            ticks = 0;
            if (!element.TryGetDateTime(out var dateTime))
            {
                return false;
            }

            if (dateTime.Kind == DateTimeKind.Local)
            {
                if (!element.TryGetDateTimeOffset(out var offset))
                {
                    return false;
                }

                ticks = offset.UtcTicks;
                return true;
            }

            ticks = dateTime.Ticks;
            return true;
        }

        public static int Compare(SortValue a, SortValue b, SortDirection direction)
        {
            if (a.Rank == TypeRank.Missing || b.Rank == TypeRank.Missing)
            {
                return a.Rank == b.Rank ? 0 : a.Rank == TypeRank.Missing ? 1 : -1;
            }

            var result = a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : CompareSameRank(a, b);
            return direction == SortDirection.Descending ? -result : result;
        }

        private static int CompareSameRank(SortValue a, SortValue b)
        {
            return a.Rank switch
            {
                TypeRank.Number => a.Decimal is { } da && b.Decimal is { } db && da.CompareTo(db) is var byDecimal
                                   && byDecimal != 0
                    ? byDecimal
                    : a.Double.CompareTo(b.Double),
                TypeRank.String => string.CompareOrdinal(a.Text, b.Text),
                TypeRank.Boolean or TypeRank.DateTime => a.Ticks.CompareTo(b.Ticks),
                _ => 0
            };
        }
    }
}
