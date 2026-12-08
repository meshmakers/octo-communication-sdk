using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using NJsonSchema;
using NJsonSchema.Annotations;
using NJsonSchema.Generation;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Configuration of <c>Gzip@1</c>: compresses a value with gzip (RFC 1952) and writes the compressed bytes as a
/// base64 string to <c>targetPath</c>. Exactly one of <c>value</c> and <c>valuePath</c> is set.
/// </summary>
[NodeName("Gzip", 1)]
[NodeSchemaStrict]
[JsonSchemaProcessor(typeof(GzipNodeSchemaProcessor))]
public record GzipNodeConfiguration : TargetPathNodeConfiguration
{
    /// <summary>
    /// Path of the value to compress in the data context. A string is compressed as text; any other value (number,
    /// boolean, object, array) as its compact JSON text. With <c>inputType: Bytes</c> the value must be a base64
    /// string. Either this or <see cref="Value"/> is required.
    /// </summary>
    [PropertyGroup("Paths", 2, "jsonpath")]
    public string? ValuePath { get; set; }

    /// <summary>
    /// Static value to compress. Either this or <see cref="ValuePath"/> is required.
    /// </summary>
    [PropertyGroup("Options", 0)]
    public string? Value { get; set; }

    /// <summary>
    /// How the input value is read: <c>String</c> (default) encodes the text with <see cref="Encoding"/>;
    /// <c>Bytes</c> decodes a base64 string and compresses the bytes.
    /// </summary>
    [PropertyGroup("Options", 1)]
    public GzipValueType? InputType { get; set; }

    /// <summary>
    /// Encoding of the text for <c>inputType: String</c>. Default <c>Utf8</c>. A character the encoding cannot
    /// represent fails the node.
    /// </summary>
    [PropertyGroup("Options", 2)]
    public GzipTextEncoding? Encoding { get; set; }

    /// <summary>
    /// Compression level. Default <c>Optimal</c>.
    /// </summary>
    [PropertyGroup("Options", 3)]
    public GzipCompressionLevel? CompressionLevel { get; set; }
}

/// <summary>
/// Requires exactly one of <c>value</c> (a string) and <c>valuePath</c> (a non-blank string), and requires
/// <c>targetPath</c> below the root (not <c>$</c>), in the schema of <c>Gzip@1</c> and <c>Gunzip@1</c>.
/// </summary>
public sealed class GzipNodeSchemaProcessor : ISchemaProcessor
{
    /// <inheritdoc />
    public void Process(SchemaProcessorContext context)
    {
        if (context.ContextualType.Type != typeof(GzipNodeConfiguration) &&
            context.ContextualType.Type != typeof(GunzipNodeConfiguration))
        {
            return;
        }

        var withValue = new JsonSchema();
        withValue.RequiredProperties.Add("value");
        withValue.Properties["value"] = new JsonSchemaProperty { Type = JsonObjectType.String };
        withValue.Not = new JsonSchema();
        withValue.Not.RequiredProperties.Add("valuePath");

        var withValuePath = new JsonSchema();
        withValuePath.RequiredProperties.Add("valuePath");
        withValuePath.Properties["valuePath"] = new JsonSchemaProperty
            { Type = JsonObjectType.String, MinLength = 1, Pattern = @"\S" };
        withValuePath.Not = new JsonSchema();
        withValuePath.Not.RequiredProperties.Add("value");

        context.Schema.OneOf.Add(withValue);
        context.Schema.OneOf.Add(withValuePath);

        if (!context.Schema.RequiredProperties.Contains("targetPath"))
        {
            context.Schema.RequiredProperties.Add("targetPath");
        }

        if (context.Schema.Properties.TryGetValue("targetPath", out var targetPath))
        {
            // Below the root: "$" would replace the whole data context with the result. No lookaround in the
            // pattern: the controller compiles schema patterns with RegexOptions.NonBacktracking, which rejects
            // lookarounds and then cannot evaluate the schema at all. " $ " is caught by the node at run time.
            targetPath.MinLength = 1;
            targetPath.Pattern = @"\S";
            targetPath.Not = new JsonSchema();
            targetPath.Not.Enumeration.Add("$");
        }
    }
}

/// <summary>
/// Compresses a value with gzip (RFC 1952) and writes the compressed bytes as a base64 string to
/// <c>targetPath</c>. <c>Gunzip@1</c> restores the value byte-exact.
/// </summary>
[NodeConfiguration(typeof(GzipNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class GzipNode(NodeDelegate next) : IPipelineNode
{
    private const string NodeName = "Gzip@1";

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GzipNodeConfiguration>();
        GzipCodec.ValidateEnum(nodeContext, NodeName, c.InputType, "inputType");
        GzipCodec.ValidateEnum(nodeContext, NodeName, c.Encoding, "encoding");
        GzipCodec.ValidateEnum(nodeContext, NodeName, c.CompressionLevel, "compressionLevel");
        GzipCodec.ValidateTargetPath(nodeContext, NodeName, c.TargetPath);

        var value = GzipCodec.ReadValue(dataContext, nodeContext, NodeName, c.Value, c.ValuePath);
        var input = (c.InputType ?? GzipValueType.String) == GzipValueType.Bytes
            ? GzipCodec.FromBase64(nodeContext, NodeName, value)
            : EncodeText(nodeContext, value, c.Encoding ?? GzipTextEncoding.Utf8);

        var compressed = GzipCodec.Compress(input,
            GzipCodec.ToCompressionLevel(c.CompressionLevel ?? GzipCompressionLevel.Optimal));

        dataContext.Set(c.TargetPath, Convert.ToBase64String(compressed), c.DocumentMode, c.TargetValueKind,
            c.TargetValueWriteMode);

        await next(dataContext, nodeContext).ConfigureAwait(false);
    }

    private static byte[] EncodeText(INodeContext nodeContext, JsonNode value, GzipTextEncoding encoding)
    {
        var text = value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var s)
            ? s
            : value.ToJsonString();
        try
        {
            return GzipCodec.GetStrictEncoding(encoding).GetBytes(text);
        }
        catch (System.Text.EncoderFallbackException)
        {
            throw GzipCodec.Error(nodeContext, NodeName, GzipErrorCodes.InvalidText,
                $"cannot encode the text with encoding '{encoding}': it contains characters the encoding cannot represent.");
        }
    }
}
