using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.timing (G5.1) on the fixture: the explicit permission state today, the success shape once collection works.</summary>
public class GpuTimingFixtureTests
{
    [Fact]
    public void TimingIsBlockedOrTimesTheDraw()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) return;
        var (root, exit) = PerfTestSupport.Run("gpu.timing", "--capture", capture, "--workspace", PerfTestSupport.Workspace(), "--limit", "500");
        if (PerfTestSupport.IsPermissionBlocked(root, exit, "CollectTiming")) return;

        var d = root["data"]!;
        Assert.True(d["eventsWithTiming"]!.GetValue<int>() > 0);
        var draw = d["events"]!.AsArray().Single(e => e!["globalId"]?.GetValue<int>() == 6)!;
        Assert.Equal("DrawInstanced", draw["name"]!.GetValue<string>());
        Assert.NotNull(draw["eopDuration"]);
        Assert.False(d["additionalDataSources"]!["requested"]!.GetValue<bool>());
    }
}
