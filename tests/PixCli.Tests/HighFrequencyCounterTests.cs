using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.high-frequency-counters (G5.3) on the fixture (RTX 5080 analysis adapter, PIX 2610.28).</summary>
public class HighFrequencyCounterFixtureTests
{
    [Fact]
    public void CatalogHasCountersGroupsAndSets()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = PerfTestSupport.Workspace();
        var counters = PerfTestSupport.Data("gpu.high-frequency-counters", "--capture", capture, "--workspace", ws, "--limit", "500", "--descriptions", "false");
        var cat = counters["catalog"]!;
        Assert.Equal(140, cat["counterTotal"]!.GetValue<int>());
        Assert.Equal(26, cat["groupTotal"]!.GetValue<int>());
        Assert.Equal(16, cat["counterSetTotal"]!.GetValue<int>());
        var items = cat["items"]!.AsArray();
        Assert.Equal(140, items.Count);
        Assert.Equal(140, items.Select(c => c!["name"]!.GetValue<string>()).Distinct().Count());
        var ids = items.Select(c => c!["id"]!.GetValue<uint>()).ToHashSet();
        Assert.Equal(140, ids.Count);
        Assert.Contains(items, c => c!["name"]!.GetValue<string>() == "VRAM Throughput(%)" && c["maximumValue"]?.GetValue<ulong>() == 100);

        // Every member of a curated set refers to a catalog counter by id (set member names are display names).
        var sets = PerfTestSupport.Data("gpu.high-frequency-counters", "--capture", capture, "--workspace", ws, "--section", "counter-sets", "--limit", "500")["catalog"]!["items"]!.AsArray();
        Assert.Equal(16, sets.Count);
        var unit = sets.Single(s => s!["name"]!.GetValue<string>() == "NVIDIA: Unit Throughputs")!;
        Assert.Equal("overlaid", unit["combiner"]!.GetValue<string>());
        Assert.Equal(9, unit["counterIds"]!.AsArray().Count);
        Assert.All(sets, s => Assert.All(s!["counterIds"]!.AsArray(), id => Assert.Contains(id!.GetValue<uint>(), ids)));
    }

    [Fact]
    public void CollectionIsBlockedOrReturnsSamples()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (root, exit) = PerfTestSupport.Run("gpu.high-frequency-counters", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--collect", "true", "--counter-sets", "NVIDIA: Unit Throughputs", "--counters", "VRAM Throughput(%)", "--limit", "500");
        if (PerfTestSupport.IsPermissionBlocked(root, exit, "CollectCounterData")) throw new FixtureUnavailableException("Missing PIX counter permissions for CollectCounterData.");

        var c = root["data"]!["collection"]!;
        Assert.Equal("collected", c["state"]!.GetValue<string>());
        Assert.Equal(10, c["total"]!.GetValue<int>()); // 9 set members + 1 user-defined set member
        foreach (var s in c["series"]!.AsArray())
        {
            Assert.Contains(s!["state"]!.GetValue<string>(), new[] { "ok", "empty", "error" });
            if (s["state"]!.GetValue<string>() == "ok") Assert.True(s["sampleCount"]!.GetValue<int>() > 0);
        }
        Assert.True(File.Exists(c["samplesCsv"]!.GetValue<string>()));
    }

    [Fact]
    public void UnknownCounterNameIsNamedError()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (root, exit) = PerfTestSupport.Run("gpu.high-frequency-counters", "--capture", capture, "--workspace", PerfTestSupport.Workspace(),
            "--collect", "true", "--counters", "No Such Counter(%)");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("counter.not_found", root["error"]!["code"]!.GetValue<string>());
    }
}
