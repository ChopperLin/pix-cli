using System.Text.Json.Nodes;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.frame-outline segmentation rules on synthetic work items (no PIX).</summary>
public class FrameOutlineSegmentTests
{
    private static JsonObject Item(long gid, string name, string[]? markers, params (string Kind, ulong Id)[] outputs)
    {
        var o = new JsonObject
        {
            ["index"] = gid * 2, ["globalId"] = gid, ["name"] = name, ["commandListId"] = 1L,
            ["markerPath"] = new JsonArray((markers ?? Array.Empty<string>()).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
        };
        if (name.StartsWith("Draw") || name.StartsWith("Dispatch"))
        {
            o["programType"] = "D3D12_PROGRAM_TYPE_GENERIC_PIPELINE";
            o["pipelineState"] = new JsonObject { ["apiObjectId"] = (ulong)(100 + gid % 2), ["name"] = $"pso{gid % 2}" };
            o["outputs"] = new JsonArray(outputs.Select(x => (JsonNode)new JsonObject { ["kind"] = x.Kind, ["apiObjectId"] = x.Id }).ToArray());
        }
        else
        {
            // Barriers, clears, ExecuteIndirect parents: a program state whose views PIX does not resolve.
            o["programType"] = "D3D12_PROGRAM_TYPE_GENERIC_PIPELINE";
            o["viewsError"] = "0x80004005";
        }
        return o;
    }

    [Fact]
    public void SegmentsFollowOutputsAndMarkersAndCallsWithoutViewsJoinTheNextSegment()
    {
        var inventory = new Dictionary<ulong, JsonNode> { [7] = new JsonObject { ["name"] = "GBufferA", ["desc"] = new JsonObject { ["Format"] = "R8", ["Width"] = 4, ["Height"] = 2 } } };
        var items = new List<JsonObject>
        {
            Item(1, "ClearRenderTargetView", null),
            Item(2, "DrawIndexedInstanced", null, ("rtv", 7), ("dsv", 8)),
            Item(3, "ResourceBarrier", null),
            Item(4, "DrawIndexedInstanced", null, ("dsv", 8), ("rtv", 7)), // same set, other order: same segment
            Item(5, "ResourceBarrier", null),
            Item(6, "Dispatch", null, ("uav", 9)),
            Item(7, "Dispatch", new[] { "Post" }, ("uav", 9)),          // marker path differs: new segment
            Item(8, "Signal", null),
        };
        var segs = GpuFrameOutlineOperation.Segment(items, 1, inventory);
        Assert.Equal(new[] { "draw", "dispatch", "dispatch", "no_program" }, segs.Select(s => s["kind"]!.GetValue<string>()).ToArray());
        Assert.Equal(new long[] { 1, 4 }, new[] { segs[0]["globalIdRange"]!["first"]!.GetValue<long>(), segs[0]["globalIdRange"]!["last"]!.GetValue<long>() });
        Assert.Equal(2, segs[0]["workItemsWithViews"]!.GetValue<int>());
        Assert.Equal("GBufferA", segs[0]["outputs"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(1, segs[0]["pipelineStateCount"]!.GetValue<int>()); // draws 2 and 4 both use pso0
        Assert.Equal(2, segs[0]["pipelineStates"]![0]!["workItems"]!.GetValue<int>());
        Assert.Equal(5, segs[1]["globalIdRange"]!["first"]!.GetValue<long>()); // the barrier before the dispatch joins it
        Assert.Equal("Post", segs[2]["markerPath"]![0]!.GetValue<string>());
        Assert.Equal(1, segs[3]["calls"]!["Signal"]!.GetValue<int>());
    }
}

/// <summary>gpu.frame-outline and gpu.pixel-trace on the d3d12 fixture (main.cpp). Skipped when the capture or a host is absent.</summary>
public class FrameWrapperFixtureTests
{
    private static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void OutlineFollowsTheFixtureMarkers()
    {
        string? capture = Ready();
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("gpu.frame-outline", "--capture", capture, "--workspace", ws);
        var segs = d["segments"]!.AsArray();
        Assert.Equal(3, d["segmentCountAll"]!.GetValue<int>());
        Assert.Equal(11, d["workItems"]!.GetValue<int>());
        Assert.Equal("dispatch|Frame/ComputePass|uav:FixtureComputeOut|FixtureComputePSO", Row(segs[0]!));
        Assert.Equal("draw|Frame/OffscreenPass|rtv:FixtureOffscreenRT,dsv:FixtureDepth|FixtureTrianglePSO", Row(segs[1]!));
        Assert.Equal("no_program|||", Row(segs[2]!));
        Assert.Equal(1, segs[1]!["calls"]!["ClearRenderTargetView"]!.GetValue<int>());
        // A second call is served from the workspace cache of the work-item scan.
        var (text, _) = PixRun.Run(new[] { "gpu.frame-outline", "--capture", capture, "--workspace", ws, "--name-contains", "triangle" });
        var again = JsonNode.Parse(text)!;
        Assert.Equal("hit", again["provenance"]!["workItemScanCache"]!.GetValue<string>());
        Assert.Single(again["data"]!["segments"]!.AsArray());

        static string Row(JsonNode s) => string.Join("|",
            s["kind"]!.GetValue<string>(),
            string.Join("/", s["markerPath"]!.AsArray().Select(m => m!.GetValue<string>())),
            string.Join(",", s["outputs"]!.AsArray().Select(o => $"{o!["kind"]}:{o["name"]}")),
            string.Join(",", s["pipelineStates"]!.AsArray().Select(p => p!["name"]!.GetValue<string>())));
    }

    [Fact]
    public void TraceWalksFromTheTargetToTheSampledTexture()
    {
        string? capture = Ready();
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

        // Default: the 64x64 checker differs in size from the 256x256 target, so it is listed, not followed.
        var d = Data("gpu.pixel-trace", "--capture", capture, "--workspace", ws, "--resource-name", "FixtureOffscreenRT", "--pixel", "128,128");
        Assert.Equal(1, d["nodeCount"]!.GetValue<int>());
        var root = d["nodes"]![0]!;
        Assert.Equal("clear", root["base"]!["modType"]!.GetValue<string>());
        Assert.Equal(4, root["base"]!["globalId"]!.GetValue<int>());
        var c = Assert.Single(root["contributors"]!.AsArray())!;
        Assert.Equal(6, c["globalId"]!.GetValue<int>());
        Assert.Equal("DrawInstanced", c["event"]!["name"]!.GetValue<string>());
        Assert.Equal("FixtureTrianglePSO", c["pipelineState"]!["name"]!.GetValue<string>());
        Assert.Equal(new[] { 255, 127, 64, 255 }, c["after"]!["value"]!.AsArray().Select(v => v!.GetValue<int>()).ToArray());
        var tex = c["inputs"]!.AsArray().Single(i => i!["name"]?.GetValue<string>() == "FixtureCheckerTex")!;
        Assert.Equal("size_differs", tex["notFollowed"]!.GetValue<string>());

        // --follow-scaled: texel (128,128) of 256x256 maps to (32,32) of 64x64, read before draw 6: frame-start content.
        d = Data("gpu.pixel-trace", "--capture", capture, "--workspace", ws, "--resource-name", "FixtureOffscreenRT", "--pixel", "128,128", "--follow-scaled", "true");
        Assert.Equal(2, d["nodeCount"]!.GetValue<int>());
        var child = d["nodes"]![1]!;
        Assert.Equal("FixtureCheckerTex", child["resource"]!["name"]!.GetValue<string>());
        Assert.Equal(32, child["texel"]!["x"]!.GetValue<int>());
        Assert.Equal(6, child["beforeGlobalId"]!.GetValue<int>());
        Assert.Equal("frame_start_content", child["terminal"]!.GetValue<string>());
        var edge = Assert.Single(d["edges"]!.AsArray())!;
        Assert.Equal("0<-1 via 6", $"{edge["to"]}<-{edge["from"]} via {edge["viaGlobalId"]}");
    }
}
