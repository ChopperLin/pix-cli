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
    [Fact]
    public void SearchIncludesCroppedMembersAndMarkerHierarchyIsStructural()
    {
        var ids = Enumerable.Range(1, 17).Select(i => ("uav", (ulong)i)).ToArray();
        var inventory = ids.ToDictionary(x => x.Item2, x => (JsonNode)new JsonObject { ["name"] = $"output{x.Item2}" });
        var items = Enumerable.Range(1, 9).Select(i => Item(i, "Dispatch", new[] { "A/B" }, ids)).ToList();
        foreach (var item in items)
        {
            var id = item["globalId"]!.GetValue<long>();
            item["pipelineState"] = new JsonObject { ["apiObjectId"] = (ulong)id, ["name"] = $"pipeline{id}" };
        }
        items.Add(Item(10, "Dispatch", new[] { "A", "B" }, ids));
        foreach (string name in new[] { "output17", "pipeline9" })
        {
            var segments = GpuFrameOutlineOperation.Segment(items, 1, inventory, name);
            Assert.Equal(2, segments.Count);
            Assert.Equal(name, Assert.Single(segments[0]["matches"]!.AsArray())!["name"]!.GetValue<string>());
            Assert.Equal(16, segments[0]["outputs"]!.AsArray().Count);
            Assert.Equal(8, segments[0]["pipelineStates"]!.AsArray().Count);
        }
    }

    [Fact]
    public void UnknownViewsAndInheritedViewsKeepDistinctEventScopes()
    {
        var ray = Item(1, "DispatchRays", null);
        ray.Remove("outputs");
        ray["programStateReason"] = "InvalidCastException";
        var draw = Item(2, "DrawInstanced", null, ("rtv", 7));
        var barrier = Item(3, "ResourceBarrier", null);
        barrier.Remove("viewsError");
        barrier["outputs"] = draw["outputs"]!.DeepClone();
        var segments = GpuFrameOutlineOperation.Segment(new() { ray, draw, barrier }, 1, new());
        Assert.Equal(2, segments.Count);
        Assert.Null(segments[0]["outputCount"]);
        Assert.Equal("InvalidCastException", segments[0]["unavailableShaderEvents"]![0]!["reason"]!.GetValue<string>());
        Assert.Equal(2L, segments[1]["programGlobalIdRange"]!["last"]!.GetValue<long>());
        Assert.Equal(2, segments[1]["workItemsWithViews"]!.GetValue<int>());
    }

    [Fact]
    public void ReversedWindowIsRejectedBeforeCaptureIsOpened()
    {
        var (text, _) = PixRun.Run(new[] { "gpu.frame-outline", "--capture", "file-does-not-exist.wpix",
            "--from-global-id", "5", "--to-global-id", "2" });
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ThreadDependentHeapIndicesStayUnknown()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "shader.il.txt");
        File.WriteAllText(path, """
            ; NumThreads=(8,1,1)
            define void @main() {
              %1 = call %dx.types.Handle @dx.op.createHandleFromHeap(i32 218, i32 17, i1 false, i1 false)
              %2 = call %dx.types.Handle @dx.op.annotateHandle(i32 216, %dx.types.Handle %1, %dx.types.ResourceProperties zeroinitializer)
              call void @dx.op.textureStore.i32(i32 67, %dx.types.Handle %2, i32 0)
              %3 = call i32 @dx.op.threadId.i32(i32 93, i32 0)
              %4 = call %dx.types.Handle @dx.op.createHandleFromHeap(i32 218, i32 %3, i1 false, i1 true)
              call void @dx.op.textureStore.i32(i32 67, %dx.types.Handle %4, i32 0)
            }
            """);
        var (instructions, threads) = DxilHeapAccess.Read(path, new JsonArray(), "CS");
        Assert.Equal(2, instructions.Count);
        Assert.Equal(8, threads![0]!.GetValue<int>());
        Assert.Equal(17u, instructions[0]["descriptorIndex"]!.GetValue<uint>());
        Assert.Null(instructions[1]["descriptorIndex"]);
        Assert.All(instructions, r => Assert.Equal("write_candidate", r["role"]!.GetValue<string>()));
    }

    [Fact]
    public void ShaderAccessAdvertisesOnlyTheAnalysisFlagAcceptedByBothInputs()
    {
        var (text, exit) = PixRun.Run(new[] { "describe", "gpu.shader-access" });
        Assert.Equal(Program.ExitOk, exit);
        var flags = JsonNode.Parse(text)!["data"]!["parameters"]!.AsArray().Single(p => p!["name"]!.ToString() == "--analysis-flags");
        Assert.Equal("Only ignore-incompatibilities.", flags!["description"]!.GetValue<string>());
    }

    [Fact]
    public void DxilHeapAccessEvaluatesArithmeticWithLlvmOverflowFlags()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "shader-flags.il.txt");
        File.WriteAllText(path, """
            ; NumThreads=(8,8,1)
            define void @main() {
              %1 = call %dx.types.Handle @dx.op.createHandleFromBinding(i32 217, %dx.types.ResBind { i32 0, i32 0, i32 0, i8 2 }, i32 0, i1 false)
              %2 = call %dx.types.Handle @dx.op.annotateHandle(i32 216, %dx.types.Handle %1, %dx.types.ResourceProperties zeroinitializer)
              %3 = call %dx.types.CBufRet.i32 @dx.op.cbufferLoadLegacy.i32(i32 59, %dx.types.Handle %2, i32 0)
              %4 = extractvalue %dx.types.CBufRet.i32 %3, 0
              %5 = shl nuw nsw i32 %4, 1
              %6 = add nuw i32 %5, 3
              %7 = call %dx.types.Handle @dx.op.createHandleFromHeap(i32 218, i32 %6, i1 false, i1 false)
              call void @dx.op.textureStore.i32(i32 67, %dx.types.Handle %7, i32 0)
            }
            """);
        var roots = new JsonArray
        {
            new JsonObject
            {
                ["stage"] = "CS",
                ["pixFields"] = new JsonObject { ["shaderRegister"] = "0", ["registerSpace"] = "0" },
                ["values"] = new JsonArray { new JsonObject { ["index"] = 0, ["uint32"] = 10u } },
            },
        };
        var (instructions, threads) = DxilHeapAccess.Read(path, roots, "CS");
        Assert.Equal(new[] { 8, 8, 1 }, threads!.Select(v => v!.GetValue<int>()).ToArray());
        Assert.Equal(23u, Assert.Single(instructions)["descriptorIndex"]!.GetValue<uint>());
    }

    [Fact]
    public void UsageErrorsFailBeforeOpeningCaptures()
    {
        var (badFlag, flagExit) = PixRun.Run(new[] { "gpu.shader-access", "--capture", "missing.wpix", "--global-id", "2", "--analysis-flags", "single-command-queue" });
        Assert.Equal(Program.ExitUsage, flagExit);
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, JsonNode.Parse(badFlag)!["error"]!["code"]!.GetValue<string>());

        var (badTargets, targetExit) = PixRun.Run(new[] { "gpu.frame-report", "--capture", "missing.wpix", "--targets", "not-a-target" });
        Assert.Equal(Program.ExitUsage, targetExit);
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, JsonNode.Parse(badTargets)!["error"]!["code"]!.GetValue<string>());

        var (badEdgeOpt, edgeExit) = PixRun.Run(new[] { "gpu.resource-edges", "--capture", "missing.wpix", "--api-object-id", "6", "--include-pix-bindings", "true" });
        Assert.Equal(Program.ExitUsage, edgeExit);
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, JsonNode.Parse(badEdgeOpt)!["error"]!["code"]!.GetValue<string>());
    }

}

/// <summary>gpu.frame-outline and gpu.pixel-trace on the d3d12 fixture (main.cpp). Skipped when the capture or a host is absent.</summary>
public class FrameWrapperFixtureTests
{
    private static string Ready(string fixture, bool l2 = false)
    {
        string? capture = fixture == "fixture-rt.wpix" ? RaytracingFixtureTests.RtFixture(fixture) : FixtureOracleTests.FixturePath(fixture);
        if (capture == null) throw new FixtureUnavailableException($"Missing fixture {fixture}.");
        if (ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Missing PIX API host.");
        if (l2 && ApiHostRunner.Locate(HostKind.L2) == null) throw new FixtureUnavailableException("Missing PIX L2 host.");
        return capture;
    }

    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact, Trait("Category", "LocalReplay")]
    public void LocalRasterReplayReadsDrawAndDepthAndReportsEachExport()
    {
        string capture = Ready("fixture-gpu.wpix");
        string ws = Directory.CreateTempSubdirectory("pix-cli-local-replay-").FullName;
        JsonNode Read(string name, string pixels) => Data("gpu.resource", "--capture", capture, "--workspace", ws,
            "--global-id", "6", "--expect-name", "DrawInstanced", "--resource-name", name, "--pixel", pixels);

        // The deterministic triangle covers one white and one blue checker texel here.
        var color = Read("FixtureOffscreenRT", "120,153;134,150;5,5")["pixels"]!.AsArray();
        static int[] Rgba(JsonNode? pixel) => pixel!["value"]!.AsArray().Select(c => c!.GetValue<int>()).ToArray();
        var orange = Rgba(color[0]);
        Assert.Equal(255, orange[0]);
        Assert.InRange(orange[1], 127, 128);
        Assert.Equal(64, orange[2]);
        Assert.Equal(255, orange[3]);
        Assert.Equal(new[] { 0, 0, 64, 255 }, Rgba(color[1]));
        var clear = Rgba(color[2]);
        Assert.InRange(clear[0], 25, 26);
        Assert.Equal(51, clear[1]);
        Assert.InRange(clear[2], 76, 77);
        Assert.Equal(255, clear[3]);

        var depth = Read("FixtureDepth", "120,153;5,5")["pixels"]!.AsArray();
        Assert.Equal(0.5, depth[0]!["value"]![0]!.GetValue<double>());
        Assert.Equal(1.0, depth[1]!["value"]![0]!.GetValue<double>());
        var batch = Data("gpu.export-targets", "--capture", capture, "--workspace", ws, "--targets", "6:rtv0,6:rtv7,6:depth");
        Assert.Equal("partial", batch["status"]!.GetValue<string>());
        Assert.Equal(2, batch["succeeded"]!.GetValue<int>());
        var images = batch["images"]!.AsArray();
        void CheckImage(int index, string slot, int bits)
        {
            var image = images[index]!;
            Assert.True(image["ok"]!.GetValue<bool>());
            Assert.Equal(slot, image["target"]!.GetValue<string>());
            Assert.Equal(6, image["event"]!["globalId"]!.GetValue<int>());
            var png = image["artifact"]!;
            Assert.Equal(256, png["width"]!.GetValue<int>());
            Assert.Equal(256, png["height"]!.GetValue<int>());
            Assert.Equal(bits, png["bitDepth"]!.GetValue<int>());
            Assert.True(File.Exists(png["path"]!.GetValue<string>()));
        }
        CheckImage(0, "rtv0", 8);
        Assert.Equal(PixCli.Contracts.ErrorCodes.TargetUnavailable, images[1]!["error"]!["code"]!.GetValue<string>());
        CheckImage(2, "depth", 16);
    }

    [Fact, Trait("Category", "LocalReplay")]
    public void LocalRaytracingReplayReadsHitAndMissColors()
    {
        string capture = Ready("fixture-rt.wpix");
        var d = Data("gpu.resource", "--capture", capture, "--workspace", Directory.CreateTempSubdirectory().FullName,
            "--global-id", "6", "--expect-name", "DispatchRays", "--resource-name", "FixtureRtOutput",
            "--pixel", "64,138;192,138;128,128");
        Assert.Equal(new[] { "FF0000FF", "00FF00FF", "0000FFFF" },
            d["pixels"]!.AsArray().Select(p => p!["rawHex"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void OutlineFollowsTheFixtureMarkers()
    {
        string capture = Ready("fixture-gpu.wpix");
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
    public void OutlineRetainsRaytracingDispatchWhenGenericViewsAreUnavailable()
    {
        var capture = Ready("fixture-rt.wpix");
        var d = Data("gpu.frame-outline", "--capture", capture, "--workspace", Directory.CreateTempSubdirectory().FullName,
            "--from-global-id", "6", "--to-global-id", "6");
        var segment = Assert.Single(d["segments"]!.AsArray())!;
        Assert.Equal(1, segment["calls"]!["DispatchRays"]!.GetValue<int>());
        Assert.Equal(6, segment["programGlobalIdRange"]!["first"]!.GetValue<int>());
        if (segment["staticViewStatus"]!.GetValue<string>() == "unavailable")
        {
            Assert.Null(segment["outputs"]);
            Assert.NotNull(segment["unavailableShaderEvents"]![0]!["reason"]);
        }
    }

    [Fact]
    public void OutlineWindowReusesFixedShardCacheAndEventsShareConcreteQueueCache()
    {
        string capture = Ready("fixture-gpu.wpix");
        string ws = Directory.CreateTempSubdirectory("pix-cli-cache-reuse-").FullName;

        // 1. Default-queue gpu.events populates concrete queue cache so explicit --queue-id hits immediately.
        var (evDefaultText, evDefaultExit) = PixRun.Run(new[] { "gpu.events", "--capture", capture, "--workspace", ws });
        Assert.Equal(Program.ExitOk, evDefaultExit);
        var evDefaultRoot = JsonNode.Parse(evDefaultText)!;
        uint qid = evDefaultRoot["data"]!["queue"]!["id"]!.GetValue<uint>();
        var (evExplicitText, evExplicitExit) = PixRun.Run(new[] { "gpu.events", "--capture", capture, "--workspace", ws, "--queue-id", qid.ToString() });
        Assert.Equal(Program.ExitOk, evExplicitExit);
        Assert.Equal("hit", JsonNode.Parse(evExplicitText)!["provenance"]!["cache"]!.GetValue<string>());

        // 2. Full outline populates fixed shards; subsequent narrow window gets 100% cache hit.
        var (fullText, fullExit) = PixRun.Run(new[] { "gpu.frame-outline", "--capture", capture, "--workspace", ws });
        Assert.Equal(Program.ExitOk, fullExit);
        Assert.Equal("miss", JsonNode.Parse(fullText)!["provenance"]!["workItemScanCache"]!.GetValue<string>());

        var (winText, winExit) = PixRun.Run(new[] { "gpu.frame-outline", "--capture", capture, "--workspace", ws, "--from-global-id", "2", "--to-global-id", "6" });
        Assert.Equal(Program.ExitOk, winExit);
        var winRoot = JsonNode.Parse(winText)!;
        Assert.Equal("hit", winRoot["provenance"]!["workItemScanCache"]!.GetValue<string>());
        Assert.Equal("window_local", winRoot["data"]!["scope"]!.GetValue<string>());
        Assert.NotEmpty(winRoot["data"]!["segments"]!.AsArray());
    }

    [Fact]
    public void ShaderAccessRunsInOneL2SessionAndRejectsMissingReceiptBeforeHostLaunch()
    {
        string capture = Ready("fixture-gpu.wpix", l2: true);
        string ws = Directory.CreateTempSubdirectory("pix-cli-shader-access-").FullName;

        var (missingReceiptText, missingExit) = PixRun.Run(new[] { "gpu.shader-access", "--capture", capture, "--workspace", ws,
            "--global-id", "2", "--cpp-receipt", Path.Combine(ws, "nope.json") });
        Assert.Equal(Program.ExitUsage, missingExit);
        var missingRoot = JsonNode.Parse(missingReceiptText)!;
        Assert.Equal(PixCli.Contracts.ErrorCodes.UsageInvalidArgument, missingRoot["error"]!["code"]!.GetValue<string>());
        Assert.Null(missingRoot["provenance"]?["l2Host"]);

        var (okText, okExit) = PixRun.Run(new[] { "gpu.shader-access", "--capture", capture, "--workspace", ws,
            "--global-id", "2", "--analysis-flags", "ignore-incompatibilities" });
        Assert.Equal(Program.ExitOk, okExit);
        var okRoot = JsonNode.Parse(okText)!;
        Assert.Equal(2, okRoot["data"]!["event"]!["globalId"]!.GetValue<int>());
        Assert.NotNull(okRoot["data"]!["timings"]?["sharedSession"]);
        Assert.NotNull(okRoot["provenance"]?["l2Host"]);
    }

    [Fact]
    public void TraceWalksFromTheTargetToTheSampledTexture()
    {
        string capture = Ready("fixture-gpu.wpix", l2: true);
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
