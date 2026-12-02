using System.Text.Json.Nodes;
using PixCli.Operations;
using PixCli.Timing;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-Q metric series rules (PixStorage's native series, PIX 2610.28); no capture needed.</summary>
public class TimingBatchQUnitTests
{
    [Fact]
    public void GridRoundsTheStartUpAndTheEndDown()
    {
        Assert.Equal((200_000_000L, 30L), MetricSeries.Grid(106_639_900, 3_133_522_500));   // oracle capture: 30 buckets 200 ms .. 3100 ms
        Assert.Equal((100_000_000L, 31L), MetricSeries.Grid(90_450_700, 3_133_367_400));     // fixture: 31 buckets from 100 ms
        Assert.Equal((100_000_000L, 1L), MetricSeries.Grid(100_000_000, 100_000_000));
        Assert.Equal(0L, MetricSeries.Grid(150_000_000, 160_000_000).Count);
    }

    [Fact]
    public void EventRateCountsAllocationsPer100msBucket()
    {
        var ev = new List<TimingMemoryOperation.Event>
        {
            new(1, 100_000_000, 0x1000, 16, 0, 1, false),
            new(2, 199_999_999, 0x1000, 16, 0, 1, true),    // frees do not count
            new(3, 199_999_999, 0x2000, 16, 0, 1, false),
            new(4, 200_000_000, 0x3000, 16, 0, 1, false),
        };
        var p = MetricSeries.MemoryEventRate(ev, 50_000_000, 250_000_000);
        Assert.Equal(new[] { (100_000_000L, 20.0), (200_000_000L, 10.0) }, p.Select(x => (x.TimeNs, x.Value)));
    }

    [Fact]
    public void MemoryUsageFollowsThePairingIncludingReleaseOfAReservation()
    {
        // The oracle capture's first VirtualAlloc events: commit 4096, reserve 3 MiB, two commits inside it, release of the reservation, free.
        const long Commit = 0x1000, Reserve = 0x2000, Release = 0x8000;
        var ev = new List<TimingMemoryOperation.Event>
        {
            new(5002, 10, 0x13800300000, 4096, Commit | Reserve, 1, false),
            new(5003, 20, 0x2A7AC60000, 3_014_656, Reserve, 1, false),
            new(5004, 30, 0x2A7AF3F000, 4096, Commit, 1, false),
            new(5005, 40, 0x2A7AF3C000, 12288, Commit, 1, false),
            new(5006, 50, 0x2A7AC60000, 3_014_656, Release, 1, true),
            new(5007, 60, 0x13800300000, 4096, Release, 1, true),
        };
        var pieces = AllocationPairing.Pair(ev, 0);
        var usage = MetricSeries.MemoryUsage(ev, pieces, 0, 100);
        Assert.Equal(new[] { 4096.0, 4096, 8192, 20480, 4096, 0 }, usage.Select(x => x.Value));   // = P3SQueryCpuMemoryUsageValues
        Assert.Equal(new[] { 5002L, 5003, 5004, 5005, 5006, 5007 }, usage.Select(x => x.SourceId));
        Assert.All(MetricSeries.MemoryLeakSize(ev, pieces, 0, 100), x => Assert.Equal(0.0, x.Value));
    }

    [Fact]
    public void DeviceUsageUsesMillisecondSlotsAndPointsAtWhole100ms()
    {
        // A read over [100.5 ms, 102.2 ms) touches slots 100, 101, 102; a write [150 ms, 150 ms + 1 ns) slot 150.
        var ops = new List<MetricSeries.DeviceOp> { new(100_500_000, 102_200_000, 1_000_000, 4), new(150_000_000, 150_000_001, 10, 5), new(160_000_000, 170_000_000, 5, 0) };
        var util = MetricSeries.DeviceUsage(ops, 99_400_000, 200_500_000, false);
        // slots 99..200: first point at 100 averages slots 99 and 100; the next at 200 averages 101..200 (101, 102, 150 busy).
        Assert.Equal(new[] { (100_000_000L, 50.0), (200_000_000L, 3.0) }, util.Select(x => (x.TimeNs, x.Value)));
        var bw = MetricSeries.DeviceUsage(ops, 100_000_000, 101_000_000, true);
        // 1e6 bytes over 1.7 ms = 588,235,294 B/s (truncated) in slot 100; slot 100 only
        Assert.Equal(588.235294, Assert.Single(bw).Value, 9);
    }

    [Fact]
    public void CpuUsageCreditsEitherEndOfTheIntervalBetweenSwitches()
    {
        const long A = (7L << 32) | 1, B = (8L << 32) | 2;
        var sw = new List<ContextSwitches.Switch>
        {
            new(1, 0, 110_000_000, 0, A, 0, 0, 0, 0),
            new(2, 0, 120_000_000, B, 0, 0, 0, 0, 0),   // lost events: the outgoing thread is B, not A
            new(3, 0, 130_000_000, 0, B, 0, 0, 0, 0),
        };
        var title = MetricSeries.CpuUsage(sw, 0, 100_000_000, 200_000_000, t => t != 0 && TimingTrack.Pid(t) == 7);
        Assert.Equal(new[] { 10.0, 0.0 }, title.Select(x => x.Value));   // [110, 120) credited to A (incoming of switch 1)
        var all = MetricSeries.CpuUsage(sw, 0, 100_000_000, 200_000_000, t => t != 0);
        Assert.Equal(new[] { 80.0, 100.0 }, all.Select(x => x.Value));   // [110, 120), and B from 130 ms on to the open end
    }

    [Fact]
    public void ApiObjectMemoryIsTheUnionOfLiveRangesAndSkipsUnchangedPoints()
    {
        // fixture-timing.wpix objects 4, 5 and 7: an upload buffer overlapping a default buffer adds only its own 4 KiB; an allocator inside adds nothing.
        var objs = new List<MetricSeries.ApiObject>
        {
            new(4, 92_745_500, null, 105_082_880, 65536),
            new(5, 92_748_700, null, 105_078_784, 65536),
            new(7, 92_755_100, null, 105_107_456, 4096),
            new(8, 92_760_000, 92_770_000, 900_000_000, 100),
        };
        var p = MetricSeries.ApiObjectMemory(objs, 0, long.MaxValue);
        Assert.Equal(new[] { (92_745_500L, 65536.0), (92_748_700L, 69632.0), (92_760_000L, 69732.0), (92_770_000L, 69632.0) }, p.Select(x => (x.TimeNs, x.Value)));
        Assert.Equal(69632.0, MetricSeries.ApiObjectMemory(objs, 92_755_100, 92_755_100).Single().Value);   // first point of a window is always emitted
    }

    [Fact]
    public void CounterRateRestartsPerStoredRow()
    {
        var s = new List<MetricSeries.CounterSample> { new(20000, 79_512_000, 127), new(20001, 95_116_000, 127), new(20002, 109_914_400, 76) };
        var all = MetricSeries.CounterRateSeconds(s, 0, long.MaxValue);
        Assert.Equal(127 / 0.015604, all[0].Value, 6);   // a row's first sample takes the second sample's rate (fixture: 8138.938733658037)
        Assert.Equal(all[0].Value, all[1].Value, 9);
        Assert.Equal(76 / 0.0147984, all[2].Value, 6);   // 5135.690344902152
        var mid = MetricSeries.CounterRateSeconds(s, 109_914_400, long.MaxValue);
        Assert.Equal(76 / 0.1099144, Assert.Single(mid).Value, 6);   // window inside the row: divided by its own timestamp (691.447...)
    }

    [Fact]
    public void SummaryOfLeakSizeCountsOnlyPositivePoints()
    {
        var pts = new[] { new MetricSeries.Point(1, 0, 1), new MetricSeries.Point(2, 8, 2), new MetricSeries.Point(3, 24, 3) };
        Assert.Equal(new MetricSeries.Aggregate(2, 8, 24, 32, 16), MetricSeries.Summarise(pts, positiveOnly: true));
        Assert.Equal(3, MetricSeries.Summarise(pts).Count);
        Assert.Equal(0, MetricSeries.Summarise(Array.Empty<MetricSeries.Point>()).Count);
    }
}

/// <summary>
/// Batch-Q fixture tests (T2.12–T2.15): values from PIX's own native series and checklist (tools/probes/timing-p3s-oracle
/// compare_metric_series.py / compare_checklist.py) and MCP pix_get_bookmarks. Skipped when a capture is absent.
/// </summary>
public class TimingBatchQFixtureTests
{
    private static string? Fixture(string name) => FixtureOracleTests.FixturePath(name);

    private static string? Extra(string name)
    {
        string? dir = Environment.GetEnvironmentVariable("PIX_CLI_TIMING_FIXTURES");
        if (dir is not { Length: > 0 }) return null;
        string p = Path.Combine(dir, name);
        return File.Exists(p) ? p : null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void OracleCaptureSeriesEqualPixs()
    {
        string? capture = Extra("oracle-timing.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        const string VirtualAlloc = "44547400794112", HeapAlloc = "44547400794113";   // pid 10372 << 32 | allocator
        var rate = Run("timing.metric-series", "--capture", capture, "--metric", "memory-event-rate", "--allocator", VirtualAlloc, "--limit", "1");
        Assert.Equal(30, rate["total"]!.GetValue<int>());
        Assert.Equal(200_000_000, rate["points"]![0]!["timeNs"]!.GetValue<long>());
        Assert.Equal(280.0, rate["aggregate"]!["sum"]!.GetValue<double>());   // = P3SQueryCpuMemoryEventRateRange
        var usage = Run("timing.metric-series", "--capture", capture, "--metric", "memory-usage", "--allocator", HeapAlloc, "--limit", "1");
        Assert.Equal(292, usage["aggregate"]!["count"]!.GetValue<long>());
        Assert.Equal(904826.0, usage["aggregate"]!["sum"]!.GetValue<double>());
        Assert.Equal(13122.0, usage["aggregate"]!["max"]!.GetValue<double>());
        var util = Run("timing.metric-series", "--capture", capture, "--metric", "device-utilization", "--device-id", "1", "--limit", "1");
        Assert.Equal(54.73684210526316, util["points"]![0]!["value"]!.GetValue<double>(), 12);   // first point averages 95 slots
        Assert.Equal(832.7368421052631, util["aggregate"]!["sum"]!.GetValue<double>(), 9);
        var catalog = Run("timing.metric-series", "--capture", capture, "--view", "catalog", "--limit", "500");
        Assert.Contains(catalog["series"]!.AsArray(), s => s!["universalId"]!["name"]!.GetValue<string>() == "Unfreed Allocations - HeapAlloc");
    }

    [Fact]
    public void FixtureSeriesEqualPixs()
    {
        string? capture = Fixture("fixture-timing.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var api = Run("timing.metric-series", "--capture", capture, "--metric", "api-object-memory", "--range", "all", "--limit", "500");
        Assert.Equal(14, api["total"]!.GetValue<int>());
        Assert.Equal(1_280_000.0, api["points"]![13]!["value"]!.GetValue<double>());   // = P3SQueryApiObjectMemoryUsageValues
        var cpu = Run("timing.metric-series", "--capture", capture, "--metric", "cpu-usage", "--core", "16", "--all-processes", "true", "--limit", "1");
        Assert.Equal(31, cpu["aggregate"]!["count"]!.GetValue<long>());
        Assert.Equal(476.1891, cpu["aggregate"]!["sum"]!.GetValue<double>(), 6);   // = P3SQueryCpuUsageRange
        var clocks = Run("timing.metric-series", "--capture", capture, "--metric", "counter-rate-gpu-clocks", "--counter-id", "1");
        Assert.Equal("unavailable", clocks["state"]!.GetValue<string>());
        var title = Run("timing.metric-series", "--capture", capture, "--metric", "title-memory-usage");
        Assert.Equal("not-stored", title["state"]!.GetValue<string>());
        var mem = Run("timing.metric-series", "--capture", capture, "--metric", "memory-usage", "--kind", "HeapAlloc");
        Assert.Equal("not-recorded", mem["state"]!.GetValue<string>());
    }

    [Fact]
    public void BookmarksEqualPixs()
    {
        string? plain = Fixture("fixture-timing.wpix");
        if (plain != null)
        {
            var none = Run("timing.bookmarks", "--capture", plain);
            Assert.Equal("empty", none["state"]!.GetValue<string>());
            Assert.Equal(0, none["total"]!.GetValue<int>());
        }
        string? capture = Fixture(Path.Combine("timing-q", "fixture-bookmarks.wpix"));
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.bookmarks", "--capture", capture, "--limit", "500");
        var b = d["bookmarks"]!.AsArray();
        Assert.Equal(new long[] { 1, 2, 4, 5, 6, 7 }, b.Select(x => x!["id"]!.GetValue<long>()));   // = MCP pix_get_bookmarks (3 was replaced by 7)
        Assert.Equal("cpu_thread", b[0]!["lane"]!["type"]!.GetValue<string>());
        Assert.Equal(31176, b[0]!["lane"]!["resolved"]!["pid"]!.GetValue<long>());
        Assert.Equal(507_250_000, b[0]!["endNs"]!.GetValue<long>());
        Assert.Equal("pix-cli (edited)", b[1]!["author"]!.GetValue<string>());
        Assert.Equal("Monitor #1", b[2]!["lane"]!["resolved"]!["name"]!.GetValue<string>());
        Assert.Equal(2_999_000_000, b[3]!["startNs"]!.GetValue<long>());   // swapped by PIX's MCP (end < start)
        Assert.Equal("Ünïcødé ✓", b[4]!["author"]!.GetValue<string>());
        Assert.Equal("line one\nline two, \"quoted\"", b[4]!["comment"]!.GetValue<string>());
        Assert.Equal("api_queue", b[5]!["lane"]!["type"]!.GetValue<string>());
        Assert.Equal(1, d["byLaneType"]!["metrics_view"]!.GetValue<int>());
    }

    private static bool L2Ready => ApiHostRunner.Locate(HostKind.L2) != null;

    private static string Hash(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f));
    }

    [Fact]
    public void ChecklistEqualsPixs()
    {
        string? capture = Fixture("fixture-timing.wpix");
        if (capture == null || !L2Ready) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.checklist", "--capture", capture);
        var rules = d["rules"]!.AsArray();
        Assert.Equal(new long[] { 4, 5 }, rules.Select(r => r!["id"]!.GetValue<long>()));
        Assert.Equal("PIX event depth within limits", rules[0]!["title"]!.GetValue<string>());
        Assert.Equal("passed", rules[0]!["state"]!.GetValue<string>());
        Assert.Equal("no-data", rules[1]!["state"]!.GetValue<string>());
        string? debug = Fixture(Path.Combine("timing-q", "fixture-debug-layer.wpix"));
        if (debug == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var f = Run("timing.checklist", "--capture", debug)["rules"]!.AsArray();
        Assert.Equal("failed", f[1]!["state"]!.GetValue<string>());
        var v = Assert.Single(f[1]!["violations"]!.AsArray());
        Assert.Equal("InformationInstance", v!["type"]!.GetValue<string>());
        Assert.Equal("Detected d3d12SDKLayers.dll in target process.", v["details"]!.GetValue<string>());
    }

    [Fact]
    public void ExtractRangeWritesOnlyTheRange()
    {
        string? capture = Fixture("fixture-timing.wpix");
        if (capture == null || !L2Ready) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string dir = Path.Combine(Path.GetTempPath(), "pix-cli-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string output = Path.Combine(dir, "range.wpix");
            string before = Hash(capture);
            var d = Run("timing.extract-range", "--capture", capture, "--begin-ns", "1000000000", "--end-ns", "1500000000", "--out", output);
            Assert.Equal(before, Hash(capture));
            Assert.Equal(before, d["input"]!["sha256"]!.GetValue<string>(), ignoreCase: true);
            Assert.Equal(1_000_000_000, d["outputFacts"]!["captureFirstReliableTime"]!.GetValue<long>());
            Assert.Equal(1_500_000_000, d["outputFacts"]!["captureStopTime"]!.GetValue<long>());
            Assert.Equal(new[] { "range.wpix" }, Directory.GetFiles(dir).Select(Path.GetFileName));
            const string Main = "133899900467128";
            var inSw = Run("timing.context-switches", "--capture", capture, "--thread", Main, "--begin-ns", "1000000000", "--end-ns", "1500000000", "--limit", "1");
            var outSw = Run("timing.context-switches", "--capture", output, "--thread", Main, "--range", "all", "--limit", "1");
            Assert.Equal(162, inSw["total"]!.GetValue<int>());
            Assert.Equal(162, outSw["total"]!.GetValue<int>());
            long frame = Run("timing.events", "--capture", output, "--range", "all", "--limit", "500")["events"]!.AsArray()
                .Single(e => e!["name"]!.GetValue<string>() == "CpuFrame")!["eventId"]!.GetValue<long>();
            var outEv = Run("timing.executions", "--capture", output, "--event-id", frame.ToString(System.Globalization.CultureInfo.InvariantCulture), "--side", "cpu", "--range", "all", "--limit", "500");
            Assert.NotEmpty(outEv["executions"]!.AsArray());
            Assert.All(outEv["executions"]!.AsArray(), x => Assert.True(x!["beginNs"]!.GetValue<long>() <= 1_500_000_000 && x["endNs"]!.GetValue<long>() >= 1_000_000_000));
            var again = PixRun.Run(new[] { "timing.extract-range", "--capture", capture, "--begin-ns", "1000000000", "--end-ns", "1500000000", "--out", output });
            Assert.NotEqual(Program.ExitOk, again.ExitCode);   // an existing --out needs --overwrite true
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
