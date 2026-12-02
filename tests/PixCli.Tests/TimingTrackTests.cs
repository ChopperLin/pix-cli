using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Timing;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-E timing helpers (no capture needed).</summary>
public class TimingTrackUnitTests
{
    [Theory]
    [InlineData(0, "Executive")]
    [InlineData(6, "UserRequest")]
    [InlineData(15, "WrQueue")]
    [InlineData(32, "WrPreempted")]
    [InlineData(40, "WrIoRing")]
    public void WaitReasonsUseWindowsNames(long value, string name) => Assert.Equal(name, TimingTrack.WaitReasonName(value));

    [Fact]
    public void UnknownWaitReasonStaysRaw() => Assert.Null(TimingTrack.WaitReasonName(41));

    [Fact]
    public void ProcThreadIdPacking()
    {
        long p = TimingTrack.Pack(31176, 47032);
        Assert.Equal(133899900467128, p);
        Assert.Equal(31176, TimingTrack.Pid(p));
        Assert.Equal(47032, TimingTrack.Tid(p));
        Assert.Equal("0xfffff80490adc0b9", TimingTrack.Hex(unchecked((long)0xfffff80490adc0b9UL)));
        Assert.True(TimingTrack.IsKernelAddress(0xfffff80490adc0b9UL));
        Assert.False(TimingTrack.IsKernelAddress(0x7ff7367c7001UL));
    }

    [Fact]
    public void ThreadSummaryClipsToWindow()
    {
        const long T = 5, Idle = 0;
        var s = new List<ContextSwitches.Switch>
        {
            new(1, 0, 150, T, Idle, 0, 9, 0, 6),   // out (window opens with the thread running): 100..150
            new(2, 0, 200, Idle, T, 7, 0, 9, 0),   // in, readied at 190
            new(3, 0, 260, T, Idle, 0, 9, 0, 15),  // out: 200..260
            new(4, 0, 280, Idle, T, 0, 0, 9, 0),   // in, still running at the end (300)
        };
        var ready = new Dictionary<long, ContextSwitches.Ready> { [7] = new(7, 190, 0, 1, 0, null) };
        var sum = ContextSwitches.ThreadSummary(T, s, 100, 300, ready);
        Assert.Equal(50 + 60 + 20, sum["runningNs"]!.GetValue<long>());
        Assert.Equal(10, sum["readyNs"]!.GetValue<long>());
        Assert.Equal(2, sum["switchIns"]!.GetValue<long>());
        Assert.True(sum["runningAtWindowEnd"]!.GetValue<bool>());
        Assert.Equal(1, sum["waitReasons"]!["UserRequest"]!.GetValue<long>());
        Assert.Equal(1, sum["waitReasons"]!["WrQueue"]!.GetValue<long>());
    }

    [Fact]
    public void StatsUseNearestRankPercentiles()
    {
        var r = TimingStats.Summary(Enumerable.Range(1, 100).Select(i => (double)i).ToList(), 4);
        Assert.Equal(100, r["count"]!.GetValue<int>());
        Assert.Equal(50.5, r["mean"]!.GetValue<double>());
        Assert.Equal(50, r["percentiles"]!["p50"]!.GetValue<double>());
        Assert.Equal(99, r["percentiles"]!["p99"]!.GetValue<double>());
        Assert.Equal(100, r["histogram"]!.AsArray().Sum(b => b!["count"]!.GetValue<long>()));
        var empty = TimingStats.Summary(new List<double>(), 4);
        Assert.Equal(0, empty["count"]!.GetValue<int>());
        Assert.Null(empty["mean"]);
    }

    [Fact]
    public void AllocatorKindsFollowPixNumbering()
    {
        Assert.Equal("VirtualAlloc", TimingMemoryOperation.KindName(0));
        Assert.Equal("HeapAlloc", TimingMemoryOperation.KindName(1));
        Assert.Equal("Kernel Pool", TimingMemoryOperation.KindName(3));
        Assert.Equal("CustomAlloc 2", TimingMemoryOperation.KindName(34));
    }
}

/// <summary>
/// Batch-E oracle tests. fixture-timing.wpix (PIX_CLI_FIXTURES) is the 2610.28 timing capture of
/// fixtures/d3d12-fixture; the exact numbers below were matched record for record against PIX's own
/// PixTimingCapturesMcp.exe (tools/probes/timing-mcp-oracle). The extra captures (file I/O, memory,
/// PDB-backed symbols) live in PIX_CLI_TIMING_FIXTURES and are skipped when absent (docs/survey.md, batch E).
/// </summary>
public class TimingTrackFixtureTests
{
    private const long MainThread = 133899900467128;   // d3d12-fixture.exe pid 31176, tid 47032 (CPU PIX events)

    private static string? Fixture() => FixtureOracleTests.FixturePath("fixture-timing.wpix");

    private static string? Extra(string name)
    {
        // PIX_CLI_TIMING_FIXTURES, else <repo>/.local/fixtures/timing-extra (never committed).
        string? dir = Environment.GetEnvironmentVariable("PIX_CLI_TIMING_FIXTURES") is { Length: > 0 } env ? env : DefaultTimingExtra();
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

    [Fact]
    public void ContextSwitchesOfMainThreadMatchPixOracle()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.context-switches", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--limit", "3");
        Assert.Equal(1112, d["total"]!.GetValue<int>());
        var s = d["switches"]!.AsArray();
        Assert.Equal(15107, s[0]!["instanceId"]!.GetValue<long>());
        Assert.Equal(89944600, s[0]!["timestampNs"]!.GetValue<long>());
        Assert.True(s[0]!["from"]!["idle"]!.GetValue<bool>());
        Assert.Equal(47032, s[0]!["to"]!["tid"]!.GetValue<long>());
        Assert.Equal("Unwait", s[0]!["ready"]!["adjustReason"]!.GetValue<string>());
        Assert.Equal(15108, s[1]!["instanceId"]!.GetValue<long>());
        Assert.Equal("UserRequest", s[1]!["fromWaitReason"]!.GetValue<string>());
        Assert.Equal(34, s[1]!["fromStackId"]!.GetValue<long>());     // the stack at its next switch-in (85189)
        Assert.Null(s[1]!["ready"]);
        Assert.Equal(85189, s[2]!["instanceId"]!.GetValue<long>());
        Assert.Equal(34, s[2]!["toStackId"]!.GetValue<long>());
        Assert.Equal(1846, s[2]!["ready"]!["readyThreadId"]!.GetValue<long>());
        Assert.Equal(33, s[2]!["ready"]!["readyingStackId"]!.GetValue<long>());

        var sum = d["summary"]!;
        Assert.Equal(556, sum["switchIns"]!.GetValue<long>());
        Assert.Equal(556, sum["switchOuts"]!.GetValue<long>());
        Assert.Equal(500, sum["waitReasons"]!["UserRequest"]!.GetValue<long>());
        Assert.Equal("recorded", d["switchStacks"]!["state"]!.GetValue<string>());

        var core = Run("timing.context-switches", "--capture", capture, "--core", "16", "--range", "all", "--limit", "1");
        Assert.Equal(11181, core["total"]!.GetValue<int>());
    }

    [Fact]
    public void ThreadLanesOfTitleProcessAgreeWithSwitchList()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var lanes = Run("timing.context-switches", "--capture", capture, "--view", "threads", "--range", "all", "--limit", "100");
        Assert.Equal(31176, lanes["pid"]!.GetValue<long>());
        var main = lanes["threads"]!.AsArray().Single(t => t!["procThreadId"]!.GetValue<long>() == MainThread)!;
        Assert.Equal(556, main["switchIns"]!.GetValue<long>());
        var one = Run("timing.context-switches", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--limit", "1");
        Assert.Equal(one["summary"]!["runningNs"]!.GetValue<long>(), main["runningNs"]!.GetValue<long>());
        // 7 threads of the fixture process switched (Threads.ContextSwitchCount > 0).
        Assert.Equal(7, lanes["total"]!.GetValue<int>());
    }

    [Fact]
    public void SamplesOfMainThreadMatchPixOracleAndReportSymbolState()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.samples", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--stacks", "true", "--limit", "5");
        Assert.Equal(129, d["total"]!.GetValue<int>());
        Assert.Equal(128, d["withStack"]!.GetValue<int>());
        Assert.Equal(116383100, d["samples"]![0]!["timestampNs"]!.GetValue<long>());
        Assert.Equal(40, d["samples"]![0]!["stackId"]!.GetValue<long>());
        Assert.Equal(1_000_000, d["sampling"]![0]!["intervalNs"]!.GetValue<long>());
        Assert.Equal("no-symbols-in-capture", d["symbols"]!["state"]!.GetValue<string>());
        // The Release fixture has no PDB: its frames carry module + RVA and no PDB identity.
        var frames = d["samples"]!.AsArray().SelectMany(s => s!["stack"]?.AsArray() ?? new JsonArray()).ToList();
        var exe = frames.Where(f => f!["module"]?.GetValue<string>() == "d3d12-fixture.exe").ToList();
        Assert.NotEmpty(exe);
        Assert.All(exe, f => Assert.Equal("no-pdb-identity", f!["symbolStatus"]!.GetValue<string>()));
        Assert.All(frames, f => Assert.Null(f!["function"]));

        var tree = Run("timing.sample-tree", "--capture", capture, "--thread", MainThread.ToString(), "--range", "all", "--view", "modules", "--limit", "50");
        Assert.Equal(129, tree["samples"]!["inWindow"]!.GetValue<int>());
        Assert.Equal(128, tree["samples"]!["withStack"]!.GetValue<long>());
        // 127 of the 128 stacks reach the exe (one ends in ntdll/kernel frames).
        Assert.Contains(tree["modules"]!.AsArray(), m => m!["key"]!.GetValue<string>() == "d3d12-fixture.exe" && m["inclusive"]!.GetValue<long>() == 127);
    }

    [Fact]
    public void FileIoAndMemoryNotRecordedAreNotEmpty()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var io = Run("timing.file-io", "--capture", capture);
        Assert.Equal("not-recorded", io["state"]!.GetValue<string>());
        Assert.Null(io["total"]);
        Assert.Null(io["devices"]);
        var mem = Run("timing.memory", "--capture", capture);
        Assert.Equal("not-recorded", mem["state"]!.GetValue<string>());
        Assert.Null(mem["allocators"]);
    }

    [Fact]
    public void WrappersOnlyJoinAtomFacts()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var events = Run("timing.events", "--capture", capture, "--limit", "100")["events"]!.AsArray();
        var frame = events.Single(e => e!["name"]!.GetValue<string>() == "CpuFrame")!["cpu"]!;

        var m = Run("timing.metrics", "--capture", capture, "--event-name", "CpuFrame");
        Assert.Equal(frame["count"]!.GetValue<long>(), m["count"]!.GetValue<long>());
        Assert.Equal(frame["totalNs"]!.GetValue<long>(), (long)m["sum"]!.GetValue<double>());
        Assert.Equal(frame["minNs"]!.GetValue<long>(), (long)m["min"]!.GetValue<double>());
        Assert.Equal(frame["maxNs"]!.GetValue<long>(), (long)m["max"]!.GetValue<double>());

        var range = Run("timing.range", "--capture", capture, "--top", "20");
        var rEvents = range["events"]!["items"]!.AsArray();
        Assert.Equal(9, range["events"]!["total"]!.GetValue<int>());   // 5 CPU + 4 GPU markers
        Assert.Equal(frame["count"]!.GetValue<long>(), rEvents.Single(e => e!["name"]!.GetValue<string>() == "CpuFrame")!["cpu"]!["count"]!.GetValue<long>());
        Assert.Equal("not-recorded", range["fileIo"]!["state"]!.GetValue<string>());
        var lanes = Run("timing.context-switches", "--capture", capture, "--view", "threads", "--limit", "100")["threads"]!.AsArray();
        var mainLane = lanes.Single(t => t!["procThreadId"]!.GetValue<long>() == MainThread)!;
        var mainRange = range["threads"]!["items"]!.AsArray().Single(t => t!["procThreadId"]!.GetValue<long>() == MainThread)!;
        Assert.Equal(mainLane["runningNs"]!.GetValue<long>(), mainRange["runningNs"]!.GetValue<long>());

        // Two halves of the reliable range: CPU frames split between them (none straddling is counted).
        var info = Run("timing.info", "--capture", capture)["facts"]!;
        long b = info["captureFirstReliableTime"]!.GetValue<long>(), e = info["captureStopTime"]!.GetValue<long>(), mid = (b + e) / 2;
        var cmp = Run("timing.compare", "--capture", capture, "--begin-ns", b.ToString(), "--end-ns", mid.ToString(),
            "--other-begin-ns", mid.ToString(), "--other-end-ns", e.ToString(), "--limit", "100");
        var cpuFrame = cmp["events"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == "CpuFrame")!;
        long l = (long)cpuFrame["cpu"]!["count"]!["left"]!.GetValue<double>(), r = (long)cpuFrame["cpu"]!["count"]!["right"]!.GetValue<double>();
        Assert.InRange(frame["count"]!.GetValue<long>() - (l + r), 0, 1);
        Assert.All(cmp["events"]!.AsArray(), row => Assert.Equal("both", row!["presence"]!.GetValue<string>()));

        var (text, _) = PixRun.Run(new[] { "timing.compare", "--capture", capture });
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void UnknownThreadIsAnExplicitError()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (text, _) = PixRun.Run(new[] { "timing.context-switches", "--capture", capture, "--tid", "999999999" });
        Assert.Equal(ErrorCodes.TimingThreadNotFound, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void OracleFileIoMatchesTheScriptsOperations()
    {
        // fixtures/timing-oracle/timing_oracle.py: per round write 65536 @0, read 4096 @8192, read 512 @60000 on oracle-io.bin.
        string? capture = Extra("oracle-timing.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var devices = Run("timing.file-io", "--capture", capture);
        Assert.Equal("recorded", devices["state"]!.GetValue<string>());
        Assert.Equal(218, devices["devices"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "E:")!["titleOpCount"]!.GetValue<long>());

        var ops = Run("timing.file-io", "--capture", capture, "--view", "operations", "--path-contains", "oracle-io.bin", "--range", "all", "--limit", "500");
        var list = ops["operations"]!.AsArray().Select(o => o!).ToList();
        Assert.All(list, o => Assert.Equal("OracleWorker", ThreadName(capture, o["tid"]!.GetValue<long>())));
        int writes = list.Count(o => o["type"]!.GetValue<string>() == "Write" && o["size"]!.GetValue<long>() == 65536 && o["offset"]!.GetValue<long>() == 0);
        int reads1 = list.Count(o => o["type"]!.GetValue<string>() == "Read" && o["size"]!.GetValue<long>() == 4096 && o["offset"]!.GetValue<long>() == 8192);
        int reads2 = list.Count(o => o["type"]!.GetValue<string>() == "Read" && o["size"]!.GetValue<long>() == 512 && o["offset"]!.GetValue<long>() == 60000);
        Assert.Equal(36, writes);
        Assert.Equal(36, reads1);
        Assert.Equal(36, reads2);
        Assert.All(list, o => Assert.Equal("0x00000000", o["status"]!.GetValue<string>()));

        var files = Run("timing.file-io", "--capture", capture, "--view", "files", "--path-contains", "oracle-io.bin", "--range", "all");
        var f = files["files"]![0]!;
        Assert.Equal(36L * 65536, f["bytesWritten"]!.GetValue<long>());
        Assert.Equal(36L * (4096 + 512), f["bytesRead"]!.GetValue<long>());
    }

    [Fact]
    public void OracleAllocationsMatchTheScript()
    {
        // Per round: VirtualAlloc 1 MiB + VirtualFree, HeapAlloc 12345 and 777 + HeapFree (private heap).
        string? capture = Extra("oracle-timing.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var allocs = Run("timing.memory", "--capture", capture);
        var kinds = allocs["allocators"]!.AsArray().Select(a => a!["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "VirtualAlloc", "HeapAlloc" }, kinds);

        var va = Run("timing.memory", "--capture", capture, "--view", "events", "--kind", "VirtualAlloc", "--size", "1048576", "--range", "all", "--limit", "500");
        Assert.Equal(37, va["summary"]!["allocations"]!.GetValue<int>());
        Assert.Equal(37, va["summary"]!["frees"]!.GetValue<int>());
        Assert.Contains("MEM_COMMIT", va["events"]![0]!["flags"]!.AsArray().Select(x => x!.GetValue<string>()));
        foreach (var size in new[] { "12345", "777" })
        {
            var h = Run("timing.memory", "--capture", capture, "--view", "events", "--kind", "HeapAlloc", "--size", size, "--range", "all", "--limit", "500");
            Assert.Equal(36, h["summary"]!["allocations"]!.GetValue<int>());
            Assert.Equal(36, h["summary"]!["frees"]!.GetValue<int>());
            Assert.Null(h["events"]![0]!["flags"]);   // heap events carry the heap handle, not MEM_* flags
        }
        var all = Run("timing.memory", "--capture", capture, "--view", "events", "--kind", "HeapAlloc", "--range", "all", "--limit", "1");
        Assert.Equal(362, all["total"]!.GetValue<int>());   // = PIX MCP raw events of this allocator
    }

    [Fact]
    public void ResolveSymbolsWritesACopyAndTreeShowsFixtureFunctions()
    {
        string? capture = Extra("fixture-timing-full.wpix");   // RelWithDebInfo fixture with its PDB at the recorded path
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string sha = CaptureFile.Identify(capture).Sha256;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outPath = Path.Combine(ws, "symbolised.wpix");

        var before = Run("timing.samples", "--capture", capture, "--tid", "13908", "--range", "all", "--stacks", "true", "--limit", "20");
        Assert.Equal("no-symbols-in-capture", before["symbols"]!["state"]!.GetValue<string>());
        Assert.Contains(before["samples"]!.AsArray().SelectMany(s => s!["stack"]?.AsArray() ?? new JsonArray()),
            f => f!["module"]?.GetValue<string>() == "d3d12-fixture.exe" && f["symbolStatus"]!.GetValue<string>() == "symbols-not-in-capture");

        var res = Run("timing.resolve-symbols", "--capture", capture, "--out", outPath, "--workspace", ws, "--limit", "500");
        Assert.Equal(sha, CaptureFile.Identify(capture).Sha256);
        Assert.Equal(0, res["functionRows"]!["before"]!.GetValue<long>());
        Assert.True(res["functionRows"]!["after"]!.GetValue<long>() > 0);
        var exe = res["modules"]!.AsArray().Single(m => m!["image"]!.GetValue<string>().EndsWith("d3d12-fixture.exe", StringComparison.OrdinalIgnoreCase))!;
        Assert.Equal("resolved", exe["status"]!.GetValue<string>());

        var tree = Run("timing.sample-tree", "--capture", outPath, "--tid", "13908", "--range", "all", "--frames", "user", "--max-depth", "5", "--limit", "20");
        var keys = tree["nodes"]!.AsArray().Select(n => n!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("d3d12-fixture.exe!wmain", keys);
        Assert.Contains("d3d12-fixture.exe!`anonymous namespace'::Fixture::RenderFrame", keys);
        var stacks = Run("timing.samples", "--capture", outPath, "--tid", "13908", "--range", "all", "--stacks", "true", "--limit", "20");
        var wmain = stacks["samples"]!.AsArray().SelectMany(s => s!["stack"]?.AsArray() ?? new JsonArray()).First(f => f!["function"]?.GetValue<string>() == "wmain")!;
        Assert.EndsWith("main.cpp", wmain["sourceFile"]!.GetValue<string>());
        Assert.Equal("resolved", wmain["symbolStatus"]!.GetValue<string>());
    }

    [Fact]
    public void TimingCaptureTakesANewCaptureOfTheFixture()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? fixtures = Environment.GetEnvironmentVariable("PIX_CLI_FIXTURES");
        if (fixtures is not { Length: > 0 }) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string exe = Path.GetFullPath(Path.Combine(fixtures, "..", "build", "d3d12-fixture", "Release", "d3d12-fixture.exe"));
        if (!File.Exists(exe)) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outPath = Path.Combine(ws, "x3.wpix");
        var d = Run("timing.capture", "--exe", exe, "--env", "FIXTURE_SECONDS=15", "--out", outPath, "--duration-ms", "1000", "--workspace", ws);
        Assert.Equal("sqlite-capture", d["output"]!["kind"]!.GetValue<string>());
        Assert.Equal("2", d["capture"]!["captureOptions"]!["CaptureCpuSamples"]!.GetValue<string>());
        var events = Run("timing.events", "--capture", outPath, "--limit", "100")["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("CpuFrame", events);
        Assert.Contains("ComputePass", events);

        var (text, _) = PixRun.Run(new[] { "timing.capture", "--exe", exe, "--out", outPath, "--workspace", ws });
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());   // exists, no --overwrite
    }

    private static readonly Dictionary<(string, long), string?> NameCache = new();

    private static string? ThreadName(string capture, long tid)
    {
        if (!NameCache.TryGetValue((capture, tid), out var n))
        {
            var d = Run("timing.context-switches", "--capture", capture, "--tid", tid.ToString(), "--range", "all", "--limit", "1");
            NameCache[(capture, tid)] = n = d["thread"]!["name"]?.GetValue<string>();
        }
        return n;
    }

    private static string? DefaultTimingExtra()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(d.FullName, ".local", "fixtures", "timing-extra");
                return Directory.Exists(p) ? p : null;
            }
        return null;
    }
}
