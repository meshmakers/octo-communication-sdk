using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using NJsonSchema;
using NJsonSchema.Annotations;
using NJsonSchema.Generation;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Configuration for keeping the first items of an array, optionally after skipping some.
/// </summary>
[NodeName("Take", 1)]
[NodeSchemaStrict]
[JsonSchemaProcessor(typeof(TakeNodeSchemaProcessor))]
public record TakeNodeConfiguration : SourceTargetPathNodeConfiguration
{
    /// <summary>
    /// Number of items to keep (static value). Used when <see cref="CountPath"/> is not set; 0 or less
    /// gives an empty array. Either this or <see cref="CountPath"/> is required.
    /// </summary>
    [PropertyGroup("Options", 0)]
    public int? Count { get; set; }

    /// <summary>
    /// JSON path to the number of items to keep in the data context; takes precedence over
    /// <see cref="Count"/> when set. The value must be a non-negative integer.
    /// </summary>
    [PropertyGroup("Paths", 2, "jsonpath")]
    public string? CountPath { get; set; }

    /// <summary>
    /// Number of items to skip before taking (static value, default 0). Used when <see cref="SkipPath"/>
    /// is not set; 0 or less skips nothing.
    /// </summary>
    [PropertyGroup("Options", 1)]
    public int? Skip { get; set; }

    /// <summary>
    /// JSON path to the number of items to skip in the data context; takes precedence over
    /// <see cref="Skip"/> when set. The value must be a non-negative integer.
    /// </summary>
    [PropertyGroup("Paths", 3, "jsonpath")]
    public string? SkipPath { get; set; }
}

/// <summary>
/// Requires <c>count</c> (an integer) or <c>countPath</c> (a non-empty string) in the schema of <c>Take@1</c>.
/// </summary>
public sealed class TakeNodeSchemaProcessor : ISchemaProcessor
{
    /// <inheritdoc />
    public void Process(SchemaProcessorContext context)
    {
        if (context.ContextualType.Type != typeof(TakeNodeConfiguration))
        {
            return;
        }

        var withCount = new JsonSchema();
        withCount.RequiredProperties.Add("count");
        withCount.Properties["count"] = new JsonSchemaProperty { Type = JsonObjectType.Integer };

        var withCountPath = new JsonSchema();
        withCountPath.RequiredProperties.Add("countPath");
        withCountPath.Properties["countPath"] = new JsonSchemaProperty { Type = JsonObjectType.String, MinLength = 1 };

        context.Schema.AnyOf.Add(withCount);
        context.Schema.AnyOf.Add(withCountPath);
    }
}

/// <summary>
/// Keeps the first <c>count</c> items of an array after skipping <c>skip</c> items, in input order.
/// A missing or null array leaves the target untouched; any other non-array value fails the node.
/// </summary>
[NodeConfiguration(typeof(TakeNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class TakeNode(NodeDelegate next) : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<TakeNodeConfiguration>();
        if (string.IsNullOrWhiteSpace(c.CountPath) && c.Count is null)
        {
            throw new PipelineConfigurationException(
                $"[{nodeContext.NodePath}]: Take@1 needs 'count' or 'countPath'.");
        }

        var count = ResolveNumber(dataContext, nodeContext, c.CountPath, nameof(c.CountPath), c.Count);
        var skip = ResolveNumber(dataContext, nodeContext, c.SkipPath, nameof(c.SkipPath), c.Skip);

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
        var resultArray = new JsonArray();
        foreach (var item in sourceArray.Skip(Math.Max(skip, 0)).Take(Math.Max(count, 0)))
        {
            resultArray.Add(item?.DeepClone());
        }

        dataContext.Set(c.TargetPath, resultArray, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }

    private static int ResolveNumber(IDataContext dataContext, INodeContext nodeContext, string? path,
        string propertyName, int? staticValue)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return staticValue ?? 0;
        }

        decimal? value = dataContext.GetKind(path) == DataKind.Number ? dataContext.Get<decimal?>(path) : null;
        if (value is not { } number || number != decimal.Truncate(number) || number < 0 || number > int.MaxValue)
        {
            throw new PipelineExecutionException(
                $"[{nodeContext.NodePath}]: Take@1 '{JsonCamelCase(propertyName)}' '{path}' must point to a " +
                "non-negative integer.");
        }

        return (int)number;
    }

    private static string JsonCamelCase(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
