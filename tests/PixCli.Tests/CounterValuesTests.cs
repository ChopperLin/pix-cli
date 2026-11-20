using Xunit;

namespace PixCli.Tests;

/// <summary>
/// gpu.counter-values (G0.1 counter columns, PIX API) on the fixture: equal to pixtool's
/// save-event-list counter columns row for row, and to the frame's known work.
/// </summary>
public class CounterValuesFixtureTests
{
    private const string Names = "PS Invocations,IA Vertices,CS Invocations,CTAs Completed,VS Invocations,IA Primitives";

    [Fact]
    public void ApiValuesEqualPixtoolAndOracle()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) return;
        string ws = PerfTestSupport.Workspace();
        var api = PerfTestSupport.Data("gpu.counter-values", "--capture", capture, "--workspace", ws, "--counters", Names, "--limit", "500");
        var pixtool = PerfTestSupport.Data("gpu.events", "--source", "pixtool", "--capture", capture, "--workspace", ws, "--counters", Names, "--limit", "500");

        var apiRows = api["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!["counters"]!);
        var ptRows = pixtool["events"]!.AsArray();
        Assert.Equal(34, ptRows.Count);
        foreach (var row in ptRows)
        {
            int index = row!["index"]!.GetValue<int>();
            foreach (var name in Names.Split(','))
            {
                ulong? expected = row["counters"]![name]?.GetValue<ulong>();
                ulong? actual = apiRows.TryGetValue(index, out var v) ? v[name]?.GetValue<ulong>() : null;
                Assert.True(expected == actual, $"event {index} {name}: pixtool {expected}, api {actual}");
            }
        }

        var byGid = api["events"]!.AsArray().Where(e => e!["globalId"] != null).ToDictionary(e => e!["globalId"]!.GetValue<int>(), e => e!["counters"]!);
        Assert.Equal(8192ul, byGid[6]["PS Invocations"]!.GetValue<ulong>()); // 128x128/2 triangle
        Assert.Equal(3ul, byGid[6]["IA Vertices"]!.GetValue<ulong>());        // DrawInstanced(3,1,0,0)
        Assert.Equal(1ul, byGid[6]["IA Primitives"]!.GetValue<ulong>());
        Assert.Equal(64ul, byGid[2]["CS Invocations"]!.GetValue<ulong>());    // 64 outputs, Dispatch(1,1,1)
        Assert.Equal(6, api["collectedCounters"]!.AsArray().Count);
    }

    [Fact]
    public void UnknownCounterIsNamedError()
    {
        string? capture = PerfTestSupport.Fixture();
        if (capture == null) return;
        var (root, exit) = PerfTestSupport.Run("gpu.counter-values", "--capture", capture, "--workspace", PerfTestSupport.Workspace(), "--counters", "No Such Counter");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("counter.not_found", root["error"]!["code"]!.GetValue<string>());
    }
}
