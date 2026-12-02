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
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = PerfTestSupport.Workspace();
        var api = PerfTestSupport.DataWithoutGpuDriverErrors("gpu.counter-values", "--capture", capture, "--workspace", ws, "--counters", Names, "--limit", "500");
        var pixtool = PerfTestSupport.DataWithoutGpuDriverErrors("gpu.events", "--source", "pixtool", "--capture", capture, "--workspace", ws, "--counters", Names, "--limit", "500");

        var apiRows = api["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!["counters"]!);
        var ptRows = pixtool["events"]!.AsArray();
        Assert.Equal(34, ptRows.Count);
        foreach (var row in ptRows)
        {
            int index = row!["index"]!.GetValue<int>();
            string evName = row["name"]!.GetValue<string>();
            foreach (var name in Names.Split(','))
            {
                ulong? expected = row["counters"]![name]?.GetValue<ulong>();
                ulong? actual = apiRows.TryGetValue(index, out var v) ? v[name]?.GetValue<ulong>() : null;
                // "CTAs Completed" is an NVIDIA hardware counter. Over 38 earlier pixtool runs of this
                // fixture it read 0 at event 0 (a Signal, no work of its own) 37 times and 1 once
                // (agent N, 2026-11-20 06:33); at the Dispatch/Draw rows it never varied in 38 pixtool
                // and 46 API runs. It is compared exactly at draws/dispatches and as presence elsewhere;
                // the five D3D pipeline-statistics counters are compared exactly everywhere.
                if (name == "CTAs Completed" && !evName.StartsWith("Draw", StringComparison.Ordinal) && !evName.StartsWith("Dispatch", StringComparison.Ordinal))
                {
                    Assert.True((expected == null) == (actual == null), $"event {index} {name}: pixtool {expected}, api {actual} (presence)");
                    continue;
                }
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
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (root, exit) = PerfTestSupport.Run("gpu.counter-values", "--capture", capture, "--workspace", PerfTestSupport.Workspace(), "--counters", "No Such Counter");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal("counter.not_found", root["error"]!["code"]!.GetValue<string>());
    }
}
