using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// G1.3 full inventory, G2.4 descriptor heaps, G3.8 heaps/memory against the fixture oracle
/// (fixtures/d3d12-fixture/main.cpp). Skipped without the capture or the hosts.
/// </summary>
public class HeapAndObjectFixtureTests
{
    private static string? Ready(bool needsL2 = true)
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        if (capture == null || ApiHostRunner.Locate() == null) return null;
        return needsL2 && ApiHostRunner.Locate(HostKind.L2) == null ? null : capture;
    }

    private static JsonNode Data(string source, params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        var root = JsonNode.Parse(text)!;
        Assert.Equal(source, root["provenance"]!["source"]!.GetValue<string>());
        return root["data"]!;
    }

    private static string Error(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.NotEqual(Program.ExitOk, exit);
        return JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>();
    }

    [Fact]
    public void ObjectInventoryMatchesFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-l2", "gpu.object-inventory", "--capture", capture, "--workspace", ws, "--limit", "100");
        Assert.Equal(17, d["objectCountAll"]!.GetValue<int>());
        var rows = d["objects"]!.AsArray().Select(o => $"{o!["apiObjectId"]}|{o["type"]}|{o["name"]}").ToHashSet();
        // main.cpp: the objects it names, with the ids gpu.state / gpu.pso-usage report.
        foreach (var expected in new[]
        {
            "1|COMMAND_QUEUE|FixtureDirectQueue", "2|DEVICE|FixtureDevice", "3|FENCE|FixtureFence", "5|COMMAND_ALLOCATOR|FixtureAllocator",
            "10|GFX_PIPELINE_STATE|FixtureTrianglePSO", "11|ROOT_SIGNATURE|FixtureRootSignature", "12|COMPUTE_PIPELINE_STATE|FixtureComputePSO",
            "13|DESCRIPTOR_HEAP|FixtureSrvUavHeap", "6|RESOURCE|FixtureOffscreenRT", "14|RESOURCE|FixtureCheckerTex", "16|RESOURCE|FixtureConstants",
        })
            Assert.Contains(expected, rows);
        Assert.Equal(7, d["countsByType"]!["RESOURCE"]!.GetValue<int>());
        Assert.Equal(2, d["countsByType"]!["COMMAND_LIST"]!.GetValue<int>());
        // The official PIX API lists the same resources (and no heaps) with the same names.
        Assert.True(d["apiCrossCheck"]!["consistent"]!.GetValue<bool>());
        Assert.Equal(7, d["apiCrossCheck"]!["apiObjects"]!.GetValue<int>());
        var checker = d["objects"]!.AsArray().Single(o => o!["apiObjectId"]!.GetValue<int>() == 14)!["resource"]!;
        Assert.Equal(64, checker["width"]!.GetValue<int>());

        // PIX's details panel: queue type, root signature parameters and static sampler, PSO links.
        var det = Data("pix-l2", "gpu.object-inventory", "--capture", capture, "--workspace", ws, "--api-object-id", "1,11,10");
        string Field(int id, string name) => det["objects"]!.AsArray().Single(o => o!["apiObjectId"]!.GetValue<int>() == id)!["details"]!.AsArray()
            .First(f => f!["name"]!.GetValue<string>() == name)!["value"]!.ToString();
        Assert.Equal("DIRECT", Field(1, "Type"));
        Assert.Equal("4", Field(11, "NumParameters"));
        Assert.Equal("MIN_MAG_MIP_POINT", Field(11, "Filter"));
        var rootSigLink = det["objects"]!.AsArray().Single(o => o!["apiObjectId"]!.GetValue<int>() == 10)!["details"]!.AsArray()
            .First(f => f!["name"]!.GetValue<string>() == "Root Signature")!["link"]!;
        Assert.Equal(11, rootSigLink["apiObjectId"]!.GetValue<int>());

        Assert.Equal(ErrorCodes.ResourceNotFound, Error("gpu.object-inventory", "--capture", capture, "--workspace", ws, "--api-object-id", "999"));
    }

    [Fact]
    public void DescriptorHeapsMatchFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // PIX lists the shader-visible CBV/SRV/UAV heap; the RTV/DSV heaps are not in its list.
        var list = Data("pix-l2", "gpu.descriptor-heaps", "--capture", capture, "--workspace", ws);
        var heap = Assert.Single(list["heaps"]!.AsArray())!;
        Assert.Equal(13, heap["apiObjectId"]!.GetValue<int>());
        Assert.Equal(4294967295u, heap["descriptorCountRaw"]!.GetValue<uint>());
        Assert.Null(heap["descriptorCount"]);

        // main.cpp: [0] SRV FixtureCheckerTex (R8G8B8A8_UNORM, 2D), [1] UAV FixtureComputeOut (64 x uint).
        var draw = Data("pix-l2", "gpu.descriptor-heaps", "--capture", capture, "--workspace", ws, "--global-id", "6", "--heap-id", "13", "--expect-name", "DrawInstanced");
        var items = draw["descriptors"]!["items"]!.AsArray();
        Assert.Equal(2, draw["descriptors"]!["total"]!.GetValue<int>());
        Assert.Equal("SRV", items[0]!["kind"]!.GetValue<string>());
        Assert.Equal(14, items[0]!["resourceApiObjectId"]!.GetValue<int>());
        Assert.Contains(items[0]!["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "Format" && f["value"]!.GetValue<string>() == "R8G8B8A8_UNORM");
        Assert.Equal("UAV", items[1]!["kind"]!.GetValue<string>());
        Assert.Equal(9, items[1]!["resourceApiObjectId"]!.GetValue<int>());
        Assert.Contains(items[1]!["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "NumElements" && f["value"]!.GetValue<int>() == 64);
        // The PIX API's SRV table binding (heap index 0) names the same resource.
        Assert.Equal(1, draw["crossCheck"]!["comparedBindings"]!.GetValue<int>());
        Assert.Equal(1, draw["crossCheck"]!["agreeing"]!.GetValue<int>());

        var dispatch = Data("pix-l2", "gpu.descriptor-heaps", "--capture", capture, "--workspace", ws, "--global-id", "2", "--heap-id", "13", "--limit", "1");
        Assert.Equal("1", dispatch["descriptors"]!["nextCursor"]!.GetValue<string>());
        var row = Assert.Single(dispatch["crossCheck"]!["rows"]!.AsArray())!;
        Assert.Equal(1, row["descriptorHeapIndex"]!.GetValue<int>());
        Assert.True(row["agrees"]!.GetValue<bool>());

        Assert.Equal(ErrorCodes.UsageInvalidArgument, Error("gpu.descriptor-heaps", "--capture", capture, "--workspace", ws, "--heap-id", "13"));
        Assert.Equal(ErrorCodes.ResourceNotFound, Error("gpu.descriptor-heaps", "--capture", capture, "--workspace", ws, "--global-id", "6", "--heap-id", "12"));
        Assert.Equal(ErrorCodes.EventNotFound, Error("gpu.descriptor-heaps", "--capture", capture, "--workspace", ws, "--global-id", "99", "--heap-id", "13"));
    }

    [Fact]
    public void HeapsMatchFixture()
    {
        string? capture = Ready(needsL2: false);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // main.cpp creates only committed resources: five on DEFAULT heaps, VB and constants on UPLOAD.
        var d = Data("pix-api", "gpu.heaps", "--capture", capture, "--workspace", ws);
        var s = d["summary"]!;
        Assert.Equal(0, s["heapCount"]!.GetValue<int>());
        Assert.Equal(0, d["total"]!.GetValue<int>());
        Assert.Equal(7, s["resourceTypes"]!["PIX_D3D12_RESOURCE_COMMITTED"]!.GetValue<int>());
        Assert.Equal(5, s["committedByHeapType"]!["D3D12_HEAP_TYPE_DEFAULT"]!.GetValue<int>());
        Assert.Equal(2, s["committedByHeapType"]!["D3D12_HEAP_TYPE_UPLOAD"]!.GetValue<int>());
        Assert.True(s["placementReconciliation"]!["consistent"]!.GetValue<bool>());
        Assert.Equal("unavailable", s["residency"]!["state"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.ResourceNotFound, Error("gpu.heaps", "--capture", capture, "--workspace", ws, "--heap-id", "13"));
    }

    /// <summary>fixtures/d3d12-heap-fixture (README oracle): placed, aliased and reserved resources. Skipped without its capture.</summary>
    [Fact]
    public void HeapsMatchHeapFixture()
    {
        string? capture = FixtureOracleTests.FixturePath("heap-fixture-gpu.wpix");
        if (capture == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var all = Data("pix-api", "gpu.heaps", "--capture", capture, "--workspace", ws);
        var s = all["summary"]!;
        Assert.Equal(2, s["heapCount"]!.GetValue<int>());
        Assert.Equal(4, s["placedResourceCount"]!.GetValue<int>());
        Assert.Equal(1, s["reservedResourceCount"]!.GetValue<int>());
        Assert.True(s["placementReconciliation"]!["consistent"]!.GetValue<bool>());
        Assert.Equal(1, s["sameOffsetGroups"]!.GetValue<int>());
        Assert.Equal(2, s["provenOverlapPairs"]!.GetValue<long>());
        var heaps = all["heaps"]!.AsArray().ToDictionary(h => h!["name"]!.GetValue<string>());
        Assert.Equal(1048576, heaps["HeapFixtureBufferHeap"]!["desc"]!["SizeInBytes"]!.GetValue<long>());
        Assert.Equal(262144, heaps["HeapFixtureTileHeap"]!["desc"]!["SizeInBytes"]!.GetValue<long>());

        ulong bufferHeap = heaps["HeapFixtureBufferHeap"]!["apiObjectId"]!.GetValue<ulong>();
        var one = Data("pix-api", "gpu.heaps", "--capture", capture, "--workspace", ws, "--heap-id", bufferHeap.ToString());
        var placed = one["placedResources"]!["items"]!.AsArray().ToDictionary(p => p!["name"]!.GetValue<string>(), p => p!);
        Assert.Equal(0, placed["HeapFixtureAliasA"]!["heapOffset"]!.GetValue<long>());
        Assert.Equal(0, placed["HeapFixtureAliasB"]!["heapOffset"]!.GetValue<long>());
        Assert.Equal(65536, placed["HeapFixtureAliasC"]!["heapOffset"]!.GetValue<long>());
        Assert.Equal(262144, placed["HeapFixturePlacedD"]!["heapOffset"]!.GetValue<long>());
        Assert.Equal(131072, placed["HeapFixtureAliasB"]!["certainBytes"]!.GetValue<long>());
        ulong Id(string n) => placed[n]!["apiObjectId"]!.GetValue<ulong>();
        var pairs = one["provenOverlaps"]!["pairs"]!.AsArray().Select(p => (p!["a"]!.GetValue<ulong>(), p["b"]!.GetValue<ulong>(), p["overlapBytes"]!.GetValue<long>())).ToHashSet();
        Assert.Equal(new HashSet<(ulong, ulong, long)> { (Id("HeapFixtureAliasA"), Id("HeapFixtureAliasB"), 65536), (Id("HeapFixtureAliasB"), Id("HeapFixtureAliasC"), 65536) }, pairs);

        // Reserved 256x256 RGBA8: 2x2 tiles of 128x128; three mapped at frame start, then UpdateTileMappings (0,1) -> heap tile 2.
        var reserved = Assert.Single(all["reservedResources"]!.AsArray())!;
        Assert.Equal("HeapFixtureReservedTex", reserved["name"]!.GetValue<string>());
        Assert.Equal(4, reserved["tiling"]!["numTilesForEntireResource"]!.GetValue<int>());
        Assert.Equal(128, reserved["tiling"]!["standardTileShapeForNonPackedMips"]!["WidthInTexels"]!.GetValue<int>());
        var events = reserved["tileMappings"]!["events"]!.AsArray();
        Assert.Equal(new[] { "PIX_TILE_MAP_EVENT_INITIAL_MAPPINGS", "PIX_TILE_MAP_EVENT_UPDATE" }, events.Select(e => e!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal(3, events[0]!["snapshot"]!["tilesWithMappings"]!.GetValue<int>());
        var update = events[1]!;
        Assert.Equal("UpdateTileMappings", update["event"]!["name"]!.GetValue<string>());
        Assert.Equal(1, update["definition"]!["resourceRegions"]![0]!["StartCoordinate"]!["Y"]!.GetValue<int>());
        Assert.Equal(2, update["definition"]!["heapRanges"]![0]!["StartOffset"]!.GetValue<int>());
    }
}
