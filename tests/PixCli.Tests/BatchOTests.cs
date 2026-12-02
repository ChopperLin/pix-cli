using System.Buffers.Binary;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Capture-free unit facts of batch O: GPU-reset evidence parsing, dropped counter columns, DDS layout.</summary>
public class GpuDriverEvidenceTests
{
    [Fact]
    public void RemovalReasonDecodesPixtoolsSignedHex()
    {
        // Verbatim from a failed fixture counter replay (2026-11-20): pixtool prints HRESULTs as signed hex.
        const string log = " 16.8: Replay: device has been removed. (0x-7785fffa: The GPU will not respond to more commands, most likely because of an invalid command passed by the calling application.\n";
        var r = GpuDriverEvents.RemovalReason(log)!;
        Assert.Equal("0x887A0006", r["hresult"]!.GetValue<string>());
        Assert.Equal("DXGI_ERROR_DEVICE_HUNG", r["name"]!.GetValue<string>());
        Assert.Null(GpuDriverEvents.RemovalReason("0.1: Analysis device: NVIDIA GeForce RTX 5080\n"));
    }

    [Fact]
    public void PluginFailureLinesAreFound()
    {
        const string log = " 13.1: GPU Plugin initialization failed: 0x81dd0100 () - This hardware configuration is unsupported by Perfworks.\n 13.1: GPU plugin disabled: initialization failed.\n 13.4: [LocalAnalysisEngine] Handling PIX_OP_API_GPU_CAPTURE_COLLECT_COUNTERS\n";
        var lines = GpuDriverEvents.PluginFailures(log);
        Assert.Equal(2, lines.Count);
        Assert.Contains("0x81dd0100", lines[0]);
    }

    [Fact]
    public void QueryOfAnEmptyFutureWindowIsNoneLoggedOrUnavailable()
    {
        var e = GpuDriverEvents.Query(DateTime.UtcNow.AddYears(5), DateTime.UtcNow.AddYears(5).AddSeconds(1));
        Assert.Contains(e["state"]!.GetValue<string>(), new[] { "none_logged", "unavailable" });
        Assert.False(GpuDriverEvents.Any(e));
    }

    [Fact]
    public void DroppedCounterColumnIsAnErrorNotNull()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-o-").FullName;
        string logPath = Path.Combine(dir, "save-event-list.pixtool.log");
        File.WriteAllText(logPath, " 13.1: GPU Plugin initialization failed: 0x81dd0100 () - unsupported by Perfworks.\n");
        var proc = new BoundedProcessResult(0, false, 1, "", "", 0, 0, false, false, "", "", Array.Empty<string>());
        var inv = new PixtoolRunner.Invocation(proc, logPath, Array.Empty<string>());
        const string csv = "Queue ID, Parent, Name, Global ID, CS Invocations, IA Primitives\n0, -1, Signal, 1, 0, 0\n";
        var ex = Assert.Throws<PixCliException>(() => GpuEventsOperation.EnsureCountersCollected(csv, new[] { "CS Invocations", "CTAs Completed", "D3D*" }, inv, null));
        Assert.Equal(ErrorCodes.CounterNotCollected, ex.Code);
        Assert.Equal("CTAs Completed", ex.Details!["missingCounters"]![0]!.GetValue<string>());
        Assert.Equal("D3D*", ex.Details["missingCounters"]![1]!.GetValue<string>()); // a wildcard that matched nothing
        Assert.Single(ex.Details["pluginFailure"]!.AsArray());
        GpuEventsOperation.EnsureCountersCollected(csv, new[] { "CS Invocations", "IA*" }, inv, null);
    }

    [Fact]
    public void CounterNamesWithRegexCharactersAreEscapedForPixtool()
    {
        // pixtool treats --counters as a regex with '*' -> '.*'; "(ns)" unescaped matched no column.
        Assert.Equal(@"TOP to EOP Duration \(ns\)", GpuEventsOperation.PixtoolCounterPattern("TOP to EOP Duration (ns)"));
        Assert.Equal(@"*Start Time \(ns\)", GpuEventsOperation.PixtoolCounterPattern("*Start Time (ns)"));
        Assert.Equal(@"gpu__time_duration\.sum", GpuEventsOperation.PixtoolCounterPattern("gpu__time_duration.sum"));
        Assert.Equal(@"VRAM Throughput\(%\)", GpuEventsOperation.PixtoolCounterPattern("VRAM Throughput(%)"));
        Assert.True(GpuEventsOperation.GlobMatches("TOP to EOP Duration (ns)", "TOP to EOP Duration (ns)"));
        Assert.True(GpuEventsOperation.GlobMatches("*Start Time (ns)", "EOP Start Time (ns)"));
        Assert.False(GpuEventsOperation.GlobMatches("gpu__time_duration.sum", "gpu__time_durationXsum"));
        Assert.False(GpuEventsOperation.GlobMatches("PS Invocations", "PS Invocations 2"));

        string dir = Directory.CreateTempSubdirectory("pix-cli-o-").FullName;
        string logPath = Path.Combine(dir, "save-event-list.pixtool.log");
        File.WriteAllText(logPath, "");
        var proc = new BoundedProcessResult(0, false, 1, "", "", 0, 0, false, false, "", "", Array.Empty<string>());
        var inv = new PixtoolRunner.Invocation(proc, logPath, Array.Empty<string>());
        const string csv = "﻿Queue ID, Parent, Name, Global ID, EOP Start Time (ns), TOP to EOP Duration (ns)\n0, -1, Signal, 1, 0, 0\n";
        GpuEventsOperation.EnsureCountersCollected(csv, new[] { "TOP to EOP Duration (ns)", "*Start Time (ns)" }, inv, null);
    }
}

public class DdsWriterTests
{
    [Fact]
    public void WritesDx10HeaderAndPacksRows()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-dds-").FullName;
        // 2x2 RGBA8 mip 0 with a 256-byte row pitch, 1x1 mip 1.
        var mip0 = new byte[256 + 8];
        for (int i = 0; i < 8; i++) { mip0[i] = (byte)(i + 1); mip0[256 + i] = (byte)(i + 11); }
        File.WriteAllBytes(Path.Combine(dir, "s0.bin"), mip0);
        File.WriteAllBytes(Path.Combine(dir, "s1.bin"), new byte[] { 21, 22, 23, 24 });
        JsonObject Sub(int s, int w, int h, int pitch, int row, string f) => new()
        {
            ["subresource"] = s,
            ["footprint"] = new JsonObject { ["width"] = w, ["height"] = h, ["depth"] = 1, ["rowPitch"] = pitch, ["rowSizeInBytes"] = row, ["numRows"] = h },
            ["artifact"] = new JsonObject { ["path"] = Path.Combine(dir, f) },
        };
        var desc = new JsonObject { ["dimension"] = "D3D12_RESOURCE_DIMENSION_TEXTURE2D", ["width"] = 2u, ["height"] = 2u, ["depthOrArraySize"] = 1u, ["mipLevels"] = 2, ["formatValue"] = 28u };
        string path = Path.Combine(dir, "t.dds");
        long payload = Dds.Write(path, desc, 2, 1, new List<JsonObject> { Sub(0, 2, 2, 256, 8, "s0.bin"), Sub(1, 1, 1, 4, 4, "s1.bin") });
        byte[] b = File.ReadAllBytes(path);
        Assert.Equal(20, payload);
        Assert.Equal(148 + 20, b.Length);
        Assert.Equal("DDS ", System.Text.Encoding.ASCII.GetString(b, 0, 4));
        Assert.Equal(124u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4 + 8)));   // height
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4 + 24)));  // mip count
        Assert.Equal("DX10", System.Text.Encoding.ASCII.GetString(b, 4 + 80, 4));
        Assert.Equal(28u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(128)));     // DXGI_FORMAT_R8G8B8A8_UNORM
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(132)));      // TEXTURE2D
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 13, 14, 15, 16, 17, 18, 21, 22, 23, 24 }, b[148..]);
    }
}

/// <summary>Registry facts of the batch O operations (no PIX run).</summary>
public class BatchORegistryTests
{
    [Theory]
    [InlineData("acquire.d3d-settings", "X5")]
    [InlineData("gpu.screenshot-planes", "G0.9")]
    [InlineData("gpu.root-signature-hlsl", "G1.9")]
    [InlineData("gpu.power-states", "G5.6")]
    [InlineData("gpu.work-graph-inputs", "G6.5")]
    [InlineData("gpu.export-dds", "G7.3")]
    [InlineData("gpu.shader-analysis", "S1")]
    public void OperationIsDescribedWithItsRow(string op, string row)
    {
        var (text, exit) = PixRun.Run(new[] { "describe", op });
        Assert.Equal(Program.ExitOk, exit);
        Assert.Contains(row, text);
    }

    [Fact]
    public void ExportDdsRequiresOut()
    {
        var (text, exit) = PixRun.Run(new[] { "gpu.export-dds", "--capture", "C:\\none.wpix", "--global-id", "1", "--api-object-id", "1" });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Contains("usage.invalid_argument", text);
    }
}

/// <summary>
/// Batch O rows closed on the fixtures (PIX 2610.28, RTX 5080). Skipped without the fixtures or the
/// hosts. Replaying tests take the machine-wide analysis lock through the hosts.
/// </summary>
public class BatchOFixtureTests
{
    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string Ws() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
    private static string? Gpu() => ApiHostRunner.Locate() == null ? null : FixtureOracleTests.FixturePath("fixture-gpu.wpix");

    [Fact]
    public void D3DSettingsListEveryDocumentedSetting()
    {
        if (ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        var d = Data("acquire.d3d-settings", "--workspace", Ws());
        Assert.Equal(10, d["debugLayer"]!.AsArray().Count);
        Assert.Equal(9, d["device"]!.AsArray().Count);
        Assert.Equal(5, d["dred"]!.AsArray().Count);
        var mode = d["debugLayer"]!.AsArray().Single(s => s!["setting"]!.GetValue<string>() == "MODE")!;
        Assert.Equal("present", mode["state"]!.GetValue<string>());
        Assert.Equal("APP_OPTION", mode["valueType"]!.GetValue<string>());
        Assert.Equal("not_implemented", d["messageBreakAndMute"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void ScreenshotPrimaryPlaneMatchesTheBackBuffer()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.screenshot-planes", "--capture", capture, "--workspace", Ws(), "--png", "true");
        var planes = d["planes"]!.AsArray();
        var primary = planes[0]!;
        Assert.Equal("present", primary["state"]!.GetValue<string>());
        Assert.Equal(256, primary["width"]!.GetValue<int>());
        Assert.Equal(256, primary["height"]!.GetValue<int>());
        Assert.Equal("DXGI_FORMAT_B8G8R8A8_UNORM", primary["format"]!.GetValue<string>());
        Assert.Equal(256L * 256 * 4, primary["artifact"]!["bytes"]!.GetValue<long>());
        Assert.All(planes.Skip(1), p => Assert.Equal("unavailable", p!["state"]!.GetValue<string>()));
        Assert.Equal("unavailable", d["presentEvent"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void RootSignatureHlslEqualsTheFixtureRootSignature()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.root-signature-hlsl", "--capture", capture, "--workspace", Ws(), "--global-id", "6", "--expect-name", "DrawInstanced");
        Assert.Equal("FixtureRootSignature", d["resolvedFrom"]!["rootSignatureName"]!.GetValue<string>());
        string define = d["define"]!["hlsl"]!.GetValue<string>();
        Assert.StartsWith("#define RootSig", define);
        foreach (var part in new[] { "ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT", "CBV(b0)", "SRV(t0, numDescriptors=1), visibility=SHADER_VISIBILITY_PIXEL", "UAV(u0, numDescriptors=1)", "RootConstants(num32BitConstants=1, b1)", "StaticSampler(s0", "FILTER_MIN_MAG_MIP_POINT", "TEXTURE_ADDRESS_CLAMP" })
            Assert.Contains(part, define);
        Assert.StartsWith("GlobalRootSignature globalRs =", d["stateObject"]!["hlsl"]!.GetValue<string>());
    }

    [Fact]
    public void PowerStatesStartAtStablePowerState()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var local = Data("gpu.power-states", "--workspace", Ws());
        Assert.NotEmpty(local["adapters"]!.AsArray());
        var d = Data("gpu.power-states", "--capture", capture, "--workspace", Ws());
        Assert.True(d["state"]?.GetValue<string>() == "present", d.ToJsonString());
        var names = d["powerStates"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "Stable Power State", "Default State" }, names);
        Assert.Equal("Stable Power State", d["startedAt"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void WorkGraphNodeCpuInputIsTheEntryRecord()
    {
        string? capture = ApiHostRunner.Locate() == null ? null : RaytracingFixtureTests.RtFixture("fixture-rt-wg.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.work-graph-inputs", "--capture", capture, "--workspace", Ws(), "--global-id", "8", "--expect-name", "DispatchGraph");
        var input = Assert.Single(d["nodeCpuInputs"]!.AsArray())!;
        Assert.Equal("present", input["state"]!.GetValue<string>());
        Assert.Equal(4, input["bytes"]!.GetValue<int>());
        Assert.Equal(100u, input["u32"]![0]!.GetValue<uint>()); // WgEntry input record { uint base = 100 }
        Assert.Equal("absent", d["mlirProgramCpuBindings"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void DdsOfTheCheckerTextureHoldsTheOraclePattern()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string outPath = Path.Combine(Ws(), "checker.dds");
        var d = Data("gpu.export-dds", "--capture", capture, "--workspace", Ws(), "--global-id", "6", "--api-object-id", "14", "--out", outPath);
        Assert.Equal(1, d["subresourceCount"]!.GetValue<int>());
        byte[] b = File.ReadAllBytes(outPath);
        Assert.Equal(148 + 64 * 64 * 4, b.Length);
        Assert.Equal(28u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(128))); // R8G8B8A8_UNORM
        for (int y = 0; y < 64; y += 5)
            for (int x = 0; x < 64; x += 3)
            {
                int o = 148 + (y * 64 + x) * 4;
                var expected = (x / 8 + y / 8) % 2 == 0 ? new byte[] { 255, 255, 255, 255 } : new byte[] { 0, 0, 255, 255 };
                Assert.Equal(expected, b[o..(o + 4)]);
            }
    }

    [Fact]
    public void ShaderAnalysisCompilesTheModernPsoForRdna4()
    {
        string? capture = ApiHostRunner.Locate() == null ? null : FixtureOracleTests.FixturePath(Path.Combine("modern", "fixture-modern.wpix"));
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var list = Data("gpu.shader-analysis", "--capture", capture, "--workspace", Ws(), "--global-id", "10", "--limit", "5");
        Assert.True(list["adapters"]!["total"]!.GetValue<int>() > 0);
        Assert.Equal("not_requested", list["compilations"]!["state"]!.GetValue<string>());
        var d = Data("gpu.shader-analysis", "--capture", capture, "--workspace", Ws(), "--global-id", "10", "--adapter", "gfx1201", "--max-instructions", "16");
        Assert.Equal("ModernBindlessPso", d["pipeline"]!["name"]!.GetValue<string>());
        var c = Assert.Single(d["compilations"]!.AsArray())!;
        Assert.Equal("present", c["state"]!.GetValue<string>());
        var shaders = c["result"]!["shaders"]!.AsArray();
        Assert.Equal(new[] { "PIX_SHADER_STAGE_VERTEX", "PIX_SHADER_STAGE_PIXEL" }, shaders.Select(s => s!["stage"]!.GetValue<string>()));
        foreach (var s in shaders)
        {
            Assert.True(s!["blockCount"]!.GetValue<int>() >= 1);
            Assert.True(s["instructionCount"]!.GetValue<int>() > 0);
            Assert.Contains(s["registerPressure"]!.AsArray(), r => r!["registerType"]!.GetValue<string>() == "VGPR" && r["allocated"]!.GetValue<int>() > 0);
        }
        Assert.NotEmpty(c["result"]!["instructionCategories"]!.AsArray());
    }
}
