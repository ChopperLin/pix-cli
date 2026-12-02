using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Pure decoding and matching for G1.6 / G1.7 / G4.2 / G4.6 (no PIX needed).</summary>
public class ModernDecodeTests
{
    [Fact]
    public void CommandSignatureRowsAndArgumentsDecode()
    {
        // PIX's detail rows for the fixture's ModernCommandSignature (gpu.object-inventory --api-object-id).
        var rows = JsonNode.Parse("""
            [{"level":0,"name":"obj#30 (ModernCommandSignature)","value":"D3D12 Command Signature"},
             {"level":1,"name":"Root Signature","value":"obj#19","link":{"view":"OBJECT_TABLE","apiObjectId":19}},
             {"level":1,"name":"Desc","value":""},
             {"level":2,"name":"ByteStride","value":"20"},{"level":2,"name":"NumArgumentDescs","value":"2"},{"level":2,"name":"NodeMask","value":"0"},
             {"level":2,"name":"ArgumentDesc[0]","value":""},{"level":3,"name":"Type","value":"CONSTANT"},{"level":3,"name":"RootParameterIndex","value":"0"},
             {"level":3,"name":"DestOffsetIn32BitValues","value":"0"},{"level":3,"name":"Num32BitValuesToSet","value":"1"},
             {"level":2,"name":"ArgumentDesc[1]","value":""},{"level":3,"name":"Type","value":"DRAW"}]
            """)!.AsArray();
        var sig = GpuIndirectArgsOperation.ParseSignature(rows);
        Assert.Equal(20u, sig["byteStride"]!.GetValue<uint>());
        Assert.Equal(19ul, sig["rootSignatureApiObjectId"]!.GetValue<ulong>());
        Assert.Equal(new[] { "CONSTANT", "DRAW" }, sig["argumentDescs"]!.AsArray().Select(a => a!["type"]!.ToString()).ToArray());

        var bytes = new byte[64];
        for (uint k = 0; k < 3; k++)
        {
            BitConverter.GetBytes(k).CopyTo(bytes, (int)(k * 20));
            BitConverter.GetBytes(6u).CopyTo(bytes, (int)(k * 20 + 4));
            BitConverter.GetBytes(1u).CopyTo(bytes, (int)(k * 20 + 8));
        }
        var cmds = GpuIndirectArgsOperation.Decode(bytes, 0, sig, maxCount: 3, executed: 2, maxCommands: 16);
        Assert.Equal(3, cmds.Count);
        Assert.Equal(new[] { true, true, false }, cmds.Select(c => c["executed"]!.GetValue<bool>()).ToArray());
        Assert.Equal(2u, cmds[2]["arguments"]![0]!["values"]![0]!.GetValue<uint>());
        var draw = cmds[1]["arguments"]![1]!["values"]!;
        Assert.Equal(6u, draw["VertexCountPerInstance"]!.GetValue<uint>());
        Assert.Equal(1u, draw["InstanceCount"]!.GetValue<uint>());

        // A buffer that ends early is an explicit error, never zeros.
        var shortCmds = GpuIndirectArgsOperation.Decode(new byte[30], 0, sig, maxCount: 2, executed: 2, maxCommands: 16);
        Assert.Contains("ends before", shortCmds[1]["arguments"]![1]!["error"]!.GetValue<string>());
    }

    [Fact]
    public void WaitsMatchTheSmallestSatisfyingSignal()
    {
        static GpuFenceEdgesOperation.FenceOp Op(uint q, int i, string kind, ulong fence, ulong value) => new(q, "q" + q, "graphics", i, i, kind, fence, value, null);
        var ops = new List<GpuFenceEdgesOperation.FenceOp>
        {
            Op(1, 0, "Signal", 3, 2),  // frame fence, waited on by the CPU
            Op(1, 1, "Signal", 4, 2),
            Op(18, 0, "Wait", 4, 2),
            Op(18, 8, "Signal", 12, 5),
            Op(18, 9, "Signal", 12, 3),
            Op(1, 2, "Wait", 12, 3),
            Op(1, 3, "Wait", 7, 1),    // nothing signals fence 7 on a GPU queue
        };
        var (edges, unmatchedWaits, unmatchedSignals) = GpuFenceEdgesOperation.Match(ops);
        Assert.Equal(2, edges.Count);
        Assert.Contains(edges, e => e.Signal.FenceId == 4 && e.Signal.QueueId == 1 && e.Wait.QueueId == 18);
        Assert.Contains(edges, e => e.Signal.FenceId == 12 && e.Signal.Value == 3 && e.Wait.Value == 3); // not the value-5 signal
        Assert.Equal(7ul, Assert.Single(unmatchedWaits).FenceId);
        Assert.Equal(new ulong?[] { 3, 12 }, unmatchedSignals.Select(s => s.FenceId).ToArray());
    }

    [Fact]
    public void FenceCallParametersParse()
    {
        var e = new GpuEvent(2, -1, "Wait", 6, 0, 0, Array.Empty<string>(), Array.Empty<KeyValuePair<string, string>>(), 0);
        var op = GpuFenceEdgesOperation.Parse(1, "q", "graphics", e,
            "<Wait><this>ID3D12CommandQueue obj#1</this><returnValue>S_OK</returnValue><pFence>obj#12</pFence><Value>2</Value></Wait>");
        Assert.Equal(12ul, op.FenceId);
        Assert.Equal(2ul, op.Value);
        Assert.Equal(1ul, op.QueueObjectId);
    }

    [Fact]
    public void ShaderOutputRefusalsAreNamed()
    {
        Assert.Contains("E_PIX_NOT_SUPPORT_HS_DS_GS", GpuShaderOutputOperation.Refusal("GS", "0x8ABC003A"));
        Assert.Contains("E_PIX_UNSUPPORTED_PRIMITIVE_TYPE", GpuShaderOutputOperation.Refusal("VS", "0x8ABC002E"));
        Assert.Contains("only for VS, GS and MS", GpuShaderOutputOperation.Refusal("PS", "0x8000FFFF"));
        Assert.Null(GpuShaderOutputOperation.Refusal("VS", "0x8000FFFF")); // a VS E_UNEXPECTED stays a failure
    }

    [Fact]
    public void NewDebuggerStagesParse()
    {
        static string Items(List<JsonObject> l) => string.Join(";", l.Select(o => $"{o["a"]},{o["b"]},{o["c"]}"));
        Assert.Equal("0,1,0", Items(ShaderInvocations.Parse("gs", "0,1", false, 1)));
        Assert.Equal("0,2,0", Items(ShaderInvocations.Parse("hs", "0,2", false, 1)));
        Assert.Equal("4,0,0", Items(ShaderInvocations.Parse("ds", "4", false, 1)));
        Assert.Equal("5,0,0", Items(ShaderInvocations.Parse("ms", "5", false, 1)));
        Assert.Equal("1,2,3", Items(ShaderInvocations.Parse("as", "1,2,3", false, 1)));
        Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => ShaderInvocations.Parse("ds", "1,2", false, 1)).Code);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => ShaderInvocations.Parse("gs", "1,2,3", false, 1)).Code);
    }
}

/// <summary>
/// Batch K against the "modern" fixture (fixtures/d3d12-modern-fixture/README.md): SM 6.6 bindless,
/// ExecuteIndirect, two queues with fences, enhanced barriers, mesh/amplification, GS and tessellation.
/// The capture is modern/fixture-modern.wpix in the fixture directory; skipped without it or the hosts.
/// </summary>
public class ModernFixtureTests
{
    private static string? Ready(bool l2 = true)
    {
        string? capture = FixtureOracleTests.FixturePath(Path.Combine("modern", "fixture-modern.wpix"));
        if (capture == null || ApiHostRunner.Locate() == null) return null;
        return !l2 || ApiHostRunner.Locate(HostKind.L2) != null ? capture : null;
    }

    private static string Ws() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

    private static JsonNode Data(string op, params string[] args)
    {
        var (text, exit) = PixRun.Run(new[] { op }.Concat(args).ToArray());
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static JsonNode Error(string op, params string[] args)
    {
        var (text, exit) = PixRun.Run(new[] { op }.Concat(args).ToArray());
        Assert.NotEqual(Program.ExitOk, exit);
        return JsonNode.Parse(text)!["error"]!;
    }

    [Fact]
    public void EventListsMatchOracle()
    {
        string? capture = Ready(l2: false);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        var direct = Data("gpu.events", "--capture", capture, "--workspace", ws, "--queue-id", "1", "--limit", "200")["events"]!.AsArray();
        Assert.Equal(61, direct.Count);
        var work = direct.Where(e => e!["globalId"] != null).ToDictionary(e => e!["globalId"]!.GetValue<long>(), e => e!["name"]!.GetValue<string>());
        var expected = new Dictionary<long, string>
        {
            [1] = "Signal", [2] = "Signal", [6] = "Wait", [7] = "ClearRenderTargetView", [8] = "ClearRenderTargetView", [9] = "Barrier",
            [10] = "DrawInstanced", [11] = "DrawInstanced", [12] = "DrawInstanced", [13] = "DrawInstanced", [14] = "ExecuteIndirect",
            [15] = "DrawInstanced", [16] = "DrawInstanced", [17] = "DispatchMesh", [18] = "DrawInstanced", [19] = "DrawInstanced",
            [20] = "Barrier", [21] = "ResourceBarrier", [22] = "CopyResource", [23] = "ResourceBarrier", [24] = "Signal", [25] = "Present",
        };
        Assert.Equal(expected, work);
        string[] markers = { "Frame", "Clear", "EnhancedBarriers", "BindlessPass", "IndirectPass", "MeshPass", "GeometryShaderPass", "TessellationPass", "EnhancedRestore", "PresentCopy" };
        Assert.All(markers, m => Assert.Contains(direct, e => e!["name"]!.GetValue<string>() == m && e["globalId"] == null));

        var compute = Data("gpu.events", "--capture", capture, "--workspace", ws, "--queue-id", "18")["events"]!.AsArray();
        Assert.Equal(new[] { "Wait", "Reset", "AsyncComputePass", "SetComputeRootSignature", "SetComputeRootUnorderedAccessView", "SetComputeRootUnorderedAccessView", "Dispatch", "Close", "Signal" },
            compute.Select(e => e!["name"]!.GetValue<string>()).ToArray());
        Assert.Equal(new long?[] { 3, null, null, null, null, null, 4, null, 5 }, compute.Select(e => e!["globalId"]?.GetValue<long>()).ToArray());
    }

    [Fact]
    public void FenceEdgesCrossBothQueues()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.fence-edges", "--capture", capture, "--workspace", Ws());
        Assert.Equal(2, d["summary"]!["crossQueueEdges"]!.GetValue<int>());
        Assert.Equal(0, d["summary"]!["unmatchedWaits"]!.GetValue<int>());
        var edges = d["edges"]!["items"]!.AsArray();
        var d2c = edges.Single(e => e!["fence"]!["name"]?.GetValue<string>() == "ModernFenceDirectToCompute")!;
        Assert.Equal((1u, 2L, 18u, 3L), (d2c["signal"]!["queueId"]!.GetValue<uint>(), d2c["signal"]!["globalId"]!.GetValue<long>(), d2c["wait"]!["queueId"]!.GetValue<uint>(), d2c["wait"]!["globalId"]!.GetValue<long>()));
        var c2d = edges.Single(e => e!["fence"]!["name"]?.GetValue<string>() == "ModernFenceComputeToDirect")!;
        Assert.Equal((18u, 5L, 1u, 6L), (c2d["signal"]!["queueId"]!.GetValue<uint>(), c2d["signal"]!["globalId"]!.GetValue<long>(), c2d["wait"]!["queueId"]!.GetValue<uint>(), c2d["wait"]!["globalId"]!.GetValue<long>()));
        // Frame-relative value V (the captured frame's sync value): each Wait equals its Signal.
        Assert.All(edges, e => Assert.Equal(e!["signalValue"]!.GetValue<ulong>(), e["waitValue"]!.GetValue<ulong>()));
        Assert.Contains(d["unmatchedSignals"]!.AsArray(), s => s!["fence"]!["name"]?.GetValue<string>() == "ModernFrameFence");
    }

    [Fact]
    public void ExecuteIndirectArgumentsDecode()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.indirect-args", "--capture", capture, "--workspace", Ws(), "--global-id", "14", "--expect-name", "ExecuteIndirect");
        Assert.Equal("ModernCommandSignature", d["commandSignature"]!["name"]!.GetValue<string>());
        Assert.Equal(20u, d["commandSignature"]!["byteStride"]!.GetValue<uint>());
        Assert.Equal(3u, d["call"]!["maxCommandCount"]!.GetValue<uint>());
        Assert.Equal(2u, d["count"]!["countBufferValue"]!.GetValue<uint>());
        Assert.Equal(2u, d["count"]!["executed"]!.GetValue<uint>());
        var cmds = d["commands"]!["items"]!.AsArray();
        Assert.Equal(new uint[] { 0, 1, 2 }, cmds.Select(c => c!["arguments"]![0]!["values"]![0]!.GetValue<uint>()).ToArray());
        Assert.Equal(new[] { true, true, false }, cmds.Select(c => c!["executed"]!.GetValue<bool>()).ToArray());
        Assert.All(cmds, c => Assert.Equal(6u, c!["arguments"]![1]!["values"]!["VertexCountPerInstance"]!.GetValue<uint>()));
        var x = d["pixExpansion"]!;
        Assert.True(x["countMatches"]!.GetValue<bool>());
        Assert.Equal(0, x["mismatches"]!.GetValue<int>());
        Assert.Equal(new long[] { 15, 16 }, x["items"]!.AsArray().Select(i => i!["globalId"]!.GetValue<long>()).ToArray());
    }

    [Fact]
    public void AccessedResourcesRevealBindlessReads()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        static List<(string? Name, uint Heap)> Dynamic(JsonNode d) => d["views"]!["items"]!.AsArray()
            .Where(v => v!["dynamicHeap"]!.GetValue<bool>())
            .Select(v => (v!["resource"]?["name"]?.GetValue<string>(), v["bindings"]![0]!["descriptorHeapIndex"]!.GetValue<uint>())).OrderBy(t => t.Item2).ToList();

        var nonUniform = Data("gpu.accessed-resources", "--capture", capture, "--workspace", ws, "--global-id", "11");
        Assert.Equal(new (string?, uint)[] { ("ModernRedTex", 5), ("ModernGreenTex", 6) }, Dynamic(nonUniform));
        Assert.All(nonUniform["views"]!["items"]!.AsArray().Where(v => v!["dynamicHeap"]!.GetValue<bool>()), v =>
        {
            Assert.Equal("access_pass", v!["origin"]!.GetValue<string>());
            Assert.Equal("PIX_RESOURCE_BINDLESS", v["bindings"]![0]!["bindingType"]!.GetValue<string>());
            Assert.Equal("PIX_GENERIC_PIPELINE_STAGE_PS", v["bindings"]![0]!["stage"]!.GetValue<string>());
        });
        Assert.Equal(new (string?, uint)[] { ("ModernEnhancedTex", 3) }, Dynamic(Data("gpu.accessed-resources", "--capture", capture, "--workspace", ws, "--global-id", "10")));
        Assert.Equal(new (string?, uint)[] { (null, 7) }, Dynamic(Data("gpu.accessed-resources", "--capture", capture, "--workspace", ws, "--global-id", "12")));
        var mesh = Data("gpu.accessed-resources", "--capture", capture, "--workspace", ws, "--global-id", "17");
        Assert.Equal(0, mesh["summary"]!["dynamicHeapViews"]!.GetValue<int>());
    }

    [Fact]
    public void BindingsAfterGatherShowHeapAndDynamicTableFlags()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        static List<JsonNode> Items(JsonNode d) => d["bindPoints"]!["items"]!.AsArray().Select(b => b!).ToList();

        var nonUniform = Items(Data("gpu.bindings", "--capture", capture, "--workspace", ws, "--global-id", "11", "--gather-accessed", "true"));
        var heap = nonUniform.Where(b => b["binding"]!.GetValue<string>() == "SRV_FROM_DESCRIPTOR_HEAP").ToList();
        Assert.Equal(new[] { "5:ModernRedTex", "6:ModernGreenTex" }, heap.Select(b => $"{b["index"]}:{b["apiName"]}").ToArray());
        Assert.All(heap, b => Assert.True(b["referenced"]!.GetValue<bool>() && !b["invalid"]!.GetValue<bool>() && b["dynamicIndex"] == null));
        Assert.Contains(nonUniform, b => b["binding"]!.GetValue<string>() == "SAMPLER_FROM_DESCRIPTOR_HEAP" && b["index"]!.GetValue<uint>() == 0);

        // The null SRV at heap index 7 names no API resource (object id 0, no name) and is not marked invalid.
        var nullSrv = Items(Data("gpu.bindings", "--capture", capture, "--workspace", ws, "--global-id", "12", "--gather-accessed", "true"))
            .Single(b => b["binding"]!.GetValue<string>() == "SRV_FROM_DESCRIPTOR_HEAP");
        Assert.Equal(7u, nullSrv["index"]!.GetValue<uint>());
        Assert.Equal(0ul, nullSrv["resource"]?["apiObjectId"]?.GetValue<ulong>() ?? 0ul);
        Assert.Equal("", nullSrv["apiName"]!.GetValue<string>());
        Assert.False(nullSrv["invalid"]!.GetValue<bool>());
        // PIX's GUI marks a binding invalid exactly when the record HRESULT failed (GpuPipelineResource.IsInvalid = Hr.Failed);
        // for the null SRV it succeeds, so PIX never flags it (batch N). PIX points every null slot at one placeholder engine resource.
        Assert.Equal("0x00000000", nullSrv["hresult"]!.GetValue<string>());
        Assert.Null(nullSrv["rootSignatureSource"]);

        // Descriptor table indexed with a constant: static without the pass, dynamic_resolved after it.
        var table = Data("gpu.bindings", "--capture", capture, "--workspace", ws, "--global-id", "13", "--gather-accessed", "true");
        Assert.Equal(0, table["summary"]!["outOfBoundsAccesses"]!.GetValue<int>());
        var used = Items(table).Single(b => b["binding"]!.GetValue<string>() == "SRV");
        Assert.Equal(("tableTextures[6]", "ModernGreenTex", "dynamic_resolved"), (used["shaderName"]!.GetValue<string>(), used["apiName"]!.GetValue<string>(), used["dynamicIndex"]!.GetValue<string>()));
        Assert.Equal(6u, used["rootSignatureSource"]!["descriptorHeapIndex"]!.GetValue<uint>());
        var before = Items(Data("gpu.bindings", "--capture", capture, "--workspace", ws, "--global-id", "13"));
        Assert.Equal(8, before.Count(b => b["binding"]!.GetValue<string>() == "SRV" && b["dynamicIndex"]!.GetValue<string>() == "static"));
    }

    [Fact]
    public void DebuggerTracesEveryStageAsDxil()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        JsonNode Debug(string gid, string stage, string inv)
        {
            var d = Data("gpu.shader-debug", "--capture", capture, "--workspace", ws, "--global-id", gid, "--stage", stage, "--invocation", inv, "--limit", "1");
            Assert.Equal("dxil", d["ilType"]!.GetValue<string>());
            Assert.Equal("available", d["sourceLevel"]!.GetValue<string>());
            Assert.True(d["steps"]!["completed"]!.GetValue<bool>());
            return d;
        }
        static Dictionary<string, string> Hlsl(JsonNode d) => d["final"]!["hlsl"]!.AsArray().ToDictionary(v => v!["name"]!.GetValue<string>(), v => v!["value"]!.GetValue<string>());
        static List<double?> IlFloats(JsonNode d) => d["final"]!["il"]!.AsArray().Select(v => v!["bits"]?["float"]?.GetValue<double?>()).ToList();

        // GS instance 1 emits the right quad (x 200..248) in (0.8, 0.6, 0.2).
        var gs = Hlsl(Debug("18", "gs", "0,1"));
        Assert.Equal(("200.000000", "248.000000", "0.800000012", "0.600000024"), (gs["c[0].x"], gs["c[1].x"], gs["color.x"], gs["color.y"]));
        // HS control point 1 = (192, 200).
        var hs = Debug("19", "hs", "0,1");
        Assert.Equal("1 (0x1)", Hlsl(hs)["cp"]);
        Assert.Contains(192.0, IlFloats(hs));
        Assert.Contains(200.0, IlFloats(hs));
        // DS: domain color from the patch constants (0.4, 0.8, 1.0).
        var ds = Hlsl(Debug("19", "ds", "0"));
        Assert.Equal(("0.400000006", "0.800000012", "1.00000000"), (ds["o.color.x"], ds["o.color.y"], ds["o.color.z"]));
        // MS thread 5 = group 1, thread 1: corner (120, 136).
        var ms = Hlsl(Debug("17", "ms", "5"));
        Assert.Equal(("1 (0x1)", "120.000000", "136.000000"), (ms["gid.x"], ms["corner.x"], ms["corner.y"]));
        // AS thread 1 writes the green payload color (0.2, 0.8, 0.2).
        var amp = Debug("17", "as", "1");
        Assert.Equal("1 (0x1)", Hlsl(amp)["gi"]);
        Assert.Contains(0.800000011920929, IlFloats(amp));
        // PS of the bindless draw: heap index 3 and the sampled ModernEnhancedTex color (0.2, 0.4, 0.6, 1).
        var ps = Debug("10", "ps", "32,32");
        var il = ps["final"]!["il"]!.AsArray();
        Assert.Contains(il, v => v!["value"]!.GetValue<string>() == "3 (0x3)");
        Assert.Equal(new[] { 0.2, 0.4, 0.6, 1.0 }, IlFloats(ps).Where(f => f is >= 0.01 and <= 1).Select(f => Math.Round(f!.Value, 6)).ToArray());
    }

    [Fact]
    public void DebuggerTracesRayGenAndWorkGraphEntry()
    {
        string? rt = RaytracingFixtureTests.RtFixture("fixture-rt.wpix"), wg = RaytracingFixtureTests.RtFixture("fixture-rt-wg.wpix");
        if (rt == null || wg == null || ApiHostRunner.Locate(HostKind.L2) == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        string ws = Ws();
        var rg = Data("gpu.shader-debug", "--capture", rt, "--workspace", ws, "--global-id", "6", "--stage", "raygen", "--invocation", "64,138", "--limit", "1");
        Assert.Equal("dxil", rg["ilType"]!.GetValue<string>());
        var h = rg["final"]!["hlsl"]!.AsArray().ToDictionary(v => v!["name"]!.GetValue<string>(), v => v!["value"]!.GetValue<string>());
        Assert.Equal(("64 (0x40)", "138 (0x8a)"), (h["p.x"], h["p.y"]));
        Assert.Equal("RayGen", rg["final"]!["callstack"]![0]!["function"]!.GetValue<string>());
        var node = Data("gpu.shader-debug", "--capture", wg, "--workspace", ws, "--global-id", "8", "--stage", "node", "--invocation", "1", "--limit", "1");
        Assert.Equal("WgEntry", node["final"]!["callstack"]![0]!["function"]!.GetValue<string>());
    }

    [Fact]
    public void ShaderOutputMeshAndRefusals()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        var ms = Data("gpu.shader-output", "--capture", capture, "--workspace", ws, "--global-id", "17", "--stage", "MS", "--max-vertices", "64")["outputs"]![0]!;
        Assert.Equal("TRILIST", ms["primitive"]!.GetValue<string>());
        Assert.Equal(12, ms["vertexCount"]!.GetValue<int>());
        var first = ms["vertices"]!["items"]![0]!;
        Assert.Equal(new[] { -0.9375, -0.0625, 0, 1 }, first["SV_POSITION"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray());
        Assert.Equal(0.8, Math.Round(first["COLOR"]![0]!.GetValue<double>(), 6));

        Assert.Equal(ErrorCodes.FeatureUnsupportedByPix, Error("gpu.shader-output", "--capture", capture, "--workspace", ws, "--global-id", "18", "--stage", "GS")["code"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.FeatureUnsupportedByPix, Error("gpu.shader-output", "--capture", capture, "--workspace", ws, "--global-id", "10", "--stage", "PS")["code"]!.GetValue<string>());
    }

    [Fact]
    public void EnhancedBarrierLayoutsInResourceStates()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.resource-states", "--capture", capture, "--workspace", Ws(), "--resource-name", "ModernEnhancedTex");
        var recs = d["records"]!["items"]!.AsArray().Select(r => r!).ToList();
        Assert.Equal(new long[] { 8, 9, 13, 20 }, recs.Select(r => r["globalId"]!.GetValue<long>()).ToArray());
        Assert.All(recs, r => Assert.Equal("barrier_layout", r["state"]!["kind"]!.GetValue<string>()));
        Assert.Equal(new[] { "LAYOUT_RENDER_TARGET", "LAYOUT_SHADER_RESOURCE", "LAYOUT_SHADER_RESOURCE", "LAYOUT_RENDER_TARGET" },
            recs.Select(r => r["state"]!["text"]!.GetValue<string>()).ToArray());
        Assert.Equal("Barrier", recs[1]["event"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void RenderTargetPixelsMatchOracle()
    {
        string? capture = Ready(l2: false);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Data("gpu.resource", "--capture", capture, "--workspace", Ws(), "--global-id", "19", "--resource-name", "ModernRT",
            "--pixel", "32,32;76,12;116,52;32,96;96,96;150,30;190,30;230,30;32,160;96,160;160,160;224,160;192,240;5,5");
        Assert.Equal(new[]
        {
            "336699FF", "FF0000FF", "00FF00FF", "00000000", "00FF00FF", "FFFF00FF", "00FFFFFF", "000000FF",
            "CC3333FF", "33CC33FF", "9933CCFF", "CC9933FF", "66CCFFFF", "000000FF",
        }, d["pixels"]!.AsArray().Select(p => p!["rawHex"]!.GetValue<string>()).ToArray());
    }
}
