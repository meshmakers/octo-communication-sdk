using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using NJsonSchema;
using NJsonSchema.Annotations;
using NJsonSchema.Generation;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms.Aggregations;

/// <summary>
/// Configuration for counting the items of an array.
/// </summary>
[NodeName("Count", 1)]
[NodeSchemaStrict]
[JsonSchemaProcessor(typeof(CountNodeSchemaProcessor))]
public record CountNodeConfiguration : SourceTargetPathNodeConfiguration
{
    /// <summary>
    /// Leaves <see cref="TargetPathNodeConfiguration.TargetPath" /> unset instead of the inherited <c>$</c>, so a
    /// definition without <c>targetPath</c> fails the node instead of replacing the whole document with the count
    /// (also where the deploy-time schema validation is off). An explicit <c>$</c> is still allowed.
    /// </summary>
    public CountNodeConfiguration()
    {
        TargetPath = null!;
    }
}

/// <summary>
/// Requires a <c>targetPath</c> with at least one non-whitespace character in the schema of <c>Count@1</c>.
/// </summary>
public sealed class CountNodeSchemaProcessor : ISchemaProcessor
{
    /// <inheritdoc />
    public void Process(SchemaProcessorContext context)
    {
        if (context.ContextualType.Type != typeof(CountNodeConfiguration))
        {
            return;
        }

        var withTargetPath = new JsonSchema();
        withTargetPath.RequiredProperties.Add("targetPath");
        withTargetPath.Properties["targetPath"] = new JsonSchemaProperty
        {
            Type = JsonObjectType.String, MinLength = 1, Pattern = @"\S"
        };

        context.Schema.AllOf.Add(withTargetPath);
    }
}

/// <summary>
/// Writes the number of items of the array at <c>path</c> to <c>targetPath</c> as an integer.
/// An empty array, a missing path and a null value count 0; any other non-array value fails the node.
/// With Append or Prepend, a target that holds a value other than an array fails the node, naming its path.
/// Merge always fails the node with a configuration error, before anything is written.
/// </summary>
[NodeConfiguration(typeof(CountNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class CountNode(NodeDelegate next) : IPipelineNode
{
    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<CountNodeConfiguration>();
        if (string.IsNullOrWhiteSpace(c.TargetPath))
        {
            throw new PipelineConfigurationException(
                $"[{nodeContext.NodePath}]: Count@1 needs a 'targetPath'.");
        }

        if (c.TargetValueWriteMode == TargetValueWriteModes.Merge)
        {
            throw new PipelineConfigurationException(
                $"[{nodeContext.NodePath}]: Count@1 cannot write to targetPath '{c.TargetPath}' with targetValueWriteMode 'Merge': a count is never an object.");
        }

        var count = dataContext.GetKind(c.Path) switch
        {
            DataKind.Undefined or DataKind.Null => 0,
            DataKind.Array => dataContext.Length(c.Path),
            _ => throw PipelineExecutionException.PathMustBeArray(nodeContext.NodePath, nameof(c.Path), c.Path)
        };

        // Append/Prepend add to an array; the data context fails a non-array target without the node path.
        // Not for the root (always replaced) or documentMode Replace (the document is cleared first).
        if (c.TargetValueWriteMode is TargetValueWriteModes.Append or TargetValueWriteModes.Prepend
            && c.DocumentMode != DocumentModes.Replace
            && c.TargetPath != "$"
            && dataContext.GetKind(c.TargetPath) is not (DataKind.Undefined or DataKind.Null or DataKind.Array))
        {
            throw PipelineExecutionException.PathMustBeArray(nodeContext.NodePath, nameof(c.TargetPath), c.TargetPath);
        }

        dataContext.Set(c.TargetPath, count, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }
}
