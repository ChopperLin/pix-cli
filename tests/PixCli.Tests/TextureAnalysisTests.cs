using System.Buffers.Binary;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Batch M: texture decode, statistics, rendering and comparison on synthetic data.</summary>
public class TextureImageTests
{
    private static byte[] Halves(params float[] v)
    {
        var b = new byte[v.Length * 2];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteHalfLittleEndian(b.AsSpan(i * 2), (Half)v[i]);
        return b;
    }

    [Fact]
    public void DecodesHalfFloatRgbaInChannelOrder()
    {
        var img = TextureImage.Decode(Halves(1, 2, 3, 4, 0.5f, -1, 0, 10000), "DXGI_FORMAT_R16G16B16A16_FLOAT", 2, 1, 16, normalize: true);
        Assert.Equal(new[] { "r", "g", "b", "a" }, img.Channels.Select(c => c.Name));
        Assert.Equal(3.0, img[0, 0, 2]);
        Assert.Equal(10000.0, img[1, 0, 3]);
        Assert.Equal(Math.Pow(2, -14), TextureImage.MinNormal(img.Channels[0]));
    }

    [Fact]
    public void TypelessIsRefusedWithItsOwnCode()
    {
        var ex = Assert.Throws<TextureDecodeException>(() => TextureImage.Decode(new byte[8], "DXGI_FORMAT_R16G16B16A16_TYPELESS", 1, 1, 8, true));
        Assert.Equal("decode.typeless_format", ex.Code);
        Assert.Equal(8, new TextureInput(new JsonObject(), new byte[8], "DXGI_FORMAT_R16G16B16A16_TYPELESS", 1, 1, 8).Decode("R16G16B16A16_FLOAT", true).Image.ChannelCount * 2);
    }

    [Fact]
    public void InterpretAsMustKeepBytesPerTexel()
    {
        var input = new TextureInput(new JsonObject(), new byte[8], "DXGI_FORMAT_R16G16B16A16_TYPELESS", 1, 1, 8);
        var ex = Assert.Throws<PixCli.Contracts.PixCliException>(() => input.Decode("R32_FLOAT", true));
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, ex.Code);
    }

    [Fact]
    public void UnormSnormNormalisationFollowsD3DRules()
    {
        // R8G8B8A8_UNORM 255 -> 1; R8_SNORM -128 and -127 -> -1; R16_UNORM 65535 -> 1.
        var u = TextureImage.Decode(new byte[] { 255, 0, 51, 128 }, "DXGI_FORMAT_R8G8B8A8_UNORM", 1, 1, 4, true);
        Assert.Equal(1.0, u[0, 0, 0]);
        Assert.Equal(51 / 255.0, u[0, 0, 2]);
        var stored = TextureImage.Decode(new byte[] { 255, 0, 51, 128 }, "DXGI_FORMAT_R8G8B8A8_UNORM_SRGB", 1, 1, 4, false);
        Assert.Equal(255.0, stored[0, 0, 0]);
        Assert.True(stored.Srgb);
        var s = TextureImage.Decode(new byte[] { 0x80, 0x81 }, "DXGI_FORMAT_R8_SNORM", 2, 1, 2, true);
        Assert.Equal(-1.0, s[0, 0, 0]);
        Assert.Equal(-1.0, s[1, 0, 0]);
        var r16 = TextureImage.Decode(new byte[] { 0xFF, 0xFF }, "R16_UNORM", 1, 1, 2, true);
        Assert.Equal(1.0, r16[0, 0, 0]);
    }

    [Fact]
    public void DecodesPackedAndDepthFormats()
    {
        // R10G10B10A2: r=1023, g=0, b=512, a=3.
        uint packed = 1023u | (0u << 10) | (512u << 20) | (3u << 30);
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, packed);
        var img = TextureImage.Decode(b, "DXGI_FORMAT_R10G10B10A2_UNORM", 1, 1, 4, false);
        Assert.Equal(new[] { 1023.0, 0, 512, 3 }, Enumerable.Range(0, 4).Select(c => img[0, 0, c]));
        // R11G11B10_FLOAT: 1.0 in each (exponent 15, mantissa 0).
        uint one = (15u << 6) | ((15u << 6) << 11) | ((15u << 5) << 22);
        BinaryPrimitives.WriteUInt32LittleEndian(b, one);
        var f = TextureImage.Decode(b, "DXGI_FORMAT_R11G11B10_FLOAT", 1, 1, 4, true);
        Assert.Equal(new[] { 1.0, 1.0, 1.0 }, Enumerable.Range(0, 3).Select(c => f[0, 0, c]));
        // D24_UNORM_S8_UINT: depth 0xFFFFFF -> 1.0, stencil 7.
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0xFFFFFFu | (7u << 24));
        var d = TextureImage.Decode(b, "DXGI_FORMAT_D24_UNORM_S8_UINT", 1, 1, 4, true);
        Assert.Equal("depth", d.Channels[0].Name);
        Assert.Equal(1.0, d[0, 0, 0]);
        Assert.Equal(7.0, d[0, 0, 1]);
        // B8G8R8X8: output order r,g,b; X dropped.
        var bgrx = TextureImage.Decode(new byte[] { 10, 20, 30, 40 }, "B8G8R8X8_UNORM", 1, 1, 4, false);
        Assert.Equal(new[] { "r", "g", "b" }, bgrx.Channels.Select(c => c.Name));
        Assert.Equal(30.0, bgrx[0, 0, 0]);
        Assert.Equal(10.0, bgrx[0, 0, 2]);
        // R32_SINT keeps negatives.
        BinaryPrimitives.WriteInt32LittleEndian(b, -5);
        Assert.Equal(-5.0, TextureImage.Decode(b, "R32_SINT", 1, 1, 4, true)[0, 0, 0]);
    }

    [Fact]
    public void RowPitchPaddingIsSkippedAndShortDataRefused()
    {
        var data = new byte[] { 1, 2, 99, 99, 3, 4 }; // 2x2 R8, row pitch 4
        var img = TextureImage.Decode(data, "R8_UINT", 2, 2, 4, false);
        Assert.Equal(new[] { 1.0, 2, 3, 4 }, img.Values);
        Assert.Equal("decode.too_little_data", Assert.Throws<TextureDecodeException>(() => TextureImage.Decode(new byte[5], "R8_UINT", 2, 2, 4, false)).Code);
    }
}

public class TextureStatsTests
{
    private static TextureImage Floats(int w, int h, int n, params double[] v) => new()
    {
        Width = w, Height = h, Format = "test", Layout = "test", Domain = "normalized",
        Channels = Enumerable.Range(0, n).Select(i => new TextureChannel("rgba"[i].ToString(), ChannelKind.Float, 16)).ToArray(),
        Values = v,
    };

    private static TextureStats.Options Opt(int top = 3, bool nonZero = false, TextureSeries? topBy = null) =>
        new(new double[] { 0, 25, 50, 100 }, new double[] { 1.0 }, new double[] { 0.0 }, top, topBy, nonZero, 10);

    [Fact]
    public void CountsNonFiniteZeroAndDenormalApart()
    {
        double den = Math.Pow(2, -20);
        var img = Floats(6, 1, 1, 0, -0.0, double.NaN, double.PositiveInfinity, den, 2);
        var s = TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0 }, Array.Empty<TextureSeries>(), Opt())["series"]![0]!;
        Assert.Equal(1, s["nan"]!.GetValue<long>());
        Assert.Equal(1, s["posInf"]!.GetValue<long>());
        Assert.Equal(2, s["zero"]!.GetValue<long>());
        Assert.Equal(1, s["denormal"]!.GetValue<long>());
        Assert.Equal(4, s["finite"]!.GetValue<long>());
        Assert.Equal(2.0, s["max"]!.GetValue<double>());
        Assert.Equal((den + 2) / 4, s["mean"]!.GetValue<double>(), 15);
        // above 1.0: the 2 and +Inf; NaN never.
        Assert.Equal(2, s["above"]![0]!["count"]!.GetValue<long>());
    }

    [Fact]
    public void PercentilesAreNearestRank()
    {
        var img = Floats(4, 1, 1, 40, 10, 30, 20);
        var p = TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0 }, Array.Empty<TextureSeries>(), Opt())["series"]![0]!["percentiles"]!.AsArray();
        // p0 -> rank 1, p25 -> ceil(1) = 1, p50 -> 2, p100 -> 4.
        Assert.Equal(new[] { 10.0, 10, 20, 40 }, p.Select(x => x!["value"]!.GetValue<double>()));
    }

    [Fact]
    public void DerivedMeanAndZeroTexelsMatchTheHandDefinition()
    {
        // 3 texels RGB: (0,0,0), (3,0,0) mean 1 (not > 1), (3,3,0) mean 2.
        var img = Floats(3, 1, 3, 0, 0, 0, 3, 0, 0, 3, 3, 0);
        var mean = TextureSeries.Parse("mean(r,g,b)", img);
        var r = TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0, 1, 2 }, new[] { mean }, Opt(topBy: mean));
        Assert.Equal(1, r["texelCounts"]!["allSelectedChannelsZero"]!.GetValue<long>());
        var m = r["series"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == "mean(r,g,b)")!;
        Assert.Equal(1, m["above"]![0]!["count"]!.GetValue<long>());
        var top = r["top"]!["texels"]!.AsArray();
        Assert.Equal(2, top[0]!["x"]!.GetValue<int>());
        Assert.Equal(1, top[1]!["x"]!.GetValue<int>());
        // nonzero filter drops texel 0.
        var nz = TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0, 1, 2 }, new[] { mean }, Opt(nonZero: true));
        Assert.Equal(2, nz["texels"]!.GetValue<long>());
        Assert.Equal(3.0, nz["series"]![0]!["mean"]!.GetValue<double>());
    }

    [Fact]
    public void ExcludeAtLeastDropsSentinelTexelsAndPixelValuesAreRaw()
    {
        // 4 texels RG: (0.5, 0), (65024, 65024) sentinel, (2, 1), (NaN, 0): >= 65024 dropped, NaN kept (never compares).
        var img = Floats(4, 1, 2, 0.5, 0, 65024, 65024, 2, 1, double.NaN, 0);
        var o = Opt() with { ExcludeAtLeast = 65024 };
        var r = TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0, 1 }, Array.Empty<TextureSeries>(), o);
        Assert.Equal(3, r["texels"]!.GetValue<long>());
        Assert.Equal(1, r["texelCounts"]!["excludedAtLeast"]!.GetValue<long>());
        Assert.Contains(">= 65024", r["texelFilter"]!.GetValue<string>());
        Assert.Equal(2.0, r["series"]![0]!["max"]!.GetValue<double>());
        Assert.Null(TextureStats.Compute(img, TexelRegion.Whole(img), new[] { 0 }, Array.Empty<TextureSeries>(), Opt())["texelCounts"]!["excludedAtLeast"]);
        var px = GpuResourceBatchOperation.PixelValues(img, new List<(int X, int Y)> { (1, 0), (3, 0), (9, 0) });
        Assert.Equal(65024.0, px[0]!["values"]!["r"]!.GetValue<double>());
        Assert.Equal("NaN", px[1]!["values"]!["r"]!.GetValue<string>());
        Assert.Equal("pixel.out_of_range", px[2]!["error"]!.GetValue<string>());
    }

    [Fact]
    public void TopTiesAreRowMajorAndRegionsClip()
    {
        var img = Floats(2, 2, 1, 5, 5, 5, 1);
        var r = TextureStats.Compute(img, new TexelRegion(0, 0, 2, 2), new[] { 0 }, Array.Empty<TextureSeries>(), Opt(top: 2));
        var t = r["top"]!["texels"]!.AsArray();
        Assert.Equal((0, 0), (t[0]!["x"]!.GetValue<int>(), t[0]!["y"]!.GetValue<int>()));
        Assert.Equal((1, 0), (t[1]!["x"]!.GetValue<int>(), t[1]!["y"]!.GetValue<int>()));
        var sub = TextureStats.Compute(img, new TexelRegion(1, 1, 1, 1), new[] { 0 }, Array.Empty<TextureSeries>(), Opt());
        Assert.Equal(1.0, sub["series"]![0]!["max"]!.GetValue<double>());
    }

    [Fact]
    public void Luma709NeedsThreeChannelsAndUnknownChannelsAreRefused()
    {
        var img = Floats(1, 1, 3, 1, 1, 1);
        Assert.Throws<ArgumentException>(() => TextureSeries.Parse("luma709(r,g)", img));
        Assert.Throws<ArgumentException>(() => TextureSeries.Parse("mean(r,q)", img));
        Assert.Equal(1.0, TextureSeries.Parse("luma709(r,g,b)", img).Eval(img, 0), 12);
    }
}

public class TextureRenderAndCompareTests
{
    private static TextureImage Img(int w, int h, int n, double[] v, ChannelKind k = ChannelKind.Float) => new()
    {
        Width = w, Height = h, Format = "test", Layout = "test", Domain = "normalized",
        Channels = Enumerable.Range(0, n).Select(i => new TextureChannel(n == 1 ? "depth" : "rgba"[i].ToString(), k, 32)).ToArray(),
        Values = v,
    };

    [Fact]
    public void RenderRecordsMappingAndWritesItIntoThePng()
    {
        var img = Img(3, 1, 1, new[] { 0.5, 1.0, double.NaN });
        string path = Path.Combine(Directory.CreateTempSubdirectory("pix-cli-render-").FullName, "d.png");
        var m = new TextureRender.Mapping(new[] { 0 }, "linear", 0.5, 1.0, "test", 0, false, "turbo", 2);
        var d = TextureRender.Render(img, TexelRegion.Whole(img), m, path);
        Assert.Equal(1, d["nonFiniteTexels"]!["nan"]!.GetValue<long>());
        var png = PngInfo.Validate(path);
        Assert.Equal(6, png["width"]!.GetValue<int>());
        Assert.Equal("rgb", png["colorType"]!.GetValue<string>());
        string text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));
        Assert.Contains("display rendering, not the raw values", text);
        Assert.Contains("tEXt", text);
    }

    [Fact]
    public void TurboEndsAreDistinctFromSpecialColours()
    {
        Span<byte> lo = stackalloc byte[3], hi = stackalloc byte[3];
        TextureRender.Turbo(0, lo);
        TextureRender.Turbo(1, hi);
        Assert.NotEqual(TextureRender.NanColour, lo.ToArray());
        Assert.NotEqual(TextureRender.PosInfColour, hi.ToArray());
        Assert.True(lo[0] + lo[1] + lo[2] < hi[0] + hi[1] + hi[2]); // dark low end
        Assert.True(hi[0] > hi[2]); // red-ish high end
    }

    [Fact]
    public void CompareFindsRegionsBoundingBoxAndNaNRules()
    {
        // 4x3 single channel. B differs at (0,0) and the 8-connected pair (2,1),(3,2); NaN vs NaN equal at (1,0).
        double nan = double.NaN;
        var a = Img(4, 3, 1, new[] { 0, nan, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0 });
        var b = Img(4, 3, 1, new[] { 1, nan, 0, 0, 0, 0, 2, 0, 0, 0, 0, 3.0 });
        var r = TextureCompare.Compare(a, b, TexelRegion.Whole(a), new[] { 0 }, new TextureCompare.Options(0, 0, new double[] { 100 }, 10, 3), out var differs, out _);
        Assert.Equal(3, r["differingTexels"]!.GetValue<long>());
        Assert.Equal(1, r["channels"]![0]!["bothNaN"]!.GetValue<long>());
        Assert.Equal(2, r["regionCount"]!.GetValue<long>());
        var regions = r["regions"]!["items"]!.AsArray();
        Assert.Equal(2, regions[0]!["texels"]!.GetValue<long>());
        Assert.Equal(2, regions[0]!["boundingBox"]!["width"]!.GetValue<int>());
        var bbox = r["boundingBox"]!;
        Assert.Equal((0, 0, 4, 3), (bbox["x"]!.GetValue<int>(), bbox["y"]!.GetValue<int>(), bbox["width"]!.GetValue<int>(), bbox["height"]!.GetValue<int>()));
        Assert.Equal(3.0, r["channels"]![0]!["maxAbsDiff"]!.GetValue<double>());
        Assert.Equal(3.0, r["topTexels"]!["texels"]![0]!["maxAbsDiff"]!.GetValue<double>());
        Assert.Equal(12, differs.Length);
        // Tolerance 2.5 keeps only the 3.
        var t = TextureCompare.Compare(a, b, TexelRegion.Whole(a), new[] { 0 }, new TextureCompare.Options(2.5, 0, new double[] { 100 }, 10, 3), out _, out _);
        Assert.Equal(1, t["differingTexels"]!.GetValue<long>());
        // One-sided NaN differs.
        var c = Img(4, 3, 1, new[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0 });
        var n = TextureCompare.Compare(a, c, TexelRegion.Whole(a), new[] { 0 }, new TextureCompare.Options(0, 0, new double[] { 100 }, 10, 3), out _, out _);
        Assert.Equal(1, n["channels"]![0]!["nanMismatch"]!.GetValue<long>());
    }
}

public class MarkerWorkUnitTests
{
    [Fact]
    public void ClassifiesCallNamesExactly()
    {
        Assert.Equal("dispatch", GpuMarkerWorkOperation.Kind("Dispatch"));
        Assert.Equal("draw", GpuMarkerWorkOperation.Kind("DrawIndexedInstanced(36, 1, 0, 0, 0)"));
        Assert.Equal("barrier", GpuMarkerWorkOperation.Kind("ResourceBarrier"));
        Assert.Equal("clear", GpuMarkerWorkOperation.Kind("ClearUnorderedAccessViewUint"));
        Assert.Equal("copy", GpuMarkerWorkOperation.Kind("CopyBufferRegion"));
        Assert.Equal("other", GpuMarkerWorkOperation.Kind("DispatchSomethingElse"));
        Assert.All(GpuMarkerWorkOperation.Categories.Where(c => c.Shader), c => Assert.Contains(c.Category, new[] { "draw", "dispatch", "dispatchRays", "dispatchMesh", "executeIndirect", "dispatchGraph" }));
    }

    [Fact]
    public void ParsesBarrierEntries()
    {
        var one = GpuMarkerWorkOperation.ParseBarrierCall("<ResourceBarrier><this>x</this><NumBarriers>1</NumBarriers><pBarriers><Type>D3D12_RESOURCE_BARRIER_TYPE_UAV</Type><UAV><pResource>obj#9</pResource></UAV></pBarriers></ResourceBarrier>");
        Assert.Equal(1, one!.Value.Declared);
        Assert.Equal(new[] { "UAV" }, one.Value.Types);
        // Several entries: PIX wraps each in <Element> (fixture PresentCopy).
        var two = GpuMarkerWorkOperation.ParseBarrierCall("<ResourceBarrier><NumBarriers>2</NumBarriers><pBarriers><Element><Type>D3D12_RESOURCE_BARRIER_TYPE_TRANSITION</Type></Element><Element><Type>D3D12_RESOURCE_BARRIER_TYPE_UAV</Type></Element></pBarriers></ResourceBarrier>");
        Assert.Equal(new[] { "TRANSITION", "UAV" }, two!.Value.Types);
        Assert.Null(GpuMarkerWorkOperation.ParseBarrierCall("<ResourceBarrier><NumBarriers>x</NumBarriers></ResourceBarrier>"));
        Assert.Null(GpuMarkerWorkOperation.ParseBarrierCall(null));
    }
}

public class CpuTimelineUnitTests
{
    [Fact]
    public void ColumnArraysBecomeRowsWithExplicitNone()
    {
        var ctx = JsonNode.Parse("""
            {"engineContextId":17,"name":"CPU Timeline","type":"cpu","eventCount":2,"columns":{
              "1":{"name":"Name","values":["ExecuteCommandLists","SetName"]},
              "3":{"name":"Parent","values":[-1,0]},
              "4":{"name":"Global ID","values":[4294967295,7]},
              "260":{"name":"Moment","values":[5,6]}}}
            """)!.AsObject();
        var rows = GpuCpuTimelineOperation.Rows(ctx).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0]["parent"]);
        Assert.Null(rows[0]["globalId"]);
        Assert.Equal(0, rows[1]["parent"]!.GetValue<long>());
        Assert.Equal(7, rows[1]["globalId"]!.GetValue<long>());
        Assert.Equal(6, rows[1]["pixColumns"]!["Moment"]!.GetValue<long>());
    }
}

/// <summary>Texture atoms and marker work on the deterministic fixture (skipped when captures or host are absent).</summary>
public class TextureFixtureTests
{
    private static string? Ready() =>
        FixtureOracleTests.FixturePath("fixture-gpu.wpix") is { } c && ApiHostRunner.Locate() != null ? c : null;

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void StatsRenderAndCompareMatchFixtureOracle()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string[] flags = { "--analysis-flags", "ignore-incompatibilities" };
        JsonNode R(params string[] a) => Run(a.Concat(flags).ToArray());

        // Render target after the draw: 8,192 covered texels (PS invocations), the rest the clear colour (25,51,76).
        var rt = R("gpu.texture-stats", "--capture", capture, "--workspace", ws, "--global-id", "6", "--resource-name", "FixtureOffscreenRT",
                   "--domain", "stored", "--channels", "r,g,b", "--below", "10", "--above", "100", "--top", "1");
        var r = rt["regions"]![0]!["series"]![0]!;
        Assert.Equal(65536, r["count"]!.GetValue<long>());
        // Shaded texels are orange (red 255) or navy (red 0); the clear colour's red is 25 or 26.
        Assert.Equal(8192, r["above"]![0]!["count"]!.GetValue<long>() + r["below"]![0]!["count"]!.GetValue<long>());
        Assert.InRange(r["percentiles"]![4]!["value"]!.GetValue<double>(), 25, 26); // median = clear colour
        string artifact = rt["source"]!["artifact"]!["path"]!.GetValue<string>();

        // Depth after the draw (D32_FLOAT): 1.0 cleared, 0.5 under the triangle.
        var depth = R("gpu.texture-stats", "--capture", capture, "--workspace", ws, "--global-id", "6", "--resource-name", "FixtureDepth", "--below", "0.75", "--top", "0");
        var d = depth["regions"]![0]!["series"]![0]!;
        Assert.Equal("depth", d["name"]!.GetValue<string>());
        Assert.Equal(0.5, d["min"]!.GetValue<double>());
        Assert.Equal(1.0, d["max"]!.GetValue<double>());
        Assert.Equal(8192, d["below"]![0]!["count"]!.GetValue<long>());
        Assert.Equal(0, d["denormal"]!.GetValue<long>());

        // Depth rendered with false colour and an auto range of exactly [0.5, 1].
        var render = Run("gpu.texture-render", "--artifact", depth["source"]!["artifact"]!["path"]!.GetValue<string>(), "--workspace", ws);
        Assert.Equal("palette turbo", render["mapping"]!["output"]!.GetValue<string>());
        Assert.Equal(0.5, render["mapping"]!["range"]!["lo"]!.GetValue<double>());
        Assert.Equal(1.0, render["mapping"]!["range"]!["hi"]!.GetValue<double>());
        Assert.Equal(256, render["png"]!["width"]!.GetValue<int>());

        // Checker texture: 64x64, half white, half blue (blue channel 255 everywhere, red 0 on 2,048 texels).
        var checker = R("gpu.texture-stats", "--capture", capture, "--workspace", ws, "--global-id", "6", "--resource-name", "FixtureCheckerTex", "--domain", "stored", "--top", "0");
        var cr = checker["regions"]![0]!["series"]![0]!;
        Assert.Equal(2048, cr["zero"]!.GetValue<long>());
        Assert.Equal(255.0, checker["regions"]![0]!["series"]![2]!["min"]!.GetValue<double>());

        // RT after the clear (GID 4) vs after the draw (GID 6): the triangle's texels differ, one 8-connected region
        // inside the triangle's bounds; sizes and format equal. Side A from the artifact, side B replayed.
        var cmp = R("gpu.texture-compare", "--workspace", ws, "--artifact", artifact,
                    "--b-capture", capture, "--b-global-id", "4", "--b-resource-name", "FixtureOffscreenRT", "--diff-png", "true");
        var c = cmp["comparison"]!;
        Assert.Equal(8192, c["differingTexels"]!.GetValue<long>());
        Assert.Equal(1, c["regionCount"]!.GetValue<long>());
        var box = c["boundingBox"]!;
        Assert.InRange(box["x"]!.GetValue<int>(), 62, 66);
        Assert.InRange(box["width"]!.GetValue<int>(), 126, 130);
        Assert.Equal(256, cmp["diffPng"]!["width"]!.GetValue<int>());

        // Mismatched size is refused explicitly.
        var (text, exit) = PixRun.Run(new[] { "gpu.texture-compare", "--workspace", ws, "--artifact", artifact, "--b-artifact", checker["source"]!["artifact"]!["path"]!.GetValue<string>() });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("texture.mismatch", JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void MarkerWorkCountsFixtureWork()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // OffscreenPass (event 11): clear RT, clear depth, one draw.
        var off = Run("gpu.marker-work", "--capture", capture, "--workspace", ws, "--index", "11", "--expect-name", "OffscreenPass");
        Assert.Equal(3, off["work"]!["gpuWorkItems"]!.GetValue<long>());
        Assert.Equal(1, off["work"]!["shaderWorkItems"]!.GetValue<long>());
        Assert.Equal(2, off["work"]!["workItemsByKind"]!["clear"]!.GetValue<long>());
        // PresentCopy (event 24): 2 barriers + 1 copy, no shader work; it is the only such marker.
        var none = Run("gpu.marker-work", "--capture", capture, "--workspace", ws, "--without-shader-work", "true", "--outermost", "true");
        var markers = none["markers"]!.AsArray();
        Assert.Single(markers);
        Assert.Equal("PresentCopy", markers[0]!["marker"]!["name"]!.GetValue<string>());
        Assert.Equal(0, markers[0]!["work"]!["shaderWorkItems"]!.GetValue<long>());
        var pc = Run("gpu.marker-work", "--capture", capture, "--workspace", ws, "--index", "24", "--barrier-entries", "true");
        // main.cpp: two ResourceBarrier calls with two transitions each (RT -> COPY_SOURCE + back buffer -> COPY_DEST, and back).
        Assert.Equal(2, pc["barrierEntries"]!["calls"]!.GetValue<long>());
        Assert.Equal(4, pc["barrierEntries"]!["entries"]!.GetValue<long>());
        Assert.Equal(4, pc["barrierEntries"]!["declaredEntries"]!.GetValue<long>());
        Assert.Equal(4, pc["barrierEntries"]!["byType"]!["TRANSITION"]!.GetValue<long>());
    }

    [Fact]
    public void CpuTimelineMatchesFixtureSubmissions()
    {
        string? capture = Ready();
        if (capture == null || ApiHostRunner.Locate(HostKind.L2) == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var sum = Run("gpu.cpu-timeline", "--capture", capture, "--workspace", ws);
        Assert.Contains(sum["contexts"]!.AsArray(), c => c!["type"]!.GetValue<string>() == "cpu" && c["name"]!.GetValue<string>() == "CPU Timeline");
        Assert.Equal("absent", sum["scheduler"]!["schedulerContext"]!.GetValue<string>());
        Assert.True(sum["submissions"]!["momentOrder"]!["monotonicInEveryContext"]!.GetValue<bool>());
        var subs = Run("gpu.cpu-timeline", "--capture", capture, "--workspace", ws, "--view", "submissions")["submissions"]!.AsArray();
        // main.cpp: Signal (GID 1), ExecuteCommandLists (frame), ExecuteCommandLists (DXGI present prep), Signal (GID 10), Present (GID 11).
        Assert.Equal(new[] { "Signal", "ExecuteCommandLists", "ExecuteCommandLists", "Signal", "Present" }, subs.Select(s => s!["name"]!.GetValue<string>()));
        Assert.Equal(new long?[] { 1, null, null, 10, 11 }, subs.Select(s => s!["globalId"]?.GetValue<long>()));
        Assert.Equal("ExecuteCommandLists", subs[1]!["apiCall"]!["function"]!.GetValue<string>());
        Assert.Equal("Signal", subs[0]!["apiCall"]!["function"]!.GetValue<string>());
    }
}
