using System.Text;
using System.Text.Json.Nodes;
using PixCli.Operations;
using Xunit;

namespace PixCli.Tests;

/// <summary>G3.10 leaf decoding and the DXBC/DXIL container reader (no PIX needed).</summary>
public class BufferFieldDecoderTests
{
    private static JsonObject Leaf(string basic, string display, long bitOffset, long bitSize) => new()
    {
        ["path"] = "f", ["type"] = "t", ["basicType"] = basic, ["display"] = display, ["bitOffset"] = bitOffset, ["bitSize"] = bitSize,
    };

    [Fact]
    public void DecodesPixBasicTypes()
    {
        Assert.Equal(0.5, BufferFieldDecoder.Value(0x3F000000, 32, "FLOAT32", "SIGNED")!.GetValue<double>());
        Assert.Equal(1.0, BufferFieldDecoder.Value(0x3C00, 16, "FLOAT16", "SIGNED")!.GetValue<double>());
        Assert.Equal("NaN", BufferFieldDecoder.Value(0x7FC00000, 32, "FLOAT32", "SIGNED")!.GetValue<string>());
        Assert.Equal(-2L, BufferFieldDecoder.Value(0xFFFFFFFE, 32, "INT32", "SIGNED")!.GetValue<long>());
        Assert.Equal(4294967294UL, BufferFieldDecoder.Value(0xFFFFFFFE, 32, "INT32", "UNSIGNED")!.GetValue<ulong>());
        Assert.Equal(1.0, BufferFieldDecoder.Value(0xFF, 8, "INT8", "UNSIGNED_NORMALIZED")!.GetValue<double>());
        Assert.Equal(-1.0, BufferFieldDecoder.Value(0x80, 8, "INT8", "SIGNED_NORMALIZED")!.GetValue<double>());
        Assert.True(BufferFieldDecoder.Value(2, 32, "BOOL32", "SIGNED")!.GetValue<bool>());
        Assert.Null(BufferFieldDecoder.Value(0x12, 8, "FLOAT8M3E4S1", "SIGNED"));
    }

    [Fact]
    public void DecodesAtBitOffsetsAndBoundsChecks()
    {
        // Two floats then a 4-bit field at bit 68 (inside byte 8).
        var bytes = new byte[12];
        BitConverter.GetBytes(1.5f).CopyTo(bytes, 4);
        bytes[8] = 0xA0;
        Assert.Equal(1.5, BufferFieldDecoder.Decode(bytes, 0, Leaf("FLOAT32", "SIGNED", 32, 32))["value"]!.GetValue<double>());
        var bits = BufferFieldDecoder.Decode(bytes, 0, Leaf("INT32", "UNSIGNED", 68, 4));
        Assert.Equal(10UL, bits["value"]!.GetValue<ulong>());
        Assert.Equal("0xa", bits["raw"]!.GetValue<string>());
        Assert.Equal("out_of_range", BufferFieldDecoder.Decode(bytes, 8, Leaf("FLOAT32", "SIGNED", 32, 32))["state"]!.GetValue<string>());
    }

    private static byte[] Container(params string[] parts)
    {
        var body = new List<byte>();
        int header = 32 + 4 * parts.Length;
        var offsets = new List<int>();
        foreach (var p in parts)
        {
            offsets.Add(header + body.Count);
            body.AddRange(Encoding.ASCII.GetBytes(p));
            body.AddRange(BitConverter.GetBytes(4));
            body.AddRange(new byte[4]);
        }
        var b = new List<byte>(Encoding.ASCII.GetBytes("DXBC"));
        b.AddRange(new byte[16]);
        b.AddRange(BitConverter.GetBytes((ushort)1));
        b.AddRange(BitConverter.GetBytes((ushort)0));
        b.AddRange(BitConverter.GetBytes(header + body.Count));
        b.AddRange(BitConverter.GetBytes(parts.Length));
        foreach (var o in offsets) b.AddRange(BitConverter.GetBytes(o));
        b.AddRange(body);
        return b.ToArray();
    }

    [Fact]
    public void ReadsContainerIlType()
    {
        // Parts of the game's DXIL shadow shader and of the fixture's DXBC compute shader (gpu.shader-disassembly).
        var dxil = GpuShaderDisassemblyOperation.Container(Container("SFI0", "ISG1", "OSG1", "PSV0", "HASH", "DXIL"));
        Assert.Equal("DXIL", dxil["ilType"]!.GetValue<string>());
        Assert.Equal(6, dxil["parts"]!.AsArray().Count);
        Assert.Equal("DXBC", GpuShaderDisassemblyOperation.Container(Container("RDEF", "ISGN", "OSGN", "SHEX", "STAT"))["ilType"]!.GetValue<string>());
        Assert.Equal("empty", GpuShaderDisassemblyOperation.Container(Array.Empty<byte>())["format"]!.GetValue<string>());
        Assert.Null(GpuShaderDisassemblyOperation.Container(Encoding.ASCII.GetBytes("not a container at all, 32+ bytes long"))["ilType"]);
    }
}

/// <summary>G2.13, G4.7 and G3.10 against the fixture oracle (main.cpp / fixture.hlsl: cs_5_1 DXBC, /Zi /Od).</summary>
public class ShaderCodeFixtureTests
{
    [Fact]
    public void ComputeShaderIlMatchesFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.shader-disassembly", "--capture", capture, "--workspace", L2Fixture.Workspace(),
            "--global-id", "2", "--expect-name", "Dispatch", "--limit", "500");
        var s = Assert.Single(d["shaders"]!.AsArray())!;
        Assert.Equal(7, s["shaderId"]!.GetValue<int>());
        Assert.Equal("DXBC", s["ilType"]!.GetValue<string>());
        Assert.Equal("DXBC", s["containerIlType"]!.GetValue<string>());
        Assert.Equal("cs_5_1", s["compileOptions"]!["target"]!.GetValue<string>());
        Assert.Equal("CSMain", s["compileOptions"]!["entryPoint"]!.GetValue<string>());
        Assert.Contains(s["shaderBlob"]!["container"]!["parts"]!.AsArray(), p => p!["fourcc"]!.GetValue<string>() == "SHEX");
        // ISA comes from the adapter's driver or plugin: the RTX 5080 gives only PIX's placeholder (the AMD iGPU: AmdAdapterTests).
        Assert.Contains(s["isa"]!["state"]!.GetValue<string>(), new[] { "available", "unsupported_by_adapter" });
        var lines = d["text"]!["lines"]!.AsArray().Select(l => l!["text"]!.GetValue<string>()).ToList();
        Assert.Equal(s["il"]!["text"]!["lines"]!.GetValue<int>(), d["text"]!["total"]!.GetValue<int>());
        // CSMain: computeOut[id.x] = id.x * multiplier (fixture.hlsl line 47).
        int imul = lines.FindIndex(l => l.Contains("imul null, r0.x, vThreadID.x, CB0[1][0].x", StringComparison.Ordinal));
        Assert.True(imul > 0, string.Join("\n", lines));
        Assert.Contains("0x00000064", lines[imul], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("store_structured U0[0].x, vThreadID.x, l(0), r0.x", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("#line 47", StringComparison.Ordinal));
        Assert.True(File.Exists(s["il"]!["text"]!["path"]!.GetValue<string>()));
    }

    [Fact]
    public void DebuggerRunsToBreakpointAndStepsBack()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.shader-debugger", "--capture", capture, "--workspace", L2Fixture.Workspace(),
            "--global-id", "2", "--expect-name", "Dispatch", "--stage", "cs", "--invocation", "5",
            "--break-offsets", "136", "--break-lines", "47", "--evaluate", "r0.x", "--reverse-steps", "2", "--run-back", "true");
        Assert.Equal("DXBC", d["trace"]!["ilType"]!.GetValue<string>());
        var row = Assert.Single(d["invocationTable"]!["rows"]!.AsArray())!;
        Assert.Equal("CS", row["cells"]![1]!.GetValue<string>());
        Assert.Equal(100, d["start"]!["instructionOffset"]!.GetValue<int>()); // 0x64: imul
        var bps = d["breakpoints"]!.AsArray();
        Assert.Equal("set", bps.Single(b => b!["instructionOffset"] != null)!["state"]!.GetValue<string>());
        // 2610.28 maps source lines to offsets for DXIL traces only; the DXBC fixture answers E_FAIL.
        Assert.Equal("unresolved", bps.Single(b => b!["line"] != null)!["state"]!.GetValue<string>());

        var stops = d["run"]!["stops"]!.AsArray();
        Assert.Equal(2, stops.Count);
        Assert.Equal(136, stops[0]!["position"]!["instructionOffset"]!.GetValue<int>()); // store_structured
        Assert.True(stops[0]!["atBreakpoint"]!.GetValue<bool>());
        Assert.Equal(47, stops[0]!["position"]!["sourceLine"]!.GetValue<int>());
        var r0 = stops[0]!["changedSincePrevious"]!["items"]!.AsArray().Single(v => v!["name"]!.GetValue<string>() == "r0.x")!;
        Assert.Equal(10u, r0["bits"]!["uint"]!.GetValue<uint>()); // 5 * multiplier 2
        Assert.Equal("unsupported", stops[0]!["evaluate"]![0]!["state"]!.GetValue<string>());
        Assert.True(stops[1]!["atEnd"]!.GetValue<bool>());
        Assert.Equal(172, stops[1]!["position"]!["instructionOffset"]!.GetValue<int>()); // ret

        var back = d["reverse"]!["steps"]!.AsArray();
        Assert.Equal(new[] { 136, 100 }, back.Select(b => b!["position"]!["instructionOffset"]!.GetValue<int>()).ToArray());
        var undone = Assert.Single(back[1]!["undone"]!.AsArray())!;
        Assert.Equal("r0.x", undone["name"]!.GetValue<string>());
        Assert.True(d["reverse"]!["runBack"]!["atStart"]!.GetValue<bool>());
    }

    [Fact]
    public void BufferFormatsDecodeFixtureBuffers()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = L2Fixture.Workspace();
        var all = L2Fixture.Data("gpu.buffer-format", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");
        var cbv = all["buffers"]!["items"]!.AsArray().First(b => b!["stage"]!.GetValue<string>() == "PS" && b["binding"]!.GetValue<string>() == "CONSTANT")!;
        Assert.Contains("cbuffer FixtureConstants", cbv["format"]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(new[] { "tint.x", "tint.y", "tint.z", "tint.w", "offset.x", "offset.y", "offset.z", "offset.w" },
            cbv["format"]!["layout"]!["leaves"]!.AsArray().Select(l => l!["path"]!.GetValue<string>()).ToArray());

        static double[] Values(JsonNode e) => e["fields"]!.AsArray().Select(f => f!["value"]!.GetValue<double>()).ToArray();
        var c = L2Fixture.Data("gpu.buffer-format", "--capture", capture, "--workspace", ws, "--global-id", "6", "--stage", "PS", "--binding", "cbv", "--decode", "true");
        Assert.Equal(new[] { 1.0, 0.5, 0.25, 1.0, 0, 0, 0, 0 }, Values(Assert.Single(c["decoded"]!["elements"]!.AsArray())!));

        var vb = L2Fixture.Data("gpu.buffer-format", "--capture", capture, "--workspace", ws, "--global-id", "6", "--binding", "vb", "--decode", "true");
        Assert.Equal(new[] { 0.0, 0.5, 0.5, 0.5, 0 }, Values(vb["decoded"]!["elements"]![1]!)); // vertex 1: pos (0, 0.5, 0.5), uv (0.5, 0)

        var uav = L2Fixture.Data("gpu.buffer-format", "--capture", capture, "--workspace", ws, "--global-id", "2", "--binding", "uav", "--decode", "true", "--max-elements", "64");
        Assert.Equal("RWStructuredBuffer computeOut", uav["buffers"]!["items"]![0]!["format"]!["text"]!.GetValue<string>().Split('\n')[0].Replace("// ", "").Split(" (")[0]);
        var elements = uav["decoded"]!["elements"]!.AsArray();
        Assert.Equal(64, elements.Count);
        Assert.All(elements, e => Assert.Equal(e!["element"]!.GetValue<long>() * 2, e["fields"]![0]!["value"]!.GetValue<long>()));
    }
}
