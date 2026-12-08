using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Compression level of <c>Gzip@1</c>.
/// </summary>
public enum GzipCompressionLevel
{
    /// <summary>Balance between speed and size (default).</summary>
    Optimal = 0,

    /// <summary>Fastest compression, larger output.</summary>
    Fastest = 1,

    /// <summary>Smallest output, slowest compression.</summary>
    SmallestSize = 2,
}

/// <summary>
/// Text encoding used by <c>Gzip@1</c> to turn a string into bytes and by <c>Gunzip@1</c> to turn bytes back into a
/// string. Characters the encoding cannot represent, and bytes that are not valid in it, fail the node instead of
/// being replaced, so a round trip is either exact or an error.
/// </summary>
public enum GzipTextEncoding
{
    /// <summary>UTF-8 without byte order mark (default).</summary>
    Utf8 = 0,

    /// <summary>UTF-16 little endian without byte order mark.</summary>
    Utf16 = 1,

    /// <summary>UTF-16 big endian without byte order mark.</summary>
    Utf16BigEndian = 2,

    /// <summary>UTF-32 little endian without byte order mark.</summary>
    Utf32 = 3,

    /// <summary>7-bit US-ASCII.</summary>
    Ascii = 4,

    /// <summary>ISO-8859-1 (Latin-1).</summary>
    Latin1 = 5,
}

/// <summary>
/// How a value is interpreted: as text, or as bytes in the SDK's byte representation (a base64 string).
/// </summary>
public enum GzipValueType
{
    /// <summary>Text, encoded or decoded with the configured encoding.</summary>
    String = 0,

    /// <summary>Bytes, represented as a base64 string in the data context.</summary>
    Bytes = 1,
}

/// <summary>
/// Stable error codes of <c>Gzip@1</c> and <c>Gunzip@1</c>. Every error message has the form
/// <c>[&lt;node path&gt;]: &lt;code&gt;: &lt;message&gt;</c>; messages never contain the payload.
/// </summary>
public static class GzipErrorCodes
{
    /// <summary>The configuration is invalid (both or neither of value and valuePath, no targetPath or the root
    /// <c>$</c>, an unknown enum value, a maxOutputBytes outside 1..536870912).</summary>
    public const string InvalidConfiguration = "COMPRESSION_INVALID_CONFIGURATION";

    /// <summary>The value at valuePath is missing or null, or the static value is null.</summary>
    public const string ValueNotSet = "COMPRESSION_VALUE_NOT_SET";

    /// <summary>The value has the wrong type or is not valid base64 where bytes are expected.</summary>
    public const string InvalidInput = "COMPRESSION_INVALID_INPUT";

    /// <summary>The bytes are not valid gzip data (no gzip header, corrupt, truncated, wrong checksum).</summary>
    public const string InvalidGzipData = "COMPRESSION_INVALID_GZIP_DATA";

    /// <summary>The decompressed data is larger than maxOutputBytes.</summary>
    public const string OutputTooLarge = "COMPRESSION_OUTPUT_TOO_LARGE";

    /// <summary>The text cannot be represented in the encoding, or the bytes are not valid in it.</summary>
    public const string InvalidText = "COMPRESSION_INVALID_TEXT";
}

/// <summary>
/// Shared gzip, encoding and value handling of <c>Gzip@1</c> and <c>Gunzip@1</c>.
/// </summary>
internal static class GzipCodec
{
    /// <summary>Default of <c>Gunzip@1</c> maxOutputBytes: 64 MiB.</summary>
    public const long DefaultMaxOutputBytes = 64L * 1024 * 1024;

    /// <summary>Largest allowed <c>Gunzip@1</c> maxOutputBytes: 512 MiB. The output must still fit into one .NET
    /// string (about 1.07e9 characters) as base64 (<c>outputType: Bytes</c>) or as text.</summary>
    public const long MaxAllowedOutputBytes = 536870912;

    private const int BufferSize = 81920;

    /// <summary>A gzip member with no data: header (deflate, no flags, no time, OS unknown), an empty final fixed
    /// deflate block, CRC32 0 and size 0.</summary>
    private static readonly byte[] EmptyGzipMember =
        [0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0x03, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    public static Exception Error(INodeContext nodeContext, string nodeName, string code, string message) =>
        code == GzipErrorCodes.InvalidConfiguration
            ? new PipelineConfigurationException($"[{nodeContext.NodePath}]: {code}: {nodeName} {message}")
            : new PipelineExecutionException($"[{nodeContext.NodePath}]: {code}: {nodeName} {message}");

    public static void ValidateEnum<TEnum>(INodeContext nodeContext, string nodeName, TEnum? value,
        string propertyName) where TEnum : struct, Enum
    {
        if (value is { } v && !Enum.IsDefined(v))
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidConfiguration,
                $"'{propertyName}' has the unknown value '{v}'.");
        }
    }

    /// <summary>
    /// A target path must name a path below the root: writing the result to <c>$</c> would replace the whole data
    /// context with a string. <c>targetPath</c> defaults to <c>$</c> in the base configuration, so a missing
    /// <c>targetPath</c> is caught here too.
    /// </summary>
    public static void ValidateTargetPath(INodeContext nodeContext, string nodeName, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || targetPath.Trim() == "$")
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidConfiguration,
                "needs a 'targetPath' below the root ('$' would replace the whole data context).");
        }
    }

    /// <summary>
    /// Reads the input value: the static value when valuePath is not set, else the value at valuePath. Exactly one
    /// of both must be set; a missing or null value fails the node.
    /// </summary>
    public static JsonNode ReadValue(IDataContext dataContext, INodeContext nodeContext, string nodeName,
        string? value, string? valuePath)
    {
        var hasValuePath = !string.IsNullOrWhiteSpace(valuePath);
        var hasValue = value is not null;
        if (hasValuePath == hasValue)
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidConfiguration,
                "needs exactly one of 'value' and 'valuePath'.");
        }

        if (hasValue)
        {
            return JsonValue.Create(value)!;
        }

        var kind = dataContext.GetKind(valuePath!);
        if (kind is DataKind.Undefined or DataKind.Null)
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.ValueNotSet,
                $"found no value at 'valuePath' '{valuePath}'.");
        }

        return dataContext.Get<JsonNode>(valuePath!)
               ?? throw Error(nodeContext, nodeName, GzipErrorCodes.ValueNotSet,
                   $"found no value at 'valuePath' '{valuePath}'.");
    }

    public static byte[] FromBase64(INodeContext nodeContext, string nodeName, JsonNode node)
    {
        if (node is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var text))
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidInput,
                $"expects a base64 string, but the value is {node.GetValueKind()}.");
        }

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidInput, "expects a base64 string, but the value is not valid base64.");
        }
    }

    public static Encoding GetStrictEncoding(GzipTextEncoding encoding) => encoding switch
    {
        GzipTextEncoding.Utf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
        GzipTextEncoding.Utf16 => new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true),
        GzipTextEncoding.Utf16BigEndian => new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true),
        GzipTextEncoding.Utf32 => new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true),
        GzipTextEncoding.Ascii => Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback),
        GzipTextEncoding.Latin1 => Encoding.GetEncoding("iso-8859-1", EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding), encoding, null)
    };

    public static CompressionLevel ToCompressionLevel(GzipCompressionLevel level) => level switch
    {
        GzipCompressionLevel.Optimal => CompressionLevel.Optimal,
        GzipCompressionLevel.Fastest => CompressionLevel.Fastest,
        GzipCompressionLevel.SmallestSize => CompressionLevel.SmallestSize,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, null)
    };

    public static byte[] Compress(byte[] input, CompressionLevel level)
    {
        if (input.Length == 0)
        {
            // GZipStream writes nothing at all when nothing was written to it; an empty value still becomes a
            // valid gzip member, so that every gzip tool (and Gunzip@1) reads it back as empty.
            return (byte[])EmptyGzipMember.Clone();
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, level, leaveOpen: true))
        {
            gzip.Write(input, 0, input.Length);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Decompresses gzip data (RFC 1952, also several concatenated members) and fails as soon as the output would
    /// exceed <paramref name="maxOutputBytes"/>, without materialising more than that.
    /// </summary>
    public static byte[] Decompress(INodeContext nodeContext, string nodeName, byte[] input, long maxOutputBytes)
    {
        // A gzip member is at least 18 bytes (10 header, 2 empty deflate block, 8 trailer) and starts with 1F 8B.
        if (input.Length < 18 || input[0] != 0x1F || input[1] != 0x8B)
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidGzipData, "found no gzip data (missing gzip header).");
        }

        try
        {
            using var source = new MemoryStream(input, writable: false);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[BufferSize];
            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxOutputBytes)
                {
                    throw Error(nodeContext, nodeName, GzipErrorCodes.OutputTooLarge,
                        $"stopped: the decompressed data exceeds 'maxOutputBytes' ({maxOutputBytes} bytes).");
                }

                output.Write(buffer, 0, read);
            }

            var result = output.ToArray();
            if (!LastMemberTrailerMatches(input, result))
            {
                throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidGzipData,
                    "cannot decompress the data: it is truncated or its gzip trailer does not match.");
            }

            return result;
        }
        catch (InvalidDataException ex)
        {
            throw Error(nodeContext, nodeName, GzipErrorCodes.InvalidGzipData,
                $"cannot decompress the data: {ex.Message}");
        }
    }

    /// <summary>
    /// GZipStream returns the data read so far, without an error, when the input ends inside a member. The trailer
    /// of the last member (CRC32 and size of its data, RFC 1952) must match the end of the output: a truncated
    /// input has no trailer there, so a match by chance has a probability of 2^-32.
    /// </summary>
    private static bool LastMemberTrailerMatches(byte[] input, byte[] output)
    {
        var expectedCrc = BitConverter.ToUInt32(input.AsSpan(input.Length - 8, 4));
        var expectedSize = BitConverter.ToUInt32(input.AsSpan(input.Length - 4, 4));
        if (!BitConverter.IsLittleEndian)
        {
            expectedCrc = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(expectedCrc);
            expectedSize = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(expectedSize);
        }

        if (expectedSize == 0)
        {
            // An empty last member: CRC32 and size 0 alone would also match a cut through zero bytes (for example
            // inside a stored block of zeros), whose output suffix of length 0 trivially "matches". A real empty
            // member ends with an empty final deflate block right before its trailer.
            return expectedCrc == 0 && EndsWithEmptyFinalBlock(input.AsSpan(0, input.Length - 8));
        }

        if (expectedSize > output.Length)
        {
            return false;
        }

        return Crc32(output.AsSpan(output.Length - (int)expectedSize)) == expectedCrc;
    }

    /// <summary>
    /// The deflate data before a trailer ends with an empty final block: fixed Huffman (<c>03 00</c>, what zlib and
    /// .NET write) or stored (<c>01 00 00 FF FF</c>).
    /// </summary>
    private static bool EndsWithEmptyFinalBlock(ReadOnlySpan<byte> deflateEnd) =>
        deflateEnd.EndsWith((ReadOnlySpan<byte>)[0x03, 0x00]) ||
        deflateEnd.EndsWith((ReadOnlySpan<byte>)[0x01, 0x00, 0x00, 0xFF, 0xFF]);

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
