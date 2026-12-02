using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Batch W pieces that need no PIX: target specs, --origin conversion, orientation scoring, heap placement, engine teardown.</summary>
public class BatchWUnitTests
{
    [Fact]
    public void PixelHistoryTargetsSpecIsStrict()
    {
        var t = GpuPixelHistoryBatchOperation.ParseTargets("63638:899,495;1062,740 | 63623@1,2,3,0:5,6");
        Assert.Equal(2, t.Count);
        Assert.Equal(63638UL, t[0].ApiObjectId);
        Assert.Equal(new[] { (899, 495), (1062, 740) }, t[0].Pixels);
        Assert.Equal(new GpuPixelHistoryOperation.Subresource(1, 2, 3, 0), t[1].Sub);
        foreach (var bad in new[] { "", "63638", "x:1,2", "6:1", "6@-1:1,2", "6@1,2,3,4,5:1,2", "6:1,2|6:3,4", string.Join("|", Enumerable.Range(1, 9).Select(i => $"{i}:0,0")) })
            Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => GpuPixelHistoryBatchOperation.ParseTargets(bad)).Code);
        Assert.Throws<PixCliException>(() => GpuPixelHistoryBatchOperation.ParseTargets("6:" + string.Join(";", Enumerable.Range(0, 17).Select(i => $"{i},0"))));
    }

    [Fact]
    public void OriginScreenFlipsRowsAndRegionsOnlyWhenAsserted()
    {
        var px = new List<(int, int)> { (1062, 339), (0, 0), (5, 1079) };
        Assert.Equal(px, TextureOrigin.Pixels(px, screen: false, 1080, "p"));
        Assert.Equal(new List<(int, int)> { (1062, 740), (0, 1079), (5, 0) }, TextureOrigin.Pixels(px, screen: true, 1080, "p"));
        Assert.Throws<PixCliException>(() => TextureOrigin.Pixels(new List<(int, int)> { (0, 1080) }, true, 1080, "p"));
        // DLSSRR-ON: batch I's screen box 750,225,450,300 is texture 750,555,450,300.
        Assert.Equal("750,555,450,300;0,0,10,1080", TextureOrigin.Regions("750,225,450,300; 0,0,10,1080", true, 1080));
        Assert.Equal("750,225,450,300", TextureOrigin.Regions("750,225,450,300", false, 1080));
        Assert.Throws<PixCliException>(() => TextureOrigin.Regions("0,1000,10,100", true, 1080));
        var annotated = TextureOrigin.Annotate(new JsonArray(new JsonObject { ["x"] = 1062, ["y"] = 740 }), new List<(int, int)> { (1062, 339) });
        Assert.Equal(339, annotated[0]!["screen"]!["y"]!.GetValue<int>());
    }

    private static TextureImage Gray(int w, int h, Func<int, int, double> f)
    {
        var v = new double[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) v[y * w + x] = f(x, y);
        return new TextureImage { Width = w, Height = h, Format = "R32_FLOAT", Layout = "R32_FLOAT", Channels = new[] { new TextureChannel("r", ChannelKind.Float, 32) }, Values = v, Domain = "stored" };
    }

    [Fact]
    public void OrientationScoresPickTheStoredFlip()
    {
        // A scene with structure in both axes; the "texture" is the screen stored bottom-up and 2x smaller.
        static double Scene(double u, double v) => Math.Sin(7 * u) + (v < 0.3 ? 3 : 0) + u * v * 2;
        var screen = Gray(128, 72, (x, y) => Scene(x / 128.0, y / 72.0));
        var texture = Gray(64, 36, (x, y) => Math.Exp(Scene(x / 64.0, (35 - y) / 36.0))); // tone-mapped differently
        var a = GpuOrientationOperation.Grid(GpuOrientationOperation.Luma(texture), 64, 36, 32, 18);
        var b = GpuOrientationOperation.Grid(GpuOrientationOperation.Luma(screen), 128, 72, 32, 18);
        var scores = new[] { "identity", "flip_y", "flip_x", "rotate_180" }
            .ToDictionary(o => o, o => GpuOrientationOperation.Correlate(GpuOrientationOperation.Transform(a, 32, 18, o), b).Spearman);
        Assert.Equal("flip_y", scores.MaxBy(kv => kv.Value).Key);
        Assert.True(scores["flip_y"] > 0.9, scores["flip_y"].ToString());
        Assert.True(scores["flip_y"] - scores.Where(kv => kv.Key != "flip_y").Max(kv => kv.Value) > 0.2);
        Assert.Equal(new[] { 0.5, 0.5, 2.0, 3.0 }, GpuOrientationOperation.Ranks(new[] { 1.0, 1.0, 2.0, 5.0 }));
    }

    [Fact]
    public void HeapPlacementResolvesTheCoveringPlacedResource()
    {
        // DLSSRR-ON heap 520 (gpu.heaps): root CBV 1 at offset 33,065,984 = placed Buffer-512-1088 (1,280 bytes).
        var heap = new JsonObject
        {
            ["apiObjectId"] = 520, ["name"] = "", ["desc"] = new JsonObject { ["SizeInBytes"] = 33554432 },
            ["placedResources"] = new JsonArray(
                new JsonObject { ["apiObjectId"] = 764, ["name"] = "before", ["heapOffset"] = 33064704, ["certainBytes"] = 1280 },
                new JsonObject { ["apiObjectId"] = 765, ["name"] = "Buffer-512-1088", ["heapOffset"] = 33065984, ["certainBytes"] = 1280 },
                new JsonObject { ["apiObjectId"] = 766, ["name"] = "unknown extent", ["heapOffset"] = 0 }),
        };
        heap = JsonNode.Parse(heap.ToJsonString())!.AsObject(); // as read from the inventory file
        var p = HeapBacking.Placement(heap, 33065984 + 16);
        Assert.Equal("resolved", p["state"]!.GetValue<string>());
        Assert.Equal(765UL, p["placedResources"]![0]!["apiObjectId"]!.GetValue<ulong>());
        Assert.Equal(16UL, p["placedResources"]![0]!["offsetInResource"]!.GetValue<ulong>());
        Assert.Equal(1, p["placedResourcesWithUnknownExtentBelowOffset"]!.GetValue<int>());
        Assert.Equal("no_placed_resource_covers_offset", HeapBacking.Placement(heap, 40_000_000)["state"]!.GetValue<string>());
        // The L2 size of that binding is 2^64 - offset.
        Assert.Equal(33065984UL, unchecked(0UL - 18446744073676485632UL));
        Assert.True(18446744073676485632UL >= HeapBacking.WrapThreshold);
    }

    [Fact]
    public void EngineTeardownReportsItsState()
    {
        Assert.Equal("unknown", EngineTeardown.WaitForEngines(null, DateTime.UtcNow, TimeSpan.FromSeconds(1))["state"]!.GetValue<string>());
        var none = EngineTeardown.WaitForEngines(Environment.ProcessId, DateTime.UtcNow, TimeSpan.FromSeconds(1));
        Assert.Equal("none_alive", none["state"]!.GetValue<string>());
        Assert.Equal(0, none["engineProcesses"]!.GetValue<int>());
    }
}

/// <summary>Batch W (U3, U1, U12) on the fixture: batched L2 results equal single calls; orientation of the presented target.</summary>
public class BatchWFixtureTests
{
    private static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        var root = JsonNode.Parse(text)!;
        Assert.True(exit == Program.ExitOk, text);
        return root["data"]!;
    }

    private static string Key(JsonNode n, params string[] keys) => string.Join("|", keys.Select(k => n[k]?.ToJsonString()));

    [Fact]
    public void PixelHistoryBatchEqualsSingleCallsAndKeepsItemErrors()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var a = Data("gpu.pixel-history", "--capture", capture, "--workspace", ws, "--api-object-id", "6", "--pixel", "128,128;5,5");
        var b = Data("gpu.pixel-history", "--capture", capture, "--workspace", ws, "--api-object-id", "7", "--pixel", "128,128");
        var batch = Data("gpu.pixel-history-batch", "--capture", capture, "--workspace", ws, "--targets", "6:128,128;5,5|7:128,128|9:0,0");
        var items = batch["items"]!.AsArray();
        Assert.Equal(3, batch["itemCount"]!.GetValue<int>());
        Assert.Equal(2, batch["okCount"]!.GetValue<int>());
        string[] keys = { "resource", "subresource", "engineIdEquivalence", "pixels" };
        Assert.Equal(Key(a, keys), Key(items[0]!, keys));
        Assert.Equal(Key(b, keys), Key(items[1]!, keys));
        Assert.False(items[2]!["ok"]!.GetValue<bool>());
        Assert.Equal(ErrorCodes.ResourceNotTexture, items[2]!["error"]!["code"]!.GetValue<string>());
        Assert.Equal(3, batch["timings"]!["perItemMs"]!.AsArray().Count);
        Assert.NotNull(batch["timings"]!["sharedSession"]!["startAnalysisMs"]);
    }

    [Fact]
    public void ShaderDebugBatchEqualsSingleAndStepsPageFromTheArtifact()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var single = Data("gpu.shader-debug", "--capture", capture, "--workspace", ws, "--global-id", "2", "--stage", "cs", "--invocation", "5", "--limit", "500");
        var batch = Data("gpu.shader-debug-batch", "--capture", capture, "--workspace", ws, "--global-id", "2", "--stage", "cs", "--invocations", "5;100;6", "--limit", "500");
        var items = batch["items"]!.AsArray();
        string[] keys = { "invocation", "start", "steps", "end", "final", "sourceLevel", "ilType" };
        Assert.Equal(Key(single, keys), Key(items[0]!, keys));
        Assert.Equal(single["trace"]!["trace"]!["sha256"]!.GetValue<string>(), items[0]!["trace"]!["trace"]!["sha256"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.DebugNoInvocation, items[1]!["error"]!["code"]!.GetValue<string>());
        Assert.True(items[2]!["ok"]!.GetValue<bool>());
        Assert.Equal(6, items[2]!["invocation"]!["threadId"]![0]!.GetValue<int>());
        // Each item has its own files.
        Assert.NotEqual(items[0]!["stepsArtifact"]!["path"]!.GetValue<string>(), items[2]!["stepsArtifact"]!["path"]!.GetValue<string>());

        // U12: pages come from the steps artifact without a replay and equal the replayed pages.
        string path = single["stepsArtifact"]!["path"]!.GetValue<string>();
        int total = single["steps"]!["total"]!.GetValue<int>();
        Assert.True(total >= 2);
        var (text, exit) = PixRun.Run(new[] { "gpu.shader-debug", "--capture", capture, "--workspace", ws, "--global-id", "2", "--stage", "cs", "--invocation", "5",
            "--steps-artifact", path, "--cursor", "1", "--limit", "1" });
        var paged = JsonNode.Parse(text)!;
        Assert.True(exit == Program.ExitOk, text);
        Assert.Equal("artifact", paged["provenance"]!["source"]!.GetValue<string>());
        Assert.Null(paged["provenance"]!["l2Host"]);
        Assert.Equal(single["steps"]!["items"]![1]!.ToJsonString(), paged["data"]!["steps"]!["items"]![0]!.ToJsonString());
        Assert.Equal(total, paged["data"]!["steps"]!["total"]!.GetValue<int>());
        // Another invocation's identity is refused.
        var (bad, badExit) = PixRun.Run(new[] { "gpu.shader-debug", "--capture", capture, "--workspace", ws, "--global-id", "2", "--stage", "cs", "--invocation", "6", "--steps-artifact", path });
        Assert.NotEqual(Program.ExitOk, badExit);
        Assert.Equal(ErrorCodes.ArtifactInvalid, JsonNode.Parse(bad)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void OrientationOfThePresentedTargetIsIdentityAndScreenOriginIsExplicit()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // FixtureOffscreenRT is copied to the back buffer as is (main.cpp PresentCopy): no flip expected.
        var o = Data("gpu.orientation", "--capture", capture, "--workspace", ws, "--global-id", "6", "--api-object-id", "6");
        Assert.Equal("measured", o["verdict"]!["state"]!.GetValue<string>());
        Assert.Equal("identity", o["verdict"]!["best"]!.GetValue<string>());
        Assert.Equal("texture", o["verdict"]!["originOption"]!.GetValue<string>());
        Assert.Equal(4, o["scores"]!.AsArray().Count);

        string artifact = o["texture"]!["artifact"]!["path"]!.GetValue<string>();
        var t = Data("gpu.texture-stats", "--artifact", artifact, "--workspace", ws, "--pixel", "128,127", "--region", "0,0,256,10");
        var s = Data("gpu.texture-stats", "--artifact", artifact, "--workspace", ws, "--pixel", "128,128", "--region", "0,246,256,10", "--origin", "screen");
        Assert.Equal(t["pixels"]![0]!["values"]!.ToJsonString(), s["pixels"]![0]!["values"]!.ToJsonString());
        Assert.Equal(128, s["pixels"]![0]!["screen"]!["y"]!.GetValue<int>());
        Assert.Equal(127, s["pixels"]![0]!["y"]!.GetValue<int>());
        Assert.Equal(t["regions"]![0]!.ToJsonString(), s["regions"]![0]!.ToJsonString());
        Assert.Equal("screen", s["origin"]!["origin"]!.GetValue<string>());
        Assert.Equal("texture", t["origin"]!["origin"]!.GetValue<string>());
    }
}
