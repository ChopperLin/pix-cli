using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Timing;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-J2 timing analysis helpers (no capture needed).</summary>
public class TimingAnalysisUnitTests
{
    private static TimingMemoryOperation.Event Ev(long id, long ts, long @base, long size, long flags, bool free) => new(id, ts, @base, size, flags, 1, free);

    [Fact]
    public void HeapPairingMatchesTheOpenAllocationAtTheSameAddress()
    {
        var p = AllocationPairing.Pair(new[]
        {
            Ev(1, 10, 0x100, 8, 0, false), Ev(2, 20, 0x200, 16, 0, false), Ev(3, 30, 0x100, 8, 0, true),
            Ev(4, 40, 0x100, 24, 0, false), Ev(5, 50, 0x300, 4, 0, true),   // free of an address never allocated: ignored
        }, 1);
        Assert.Equal(new[] { (1L, 3L), (2L, 0L), (4L, 0L) }, p.Select(x => (x.AllocId, x.FreeId ?? 0)).ToArray());
    }

    [Fact]
    public void VirtualAllocPairingSplitsPagesAsPixDoes()
    {
        // fixture-timing-full.wpix, pid 1884, VirtualAlloc: reserve 1 MiB at 0x41bbd00000, commits that overlap, one MEM_RELEASE.
        const long R = 0x41bbd00000, Commit = 0x1000, Reserve = 0x2000, Release = 0x8000;
        var p = AllocationPairing.Pair(new[]
        {
            Ev(10006, 1, R, 0x100000, Reserve, false),
            Ev(10007, 2, 0x41bbdff000, 0x1000, Commit, false),
            Ev(10008, 3, 0x41bbdfc000, 0x3000, Commit, false),
            Ev(10009, 4, 0x41bbdfb000, 0x3000, Commit, false),
            Ev(10010, 5, 0x41bbdfa000, 0x3000, Commit, false),
            Ev(10016, 6, R, 0x100000, Release, true),
        }, 0);
        // = PIX's P3SAnalyzeMemoryAllocations (and the MemoryPairing rows) for these events.
        var want = new[]
        {
            (10007L, 0x41bbdff000L, 4096L), (10008L, 0x41bbdfc000L, 4096L), (10008L, 0x41bbdfd000L, 4096L), (10008L, 0x41bbdfe000L, 4096L),
            (10009L, 0x41bbdfb000L, 4096L), (10010L, 0x41bbdfa000L, 4096L),
        };
        Assert.Equal(want, p.Select(x => (x.AllocId, x.Base, x.Size)).OrderBy(x => x).ToArray());
        Assert.All(p, x => Assert.Equal(10016, x.FreeId));
    }

    [Fact]
    public void StackTreeAccumulatesInclusiveAndExclusiveAndMarksTheHotPath()
    {
        var t = new StackTree("samples");
        (string, TimingSymbolizer.Frame?) F(string k) => (k, null);
        t.Add(new[] { F("main"), F("a"), F("leaf") }, new long[] { 1 });
        t.Add(new[] { F("main"), F("a") }, new long[] { 1 });
        t.Add(new[] { F("main"), F("b") }, new long[] { 1 });
        var n = t.Flatten(64, 1, 3);
        Assert.Equal(new[] { "main", "a", "leaf", "b" }, n.Select(x => x["key"]!.GetValue<string>()).ToArray());
        Assert.Equal(3, n[0]["inclusiveSamples"]!.GetValue<long>());
        Assert.Equal(1, n[1]["exclusiveSamples"]!.GetValue<long>());
        Assert.Equal(new[] { true, true, true, false }, n.Select(x => x["onHotPath"]!.GetValue<bool>()).ToArray());
        Assert.Equal(0, n[3]["parentId"]!.GetValue<int>());   // b hangs under main
    }
}

/// <summary>
/// Batch-J2 oracle tests. The numbers marked "PIX" were matched value for value against PIX's own
/// native queries (PixStorage P3S* exports, tools/probes/timing-p3s-oracle/compare_p3s.py) or its
/// PixSampleEnclosingEvent virtual table; the others are hand-checkable arithmetic over atom facts or
/// the fixture program's known behaviour (fixtures/d3d12-fixture/main.cpp).
/// </summary>
public class TimingAnalysisFixtureTests
{
    private const long MainThread = 133899900467128;   // fixture-timing.wpix: d3d12-fixture.exe pid 31176, tid 47032
    private const string RenderFrame = "d3d12-fixture.exe!`anonymous namespace'::Fixture::RenderFrame";

    private static string? Fixture() => FixtureOracleTests.FixturePath("fixture-timing.wpix");

    private static string? Extra(string name)
    {
        string? dir = Environment.GetEnvironmentVariable("PIX_CLI_TIMING_FIXTURES");
        if (dir is not { Length: > 0 })
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "PixCli.slnx"))) { dir = Path.Combine(d.FullName, ".local", "fixtures", "timing-extra"); break; }
        }
        if (dir == null) return null;
        string p = Path.Combine(dir, name);
        return File.Exists(p) ? p : null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static List<JsonNode> All(string items, params string[] args)
    {
        var list = new List<JsonNode>();
        string? cursor = null;
        do
        {
            var d = Run(args.Concat(new[] { "--limit", "500" }).Concat(cursor == null ? Array.Empty<string>() : new[] { "--cursor", cursor }).ToArray());
            list.AddRange(d[items]!.AsArray().Select(x => x!));
            cursor = d["nextCursor"]?.GetValue<string>();
        } while (cursor != null);
        return list;
    }

    [Fact]
    public void EventStacksOfSamplesEqualPixSampleEnclosingEvent()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.event-stacks", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--limit", "2");
        Assert.Equal(129, d["total"]!.GetValue<int>());
        Assert.Equal(129, d["pixAttribution"]!["equal"]!.GetValue<long>());     // PIX
        Assert.Equal(0, d["pixAttribution"]!["different"]!.GetValue<long>());
        Assert.Equal(124, d["withPixEventStack"]!.GetValue<long>());
        var first = d["items"]![0]!;
        Assert.Equal(116383100, first["timestampNs"]!.GetValue<long>());
        Assert.Equal("CpuFrame / Present", first["path"]!.GetValue<string>());

        var at = Run("timing.event-stacks", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--for", "timestamps", "--at", "116383100,1");
        Assert.Equal(2, at["total"]!.GetValue<int>());
        Assert.Null(at["items"]![0]!["pixEventStack"]);   // 1 ns: no PIX event encloses it
        Assert.Equal("CpuFrame / Present", at["items"]![1]!["path"]!.GetValue<string>());
        var (text, _) = PixRun.Run(new[] { "timing.event-stacks", "--capture", capture, "--range", "all" });
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void CpuUsageMatchesPixCoreThreadRuns()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var cores = Run("timing.cpu-usage", "--capture", capture, "--limit", "32")["cores"]!.AsArray();
        Assert.Equal(32, cores.Count);
        var c0 = cores[0]!;   // PIX (P3SQueryCoreThreadRuns, reliable range)
        Assert.Equal(14900, c0["processRunNs"]!.GetValue<long>());
        Assert.Equal(60471400, c0["allProcessesRunNs"]!.GetValue<long>());
        Assert.Equal(2951634900, c0["idleNs"]!.GetValue<long>());
        Assert.Equal(30810400, c0["notCountedNs"]!.GetValue<long>());   // the idle run open at the window end
        var threads = Run("timing.cpu-usage", "--capture", capture, "--view", "threads", "--limit", "3");
        Assert.Equal(7, threads["total"]!.GetValue<int>());
        var main = threads["threads"]![0]!;
        Assert.Equal(MainThread, main["procThreadId"]!.GetValue<long>());
        Assert.Equal(159767100, main["runNs"]!.GetValue<long>());
        Assert.Equal(main["runNs"]!.GetValue<long>(), main["cores"]!.AsArray().Sum(c => c!["runNs"]!.GetValue<long>()));
        var (text, _) = PixRun.Run(new[] { "timing.cpu-usage", "--capture", capture, "--range", "all" });
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void WaitsOfMainThreadAgreeWithItsSwitches()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.waits", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--view", "reasons");
        Assert.Equal(556, d["stallsInWindow"]!.GetValue<int>());          // = switch-ins (timing.context-switches)
        Assert.Equal(1, d["openAtWindowEnd"]!.GetValue<long>());          // 556 switch-outs, the last one never resumed
        var reasons = d["reasons"]!.AsArray();
        Assert.Equal(555, reasons.Sum(r => r!["stalls"]!.GetValue<int>()));
        Assert.Equal(499, reasons.Single(r => r!["waitReason"]!.GetValue<string>() == "UserRequest")!["stalls"]!.GetValue<int>());   // 500 UserRequest switch-outs - the open one
        var stalls = All("stalls", "timing.waits", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all");
        Assert.All(stalls.Where(s => s["stallNs"] != null), s => Assert.Equal(s["stallNs"]!.GetValue<long>(), s["switchInNs"]!.GetValue<long>() - s["switchOutNs"]!.GetValue<long>()));
        Assert.All(stalls.Where(s => s["readyNs"] != null && s["waitingNs"] != null),
            s => Assert.Equal(s["stallNs"]!.GetValue<long>(), s["waitingNs"]!.GetValue<long>() + s["readyNs"]!.GetValue<long>()));
    }

    [Fact]
    public void EventPivotExclusiveIsInclusiveMinusChildren()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var rows = Run("timing.event-pivot", "--capture", capture, "--range", "all")["events"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);
        Assert.Equal(5, rows.Count);
        var frame = rows["CpuFrame"];
        Assert.Equal(460, frame["count"]!.GetValue<int>());                       // = PixEventInfoThreadMap / PIX MCP consolidated count
        Assert.Equal(3182625600, frame["inclusiveNs"]!.GetValue<long>());        // PIX (P3SQueryPixEventDurationRange)
        Assert.Equal(170775200, frame["inclusiveExecutionNs"]!.GetValue<long>()); // PIX (scheduled time)
        Assert.Equal(3011850400, frame["inclusiveStallNs"]!.GetValue<long>());   // PIX (stalled time)
        long children = new[] { "Present", "RecordOffscreenPass", "RecordPresentCopy", "RecordComputePass" }.Sum(n => rows[n]["inclusiveNs"]!.GetValue<long>());
        Assert.Equal(frame["inclusiveNs"]!.GetValue<long>() - children, frame["exclusiveNs"]!.GetValue<long>());
        Assert.Equal("CpuFrame", rows["Present"]["parentPaths"]![0]!["path"]!.GetValue<string>());
        Assert.Null(frame["parentPaths"]![0]!["path"]);
        var gpu = Run("timing.event-pivot", "--capture", capture, "--range", "all", "--side", "gpu")["events"]!.AsArray();
        Assert.Equal(4, gpu.Count);
        Assert.All(gpu, g => Assert.Equal("FixtureDirectQueue", g!["queue"]!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void AllocationsPairAsPixPairs()
    {
        string? capture = Extra("fixture-timing-full.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        // PIX (P3SAnalyzeMemoryAllocations, P3SQueryCpuMemoryLeakSizeRange, P3SQueryMemoryEventsInAllocatorEx) for pid 1884.
        var heap = Run("timing.allocations", "--capture", capture, "--kind", "HeapAlloc", "--range", "all", "--view", "summary")["summary"]!;
        Assert.Equal(31052, heap["allocations"]!["count"]!.GetValue<int>());
        Assert.Equal(59, heap["unfreed"]!["count"]!.GetValue<int>());
        Assert.Equal(304534, heap["unfreed"]!["bytes"]!.GetValue<long>());
        var reliable = Run("timing.allocations", "--capture", capture, "--kind", "HeapAlloc", "--view", "summary")["summary"]!;
        Assert.Equal(24008, reliable["allocations"]!["count"]!.GetValue<int>());
        Assert.Equal(reliable["allocations"]!["count"]!.GetValue<int>(),
            reliable["unfreed"]!["count"]!.GetValue<int>() + reliable["freedInside"]!["count"]!.GetValue<int>() + reliable["freedOutside"]!["count"]!.GetValue<int>());

        var va = All("allocations", "timing.allocations", "--capture", capture, "--kind", "VirtualAlloc", "--range", "all");
        Assert.Equal(16, va.Count);
        var split = va.Where(a => a["allocInstanceId"]!.GetValue<long>() == 10008 && a["freeInstanceId"]!.GetValue<long>() == 10016).ToList();
        Assert.Equal(3, split.Count);
        Assert.All(split, a => Assert.Equal(4096, a["size"]!.GetValue<long>()));
        Assert.All(split, a => Assert.Equal(12288, a["allocEventSize"]!.GetValue<long>()));
        var unfreed = va.Where(a => a["lifetime"]!.GetValue<string>() == "unfreed").ToList();
        Assert.Equal(327680, unfreed.Sum(a => a["size"]!.GetValue<long>()));
        Assert.Equal(266240, va.Single(a => a["allocInstanceId"]!.GetValue<long>() == 10014)["outstandingSize"]!.GetValue<long>());
        Assert.Equal("absent", Run("timing.allocations", "--capture", capture, "--kind", "HeapAlloc", "--view", "summary")["heapNames"]!["state"]!.GetValue<string>());

        // Allocation PIX event stacks: the main thread allocates inside CpuFrame.
        var some = Run("timing.allocations", "--capture", capture, "--kind", "HeapAlloc", "--tid", "13908", "--limit", "500");
        Assert.Contains(some["allocations"]!.AsArray(), a => a!["pixEventPath"]?.GetValue<string>()?.StartsWith("CpuFrame", StringComparison.Ordinal) == true);
        var fixtureTiming = Fixture();
        if (fixtureTiming != null)
            Assert.Equal("not-recorded", Run("timing.allocations", "--capture", fixtureTiming, "--kind", "HeapAlloc")["state"]!.GetValue<string>());
    }

    [Fact]
    public void FullFixtureEventFactsMatchPix()
    {
        string? capture = Extra("fixture-timing-full.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var s = Run("timing.event-stacks", "--capture", capture, "--tid", "13908", "--range", "all", "--limit", "1");
        Assert.Equal(335, s["pixAttribution"]!["equal"]!.GetValue<long>());   // PIX: every sample
        var mem = Run("timing.event-stacks", "--capture", capture, "--tid", "13908", "--range", "all", "--for", "memory", "--limit", "1");
        Assert.Equal(58645, mem["total"]!.GetValue<int>());
        var rows = Run("timing.event-pivot", "--capture", capture, "--range", "all")["events"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);
        Assert.Equal(3752945500, rows["CpuFrame"]["inclusiveNs"]!.GetValue<long>());          // PIX
        Assert.Equal(3555822000, rows["CpuFrame"]["exclusiveNs"]!.GetValue<long>());          // 3,752,945,500 - 197,123,500 (children)
        Assert.Equal(163092700, rows["Present"]["inclusiveExecutionNs"]!.GetValue<long>());   // PIX (consolidated per thread)
        Assert.Equal(722900, rows["Present"]["inclusiveStallNs"]!.GetValue<long>());          // PIX
    }

    [Fact]
    public void SymbolisedCallGraphFunctionAndWaitsShowTheFixtureProgram()
    {
        string? capture = Extra("fixture-timing-full.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string sym = Path.Combine(ws, "sym.wpix");
        Run("timing.resolve-symbols", "--capture", capture, "--out", sym, "--workspace", ws, "--limit", "1");

        // T2.7: RenderFrame is called by wmain only; the hottest line is the Present call (main.cpp line 286).
        var f = Run("timing.function", "--capture", sym, "--tid", "13908", "--range", "all", "--frames", "user", "--function", RenderFrame);
        long incl = f["inclusive"]!.GetValue<long>();
        Assert.Equal(239, incl);
        Assert.Equal(95, f["samples"]!["ambiguousStack"]!.GetValue<long>());   // PIX's aggregation files them under no stack
        Assert.Equal("d3d12-fixture.exe!wmain", f["callers"]!["items"]![0]!["key"]!.GetValue<string>());
        Assert.Equal(incl, f["callers"]!["items"]![0]!["samples"]!.GetValue<long>());
        Assert.Equal("dxgi.dll!<unresolved>", f["callees"]!["items"]![0]!["key"]!.GetValue<string>());
        Assert.Contains(f["callees"]!["items"]!.AsArray(), c => c!["key"]!.GetValue<string>() == "d3d12-fixture.exe!`anonymous namespace'::Fixture::WaitForGpu");
        Assert.Equal(286, f["sourceLines"]!["items"]![0]!["line"]!.GetValue<long>());
        Assert.EndsWith("main.cpp", f["sourceLines"]!["items"]![0]!["sourceFile"]!.GetValue<string>());
        Assert.Equal(incl, f["threads"]!["items"]!.AsArray().Sum(t => t!["inclusive"]!.GetValue<long>()));
        Assert.False(f["recursive"]!["isRecursive"]!.GetValue<bool>());

        // T2.6: with --ambiguous-stacks first the views agree with timing.sample-tree (T1.5).
        var funcs = All("functions", "timing.sample-tree", "--capture", sym, "--tid", "13908", "--range", "all", "--frames", "user", "--view", "functions")
            .ToDictionary(x => x["key"]!.GetValue<string>());
        var bottomUp = All("nodes", "timing.call-tree", "--capture", sym, "--tid", "13908", "--range", "all", "--frames", "user", "--ambiguous-stacks", "first", "--max-depth", "1");
        Assert.All(bottomUp.Where(n => n["depth"]!.GetValue<int>() == 1), n => Assert.Equal(funcs[n["key"]!.GetValue<string>()]["exclusive"]!.GetValue<long>(), n["inclusiveSamples"]!.GetValue<long>()));
        var callers = Run("timing.call-tree", "--capture", sym, "--tid", "13908", "--range", "all", "--frames", "user", "--ambiguous-stacks", "first", "--view", "callers", "--function", RenderFrame, "--limit", "3");
        Assert.Equal(funcs[RenderFrame]["inclusive"]!.GetValue<long>(), callers["nodes"]![0]!["inclusiveSamples"]!.GetValue<long>());
        Assert.Equal("d3d12-fixture.exe!wmain", callers["nodes"]![1]!["key"]!.GetValue<string>());
        var byThread = Run("timing.call-tree", "--capture", sym, "--pid", "1884", "--range", "all", "--view", "top-down", "--group-by", "thread", "--max-depth", "1", "--limit", "50");
        Assert.All(byThread["nodes"]!.AsArray(), n => Assert.StartsWith("thread ", n!["key"]!.GetValue<string>()));

        // T2.8: the main thread blocks in WaitForGpu under RenderFrame; its first full stall is the first CpuFrame's stall.
        var tree = Run("timing.waits", "--capture", sym, "--tid", "13908", "--range", "all", "--view", "stack-tree", "--frames", "user", "--max-depth", "6", "--limit", "20");
        var wait = tree["nodes"]!.AsArray().First(n => n!["key"]!.GetValue<string>() == "d3d12-fixture.exe!`anonymous namespace'::Fixture::WaitForGpu")!;
        Assert.True(wait["onHotPath"]!.GetValue<bool>());
        var stalls = Run("timing.waits", "--capture", sym, "--tid", "13908", "--range", "all", "--limit", "2")["stalls"]!.AsArray();
        Assert.Equal(6409600, stalls[1]!["stallNs"]!.GetValue<long>());   // = PixCpuExecutionTimes stall of the CpuFrame at 106,973,200 ns
        Assert.Equal("UserRequest", stalls[1]!["waitReason"]!.GetValue<string>());
    }
}
