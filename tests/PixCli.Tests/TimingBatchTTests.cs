using System.Text.Json.Nodes;
using PixCli.Operations;
using PixCli.Timing;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-T timing analysis code (critical path, normalisation, significance); no capture needed.</summary>
public class TimingBatchTUnitTests
{
    private const long A = (1L << 32) | 10, B = (1L << 32) | 11;

    [Fact]
    public void HotPathFollowsTheReadyingChainAcrossThreads()
    {
        // A runs on core 0, readies B at 90 µs and waits at 100 µs; B runs on core 1 from 120 µs and readies A at 250 µs; A runs again from 300 µs.
        var sw = new List<HotPath.Cs>
        {
            new(1, 0, 100_000, A, 0, 10, 0, 6, 0),
            new(3, 1, 120_000, 0, B, 0, 10, 0, 30),
            new(2, 0, 300_000, 0, A, 0, 10, 0, 20),
            new(4, 1, 350_000, B, 0, 10, 0, 6, 0),
        };
        var ready = new Dictionary<long, HotPath.Readying> { [20] = new(250_000, B), [30] = new(90_000, A) };
        var r = HotPath.Calculate(sw, 2, A, 0, 400_000, s => ready.GetValueOrDefault(s.ReadyId), (_, _) => null);
        Assert.Null(r.Failure);
        var b = r.Blocks!;
        Assert.Equal(3, b.Count);
        Assert.Equal((A, 0L, 0L, 100_000L), (b[0].ProcThreadId, b[0].Core, b[0].StartTime, b[0].EndTime));
        Assert.Equal(HotPath.StartReason.FirstBlock, b[0].Start.Reason);
        Assert.Equal(HotPath.EndReason.Readies, b[0].End.Reason);
        Assert.Equal(3, b[0].End.ReadiedSwitch!.InstanceId);
        Assert.Equal((B, 1L, 120_000L, 250_000L), (b[1].ProcThreadId, b[1].Core, b[1].StartTime, b[1].EndTime));
        Assert.Equal(new HotPath.Readying(90_000, A), b[1].Start.ReadyingEvent);
        Assert.Equal(HotPath.EndReason.Readies, b[1].End.Reason);
        Assert.Equal((A, 300_000L, 400_000L), (b[2].ProcThreadId, b[2].StartTime, b[2].EndTime));
        Assert.Equal(HotPath.StartReason.SwitchIn, b[2].Start.Reason);
        Assert.Equal(HotPath.EndReason.LastBlock, b[2].End.Reason);
    }

    [Fact]
    public void HotPathFailsLikePixWhenTheThreadIsNotRunningAtTheWindowStart()
    {
        var sw = new List<HotPath.Cs> { new(1, 0, 100_000, 0, A, 0, 10, 0, 0) };
        var r = HotPath.Calculate(sw, 1, A, 0, 400_000, _ => null, (_, _) => null);
        Assert.Null(r.Blocks);
        Assert.Equal("E_NOTIMPL", r.Failure);
    }

    [Fact]
    public void ThreadRunIntervalsFollowPixsBuilder()
    {
        var sw = new List<ContextSwitches.Switch>
        {
            new(1, 3, 150, A, 0, 0, 10, 0, 6),
            new(2, 5, 300, 0, A, 0, 0, 10, 0),
        };
        Assert.True(CpuNormalization.TryBuildThreadRunIntervals(A, sw, 100, 400, 3, out var runs));
        Assert.Equal(new[] { new CpuNormalization.RunInterval(100, 150, 3), new CpuNormalization.RunInterval(300, 400, 5) }, runs);
        Assert.Equal(new[] { new CpuNormalization.RunInterval(120, 150, 3), new CpuNormalization.RunInterval(300, 320, 5) }, CpuNormalization.Intersect(runs, 120, 320));
        // A switch-in while PIX assumes the thread is running at the range start is inconsistent: PIX falls back to the stall path.
        Assert.False(CpuNormalization.TryBuildThreadRunIntervals(A, new List<ContextSwitches.Switch> { sw[1] }, 100, 400, 3, out _));
        var stalls = CpuNormalization.Stalls(A, sw);
        Assert.Equal(new CpuNormalization.Stall(150, 3, 300, 5), Assert.Single(stalls));
        Assert.Equal(runs, CpuNormalization.Build(100, 400, stalls, 3));
    }

    [Fact]
    public void WelchPValueEqualsPixsFormula()
    {
        // PIX MCP tc_compare_metric on fixture-timing.wpix, CpuFrame [0, 1500 ms] vs [1500, 3000 ms]: pValue 0.32748942324059327.
        double p = TimingSignificance.WelchPValue(6919478.109452738, 6943867.129629629, 344276.91531441343 * 344276.91531441343, 77668.15146327773 * 77668.15146327773, 201, 216);
        Assert.Equal(0.32748942324059327, p, 12);
        var few = TimingSignificance.Compare(new[] { 1.0 }, new[] { 2.0, 3.0 }, 0);
        Assert.Null(few["pValue"]);
        Assert.True(few["insufficientSamples"]!.GetValue<bool>());
        var constant = TimingSignificance.Compare(new[] { 1.0, 1.0 }, new[] { 2.0, 2.0 }, 2);
        Assert.Equal(0.0, constant["pValue"]!.GetValue<double>());
        Assert.Equal("both ranges constant with different values", constant["note"]!.GetValue<string>());
        Assert.Equal(2, constant["histogram"]!["bins"]!.AsArray().Count);
    }
}

/// <summary>
/// Batch-T fixture tests: values equal PIX's own answers on run-local copies (HotPath.TryCalculatePath through
/// tools/probes/timing-p3s-oracle, PixEventNormalizedExecution and tc_compare_metric through PIX's MCP server).
/// </summary>
public class TimingBatchTFixtureTests
{
    private const long MainThread = 133899900467128;   // fixture-timing.wpix: d3d12-fixture.exe pid 31176, tid 47032

    private static string? Fixture() => FixtureOracleTests.FixturePath("fixture-timing.wpix");

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void HotPathOfACpuFrameEqualsPix()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var ex = Run("timing.executions", "--capture", capture, "--event-id", "1", "--side", "cpu", "--range", "all", "--limit", "2");
        Assert.Equal(10001, ex["executions"]![1]!["executionRowId"]!.GetValue<long>());
        var d = Run("timing.hot-path", "--capture", capture, "--execution", "10001", "--event-name", "CpuFrame");
        Assert.Equal("computed", d["state"]!.GetValue<string>());
        Assert.Equal(MainThread, d["thread"]!["procThreadId"]!.GetValue<long>());
        var b = d["blocks"]!.AsArray();
        // = PIX HotPath.TryCalculatePath(thread, 117908700, 124810000): two blocks on core 26, the wait in between readied by no thread.
        Assert.Equal(2, b.Count);
        Assert.Equal((117908700L, 118311700L, "first-block", "switch-out"), (b[0]!["startNs"]!.GetValue<long>(), b[0]!["endNs"]!.GetValue<long>(), b[0]!["start"]!["reason"]!.GetValue<string>(), b[0]!["end"]!["reason"]!.GetValue<string>()));
        Assert.Equal(85200, b[0]!["end"]!["switchOutInstanceId"]!.GetValue<long>());
        Assert.Equal((124797400L, 124810000L, 85207L), (b[1]!["startNs"]!.GetValue<long>(), b[1]!["endNs"]!.GetValue<long>(), b[1]!["start"]!["switchInInstanceId"]!.GetValue<long>()));
        Assert.Equal("last-block", b[1]!["end"]!["reason"]!.GetValue<string>());
        Assert.Equal(6485700, d["summary"]!["uncoveredNs"]!.GetValue<long>());
    }

    [Fact]
    public void NormalizedExecutionEqualsPixsMetric()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var s = Run("timing.normalization", "--capture", capture, "--limit", "1");
        Assert.Equal("available", s["normalization"]!["state"]!.GetValue<string>());
        Assert.Equal("homogeneous-frequency", s["normalization"]!["model"]!.GetValue<string>());
        Assert.Equal(4300, s["normalization"]!["reference"]!["value"]!.GetValue<double>());
        Assert.Equal(32, s["logicalProcessorsWithDeliveredPerformance"]!.GetValue<int>());
        Assert.Equal("usable", s["logicalProcessors"]![0]!["deliveredPerformance"]!["state"]!.GetValue<string>());

        // = PIX MCP tc_query_metric_value CpuFrame PixEventNormalizedExecution over the reliable range.
        var d = Run("timing.normalization", "--capture", capture, "--view", "executions", "--event-name", "CpuFrame", "--limit", "2");
        var m = d["metric"]!;
        Assert.Equal((436L, 150302355L, 129656L, 1047724L), (m["count"]!.GetValue<long>(), m["sum"]!.GetValue<long>(), m["min"]!.GetValue<long>(), m["max"]!.GetValue<long>()));
        var e = d["executions"]![1]!;
        Assert.Equal(10001, e["executionRowId"]!.GetValue<long>());
        Assert.Equal(415600, e["scheduledExecutionNs"]!.GetValue<long>());
        Assert.Equal(461316, e["normalizedExecutionNs"]!.GetValue<long>());   // = PIX's value for this execution

        // Whole capture: executions before the first delivered-performance point are unavailable, as PIX leaves them out (457 of 460).
        var all = Run("timing.normalization", "--capture", capture, "--view", "executions", "--event-name", "CpuFrame", "--range", "all", "--limit", "1");
        Assert.Equal(457, all["metric"]!["count"]!.GetValue<long>());
        Assert.Equal(160377398, all["metric"]!["sum"]!.GetValue<long>());
        Assert.Equal(1, all["unavailableByReason"]!["incomplete-performance-coverage"]!.GetValue<int>());
        Assert.Equal(2, all["unavailableByReason"]!["performance-data-unavailable"]!.GetValue<int>());
    }

    [Fact]
    public void CompareSignificanceEqualsPixsWelchTest()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.compare", "--capture", capture, "--begin-ns", "0", "--end-ns", "1500000000", "--other-begin-ns", "1500000000", "--other-end-ns", "3000000000", "--limit", "50");
        var row = d["events"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == "CpuFrame")!;
        var s = row["significance"]!["cpu"]!;
        // = PIX MCP tc_compare_metric CpuFrame PixEventDuration, left [0, 1500 ms], right [1500, 3000 ms].
        Assert.Equal(201, s["left"]!["count"]!.GetValue<int>());
        Assert.Equal(216, s["right"]!["count"]!.GetValue<int>());
        Assert.Equal(6919478.109452738, s["left"]!["mean"]!.GetValue<double>(), 6);
        Assert.Equal(0.32748942324059327, s["pValue"]!.GetValue<double>(), 12);
        Assert.Equal("welch-t", s["test"]!.GetValue<string>());
        Assert.Equal(10, s["histogram"]!["bins"]!.AsArray().Count);
        Assert.False(s["smallSample"]!["left"]!.GetValue<bool>());
    }

    [Fact]
    public void CompareFunctionsJoinsTheSampleTreesOfBothWindows()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.compare", "--capture", capture, "--section", "functions", "--begin-ns", "0", "--end-ns", "1500000000",
            "--other-begin-ns", "1500000000", "--other-end-ns", "3000000000", "--limit", "500");
        var rows = d["functions"]!.AsArray();
        Assert.Equal(d["total"]!.GetValue<int>(), rows.Count);
        // Every sample with a stack has exactly one leaf function: exclusive counts sum to the side's samples.
        Assert.Equal(d["left"]!["samples"]!["withStack"]!.GetValue<long>(), rows.Sum(r => r!["exclusive"]!["left"]!.GetValue<double>()));
        Assert.Equal(d["right"]!["samples"]!["withStack"]!.GetValue<long>(), rows.Sum(r => r!["exclusive"]!["right"]!.GetValue<double>()));
    }
}
