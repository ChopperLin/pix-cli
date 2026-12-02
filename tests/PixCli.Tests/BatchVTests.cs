using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Batch V: static / wrapper gaps U2, U4, U9, U10, U13, U14, U16-U19. Pure parts (no PIX needed).</summary>
public class BatchVPureTests
{
    private static IReadOnlyList<GpuEvent> Tree(params (int Parent, string Name, long? Gid)[] rows) =>
        GpuEvent.BuildTree(rows.Select((r, i) => new GpuEvent.Raw(i, r.Parent, r.Name, r.Gid, new List<KeyValuePair<string, string>>())).ToList());

    [Fact]
    public void SubtreeIsRootThenDescendantsDepthBounded()
    {
        var t = Tree((-1, "Frame", null), (0, "Pass", null), (1, "Dispatch", 1), (0, "Draw", 2), (-1, "Present", 3), (1, "Inner", null), (5, "Copy", 4));
        Assert.Equal(new[] { 0, 1, 2, 3, 5, 6 }, GpuEventsOperation.Subtree(t, 0, null).Select(e => e.Index));
        Assert.Equal(new[] { 0, 1, 3 }, GpuEventsOperation.Subtree(t, 0, 1).Select(e => e.Index));
        Assert.Equal(new[] { 1, 2, 5, 6 }, GpuEventsOperation.Subtree(t, 1, null).Select(e => e.Index));
        Assert.Equal(new[] { 4 }, GpuEventsOperation.Subtree(t, 4, 3).Select(e => e.Index));
    }

    [Fact]
    public void ResourceHistoryRangeIsInclusiveAndKeepsOrder()
    {
        var usages = new[] { 3L, 7, 8, 9, 12 }.Select(g => (JsonNode)new JsonObject { ["globalId"] = g, ["name"] = "x" }).ToList();
        Assert.Equal(new long[] { 7, 8, 9 }, GpuResourceHistoryOperation.InRange(usages, 7, 9).Select(u => u["globalId"]!.GetValue<long>()));
        Assert.Equal(new long[] { 9, 12 }, GpuResourceHistoryOperation.InRange(usages, 9, null).Select(u => u["globalId"]!.GetValue<long>()));
        Assert.Equal(new long[] { 3 }, GpuResourceHistoryOperation.InRange(usages, null, 6).Select(u => u["globalId"]!.GetValue<long>()));
        Assert.Empty(GpuResourceHistoryOperation.InRange(usages, 10, 11));
    }

    [Fact]
    public void BottomLevelPagesLikeInstances()
    {
        var bl = JsonNode.Parse("{\"total\":5,\"items\":[{\"index\":0},{\"index\":1},{\"index\":2},{\"index\":3},{\"index\":4}]}")!.AsObject();
        var p0 = GpuAccelerationStructureOperation.PageBottomLevel(bl, 0, 2)!;
        Assert.Equal(5, p0["total"]!.GetValue<long>());
        Assert.Equal(2, p0["returned"]!.GetValue<int>());
        Assert.Equal(2, p0["nextCursor"]!.GetValue<int>());
        Assert.True(p0["truncated"]!.GetValue<bool>());
        var p2 = GpuAccelerationStructureOperation.PageBottomLevel(bl, 4, 2)!;
        Assert.Equal(4, p2["items"]![0]!["index"]!.GetValue<int>());
        Assert.Null(p2["nextCursor"]);
        Assert.False(p2["truncated"]!.GetValue<bool>());
        Assert.Equal(0, GpuAccelerationStructureOperation.PageBottomLevel(bl, 9, 2)!["returned"]!.GetValue<int>());
        var bad = JsonNode.Parse("{\"total\":3,\"items\":[{\"index\":0}]}")!.AsObject();
        Assert.Throws<PixCli.Contracts.PixCliException>(() => GpuAccelerationStructureOperation.PageBottomLevel(bad, 0, 2));
    }

    private static byte[] Floats(params float[] v)
    {
        var b = new byte[v.Length * 4];
        for (int i = 0; i < v.Length; i++) BitConverter.GetBytes(v[i]).CopyTo(b, i * 4);
        return b;
    }

    [Fact]
    public void BufferCompareCountsDifferingFloat4Elements()
    {
        var a = Floats(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, float.NaN, 0, 0, 0);
        var b = Floats(1, 2, 3, 4, 5, 6.5f, 7, 8, 9, 10, 11, 12, float.NaN, 0, 0, 1);
        var f = GpuBufferCompareOperation.ParseFormat("float4");
        var r = GpuBufferCompareOperation.Compare(a, b, new(f, 16, 0, 0, null, null, 50));
        Assert.Equal(4, r.ElementsA);
        Assert.Equal(4, r.Compared);
        Assert.Equal(2, r.Differing);
        Assert.Equal(new long[] { 1, 3 }, r.Differences.Select(d => d.Index));
        Assert.Equal(new[] { 1 }, r.Differences[0].Components);
        Assert.Equal(0.5, r.MaxAbsDiff[1]);
        Assert.Equal(new long[] { 0, 1, 0, 1 }, r.DifferingByComponent);
        Assert.Equal(2, r.Ranges.Count);
        // Tolerance absorbs 0.5 but not 1.0; NaN with equal bits is equal.
        var t = GpuBufferCompareOperation.Compare(a, b, new(f, 16, 0, 0, null, 0.6, 50));
        Assert.Equal(new long[] { 3 }, t.Differences.Select(d => d.Index));
        // Stride with padding: float2 in 16-byte elements compares x, y only.
        var p = GpuBufferCompareOperation.Compare(a, b, new(GpuBufferCompareOperation.ParseFormat("float2"), 16, 0, 0, null, null, 50));
        Assert.Equal(1, p.Differing);
        Assert.Equal(1, p.PaddingDiffers); // element 3's padding (0, 0) vs (0, 1)
        // Sizes differ: elements beyond the shorter side are not compared.
        var s = GpuBufferCompareOperation.Compare(a, b[..24], new(GpuBufferCompareOperation.ParseFormat("uint"), 4, 0, 0, null, null, 50));
        Assert.Equal(16, s.ElementsA);
        Assert.Equal(6, s.ElementsB);
        Assert.Equal(6, s.Compared);
        Assert.Equal(1, s.Differing);
        Assert.Throws<PixCli.Contracts.PixCliException>(() => GpuBufferCompareOperation.ParseFormat("float5"));
        Assert.Equal(8, GpuBufferCompareOperation.ParseFormat("half4").Bytes);
    }

    [Fact]
    public void BufferCompareOperationReadsSidecarsAndRefusesChangedFiles()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-bufcmp-").FullName;
        string a = Path.Combine(dir, "a.bin"), b = Path.Combine(dir, "b.bin");
        File.WriteAllBytes(a, Floats(1, 2, 3, 4, 5, 6, 7, 8));
        File.WriteAllBytes(b, Floats(1, 2, 3, 4, 5, 6, 7, 9));
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a))).ToLowerInvariant();
        File.WriteAllText(Path.Combine(dir, "a.buffer.json"), new JsonObject
        {
            ["schema"] = BufferArtifacts.SidecarSchema,
            ["event"] = new JsonObject { ["globalId"] = 2849 },
            ["resource"] = new JsonObject { ["apiObjectId"] = 1534 },
            ["artifact"] = new JsonObject { ["bytes"] = 32, ["sha256"] = sha },
        }.ToJsonString());
        var (text, exit) = PixRun.Run(new[] { "gpu.buffer-compare", "--a-artifact", a, "--b-artifact", b, "--format", "float4" });
        Assert.True(exit == Program.ExitOk, text);
        var d = JsonNode.Parse(text)!["data"]!;
        Assert.Equal(2, d["summary"]!["compared"]!.GetValue<long>());
        Assert.Equal(1, d["summary"]!["differing"]!.GetValue<long>());
        Assert.Equal(1, d["differences"]!["items"]![0]!["index"]!.GetValue<long>());
        Assert.Equal(9.0, d["differences"]!["items"]![0]!["b"]![3]!.GetValue<double>());
        Assert.Equal("verified sidecar a.buffer.json", d["a"]!["identity"]!.GetValue<string>());
        Assert.Equal(1534, d["a"]!["resource"]!["apiObjectId"]!.GetValue<int>());
        Assert.Equal("unknown", d["b"]!["identity"]!.GetValue<string>());

        File.WriteAllBytes(a, Floats(0, 2, 3, 4, 5, 6, 7, 8));
        var (text2, exit2) = PixRun.Run(new[] { "gpu.buffer-compare", "--a-artifact", a, "--b-artifact", b, "--format", "float4" });
        Assert.NotEqual(Program.ExitOk, exit2);
        Assert.Contains("artifact.invalid", text2);
    }

    [Fact]
    public void LegacyMarkerPrefixIsSplitAndVendorCallsAreRecognised()
    {
        var m = GpuMarkerWorkOperation.MarkerName("<deprecated - use pix3.h instead> nv.ngx.dlssd.Evaluate");
        Assert.Equal("nv.ngx.dlssd.Evaluate", m["text"]!.GetValue<string>());
        Assert.NotNull(m["pixPrefix"]);
        Assert.Null(GpuMarkerWorkOperation.MarkerName("DLSS_RR")["pixPrefix"]);
        Assert.True(GpuMarkerWorkOperation.IsVendorExtensionCall("NvAPI_D3D12_SetNvShaderExtnSlotSpace"));
        Assert.True(GpuMarkerWorkOperation.IsVendorExtensionCall("NGX_D3D12_EVALUATE_FEATURE"));
        Assert.False(GpuMarkerWorkOperation.IsVendorExtensionCall("ResourceBarrier"));
        Assert.False(GpuMarkerWorkOperation.IsVendorExtensionCall("nv.ngx.dlssd.Evaluate"));
    }

    private static JsonObject SamplerRow(uint index, string minLod, string maxLod) => new()
    {
        ["index"] = index,
        ["kind"] = "Sampler",
        ["resourceApiObjectId"] = null,
        ["fields"] = new JsonArray(
            new JsonObject { ["level"] = 0u, ["name"] = "Filter", ["value"] = "MIN_MAG_LINEAR_MIP_POINT" },
            new JsonObject { ["level"] = 0u, ["name"] = "AddressU", ["value"] = "CLAMP" },
            new JsonObject { ["level"] = 0u, ["name"] = "MipLODBias", ["value"] = "0.00000f" },
            new JsonObject { ["level"] = 0u, ["name"] = "MaxAnisotropy", ["value"] = 1 },
            new JsonObject { ["level"] = 0u, ["name"] = "BorderColor", ["value"] = "(0.00000f, 0.00000f, 0.00000f, 0.00000f)" },
            new JsonObject { ["level"] = 0u, ["name"] = "MinLOD", ["value"] = minLod },
            new JsonObject { ["level"] = 0u, ["name"] = "MaxLOD", ["value"] = maxLod }),
    };

    [Fact]
    public void DescriptorHeapCrossCheckSkipsOtherHeapBindingsAndKeepsBothSamplerSources()
    {
        // The DLSSRR-ON 2823 shape: a sampler heap requested; SRV / UAV indices belong to the CBV/SRV/UAV heap.
        var api = JsonNode.Parse("""
            {"state":"available","bindings":[
              {"slot":2,"viewType":"PIX_RESOURCE_SAMPLER","rootParameterIndex":3,"descriptorHeapIndex":5,
               "samplerDesc":{"Filter":"D3D12_FILTER_MIN_MAG_LINEAR_MIP_POINT","AddressU":"D3D12_TEXTURE_ADDRESS_MODE_CLAMP","MipLODBias":0,"MaxAnisotropy":1,"BorderColor":[0,0,0,0],"MinLOD":0,"MaxLOD":0}},
              {"slot":3,"viewType":"PIX_RESOURCE_SHADER_RESOURCE_VIEW","rootParameterIndex":2,"descriptorHeapIndex":122575,"resource":{"apiObjectId":63621}},
              {"slot":16,"viewType":"PIX_RESOURCE_UNORDERED_ACCESS_VIEW","rootParameterIndex":4,"descriptorHeapIndex":122588,"resource":{"apiObjectId":60530}},
              {"slot":0,"viewType":"PIX_RESOURCE_CONSTANT_BUFFER_VIEW","rootParameterIndex":0,"descriptorHeapIndex":null}]}
            """)!.AsObject();
        var probes = new List<JsonObject> { SamplerRow(5, "-3.40282e+38f", "FLT_MAX") };
        string kind = GpuDescriptorHeapsOperation.HeapKind(probes);
        Assert.Equal("sampler", kind);
        var c = GpuDescriptorHeapsOperation.CrossCheck(api, probes, 41319, 12028, kind);
        Assert.Equal(0, c["comparedBindings"]!.GetValue<int>());
        Assert.Equal(2, c["notApplicable"]!.GetValue<int>());
        Assert.Equal(1, c["samplers"]!["compared"]!.GetValue<int>());
        Assert.Equal(0, c["samplers"]!["agreeing"]!.GetValue<int>());
        Assert.Equal(1, c["samplers"]!["fieldDisagreements"]!["MinLOD"]!.GetValue<int>());
        Assert.Equal(1, c["samplers"]!["fieldDisagreements"]!["MaxLOD"]!.GetValue<int>());
        Assert.Null(c["samplers"]!["fieldDisagreements"]!["Filter"]);
        var fields = c["rows"]![0]!["samplerFields"]!.AsArray();
        var maxLod = fields.Single(f => f!["field"]!.GetValue<string>() == "MaxLOD")!;
        Assert.Equal(0, maxLod["pixApi"]!.GetValue<int>());
        Assert.Equal("FLT_MAX", maxLod["descriptorHeapView"]!.GetValue<string>());
        Assert.True(fields.Single(f => f!["field"]!.GetValue<string>() == "BorderColor")!["agrees"]!.GetValue<bool>());
        Assert.True(fields.Single(f => f!["field"]!.GetValue<string>() == "MipLODBias")!["agrees"]!.GetValue<bool>());

        // Same sampler, sources agree; and an index beyond the heap's rows is not applicable either.
        var agreeing = GpuDescriptorHeapsOperation.CrossCheck(api, new List<JsonObject> { SamplerRow(5, "0.00000f", "0.00000f") }, 41319, 12028, "sampler");
        Assert.Equal(1, agreeing["samplers"]!["agreeing"]!.GetValue<int>());
        var view = GpuDescriptorHeapsOperation.CrossCheck(api, new List<JsonObject>
        {
            new() { ["index"] = 122575u, ["kind"] = "SRV", ["resourceApiObjectId"] = 63621ul, ["fields"] = new JsonArray() },
        }, 41320, 122580, "cbv_srv_uav");
        Assert.Equal(1, view["comparedBindings"]!.GetValue<int>());
        Assert.Equal(1, view["agreeing"]!.GetValue<int>());
        Assert.Equal(2, view["notApplicable"]!.GetValue<int>()); // the sampler and index 122588 >= 122580 rows
    }

    [Fact]
    public void StateRecoveryNamesRaytracingAtoms()
    {
        var queue = new JsonObject { ["id"] = 1 };
        var t = Tree((-1, "DispatchRays", 2779), (-1, "Dispatch", 2782), (-1, "DispatchGraph", 9));
        var r = GpuStateOperation.StateRecovery(t[0], queue)!;
        Assert.Equal("use_raytracing_atoms", r["action"]!.GetValue<string>());
        Assert.Contains("gpu.shader-tables --global-id 2779", r["detail"]!.GetValue<string>());
        Assert.Null(GpuStateOperation.StateRecovery(t[1], queue));
        Assert.Equal("use_work_graph_atom", GpuStateOperation.StateRecovery(t[2], queue)!["action"]!.GetValue<string>());
    }

    [Fact]
    public void CpuTimelineLinksResolveToRows()
    {
        var timeline = JsonNode.Parse("""
            {"eventContexts":[
              {"engineContextId":1,"type":"graphics","name":"Graphics Queue 0","eventCount":0,"columns":{}},
              {"engineContextId":17,"type":"cpu","name":"CPU Timeline","eventCount":3,"columns":{
                "1":{"name":"Name","values":["ModifyResourcesFromCPU1","ExecuteCommandLists","SetName"]},
                "3":{"name":"Parent","values":[-1,-1,-1]},
                "4":{"name":"Global ID","values":[-1,-1,-1]},
                "256":{"name":"Api Call Data","values":["","<ExecuteCommandLists><NumCommandLists>1</NumCommandLists></ExecuteCommandLists>",""]},
                "260":{"name":"Moment","values":[10,11,12]}}}]}
            """)!.AsObject();
        var warnings = new List<JsonObject>
        {
            JsonNode.Parse("""
                {"instances":[{"cells":[
                  {"text":"#1 (CPU Timeline)","kind":"link","target":{"view":"EVENT_LIST_BY_QUEUE_ID","engineContextId":17,"queueId":1}},
                  {"text":"#9 (CPU Timeline)","kind":"link","target":{"view":"EVENT_LIST_BY_QUEUE_ID","engineContextId":17,"queueId":9}},
                  {"text":"#2 (Graphics)","kind":"link","target":{"view":"EVENT_LIST_BY_QUEUE_ID","engineContextId":1,"queueId":2}},
                  {"text":"#5 (Global ID)","kind":"link","target":{"view":"EVENT_LIST_BY_GLOBAL_ID","globalId":5}}]}]}
                """)!.AsObject(),
        };
        var s = CpuTimelineLinks.Resolve(warnings, timeline);
        Assert.Equal(3, s["links"]!.GetValue<int>());
        Assert.Equal(1, s["resolved"]!.GetValue<int>());
        Assert.Equal(1, s["notFound"]!.GetValue<int>());
        Assert.Equal(1, s["notCpuContext"]!.GetValue<int>());
        var cell = warnings[0]["instances"]![0]!["cells"]![0]!["target"]!;
        Assert.Equal("ExecuteCommandLists", cell["cpuTimelineEvent"]!["name"]!.GetValue<string>());
        Assert.Equal(11, cell["cpuTimelineEvent"]!["moment"]!.GetValue<long>());
        Assert.Equal("ExecuteCommandLists", cell["cpuTimelineEvent"]!["apiCall"]!["function"]!.GetValue<string>());
    }

    [Fact]
    public void EventPairingUsesNamesAndPositionAndNeverGuesses()
    {
        var a = Tree(
            (-1, "Frame", null),             // 0
            (0, "Shadows", null),            // 1
            (1, "Draw", 1),                  // 2
            (0, "Reflection Denoise", null), // 3 only in A
            (3, "Dispatch", 2),              // 4
            (0, "Blur", null),               // 5 (x2 in A, x1 in B: ambiguous)
            (5, "Dispatch", 5),              // 6
            (0, "Blur", null),               // 7
            (7, "Dispatch", 6),              // 8
            (0, "Post", null),               // 9
            (9, "Dispatch", 3),              // 10
            (9, "Dispatch", 4),              // 11
            (9, "SetPipelineState", null));  // 12 state call: not matched
        var b = Tree(
            (-1, "Frame", null),             // 0
            (0, "Shadows", null),            // 1
            (1, "Draw", 1),                  // 2
            (0, "DLSS Prepare", null),       // 3 only in B
            (3, "Dispatch", 9),              // 4
            (0, "Blur", null),               // 5
            (5, "Dispatch", 5),              // 6
            (0, "Post", null),               // 7
            (7, "Dispatch", 3),              // 8
            (7, "Dispatch", 4));             // 9
        var pairs = GpuMatchOperation.PairEvents(a, b);
        string Of(int? ia, int? ib) => pairs.Single(p => p.A == ia && p.B == ib).Status;
        Assert.Equal("paired", Of(0, 0));
        Assert.Equal("paired", Of(2, 2));
        Assert.Equal("unique_name", pairs.Single(p => p.A == 1).Evidence["rule"]!.GetValue<string>());
        Assert.Equal("only-a", Of(3, null));
        Assert.Equal("parent_only_in_a", pairs.Single(p => p.A == 4).Evidence["rule"]!.GetValue<string>());
        Assert.Equal("only-b", Of(null, 3));
        Assert.Equal("ambiguous", Of(5, null));
        Assert.Equal("ambiguous", Of(7, null));
        Assert.Equal("ambiguous", Of(null, 5));
        Assert.Equal("parent_ambiguous", pairs.Single(p => p.A == 6).Evidence["rule"]!.GetValue<string>());
        Assert.Equal("paired", Of(10, 8));
        Assert.Equal("ordinal_equal_count", pairs.Single(p => p.A == 11).Evidence["rule"]!.GetValue<string>());
        Assert.DoesNotContain(pairs, p => p.A == 12);

        // Equal counts but out of order relative to a uniquely named sibling: ambiguous, not paired.
        var c = Tree((-1, "Barrier", 1), (-1, "Copy", 2), (-1, "Barrier", 3));
        var d = Tree((-1, "Barrier", 1), (-1, "Barrier", 2), (-1, "Copy", 3));
        var cd = GpuMatchOperation.PairEvents(c, d);
        Assert.Equal("paired", cd.Single(p => p.A == 1).Status);
        Assert.All(cd.Where(p => p.A is 0 or 2 || p.B is 0 or 1), p => Assert.Equal("ambiguous", p.Status));

        var tree = GpuMatchOperation.MarkerTreeDiff(a, b);
        Assert.Equal("only-a", tree.Single(r => r.Path == "Frame / Reflection Denoise").Status);
        Assert.Equal("only-b", tree.Single(r => r.Path == "Frame / DLSS Prepare").Status);
        var blur = tree.Single(r => r.Path == "Frame / Blur");
        Assert.Equal(("both", 2, 1), (blur.Status, blur.CountA, blur.CountB));
    }

    private static JsonObject Res(ulong id, string name, int width) => new()
    {
        ["apiObjectId"] = id, ["name"] = name, ["desc"] = new JsonObject { ["Dimension"] = "TEXTURE2D", ["Width"] = width },
    };

    [Fact]
    public void ResourcePairingByNameThenDescription()
    {
        var a = new[] { Res(63638, "_ReflectionTracedBuffer", 1920), Res(1, "VB", 12), Res(2, "VB", 24), Res(3, "IB", 6), Res(4, "IB", 6), Res(5, "", 1), Res(6, "OnlyA", 1) };
        var b = new[] { Res(66580, "_ReflectionTracedBuffer", 1920), Res(11, "VB", 24), Res(12, "VB", 12), Res(13, "IB", 6), Res(14, "IB", 6), Res(15, "OnlyB", 2) };
        var p = GpuMatchOperation.PairResources(a, b);
        var traced = p.Single(x => x.A?["apiObjectId"]!.GetValue<ulong>() == 63638);
        Assert.Equal(("paired", 66580ul, "unique_name"), (traced.Status, traced.B!["apiObjectId"]!.GetValue<ulong>(), traced.Evidence["rule"]!.GetValue<string>()));
        Assert.True(traced.Evidence["descEqual"]!.GetValue<bool>());
        var vb = p.Single(x => x.A?["apiObjectId"]!.GetValue<ulong>() == 1);
        Assert.Equal(("paired", 12ul, "name_and_desc"), (vb.Status, vb.B!["apiObjectId"]!.GetValue<ulong>(), vb.Evidence["rule"]!.GetValue<string>()));
        Assert.Equal(4, p.Count(x => x.Status == "ambiguous")); // IB x2 on each side, same desc
        Assert.Equal("only-a", p.Single(x => x.A?["name"]!.GetValue<string>() == "OnlyA").Status);
        Assert.Equal("only-b", p.Single(x => x.B?["name"]!.GetValue<string>() == "OnlyB").Status);
        Assert.DoesNotContain(p, x => x.A?["apiObjectId"]!.GetValue<ulong>() == 5);
    }

    [Fact]
    public void PsoPairingByCoBindingAndUniqueNames()
    {
        GpuMatchOperation.Pso P(ulong id, string name, params long[] g) => new(id, name, g.ToList());
        var a = new Dictionary<ulong, GpuMatchOperation.Pso> { [1] = P(1, "Lit", 10, 11), [2] = P(2, "Blur", 12), [3] = P(3, "Sky", 13), [4] = P(4, "Lit", 14) };
        var b = new Dictionary<ulong, GpuMatchOperation.Pso> { [9] = P(9, "Lit", 20, 21), [8] = P(8, "Blur2", 22), [7] = P(7, "Sky", 30), [6] = P(6, "Lit", 31) };
        var atA = new Dictionary<long, ulong> { [10] = 1, [11] = 1, [12] = 2, [13] = 3, [14] = 4 };
        var atB = new Dictionary<long, ulong> { [20] = 9, [21] = 9, [22] = 8, [30] = 7, [31] = 6 };
        var pairs = GpuMatchOperation.PairPsos(a, b, new[] { (10L, 20L), (11L, 21L), (12L, 22L) }, atA, atB);
        var lit = pairs.Single(p => p.A?.Id == 1);
        Assert.Equal(("paired", 9ul, "co_bound"), (lit.Status, lit.B!.Id, lit.Evidence["rule"]!.GetValue<string>()));
        Assert.Equal(2, lit.Evidence["pairedWorkItems"]!.GetValue<int>());
        Assert.Equal("co_bound_names_differ", pairs.Single(p => p.A?.Id == 2).Evidence["rule"]!.GetValue<string>());
        Assert.Equal(("paired", "unique_name"), (pairs.Single(p => p.A?.Id == 3).Status, pairs.Single(p => p.A?.Id == 3).Evidence["rule"]!.GetValue<string>()));
        Assert.Equal(7ul, pairs.Single(p => p.A?.Id == 3).B!.Id);
        // PSO 4 'Lit' is not co-bound; after co-binding, A has one remaining 'Lit' (4) and B one (6): unique among the rest.
        Assert.Equal(6ul, pairs.Single(p => p.A?.Id == 4).B!.Id);
    }
}

/// <summary>Batch V against the fixtures, static paths only (PIX API document reads, no replay).</summary>
public class BatchVFixtureTests
{
    private static string? Gpu(string name = "fixture-gpu.wpix") => ApiHostRunner.Locate() == null ? null : FixtureOracleTests.FixturePath(name);

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string Ws() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

    [Fact]
    public void EventsSubtreeMatchesFixtureTree()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        // fixture main.cpp: Frame (2) > ComputePass (4) > Dispatch (GID 2), ResourceBarrier (GID 3).
        var d = Run("gpu.events", "--capture", capture, "--workspace", ws, "--subtree", "4", "--has-global-id", "true");
        Assert.Equal(new[] { "Dispatch", "ResourceBarrier" }, d["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()));
        Assert.Equal("ComputePass", d["subtree"]!["root"]!["name"]!.GetValue<string>());
        Assert.Equal(7, d["subtree"]!["events"]!.GetValue<int>()); // ComputePass + 4 state calls + 2 work items
        var top = Run("gpu.events", "--capture", capture, "--workspace", ws, "--subtree", "2", "--subtree-depth", "1", "--parent", "2");
        Assert.Equal(new[] { "SetDescriptorHeaps", "ComputePass", "OffscreenPass", "PresentCopy" }, top["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()));
        var (text, exit) = PixRun.Run(new[] { "gpu.events", "--capture", capture, "--workspace", ws, "--subtree", "999" });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Contains("event.not_found", text);
    }

    [Fact]
    public void ResourceHistoryGlobalIdRange()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("gpu.resource-history", "--capture", capture, "--workspace", Ws(), "--resource-name", "FixtureOffscreenRT", "--from-global-id", "7", "--to-global-id", "8");
        Assert.Equal(new[] { 7, 8 }, d["usages"]!["items"]!.AsArray().Select(u => u!["globalId"]!.GetValue<int>()));
        Assert.Equal(4, d["globalIdRange"]!["usagesAll"]!.GetValue<int>());
        Assert.Equal("incomplete", d["reconciliation"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void MarkerWorkFlagsRangesWithoutShaderWork()
    {
        string? capture = Gpu();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        // PresentCopy (24): 2 barriers + CopyResource, no draw / dispatch.
        var d = Run("gpu.marker-work", "--capture", capture, "--workspace", ws, "--index", "24", "--expect-name", "PresentCopy");
        Assert.Equal(new[] { "no_shader_work" }, d["work"]!["flags"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.False(d["work"]!["hasDrawOrDispatch"]!.GetValue<bool>());
        Assert.Equal(2, d["work"]!["workItemsByKind"]!["barrier"]!.GetValue<int>());
        Assert.Equal(1, d["work"]!["workItemsByKind"]!["copy"]!.GetValue<int>());
        Assert.Equal(0, d["work"]!["vendorExtensionCallsRecorded"]!.GetValue<int>());
        Assert.Null(d["markerName"]!["pixPrefix"]);
        var compute = Run("gpu.marker-work", "--capture", capture, "--workspace", ws, "--index", "4");
        Assert.Empty(compute["work"]!["flags"]!.AsArray());
        Assert.Equal(4, compute["work"]!["recordedNonWorkCalls"]!.GetValue<int>()); // root signature, PSO, table, 32-bit constant
    }

    [Fact]
    public void MatchPairsTheRaytracingFixtureWithTheWorkGraphVariant()
    {
        string? a = Gpu("fixture-rt.wpix"), b = Gpu("fixture-rt-wg.wpix");
        if (a == null || b == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Ws();
        var s = Run("gpu.match", "--a", a, "--b", b, "--workspace", ws);
        Assert.Equal(0, s["workItems"]!["only-a"]!.GetValue<int>());
        Assert.Equal(0, s["workItems"]!["ambiguous"]!.GetValue<int>());
        Assert.Equal(new[] { "Frame / WorkGraphPass" }, s["markerTree"]!["outermostOnlyB"]!.AsArray().Select(p => p!.GetValue<string>()));
        var rays = Run("gpu.match", "--a", a, "--b", b, "--workspace", ws, "--view", "work-items", "--name-contains", "DispatchRays");
        var pair = Assert.Single(rays["items"]!.AsArray())!;
        Assert.Equal("paired", pair["status"]!.GetValue<string>());
        Assert.Equal("unique_name", pair["evidence"]!["rule"]!.GetValue<string>());
        var graph = Run("gpu.match", "--a", a, "--b", b, "--workspace", ws, "--view", "work-items", "--status", "only-b");
        Assert.Contains("DispatchGraph", graph["items"]!.AsArray().Select(i => i!["b"]!["name"]!.GetValue<string>()));
        var res = Run("gpu.match", "--a", a, "--b", b, "--workspace", ws, "--view", "resources", "--status", "paired", "--limit", "100");
        Assert.All(res["items"]!.AsArray(), i => Assert.Equal(i!["a"]!["name"]!.GetValue<string>(), i["b"]!["name"]!.GetValue<string>()));
        var tree = Run("gpu.match", "--a", a, "--b", b, "--workspace", ws, "--view", "marker-tree", "--status", "only-b");
        Assert.Equal("Frame / WorkGraphPass", Assert.Single(tree["items"]!.AsArray())!["path"]!.GetValue<string>());
    }

    [Fact]
    public void MatchPairsPsosOfTheFaultVariant()
    {
        string? a = Gpu(), b = Gpu("fixture-fault.wpix");
        if (a == null || b == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var p = Run("gpu.match", "--a", a, "--b", b, "--workspace", Ws(), "--view", "psos");
        Assert.Equal(2, p["total"]!.GetValue<int>());
        Assert.All(p["items"]!.AsArray(), i => Assert.Equal("paired", i!["status"]!.GetValue<string>()));
        Assert.All(p["items"]!.AsArray(), i => Assert.Equal("co_bound", i!["evidence"]!["rule"]!.GetValue<string>()));
        Assert.Equal(0, p["psoScan"]!["workItemsWithoutPsoA"]!.GetValue<int>());
    }
}
