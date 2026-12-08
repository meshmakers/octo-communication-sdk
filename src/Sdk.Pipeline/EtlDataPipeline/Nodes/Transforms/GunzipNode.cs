using System.ComponentModel.DataAnnotations;
using System.Text;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using NJsonSchema.Annotations;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Configuration of <c>Gunzip@1</c>: decompresses gzip data (a base64 string) and writes the decoded text or the
/// raw bytes (a base64 string) to <c>targetPath</c>. Exactly one of <c>value</c> and <c>valuePath</c> is set.
/// </summary>
[NodeName("Gunzip", 1)]
[NodeSchemaStrict]
[JsonSchemaProcessor(typeof(GzipNodeSchemaProcessor))]
public record GunzipNodeConfiguration : TargetPathNodeConfiguration
{
    /// <summary>
    /// Path of the compressed value (a base64 string, as written by <c>Gzip@1</c>) in the data context. Either this
    /// or <see cref="Value"/> is required.
    /// </summary>
    [PropertyGroup("Paths", 2, "jsonpath")]
    public string? ValuePath { get; set; }

    /// <summary>
    /// Static compressed value (a base64 string). Either this or <see cref="ValuePath"/> is required.
    /// </summary>
    [PropertyGroup("Options", 0)]
    public string? Value { get; set; }

    /// <summary>
    /// What is written to <c>targetPath</c>: <c>String</c> (default) the text decoded with <see cref="Encoding"/>;
    /// <c>Bytes</c> the decompressed bytes as a base64 string.
    /// </summary>
    [PropertyGroup("Options", 1)]
    public GzipValueType? OutputType { get; set; }

    /// <summary>
    /// Encoding of the text for <c>outputType: String</c>. Default <c>Utf8</c>. Bytes that are not valid in the
    /// encoding fail the node.
    /// </summary>
    [PropertyGroup("Options", 2)]
    public GzipTextEncoding? Encoding { get; set; }

    /// <summary>
    /// Maximum size of the decompressed data in bytes, 1 to 2147483591. Default 67108864 (64 MiB). Larger data
    /// fails the node (protection against decompression bombs).
    /// </summary>
    [PropertyGroup("Options", 3)]
    [Range(1, 2147483591)]
    public long? MaxOutputBytes { get; set; }
}

/// <summary>
/// Decompresses gzip data written by <c>Gzip@1</c> or any standard gzip tool and writes the text or the bytes to
/// <c>targetPath</c>. Fails above <c>maxOutputBytes</c>.
/// </summary>
[NodeConfiguration(typeof(GunzipNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class GunzipNode(NodeDelegate next) : IPipelineNode
{
    private const string NodeName = "Gunzip@1";

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GunzipNodeConfiguration>();
        GzipCodec.ValidateEnum(nodeContext, NodeName, c.OutputType, "outputType");
        GzipCodec.ValidateEnum(nodeContext, NodeName, c.Encoding, "encoding");
        GzipCodec.ValidateTargetPath(nodeContext, NodeName, c.TargetPath);
        var maxOutputBytes = c.MaxOutputBytes ?? GzipCodec.DefaultMaxOutputBytes;
        if (maxOutputBytes is < 1 or > GzipCodec.MaxAllowedOutputBytes)
        {
            throw GzipCodec.Error(nodeContext, NodeName, GzipErrorCodes.InvalidConfiguration,
                $"'maxOutputBytes' is {maxOutputBytes}, allowed is 1 to {GzipCodec.MaxAllowedOutputBytes}.");
        }

        var value = GzipCodec.ReadValue(dataContext, nodeContext, NodeName, c.Value, c.ValuePath);
        var compressed = GzipCodec.FromBase64(nodeContext, NodeName, value);
        var bytes = GzipCodec.Decompress(nodeContext, NodeName, compressed, maxOutputBytes);

        var encoding = c.Encoding ?? GzipTextEncoding.Utf8;
        var result = (c.OutputType ?? GzipValueType.String) == GzipValueType.Bytes
            ? Convert.ToBase64String(bytes)
            : DecodeText(nodeContext, bytes, encoding);

        dataContext.Set(c.TargetPath, result, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext).ConfigureAwait(false);
    }

    private static string DecodeText(INodeContext nodeContext, byte[] bytes, GzipTextEncoding encoding)
    {
        try
        {
            return GzipCodec.GetStrictEncoding(encoding).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw GzipCodec.Error(nodeContext, NodeName, GzipErrorCodes.InvalidText,
                $"cannot decode the data as text with encoding '{encoding}'; use 'outputType: Bytes' for binary data.");
        }
    }
}
