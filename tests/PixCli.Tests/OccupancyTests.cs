using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.occupancy (G5.2) on the fixture (RTX 5080 analysis adapter, PIX 2610.28).</summary>
public class OccupancyFixtureTests
{
    [Fact]
    public void CatalogListsTypesAndStages()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = PerfTestSupport.Data("gpu.occupancy", "--capture", capture, "--workspace", PerfTestSupport.Workspace(), "--collect", "false");
        var types = d["catalog"]!["types"]!.AsArray();
        var type = Assert.Single(types)!;
        Assert.Equal("Wave Occupancy", type["name"]!.GetValue<string>());
        Assert.Equal(100u, type["maxSlots"]!.GetValue<uint>());
        var stages = d["catalog"]!["stages"]!.AsArray().Select(s => $"{s!["id"]}:{s["abbreviation"]}").ToList();
        Assert.Equal(new[] { "7:VTG", "4:PS", "9:Async CS", "8:Sync CS" }, stages);
        Assert.False(d["catalog"]!["supportedInTimingPass"]!.GetValue<bool>());
        Assert.Equal("not_requested", d["collection"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void WithoutGpuPluginsTheCatalogIsUnsupportedByAdapter()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (root, exit) = PerfTestSupport.Run("gpu.occupancy", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--collect", "false", "--analysis-flags", "disable-gpu-plugins");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("feature.unsupported_by_adapter", root["error"]!["code"]!.GetValue<string>());
        Assert.Equal("E_PIX_GPU_PLUGINS_NOT_SUPPORTED", root["error"]!["details"]!["hostError"]!["details"]!["pixError"]!.GetValue<string>());
    }

    [Fact]
    public void CollectionIsBlockedOrReturnsSeriesForDraw()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (root, exit) = PerfTestSupport.Run("gpu.occupancy", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--global-id", "6", "--expect-name", "DrawInstanced", "--limit", "500");
        if (PerfTestSupport.IsPermissionBlocked(root, exit, "CollectOccupancy")) throw new FixtureUnavailableException("Missing PIX counter permissions for CollectOccupancy.");

        var c = root["data"]!["collection"]!;
        Assert.Equal("collected", c["state"]!.GetValue<string>());
        int types = c["collectedTypes"]!.AsArray().Count, stages = c["collectedStages"]!.AsArray().Count;
        Assert.Equal(types * stages * 2, c["total"]!.GetValue<int>()); // global + event scope
        foreach (var s in c["series"]!.AsArray())
        {
            Assert.Contains(s!["state"]!.GetValue<string>(), new[] { "ok", "empty", "error" });
            if (s["state"]!.GetValue<string>() == "ok")
                Assert.True(s["pointCount"]!.GetValue<int>() >= s["points"]!.AsArray().Count);
        }
        Assert.True(File.Exists(c["pointsCsv"]!.GetValue<string>()));
        Assert.Equal(6, root["data"]!["event"]!["globalId"]!.GetValue<int>());
    }
}
