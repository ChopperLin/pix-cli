using System.Text.Json.Nodes;
using PixCli.Captures;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// BC1–BC7 block decoding. 8-bit expectations were produced by Pillow 12.1.1's BCn decoder on the
/// same blocks. BC6H expectations are the D3D-spec result (half bits); Pillow's BC6H differs from the
/// specification (no +32 rounding in the lerp; no re-sign-extension after the SF16 delta transform),
/// so it was used through a reference that reproduces those two deviations exactly, and the C#
/// decoder is compared against the same reference with them switched off.
/// </summary>
public class BcDecoderTests
{
    public static IEnumerable<object[]> Unorm8Blocks() => new[]
    {
        new object[] { "BC7 mode 0", "BC7_UNORM", "D751073CE5006117DA1E977D5C356C4A", "CB74B5FFAE52B5FF5726A0FFEF08FFFFD984B5FF9231B5FF96641FFFAE2DD5FFCB74B5FFBD63B5FFA57300FF6954A9FFBD63B5FFCB74B5FF96641FFF287980FF" },
        new object[] { "BC7 mode 1", "BC7_UNORM", "3E95BB4D60FD029274A34547DE1B963D", "648F4AFF90B44AFFADCB4AFF648F4AFF729B4AFFADCB4AFF81A64AFFBBD74AFF9FBF4AFF648F4AFF90B44AFF9FBF4AFF5A50BAFF5535B2FF4C00A1FF6CBDDDFF" },
        new object[] { "BC7 mode 2", "BC7_UNORM", "84CFEED86C4E964D97459E575C06BF82", "6FA670FFE278DFFF6FA670FFEF5AE7FFDE218CFFEF5AE7FF39E763FFD397D6FFDE218CFFC6B5CEFF6FA670FFE278DFFF6A706AFF314A5AFF314A5AFF6A706AFF" },
        new object[] { "BC7 mode 3", "BC7_UNORM", "58789CBF80E24FFD234A1DD8F8A50BAF", "3D1511FF9DFF4BFF02FE60FF02FE60FF7EB238FF7EA83AFF55C446FF02FE60FF5D6224FF55C446FF7EA83AFF2BE254FF02FE60FF55C446FF55C446FF55C446FF" },
        new object[] { "BC7 mode 4", "BC7_UNORM", "D0757316F2586E60EA574FFB9D5D21EF", "C2915CAFB49124D4D0969688D08E9688DE8ECE63C28E5CAFDE96CE63C98E7A9BD0919688C2915CAFD0969688AD9608E7BB9640C2D793B276C2935CAFDE93CE63" },
        new object[] { "BC7 mode 5", "BC7_UNORM", "603683BC4B047C08900FC707B2D46A5C", "15E5896C1FC92D2C02E5896C0CBB000C1FBB000C15D75C4D15E5896C02C92D2C0CBB000C0CE5896C0CC92D2C15BB000C1FBB000C02E5896C15E5896C15E5896C" },
        new object[] { "BC7 mode 6", "BC7_UNORM", "C0EDC5A37311E9FDFB7B5B839CB82E1F", "8A4F6BEF2F7589FB53667DF6775772F153667DF68A4F6BEF9B4866ED6F5B74F34B6A80F7665E77F46F5B74F353667DF6387286FAA44563EC2F7589FBAF4160EA" },
        new object[] { "BC7 mode 7", "BC7_UNORM", "804CCDA56910C9B7066A480F639E68CD", "AAD3FBD3AAD3FBD3CB00B2822C8E34A6CB00B2826D24863C2C8E34A6416B4F832C8E34A6416B4F836D24863C58476B5F58476B5F416B4F8358476B5F416B4F83" },
        new object[] { "BC1 four-colour", "BC1_UNORM", "89A53747D6862C11", "84C370FF42E7BDFF42E7BDFF63D596FF84C370FF42E7BDFFA5B24AFF84C370FFA5B24AFF63D596FF84C370FFA5B24AFF42E7BDFFA5B24AFF42E7BDFFA5B24AFF" },
        new object[] { "BC1 punch-through", "BC1_UNORM", "B42406ACE4E4FF1B", "2196A5FFAD8231FF678C6BFF000000002196A5FFAD8231FF678C6BFF000000000000000000000000000000000000000000000000678C6BFFAD8231FF2196A5FF" },
        new object[] { "BC2", "BC2_UNORM", "32BE66BEC5D2E4878A9F11F804F23F24", "9CF35222FF008C339CF352EE9CF352BBBDA265669CF35266DE5178EEDE5178BBDE517855DE5178CCDE5178229CF352DD9CF35244FF008CEEBDA265779CF35288" },
        new object[] { "BC3 eight-alpha", "BC3_UNORM", "675A689970436E3D50485FFCE60382B8", "8633AD67FF8AFF5F8633AD5FC25ED661C25ED65A4A08845A4A0884614A0884638633AD634A0884674A08845A8633AD5B4A08845D8633AD65C25ED65B8633AD5A" },
        new object[] { "BC3 six-alpha", "BC3_UNORM", "5C89689970436E3D50485FFCE60382B8", "8633AD5CFF8AFF808633AD80C25ED677C25ED6894A0884894A0884774A08846E8633AD6E4A08845C4A0884898633ADFF4A0884008633AD65C25ED6FF8633AD89" },
        new object[] { "BC4", "BC4_UNORM", "14FC7C2DAAF293D9", "9F0000FFFF0000FFCD0000FF000000FF420000FF9F0000FF420000FFCD0000FF420000FF000000FFFF0000FFFC0000FFFC0000FF700000FF000000FF000000FF" },
        new object[] { "BC5", "BC5_UNORM", "F520898866128B093A7C5323A441910C", "205400FF204700FFD66E00FF997C00FFF54700FF7B3A00FF207C00FFB86E00FFD67C00FFD63A00FF996E00FF7B3A00FFF57C00FFB87C00FFD65400FFF53A00FF" },
    };

    [Theory]
    [MemberData(nameof(Unorm8Blocks))]
    public void Unorm8BlocksMatchPillow(string label, string format, string blockHex, string expectedRgbaHex)
    {
        var kind = BcDecoder.Parse(format);
        Assert.NotNull(kind);
        var rgba = new byte[64];
        BcDecoder.DecodeUnorm8(kind!.Value, Convert.FromHexString(blockHex), rgba);
        Assert.True(expectedRgbaHex == Convert.ToHexString(rgba), label);
    }

    [Theory]
    [InlineData("BC6H_UF16", "E4E2C9FEFBE1D84D92A107183B70DBC7", "5FD430FB3DDA5FD830DC3DF05FD830DC3DF05FBD31963D6B60EF2EEC3E2E60A12F7C3E14603530413DF060EF2EEC3E2E60EF2EEC3E2E604F30113DF960692FE13E0160692FE13E015FC231783D815FB931B53D555FD430FB3DDA5FBD31963D6B")] // mode 1, two regions
    [InlineData("BC6H_UF16", "EF1DB97386BB757B4DF423BE8D098254", "72C32E3A77C072C32E3A77C072C32E3A77C072C32E3977C272C32E3A77C072C32E3B77C072C32E3977C272C32E3A77C172C32E3977C272C32E3A77C172C32E3A77C172C32E3B77BF72C32E3B77C072C32E3A77C172C32E3A77C072C32E3A77C0")] // mode 14, 16-bit, reversed high bits
    [InlineData("BC6H_SF16", "22F77F5E6131BB734BA9C8E32CE699DE", "883FDD6B157D87D1DDAB15BE8A5ADC5515FA880DDE2614A58734DE0716198961DD19156B89B4DCD8159A880DDE2614A5880BDD89159C8A07DC9615CB8905DD6115358A07DC9615CB8961DD19156B8A07DC9615CB8905DD6115358905DD611535")] // mode 3, signed, transformed, two regions
    [InlineData("BC6H_SF16", "0390D72A8153741E415ACE0CB3E107AA", "1F1F6881243582E846AA8285B6F512E9BDC08AEA3EB48BA1D8FD8EECE47AC6F802FDCFF9C6F802FDCFF91F1F6881243505184EA00697BEF70AF3C6DC171D608A1B18D8FD8EECE47A9CEF2CCAA0221F1F68812435B6F512E9BDC0B6F512E9BDC0")] // mode 11, signed, one region
    public void Bc6hBlocksMatchSpecification(string format, string blockHex, string expectedHalvesHex)
    {
        var halves = new ushort[48];
        BcDecoder.DecodeBc6h(Convert.FromHexString(blockHex), format == "BC6H_SF16", halves);
        Assert.Equal(expectedHalvesHex, string.Concat(halves.Select(h => h.ToString("X4"))));
    }

    [Fact]
    public void ReservedModesDecodeToZero()
    {
        var rgba = Enumerable.Repeat((byte)0xAA, 64).ToArray();
        var block = new byte[16];
        block[1] = 0xFF;
        BcDecoder.DecodeUnorm8(BcKind.BC7, block, rgba); // BC7 mode 8 (first byte 0): transparent black per spec
        Assert.All(rgba, b => Assert.Equal(0, b));
        var halves = Enumerable.Repeat((ushort)0xAAAA, 48).ToArray();
        block[0] = 0b10011; // BC6H reserved mode
        BcDecoder.DecodeBc6h(block, false, halves);
        Assert.All(halves, h => Assert.Equal(0, h));
    }

    [Fact]
    public void Bc4SnormFollowsSpecification()
    {
        // e0 = -128 (clamps to -1), e1 = 127 (+1): six-value mode (signed e0 <= e1).
        // 3-bit indices, little-endian: t0=0, t1=1, t2=2, t3=6, t4=7, rest 0 → 0x7C88.
        var block = new byte[] { 0x80, 0x7F, 0x88, 0x7C, 0, 0, 0, 0 };
        var v = new float[16];
        BcDecoder.DecodeSnorm(BcKind.BC4Snorm, block, v);
        Assert.Equal(-1f, v[0]);
        Assert.Equal(1f, v[1]);
        Assert.Equal((4 * -1f + 1f) / 5f, v[2], 6);
        Assert.Equal(-1f, v[3]);
        Assert.Equal(1f, v[4]);
        Assert.Equal(-1f, v[5]);
    }

    [Fact]
    public void ParseKeepsAmbiguousTypelessUnsupported()
    {
        Assert.Equal(BcKind.BC7, BcDecoder.Parse("DXGI_FORMAT_BC7_UNORM_SRGB"));
        Assert.Equal(BcKind.BC1, BcDecoder.Parse("DXGI_FORMAT_BC1_TYPELESS"));
        Assert.Null(BcDecoder.Parse("DXGI_FORMAT_BC6H_TYPELESS"));
        Assert.Null(BcDecoder.Parse("DXGI_FORMAT_BC5_TYPELESS"));
        Assert.True(BcDecoder.IsBlockCompressed("DXGI_FORMAT_BC4_TYPELESS"));
        Assert.False(BcDecoder.IsBlockCompressed("DXGI_FORMAT_B8G8R8A8_UNORM"));
    }
}

public class TexelDecoderBcTests
{
    // 8×8 BC7 texture (2×2 blocks), rowPitch 32: block (1,1) is "BC7 mode 6" from BcDecoderTests.
    private static byte[] Texture()
    {
        var data = new byte[64];
        Convert.FromHexString("C0EDC5A37311E9FDFB7B5B839CB82E1F").CopyTo(data, 48);
        return data;
    }

    [Fact]
    public void DecodesTexelInsideItsBlock()
    {
        var r = TexelDecoder.Decode(Texture(), "DXGI_FORMAT_BC7_UNORM_SRGB", 32, 6, 5);
        Assert.Equal("BC7", r["layout"]!.GetValue<string>());
        Assert.Equal("unorm8", r["domain"]!.GetValue<string>());
        // texel (2,1) in block = index 6: 0x8A4F6BEF ... "9B4866ED"
        Assert.Equal(new[] { 0x9B, 0x48, 0x66, 0xED }, r["value"]!.AsArray().Select(n => (int)n!.GetValue<byte>()).ToArray());
        Assert.Equal(1, r["block"]!["x"]!.GetValue<int>());
        Assert.Equal(48L, r["block"]!["byteOffset"]!.GetValue<long>());
        Assert.Equal(6, r["block"]!["texel"]!.GetValue<int>());
    }

    [Fact]
    public void MissingAndAmbiguousStayExplicit()
    {
        Assert.Equal("pixel.out_of_range", TexelDecoder.Decode(Texture(), "BC7_UNORM", 32, 6, 9)["error"]!.GetValue<string>());
        var t = TexelDecoder.Decode(new byte[16], "DXGI_FORMAT_BC6H_TYPELESS", 16, 0, 0);
        Assert.Equal("decode.unsupported_format", t["error"]!.GetValue<string>());
        Assert.False(TexelDecoder.TryWritePng(new byte[16], "DXGI_FORMAT_BC6H_UF16", 4, 4, 16, Path.Combine(Path.GetTempPath(), "never.png")));
    }

    [Fact]
    public void Bc6hTexelIsFloat()
    {
        var r = TexelDecoder.Decode(Convert.FromHexString("EF1DB97386BB757B4DF423BE8D098254"), "DXGI_FORMAT_BC6H_UF16", 16, 0, 0);
        Assert.Equal("float16", r["domain"]!.GetValue<string>());
        Assert.Equal((double)BitConverter.UInt16BitsToHalf(0x72C3), r["value"]![0]!.GetValue<double>());
    }

    [Fact]
    public void PngCropsPartialBlocks()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pixcli-bc-{Guid.NewGuid():N}.png");
        try
        {
            // 6×5 texture: 2×2 BC1 blocks, rowPitch 16.
            var data = new byte[32];
            Convert.FromHexString("89A53747D6862C11").CopyTo(data, 0);
            Assert.True(TexelDecoder.TryWritePng(data, "DXGI_FORMAT_BC1_UNORM", 6, 5, 16, path, out string? encoding));
            Assert.Equal("BC1 -> rgba8", encoding);
            JsonObject info = PngInfo.Validate(path);
            Assert.Equal(6, info["width"]!.GetValue<int>());
            Assert.Equal(5, info["height"]!.GetValue<int>());
            Assert.Equal("rgba", info["colorType"]!.GetValue<string>());
        }
        finally { File.Delete(path); }
    }
}

/// <summary>Formats outside TexelDecoder's own layouts decode through TextureImage (pixel history, gpu.resource --pixel).</summary>
public class TexelDecoderGeneralTests
{
    [Fact]
    public void R11G11B10FloatDecodes()
    {
        // r = 1.0 (e 15), g = 2.0 (e 16), b = 0.5 (e 14): 0x702003C0 little-endian.
        var r = TexelDecoder.Decode(Convert.FromHexString("C0032070"), "DXGI_FORMAT_R11G11B10_FLOAT", 4, 0, 0);
        Assert.Null(r["error"]);
        Assert.Equal(new[] { "r", "g", "b" }, r["channels"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray());
        Assert.Equal(new[] { 1.0, 2.0, 0.5 }, r["value"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray());
        Assert.Equal(4, TexelDecoder.BytesPerTexel("DXGI_FORMAT_R11G11B10_FLOAT"));
    }

    [Fact]
    public void SpecialFloatsAndIntegerCodesStayExact()
    {
        // R11: exponent 31, mantissa 0 = +Inf; G11: exponent 31, mantissa 1 = NaN.
        uint x = (31u << 6) | ((31u << 6 | 1u) << 11);
        var r = TexelDecoder.Decode(BitConverter.GetBytes(x), "R11G11B10_FLOAT", 4, 0, 0);
        Assert.Equal("Infinity", r["value"]![0]!.GetValue<string>());
        Assert.Equal("NaN", r["value"]![1]!.GetValue<string>());
        var u = TexelDecoder.Decode(Convert.FromHexString("FFFF0100"), "DXGI_FORMAT_R16G16_SNORM", 4, 0, 0);
        Assert.Equal(new long[] { -1, 1 }, u["value"]!.AsArray().Select(v => v!.GetValue<long>()).ToArray());
        Assert.Equal("decode.unsupported_format", TexelDecoder.Decode(new byte[8], "DXGI_FORMAT_R16G16B16A16_TYPELESS", 8, 0, 0)["error"]!.GetValue<string>());
    }

    [Fact]
    public void PixelHistoryDecodesTypelessRecordWithTheRecordedViewFormat()
    {
        static JsonObject Rec(string mod, long? gid, string format, string before, string after) => new()
        {
            ["modType"] = mod, ["globalId"] = gid, ["stage"] = "OM", ["killReason"] = "none", ["format"] = format,
            ["beforeHex"] = before, ["afterHex"] = after,
            ["slot"] = new JsonObject { ["space"] = 0, ["index"] = 0 }, ["texel"] = new JsonObject { ["x"] = 1, ["y"] = 2 },
        };
        string pad = new('0', 16), one = "003C003C003C003C"; // four halves of 1.0
        var data = new JsonObject
        {
            ["resource"] = new JsonObject(), ["subresource"] = new JsonObject(),
            ["pixels"] = new JsonArray(new JsonObject
            {
                ["x"] = 1, ["y"] = 2, ["status"] = "full",
                ["records"] = new JsonArray(
                    Rec("recreation", null, "DXGI_FORMAT_R16G16B16A16_TYPELESS", pad + pad, one + pad),
                    Rec("draw", 5, "DXGI_FORMAT_R16G16B16A16_FLOAT", one + pad, pad + pad)),
            }),
        };
        var shaped = PixCli.Operations.GpuPixelHistoryOperation.Shape(data, new Dictionary<long, List<JsonObject>>(), null);
        var rec = shaped["pixels"]![0]!["records"]!.AsArray();
        Assert.Equal("DXGI_FORMAT_R16G16B16A16_TYPELESS", rec[0]!["format"]!.GetValue<string>());
        Assert.Equal("DXGI_FORMAT_R16G16B16A16_FLOAT", rec[0]!["decodedAs"]!["format"]!.GetValue<string>());
        Assert.Equal(new[] { 1.0, 1.0, 1.0, 1.0 }, rec[0]!["after"]!["value"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray());
        Assert.Null(rec[1]!["decodedAs"]);
    }
}
