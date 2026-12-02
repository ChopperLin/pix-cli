using System.Text.Json.Nodes;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// G3.9 against the fixture oracle (main.cpp) and against G3.5 (gpu.resource-history, the static
/// scan): the engine history must list exactly the work items the scan finds, plus the RTV / DSV
/// clears the scan can only offer as descriptor candidates.
/// </summary>
public class ResourceStatesFixtureTests
{
    private static string[] Records(JsonNode d) => d["records"]!["items"]!.AsArray().Select(r =>
        $"{r!["globalId"]}:{r["event"]?["name"]}|{r["access"]}|{r["bindingLabel"]}|{r["state"]!["text"]}|{r["barrier"]?["kind"]}|{(r["stateCompatibleWithBinding"]?.GetValue<bool>() == false ? "INCOMPATIBLE" : "")}").ToArray();

    [Fact]
    public void OffscreenTargetStatesMatchFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.resource-states", "--capture", capture, "--workspace", L2Fixture.Workspace(), "--resource-name", "FixtureOffscreenRT");
        Assert.Equal("full", d["status"]!.GetValue<string>());
        // Created RENDER_TARGET; cleared (4) and drawn (6) as RTV; PresentCopy: barrier to COPY_SOURCE (7), copy (8), barrier back (9).
        Assert.Equal(new[]
        {
            "4:ClearRenderTargetView|write|OM [None]|STATE_RENDER_TARGET||",
            "6:DrawInstanced|write|OM RTV 0|STATE_RENDER_TARGET||",
            "7:ResourceBarrier|read_write|API Parameters [0]|STATE_COPY_SOURCE|transition_or_uav|",
            "8:CopyResource|read|API Parameters [Copy Source]|STATE_COPY_SOURCE||",
            "9:ResourceBarrier|read_write|API Parameters [0]|STATE_RENDER_TARGET|transition_or_uav|",
        }, Records(d));
        Assert.All(d["engineResources"]!.AsArray(), e => Assert.True(e!["sameRecordsAsFirst"]!.GetValue<bool>()));
    }

    [Fact]
    public void ComputeAndTextureStatesMatchFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = L2Fixture.Workspace();
        var uav = L2Fixture.Data("gpu.resource-states", "--capture", capture, "--workspace", ws, "--resource-name", "FixtureComputeOut");
        // PIX tracks the buffer in COMMON (buffers decay to COMMON between ExecuteCommandLists) and flags the UAV binding as incompatible, as its GUI does.
        Assert.Equal(new[]
        {
            "2:Dispatch|read_write|CS UAV 0|STATE_COMMON||INCOMPATIBLE",
            "3:ResourceBarrier|read_write|API Parameters [0]|STATE_COMMON|transition_or_uav|",
        }, Records(uav));
        var tex = L2Fixture.Data("gpu.resource-states", "--capture", capture, "--workspace", ws, "--resource-name", "FixtureCheckerTex");
        // Transitioned COPY_DEST -> PIXEL_SHADER_RESOURCE at initialisation (outside the frame), sampled by the PS at the draw.
        Assert.Equal(new[] { "6:DrawInstanced|read|PS SRV 0|STATE_PIXEL_SHADER_RESOURCE||" }, Records(tex));
    }

    [Fact]
    public void EngineHistoryCoversTheStaticScan()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = L2Fixture.Workspace();
        foreach (string name in new[] { "FixtureOffscreenRT", "FixtureDepth", "FixtureCheckerTex", "FixtureTriangleVB", "FixtureConstants", "FixtureComputeOut", "FixtureBackBuffer1" })
        {
            var (text, exit) = PixRun.Run(new[] { "gpu.resource-history", "--capture", capture, "--workspace", ws, "--resource-name", name });
            Assert.True(exit == Program.ExitOk, text);
            var scan = JsonNode.Parse(text)!["data"]!;
            var expected = scan["usages"]!["items"]!.AsArray().Select(u => u!["globalId"]!.GetValue<long>())
                .Concat(scan["reconciliation"]!["unmatched"]!.AsArray().SelectMany(u => u!["descriptorReferenceCandidates"]?.AsArray() ?? new JsonArray()).Select(c => c!["globalId"]!.GetValue<long>()))
                .Distinct().OrderBy(g => g).ToArray();
            var engine = L2Fixture.Data("gpu.resource-states", "--capture", capture, "--workspace", ws, "--resource-name", name);
            var got = engine["records"]!["items"]!.AsArray().Select(r => r!["globalId"]!.GetValue<long>()).Distinct().OrderBy(g => g).ToArray();
            Assert.True(expected.SequenceEqual(got), $"{name}: scan {string.Join(",", expected)} vs engine {string.Join(",", got)}");
        }
    }
}
