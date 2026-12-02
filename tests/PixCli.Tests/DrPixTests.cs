using System.Text.Json.Nodes;
using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.drpix (G5.4) on the fixture: experiment list and experiments with exact oracles.</summary>
public class DrPixFixtureTests
{
    private static readonly string[] Experiments =
    {
        "1x1 Viewport", "ForceEarlyZ", "ExecuteIndirect Minimal Command Count", "NonUniformResourceIndex", "DebugBreak",
        "Quad Histogram", "Vertex/Primitive Efficiency", "Tight Resource Alignment", "Bandwidth",
    };

    private static JsonNode? Metric(JsonNode result, string group, string name, string label) =>
        result["metrics"]!.AsArray().FirstOrDefault(m => m!["group"]?.GetValue<string>() == group && m["name"]?.GetValue<string>() == name && m["valueLabel"]?.GetValue<string>() == label)?["value"]?["value"];

    [Fact]
    public void ListsExperiments()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = PerfTestSupport.Data("gpu.drpix", "--capture", capture, "--workspace", PerfTestSupport.Workspace(), "--limit", "100");
        Assert.Equal(9, d["experimentTotal"]!.GetValue<int>());
        var items = d["experiments"]!["items"]!.AsArray();
        Assert.Equal(Experiments, items.Select(e => e!["name"]!.GetValue<string>()).ToArray());
        Assert.All(items, e => Assert.True(Guid.TryParse(e!["guid"]!.GetValue<string>(), out _)));
        Assert.Equal(9, d["bySource"]!["pix"]!.GetValue<int>());
        Assert.Equal(0, d["bySource"]!["gpu-plugin"]!.GetValue<int>());
        Assert.Equal("not_requested", d["run"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void ExperimentsMatchTheFixtureFrame()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = PerfTestSupport.Data("gpu.drpix", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--experiments", "Quad Histogram,Vertex/Primitive Efficiency,NonUniformResourceIndex,1x1 Viewport", "--limit", "1");
        var run = d["run"]!;
        Assert.Equal(0, run["range"]!["first"]!["index"]!.GetValue<int>());
        Assert.Equal(33, run["range"]!["last"]!["index"]!.GetValue<int>());
        var results = run["results"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);
        Assert.Equal(4, results.Count);

        // Quad Histogram: the triangle covers 128x128/2 = 8192 pixels of the 256x256 target.
        var quad = results["Quad Histogram"];
        Assert.Equal("ok", quad["state"]!.GetValue<string>());
        ulong q1 = Metric(quad, "Quad Histogram", "1 Pixel Quads", "Count")!.GetValue<ulong>();
        ulong q2 = Metric(quad, "Quad Histogram", "2 Pixel Quads", "Count")!.GetValue<ulong>();
        ulong q3 = Metric(quad, "Quad Histogram", "3 Pixel Quads", "Count")!.GetValue<ulong>();
        ulong q4 = Metric(quad, "Quad Histogram", "4 Pixel Quads", "Count")!.GetValue<ulong>();
        Assert.Equal(q1 + q2 + q3 + q4, Metric(quad, "Quad Histogram", "Total Quads", "Count")!.GetValue<ulong>());
        Assert.Equal(8192ul, q1 + 2 * q2 + 3 * q3 + 4 * q4);

        // One draw with one triangle, cull none.
        var prim = results["Vertex/Primitive Efficiency"];
        Assert.Equal("ok", prim["state"]!.GetValue<string>());
        Assert.Equal(1ul, Metric(prim, "Vertex/Primitive Efficiency", "Total Primitives", "Primitives")!.GetValue<ulong>());
        Assert.Equal(1ul, Metric(prim, "Completely Culled Draw Calls", "Draw Calls", "Total")!.GetValue<ulong>());
        Assert.Equal(0ul, Metric(prim, "Vertex/Primitive Efficiency", "Backface/frontface Culled", "Primitives")!.GetValue<ulong>());

        // The DXBC (sm5.1) dispatch (GID 2) and draw (GID 6) are listed.
        var nuri = results["NonUniformResourceIndex"];
        Assert.Equal("ok", nuri["state"]!.GetValue<string>());
        var gids = nuri["metrics"]!.AsArray().Where(m => m!["valueLabel"]?.GetValue<string>() == "Global Id")
            .Select(m => System.Text.RegularExpressions.Regex.Match(m!["value"]!["value"]!.GetValue<string>(), @"pixnavlink:///\d+/(\d+)").Groups[1].Value).ToHashSet();
        Assert.Equal(new HashSet<string> { "2", "6" }, gids);

        // 1x1 Viewport measures timing: explicit permission_missing without the permission, metrics with it.
        var vp = results["1x1 Viewport"];
        string state = vp["state"]!.GetValue<string>();
        if (state == "permission_missing")
        {
            Assert.Equal("0x8ABC0076", vp["status"]!.GetValue<string>());
            Assert.Contains("E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS", vp["messages"]![0]!["message"]!.GetValue<string>());
            Assert.NotNull(run["permissionEvidence"]);
        }
        else
        {
            Assert.Equal("ok", state);
            Assert.True(vp["metricCount"]!.GetValue<int>() > 0);
        }
    }

    [Fact]
    public void RangeScopesExperimentsToTheDispatch()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = PerfTestSupport.Data("gpu.drpix", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--experiments", "Quad Histogram", "--first-global-id", "2", "--last-global-id", "2", "--limit", "1");
        var r = d["run"]!["results"]!.AsArray().Single()!;
        Assert.Equal(9, r["firstEventIndex"]!.GetValue<int>());
        Assert.Equal(9, r["lastEventIndex"]!.GetValue<int>());
        Assert.Equal(0ul, Metric(r, "Quad Histogram", "Total Quads", "Count")!.GetValue<ulong>());
    }
}
