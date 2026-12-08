using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

/// <summary>
/// Gzip@1 and Gunzip@1 node behaviour: lossless round trips, interop with standard gzip, errors and the
/// decompression limit.
/// </summary>
public class GzipNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    /// <summary>The text of TestData/Gzip/sample.xml.gz, compressed with <c>gzip -9 -n</c>.</summary>
    private const string FixtureXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ConsumptionRecord><MarketParticipant><Sender>AT000000</Sender>" +
        "<Receiver>RC000000</Receiver></MarketParticipant><MeteringPoint>AT0000000000000000000000000000001" +
        "</MeteringPoint><Energy><Data><From>2026-01-01T00:00:00Z</From><Value>1.234</Value>" +
        "<Note>Größe für Übergabe</Note></Data></Energy></ConsumptionRecord>";

    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();

    private (IDataContext, INodeContext) Prepare(string json, NodeConfiguration config)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var root = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), _logger, dataContext);
        return (dataContext, root.RegisterChildNode("Gzip", 0, config, dataContext));
    }

    private static string Json(object data) => JsonSerializer.Serialize(data);

    private async Task<IDataContext> RunAsync(IDataContext dataContext, INodeContext nodeContext, IPipelineNode node,
        NodeDelegate next)
    {
        await node.ProcessObjectAsync(dataContext, nodeContext);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        return dataContext;
    }

    private async Task<string> GzipAsync(string json, GzipNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var next = A.Fake<NodeDelegate>();
        var ctx = await RunAsync(dataContext, nodeContext, new GzipNode(next), next);
        return ctx.Get<string>(config.TargetPath)!;
    }

    private async Task<string> GunzipAsync(string json, GunzipNodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var next = A.Fake<NodeDelegate>();
        var ctx = await RunAsync(dataContext, nodeContext, new GunzipNode(next), next);
        return ctx.Get<string>(config.TargetPath)!;
    }

    private async Task<(Exception Exception, INodeContext NodeContext)> FailAsync(string json, NodeConfiguration config)
    {
        var (dataContext, nodeContext) = Prepare(json, config);
        var next = A.Fake<NodeDelegate>();
        IPipelineNode node = config is GzipNodeConfiguration ? new GzipNode(next) : new GunzipNode(next);
        var exception = await Record.ExceptionAsync(() => node.ProcessObjectAsync(dataContext, nodeContext));
        A.CallTo(next).MustNotHaveHappened();
        return (Assert.IsAssignableFrom<Exception>(exception), nodeContext);
    }

    private async Task<string> RoundTripTextAsync(string text, GzipTextEncoding? encoding = null)
    {
        var compressed = await GzipAsync(Json(new { text }),
            new GzipNodeConfiguration { ValuePath = "$.text", TargetPath = "$.zip", Encoding = encoding });
        return await GunzipAsync(Json(new { zip = compressed }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text", Encoding = encoding });
    }

    private static string LargeXml(int minBytes)
    {
        var builder = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Messages>\n");
        var random = new Random(4711);
        var i = 0;
        while (Encoding.UTF8.GetByteCount(builder.ToString()) < minBytes)
        {
            for (var n = 0; n < 1000; n++, i++)
            {
                builder.Append("  <Message id=\"").Append(i).Append("\"><MeteringPoint>AT")
                    .Append(random.NextInt64(100000000000, 999999999999)).Append("</MeteringPoint><Value unit=\"kWh\">")
                    .Append((random.NextDouble() * 1000).ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("</Value><Remark>Übergabe &amp; Größe ").Append(i % 7).Append("</Remark></Message>\n");
            }
        }

        return builder.Append("</Messages>\n").ToString();
    }

    private static byte[] GZipStreamDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] GZipStreamCompress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    // ---- lossless round trip -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("plain ascii text 0123456789 !\"#$%&'()*+,-./")]
    [InlineData("UTF-8 mit Umlauten: äöüÄÖÜß, € und 𝄞")]
    [InlineData("")]
    [InlineData("line1\r\nline2\nline3\r  trailing spaces   ")]
    public async Task RoundTrip_Text_IsByteExact(string text)
    {
        var restored = await RoundTripTextAsync(text);

        Assert.Equal(text, restored);
        Assert.Equal(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(restored));
    }

    [Theory]
    [InlineData(GzipTextEncoding.Utf16)]
    [InlineData(GzipTextEncoding.Utf16BigEndian)]
    [InlineData(GzipTextEncoding.Utf32)]
    [InlineData(GzipTextEncoding.Latin1)]
    public async Task RoundTrip_OtherEncodings_IsExact(GzipTextEncoding encoding)
    {
        const string text = "Grüße aus Österreich";

        Assert.Equal(text, await RoundTripTextAsync(text, encoding));
    }

    [Fact]
    public async Task RoundTrip_FiveMegabyteXml_IsByteExact()
    {
        var xml = LargeXml(5 * 1024 * 1024);
        Assert.True(Encoding.UTF8.GetByteCount(xml) >= 5 * 1024 * 1024);

        var compressed = await GzipAsync(Json(new { xml }),
            new GzipNodeConfiguration { ValuePath = "$.xml", TargetPath = "$.zip" });
        var restored = await GunzipAsync(Json(new { zip = compressed }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.xml" });

        Assert.True(Convert.FromBase64String(compressed).Length < xml.Length / 3, "XML compresses to below a third");
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(xml)), SHA256.HashData(Encoding.UTF8.GetBytes(restored)));
    }

    [Fact]
    public async Task RoundTrip_BinaryInput_IsByteExact()
    {
        var bytes = new byte[70_000];
        new Random(42).NextBytes(bytes);
        bytes[0] = 0x00;
        bytes[1] = 0xFF;
        var base64 = Convert.ToBase64String(bytes);

        var compressed = await GzipAsync(Json(new { data = base64 }),
            new GzipNodeConfiguration { ValuePath = "$.data", TargetPath = "$.zip", InputType = GzipValueType.Bytes });
        var restored = await GunzipAsync(Json(new { zip = compressed }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.data", OutputType = GzipValueType.Bytes });

        Assert.Equal(base64, restored);
        Assert.Equal(bytes, Convert.FromBase64String(restored));
    }

    [Theory]
    [InlineData(GzipCompressionLevel.Optimal)]
    [InlineData(GzipCompressionLevel.Fastest)]
    [InlineData(GzipCompressionLevel.SmallestSize)]
    public async Task RoundTrip_EveryCompressionLevel_IsExact(GzipCompressionLevel level)
    {
        var xml = LargeXml(64 * 1024);

        var compressed = await GzipAsync(Json(new { xml }),
            new GzipNodeConfiguration { ValuePath = "$.xml", TargetPath = "$.zip", CompressionLevel = level });

        Assert.Equal(xml, Encoding.UTF8.GetString(GZipStreamDecompress(Convert.FromBase64String(compressed))));
    }

    [Fact]
    public async Task Gzip_StaticValue_IsCompressed()
    {
        var compressed = await GzipAsync("{}",
            new GzipNodeConfiguration { Value = "static text", TargetPath = "$.zip" });

        Assert.Equal("static text", Encoding.UTF8.GetString(GZipStreamDecompress(Convert.FromBase64String(compressed))));
    }

    [Fact]
    public async Task Gzip_NonStringValue_IsCompressedAsCompactJson()
    {
        var compressed = await GzipAsync("""{ "payload": { "a": 1, "b": [true, "x"] } }""",
            new GzipNodeConfiguration { ValuePath = "$.payload", TargetPath = "$.zip" });

        Assert.Equal("""{"a":1,"b":[true,"x"]}""",
            Encoding.UTF8.GetString(GZipStreamDecompress(Convert.FromBase64String(compressed))));
    }

    // ---- interop with standard gzip ------------------------------------------------------------------------------

    [Fact]
    public async Task Interop_FixtureFromGzipTool_IsDecompressed()
    {
        var fixtureBytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "Gzip",
            "sample.xml.gz"), TestContext.Current.CancellationToken);

        var restored = await GunzipAsync(Json(new { zip = Convert.ToBase64String(fixtureBytes) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.xml" });

        Assert.Equal(FixtureXml, restored);
    }

    [Fact]
    public async Task Interop_GzipOutput_IsReadableByGZipStream_AndHasTheGzipHeader()
    {
        var compressed = Convert.FromBase64String(await GzipAsync(Json(new { xml = FixtureXml }),
            new GzipNodeConfiguration { ValuePath = "$.xml", TargetPath = "$.zip" }));

        Assert.Equal(0x1F, compressed[0]);
        Assert.Equal(0x8B, compressed[1]);
        Assert.Equal(8, compressed[2]); // deflate
        Assert.Equal(Encoding.UTF8.GetBytes(FixtureXml), GZipStreamDecompress(compressed));
    }

    [Fact]
    public async Task Interop_GZipStreamOutput_IsDecompressed()
    {
        var compressed = GZipStreamCompress(Encoding.UTF8.GetBytes(FixtureXml));

        var restored = await GunzipAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.xml" });

        Assert.Equal(FixtureXml, restored);
    }

    [Fact]
    public async Task Interop_ConcatenatedGzipMembers_AreDecompressedAsOne()
    {
        var compressed = GZipStreamCompress("first "u8.ToArray()).Concat(GZipStreamCompress("second"u8.ToArray()))
            .ToArray();

        var restored = await GunzipAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        Assert.Equal("first second", restored);
    }

    // ---- errors --------------------------------------------------------------------------------------------------

    private static void AssertCoded(Exception exception, INodeContext nodeContext, string code)
    {
        Assert.IsType<PipelineExecutionException>(exception);
        Assert.StartsWith($"[{nodeContext.NodePath}]: {code}: ", exception.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "text": null }""")]
    public async Task Gzip_MissingOrNullValue_FailsWithNodePath(string json)
    {
        var (exception, nodeContext) = await FailAsync(json,
            new GzipNodeConfiguration { ValuePath = "$.text", TargetPath = "$.zip" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.ValueNotSet);
        Assert.Contains("$.text", exception.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "zip": null }""")]
    public async Task Gunzip_MissingOrNullValue_FailsWithNodePath(string json)
    {
        var (exception, nodeContext) = await FailAsync(json,
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.ValueNotSet);
    }

    [Theory]
    [InlineData("SGVsbG8gV29ybGQ=")] // base64 of "Hello World": no gzip header
    [InlineData("")] // no bytes at all
    public async Task Gunzip_NotGzipData_FailsWithNodePath(string base64)
    {
        var (exception, nodeContext) = await FailAsync(Json(new { zip = base64 }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidGzipData);
    }

    [Fact]
    public async Task Gunzip_CorruptGzipData_FailsWithNodePath()
    {
        var compressed = GZipStreamCompress(Encoding.UTF8.GetBytes(LargeXml(10_000)));
        compressed[compressed.Length / 2] ^= 0xFF;

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidGzipData);
    }

    [Fact]
    public async Task Gunzip_WrongChecksum_FailsWithNodePath()
    {
        var compressed = GZipStreamCompress("checksum"u8.ToArray());
        compressed[^8] ^= 0xFF; // first byte of the CRC32 in the trailer

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidGzipData);
    }

    [Fact]
    public async Task Gunzip_TruncatedGzipData_FailsWithNodePath()
    {
        var compressed = GZipStreamCompress(Encoding.UTF8.GetBytes(LargeXml(10_000)));
        var truncated = compressed[..(compressed.Length - 20)];

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(truncated) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidGzipData);
    }

    [Fact]
    public async Task Gunzip_CutInsideAStoredBlockOfZeros_FailsInsteadOfReturningPartialData()
    {
        // Header, a stored final block that declares 100 bytes, but only 50 zero bytes follow: the last eight
        // bytes read as CRC32 0 and size 0, which an empty member would also have.
        byte[] header = [0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF];
        byte[] storedBlockStart = [0x01, 0x64, 0x00, 0x9B, 0xFF];
        var truncated = header.Concat(storedBlockStart).Concat(new byte[50]).ToArray();

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(truncated) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text", OutputType = GzipValueType.Bytes });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidGzipData);
    }

    [Fact]
    public async Task Gunzip_EmptyMemberWithAStoredEmptyBlock_IsEmpty()
    {
        byte[] member = [0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0x01, 0x00, 0x00, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0];

        var restored = await GunzipAsync(Json(new { zip = Convert.ToBase64String(member) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        Assert.Equal(string.Empty, restored);
    }

    [Fact]
    public async Task Gunzip_DataFollowedByAnEmptyMember_IsDecompressed()
    {
        var compressed = GZipStreamCompress("data"u8.ToArray())
            .Concat(Convert.FromBase64String(await GzipAsync(Json(new { text = "" }),
                new GzipNodeConfiguration { ValuePath = "$.text", TargetPath = "$.zip" })))
            .ToArray();

        var restored = await GunzipAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        Assert.Equal("data", restored);
    }

    [Theory]
    [InlineData("""{ "zip": "not base64!" }""")]
    [InlineData("""{ "zip": 42 }""")]
    [InlineData("""{ "zip": { "a": 1 } }""")]
    public async Task Gunzip_ValueNotABase64String_FailsWithNodePath(string json)
    {
        var (exception, nodeContext) = await FailAsync(json,
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidInput);
    }

    [Fact]
    public async Task Gzip_BytesInputThatIsNotBase64_FailsWithNodePath()
    {
        var (exception, nodeContext) = await FailAsync("""{ "data": "not*base64" }""",
            new GzipNodeConfiguration { ValuePath = "$.data", TargetPath = "$.zip", InputType = GzipValueType.Bytes });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidInput);
    }

    [Fact]
    public async Task Gunzip_BinaryDataAsUtf8String_FailsInsteadOfReplacingBytes()
    {
        var compressed = GZipStreamCompress([0xC3, 0x28, 0xFF, 0xFE]);

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(compressed) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidText);
        Assert.Contains("outputType: Bytes", exception.Message);
    }

    [Fact]
    public async Task Gzip_CharacterOutsideTheEncoding_FailsInsteadOfReplacingIt()
    {
        var (exception, nodeContext) = await FailAsync(Json(new { text = "Größe" }),
            new GzipNodeConfiguration { ValuePath = "$.text", TargetPath = "$.zip", Encoding = GzipTextEncoding.Ascii });

        AssertCoded(exception, nodeContext, GzipErrorCodes.InvalidText);
    }

    [Fact]
    public async Task ErrorMessages_DoNotContainThePayload()
    {
        const string secretLikeText = "payload-ü-must-not-leak!";
        var (exception, _) = await FailAsync(Json(new { text = secretLikeText }),
            new GzipNodeConfiguration { ValuePath = "$.text", TargetPath = "$.zip", Encoding = GzipTextEncoding.Ascii });
        var (exception2, _) = await FailAsync(Json(new { zip = secretLikeText }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text" });

        Assert.DoesNotContain(secretLikeText, exception.Message + exception2.Message);
    }

    // ---- invalid configuration -----------------------------------------------------------------------------------

    public static TheoryData<NodeConfiguration> InvalidConfigurations() => new()
    {
        new GzipNodeConfiguration { TargetPath = "$.zip" },
        new GzipNodeConfiguration { TargetPath = "$.zip", Value = "x", ValuePath = "$.text" },
        new GzipNodeConfiguration { TargetPath = "$.zip", ValuePath = "  " },
        new GzipNodeConfiguration { TargetPath = "$.zip", ValuePath = "$.text", CompressionLevel = (GzipCompressionLevel)99 },
        new GzipNodeConfiguration { TargetPath = "$.zip", ValuePath = "$.text", Encoding = (GzipTextEncoding)99 },
        new GzipNodeConfiguration { TargetPath = "$.zip", ValuePath = "$.text", InputType = (GzipValueType)99 },
        new GunzipNodeConfiguration { TargetPath = "$.text" },
        new GunzipNodeConfiguration { TargetPath = "$.text", Value = "x", ValuePath = "$.zip" },
        new GunzipNodeConfiguration { TargetPath = "$.text", ValuePath = "$.zip", MaxOutputBytes = 0 },
        new GunzipNodeConfiguration { TargetPath = "$.text", ValuePath = "$.zip", MaxOutputBytes = 536870913 },
        new GunzipNodeConfiguration { TargetPath = "$", ValuePath = "$.zip" },
        new GunzipNodeConfiguration { ValuePath = "$.zip" },
        new GzipNodeConfiguration { TargetPath = " $ ", ValuePath = "$.text" },
        new GzipNodeConfiguration { TargetPath = "", ValuePath = "$.text" },
        new GunzipNodeConfiguration { TargetPath = "$.text", ValuePath = "$.zip", OutputType = (GzipValueType)99 },
    };

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public async Task InvalidConfiguration_FailsWithNodePath(NodeConfiguration config)
    {
        var (exception, nodeContext) = await FailAsync("""{ "text": "abc", "zip": "H4sIAAAAAAAAA0tMSgYAwiQkNQMAAAA=" }""",
            config);

        Assert.IsType<PipelineConfigurationException>(exception);
        Assert.StartsWith($"[{nodeContext.NodePath}]: {GzipErrorCodes.InvalidConfiguration}: ", exception.Message);
    }

    // ---- decompression limit -------------------------------------------------------------------------------------

    [Fact]
    public async Task Gunzip_DecompressionBomb_FailsAboveMaxOutputBytes()
    {
        // 200 MB of zeros compress to about 200 KB; the default limit of 64 MiB stops it.
        byte[] bomb;
        using (var output = new MemoryStream())
        {
            using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var zeros = new byte[1024 * 1024];
                for (var i = 0; i < 200; i++)
                {
                    gzip.Write(zeros);
                }
            }

            bomb = output.ToArray();
        }

        Assert.True(bomb.Length < 1024 * 1024);

        var (exception, nodeContext) = await FailAsync(Json(new { zip = Convert.ToBase64String(bomb) }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text", OutputType = GzipValueType.Bytes });

        AssertCoded(exception, nodeContext, GzipErrorCodes.OutputTooLarge);
        Assert.Contains("67108864", exception.Message);
    }

    [Fact]
    public async Task Gunzip_MaxOutputBytes_IsInclusive()
    {
        var compressed = Convert.ToBase64String(GZipStreamCompress("12345"u8.ToArray()));

        var exact = await GunzipAsync(Json(new { zip = compressed }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text", MaxOutputBytes = 5 });
        var (exception, nodeContext) = await FailAsync(Json(new { zip = compressed }),
            new GunzipNodeConfiguration { ValuePath = "$.zip", TargetPath = "$.text", MaxOutputBytes = 4 });

        Assert.Equal("12345", exact);
        AssertCoded(exception, nodeContext, GzipErrorCodes.OutputTooLarge);
    }
}
