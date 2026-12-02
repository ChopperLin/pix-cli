using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.timing (G5.1) on the fixture against pixtool's timing columns of the same queue.</summary>
public class GpuTimingFixtureTests
{
    static readonly (string Field, string Column)[] Columns =
    {
        ("topStart", "Execution Start Time (ns)"),
        ("topDuration", "TOP to EOP Duration (ns)"),
        ("eopStart", "EOP Start Time (ns)"),
        ("eopDuration", "EOP to EOP Duration (ns)"),
    };

    [Fact]
    public void TimingEqualsPixtoolTimingColumns()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = PerfTestSupport.Workspace();
        var (root, exit) = PerfTestSupport.Run("gpu.timing", "--capture", capture, "--workspace", ws, "--limit", "500");
        if (PerfTestSupport.IsPermissionBlocked(root, exit, "CollectTiming")) throw new FixtureUnavailableException("Missing PIX counter permissions for CollectTiming.");
        Assert.True(root["warnings"]?.AsArray().All(w => w?["code"]?.GetValue<string>() != "gpu.driver_errors_during_run") ?? true, root.ToJsonString());

        var d = root["data"]!;
        Assert.Equal("ns", d["units"]!["unit"]!.GetValue<string>());
        Assert.False(d["additionalDataSources"]!["requested"]!.GetValue<bool>());
        var api = d["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!);
        Assert.Equal(d["eventsWithTiming"]!.GetValue<int>(), api.Count);
        var draw = api.Values.Single(e => e["globalId"]?.GetValue<int>() == 6);
        Assert.Equal("DrawInstanced", draw["name"]!.GetValue<string>());

        var px = PerfTestSupport.DataWithoutGpuDriverErrors("gpu.events", "--source", "pixtool", "--capture", capture, "--workspace", ws,
            "--counters", string.Join(",", Columns.Select(c => c.Column)), "--limit", "500");
        var timed = px["events"]!.AsArray()
            .Where(e => e!["counters"] is { } c && c[Columns[3].Column] != null)
            .ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!["counters"]!);
        // Same events carry timing in both sources.
        Assert.Equal(timed.Keys.OrderBy(k => k), api.Keys.OrderBy(k => k));
        // Values are measured per replay (fixture: up to ~1.5 us apart between two replays), so they
        // agree within a tolerance, not bit for bit.
        foreach (var (index, c) in timed)
            foreach (var (field, column) in Columns)
            {
                long a = api[index][field]!.GetValue<long>(), p = c[column]!.GetValue<long>();
                Assert.True(Math.Abs(a - p) <= Math.Max(4_000, p / 4), $"event {index} {field}: api {a} vs pixtool {p}");
            }
    }
}
