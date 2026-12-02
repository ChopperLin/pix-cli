using System.Text.Json.Nodes;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Pure parsing for G6.2 (no PIX needed).</summary>
public class ShaderTableDecodeTests
{
    [Fact]
    public void DispatchRaysRangesComeFromApiCallData()
    {
        const string xml = "<DispatchRays><this>ID3D12GraphicsCommandList4 obj#4</this><pDesc>"
            + "<RayGenerationShaderRecord><StartAddress><Offset>0</Offset><ResourceOrHeap>obj#19</ResourceOrHeap></StartAddress><SizeInBytes>32</SizeInBytes></RayGenerationShaderRecord>"
            + "<MissShaderTable><StartAddress><Offset>64</Offset><ResourceOrHeap>obj#19</ResourceOrHeap></StartAddress><SizeInBytes>32</SizeInBytes><StrideInBytes>32</StrideInBytes></MissShaderTable>"
            + "<HitGroupTable><StartAddress><Offset>128</Offset><ResourceOrHeap>obj#19</ResourceOrHeap></StartAddress><SizeInBytes>128</SizeInBytes><StrideInBytes>64</StrideInBytes></HitGroupTable>"
            + "<CallableShaderTable><StartAddress><Offset>0</Offset><ResourceOrHeap>nullptr</ResourceOrHeap></StartAddress><SizeInBytes>0</SizeInBytes><StrideInBytes>0</StrideInBytes></CallableShaderTable>"
            + "<Width>256</Width><Height>256</Height><Depth>1</Depth></pDesc></DispatchRays>";
        var r = GpuShaderTablesOperation.DispatchRaysRanges(xml);
        Assert.Equal(128, r["HitGroupTable"]["startOffset"]!.GetValue<long>());
        Assert.Equal(64, r["HitGroupTable"]["strideInBytes"]!.GetValue<long>());
        Assert.Null(r["RayGenerationShaderRecord"]["strideInBytes"]);
        Assert.Equal("nullptr", r["CallableShaderTable"]["resource"]!.GetValue<string>());
        Assert.Equal(256, r["dimensions"]["width"]!.GetValue<long>());
        Assert.Empty(GpuShaderTablesOperation.DispatchRaysRanges("<Dispatch><a>1</a></Dispatch>"));
        Assert.Empty(GpuShaderTablesOperation.DispatchRaysRanges("<not xml"));
    }

    [Fact]
    public void RootArgumentsFollowLocalRootSignatureLayout()
    {
        // Constants (3 x u32) then a root CBV (8-byte aligned at 16) then a descriptor table (at 24).
        var rs = JsonNode.Parse("""
            {"parameters":[
              {"index":0,"Type":"D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS","Constant":{"Num32BitValues":3}},
              {"index":1,"Type":"D3D12_ROOT_PARAMETER_TYPE_CBV"},
              {"index":2,"Type":"D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE"}]}
            """)!.AsObject();
        var args = new byte[32];
        BitConverter.GetBytes(1.0f).CopyTo(args, 0);
        BitConverter.GetBytes(7u).CopyTo(args, 4);
        BitConverter.GetBytes(0x1122334455667788UL).CopyTo(args, 16);
        BitConverter.GetBytes(0xAABBUL).CopyTo(args, 24);
        var d = GpuShaderTablesOperation.DecodeRootArguments(args, rs);
        Assert.Equal("decoded", d["state"]!.GetValue<string>());
        Assert.Equal(32, d["bytesUsed"]!.GetValue<int>());
        var p = d["parameters"]!.AsArray();
        Assert.Equal(1.0, p[0]!["float32"]![0]!.GetValue<double>());
        Assert.Equal(7u, p[0]!["uint32"]![1]!.GetValue<uint>());
        Assert.Equal(16, p[1]!["byteOffset"]!.GetValue<int>());
        Assert.Equal("0x1122334455667788", p[1]!["gpuVirtualAddress"]!.GetValue<string>());
        Assert.Equal("0x000000000000AABB", p[2]!["gpuDescriptorHandle"]!.GetValue<string>());

        var shortArgs = GpuShaderTablesOperation.DecodeRootArguments(new byte[8], rs);
        Assert.Contains("shorter", shortArgs["parameters"]![0]!["error"]!.GetValue<string>());
        Assert.Equal("no_local_root_signature", GpuShaderTablesOperation.DecodeRootArguments(new byte[0], null)["state"]!.GetValue<string>());
    }
}

/// <summary>
/// G6.1–G6.4 against the DXR / work graph fixture (fixtures/d3d12-rt-fixture/README.md). The
/// captures are fixture-rt.wpix and fixture-rt-wg.wpix in PIX_CLI_RT_FIXTURES, else in the regular
/// fixture directory (PIX_CLI_FIXTURES / .local/fixtures). Skipped without captures or hosts.
/// </summary>
public class RaytracingFixtureTests
{
    internal static string? RtFixture(string name)
    {
        if (Environment.GetEnvironmentVariable("PIX_CLI_RT_FIXTURES") is { Length: > 0 } root)
        {
            string p = Path.Combine(root, name);
            return File.Exists(p) ? p : null;
        }
        return FixtureOracleTests.FixturePath(name);
    }

    private static string? Ready(string name, bool l2)
    {
        string? capture = RtFixture(name);
        if (capture == null || ApiHostRunner.Locate() == null) return null;
        return !l2 || ApiHostRunner.Locate(HostKind.L2) != null ? capture : null;
    }

    private static JsonNode Data(string source, params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        var root = JsonNode.Parse(text)!;
        Assert.Equal(source, root["provenance"]!["source"]!.GetValue<string>());
        return root["data"]!;
    }

    private static double[] Floats(JsonNode n) => n.AsArray().Select(v => v!.GetValue<double>()).ToArray();

    [Fact]
    public void ShaderTablesMatchFixture()
    {
        string? capture = Ready("fixture-rt.wpix", l2: false);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-api", "gpu.shader-tables", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DispatchRays");
        Assert.Equal("D3D12_PROGRAM_TYPE_RAYTRACING_PIPELINE", d["programType"]!.GetValue<string>());
        Assert.Equal("FixtureRtGlobalRootSignature", d["globalRootSignature"]!["name"]!.GetValue<string>());
        Assert.Equal(256, d["dispatch"]!["width"]!.GetValue<long>());

        var t = d["tables"]!;
        var rg = t["rayGeneration"]!;
        Assert.Equal("FixtureRtShaderTable", rg["resource"]!["name"]!.GetValue<string>());
        Assert.Equal("RayGen", rg["records"]!["items"]![0]!["exportName"]!.GetValue<string>());

        var miss = t["miss"]!;
        Assert.Equal(1, miss["dispatchedRecordCount"]!.GetValue<long>());
        var miss0 = miss["records"]!["items"]![0]!;
        Assert.Equal("Miss", miss0["exportName"]!.GetValue<string>());
        Assert.True(miss0["inDispatchedRange"]!.GetValue<bool>());
        // PIX's miss table runs from the call's start (64) to the end of the 256-byte buffer.
        Assert.Equal(6, miss["recordCount"]!.GetValue<int>());
        Assert.Equal(192, miss["pixRawBytes"]!["size"]!.GetValue<int>());
        Assert.All(miss["records"]!["items"]!.AsArray().Skip(1), r => Assert.False(r!["inDispatchedRange"]!.GetValue<bool>()));

        var hit = t["hitGroup"]!;
        Assert.Equal(2, hit["recordCount"]!.GetValue<int>());
        Assert.Equal(64, hit["recordStride"]!.GetValue<long>());
        var colors = hit["records"]!["items"]!.AsArray().Select(r =>
        {
            Assert.Equal("HitGroup", r!["exportName"]!.GetValue<string>());
            Assert.Equal("FixtureRtHitLocalRootSignature", r["localRootSignature"]!["name"]!.GetValue<string>());
            return Floats(r["rootArguments"]!["parameters"]![0]!["float32"]!);
        }).ToArray();
        Assert.Equal(new[] { 1.0, 0, 0, 1 }, colors[0]);
        Assert.Equal(new[] { 0.0, 1, 0, 1 }, colors[1]);
        Assert.Equal("absent", t["callable"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void AccelerationStructureMatchesFixture()
    {
        string? capture = Ready("fixture-rt.wpix", l2: true);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // At DispatchRays the bound TLAS is found without naming it.
        var d = Data("pix-l2", "gpu.acceleration-structure", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DispatchRays");
        Assert.Equal("TOP_LEVEL", d["type"]!.GetValue<string>());
        Assert.Equal("FixtureRtTlas", d["boundAccelerationStructures"]![0]!["apiName"]!.GetValue<string>());
        var inst = d["instances"]!["items"]!.AsArray();
        Assert.Equal(2, inst.Count);
        Assert.Equal(new[] { 0.5, 0, 0, -0.5, 0, 0.5, 0, 0, 0, 0, 0.5, 0 }, Floats(inst[0]!["transform3x4"]!));
        Assert.Equal(new[] { 0.5, 0, 0, 0.5, 0, 0.5, 0, 0, 0, 0, 0.5, 1 }, Floats(inst[1]!["transform3x4"]!));
        Assert.Equal(new[] { 10, 20 }, inst.Select(i => i!["instanceId"]!.GetValue<int>()).ToArray());
        Assert.Equal(new[] { 0, 1 }, inst.Select(i => i!["instanceContributionToHitGroupIndex"]!.GetValue<int>()).ToArray());
        Assert.All(inst, i => Assert.Equal(255, i!["instanceMask"]!.GetValue<int>()));
        Assert.Equal("TRIANGLE_CULL_DISABLE", inst[1]!["flags"]![0]!.GetValue<string>());
        var blas = Assert.Single(d["bottomLevel"]!["items"]!.AsArray())!;
        Assert.Equal(2, blas["instanceCount"]!.GetValue<int>());
        var geom = Assert.Single(blas["geometries"]!["items"]!.AsArray())!;
        Assert.Equal("TRIANGLES", geom["type"]!.GetValue<string>());
        Assert.Equal("OPAQUE", geom["flags"]!.GetValue<string>());
        var v = geom["vertices"]!["items"]!.AsArray().Select(x => Floats(x!)).ToArray();
        Assert.Equal(new[] { new[] { -0.5, -0.5, 0 }, new[] { 0.0, 0.5, 0 }, new[] { 0.5, -0.5, 0 } }, v);
        Assert.True(File.Exists(blas["geometryData"]!["path"]!.GetValue<string>()));

        // At the BLAS build, by name: the bottom level PIX built (one geometry, no instances of its own).
        var b = Data("pix-l2", "gpu.acceleration-structure", "--capture", capture, "--workspace", ws, "--global-id", "2", "--resource-name", "FixtureRtBlas");
        Assert.Equal("BOTTOM_LEVEL", b["type"]!.GetValue<string>());
        Assert.Equal(9, b["resource"]!["apiObjectId"]!.GetValue<int>());
        Assert.Equal("BUILD_DST", b["boundAccelerationStructures"]![0]!["binding"]!.GetValue<string>());
    }

    [Fact]
    public void DxrInvocationsMatchFixture()
    {
        string? capture = Ready("fixture-rt.wpix", l2: true);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // 256 x 256 rays: two triangles of 2,048 pixels each hit, the rest miss.
        var d = Data("pix-l2", "gpu.dxr-invocations", "--capture", capture, "--workspace", ws, "--global-id", "6", "--ray-index", "64,138");
        Assert.Equal(65536, d["invocationsInEvent"]!.GetValue<int>());
        Assert.False(d["logTruncated"]!.GetValue<bool>());
        Assert.Equal(4096, d["countsByShaderKind"]!["ClosestHit"]!.GetValue<int>());
        Assert.Equal(61440, d["countsByShaderKind"]!["Miss"]!.GetValue<int>());
        var hit0 = Assert.Single(d["invocations"]!.AsArray())!;
        Assert.Equal("ClosestHit", hit0["shaderKind"]!.GetValue<string>());
        Assert.Equal(1.0, hit0["tCurrent"]!.GetValue<double>());          // instance 0 at z = 0, ray from z = -1
        Assert.Equal(new[] { 0.0, 0, 1 }, Floats(hit0["rayDirection"]!));

        var far = Data("pix-l2", "gpu.dxr-invocations", "--capture", capture, "--workspace", ws, "--global-id", "6", "--ray-index", "192,138");
        Assert.Equal(2.0, Assert.Single(far["invocations"]!.AsArray())!["tCurrent"]!.GetValue<double>());   // instance 1 at z = 1

        var miss = Data("pix-l2", "gpu.dxr-invocations", "--capture", capture, "--workspace", ws, "--global-id", "6", "--shader-kind", "Miss", "--limit", "2");
        Assert.Equal(61440, miss["total"]!.GetValue<int>());
        Assert.Equal("2", miss["nextCursor"]!.GetValue<string>());
        // Ordered by DispatchRaysIndex: the first misses are (0,0) and (1,0).
        var first = miss["invocations"]!.AsArray().Select(i => string.Join(",", i!["dispatchRaysIndex"]!.AsArray())).ToArray();
        Assert.Equal(new[] { "0,0,0", "1,0,0" }, first);
        Assert.Equal(100.0, miss["invocations"]![0]!["tCurrent"]!.GetValue<double>());
    }

    [Fact]
    public void WorkGraphMatchesFixture()
    {
        string? capture = Ready("fixture-rt-wg.wpix", l2: true);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-l2", "gpu.work-graph", "--capture", capture, "--workspace", ws, "--global-id", "8", "--expect-name", "DispatchGraph");
        Assert.Equal("D3D12_PROGRAM_TYPE_WORK_GRAPH", d["program"]!["programType"]!.GetValue<string>());
        Assert.Equal("FixtureWgRootSignature", d["program"]!["globalRootSignature"]!["name"]!.GetValue<string>());
        var nodes = d["nodes"]!["items"]!.AsArray();
        Assert.Equal(new[] { "0:WgEntry:True", "1:WgLeaf:False" },
            nodes.Select(n => $"{n!["nodeIndex"]}:{n["nodeName"]}:{n["isEntrypoint"]!.GetValue<bool>()}").ToArray());
        var entry = nodes[0]!["info"]!["elements"]!.AsArray().ToDictionary(e => e!["name"]!.GetValue<string>(), e => e!["value"]);
        Assert.Equal(4, entry["EntrypointRecordSizeInBytes"]!.GetValue<int>());   // EntryRecord { uint base; }
        Assert.Equal("WgEntry", entry["ShaderName"]!.GetValue<string>());

        // Program facts alone come from the PIX API without a replay.
        var p = Data("pix-api", "gpu.work-graph", "--capture", capture, "--workspace", ws, "--global-id", "8", "--nodes", "false");
        Assert.Equal("not_requested", p["nodes"]!["state"]!.GetValue<string>());

        // A DispatchRays is not a work graph: explicit state, not an empty node list.
        var (text, exit) = PixRun.Run(new[] { "gpu.work-graph", "--capture", capture, "--workspace", ws, "--global-id", "6", "--nodes", "false" });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("state.not_work_graph", JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
