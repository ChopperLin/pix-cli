using System.Text.Json.Nodes;
using PixCli.Operations;
using PixCli.Timing;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-P decoders (no capture needed).</summary>
public class TimingBatchPUnitTests
{
    [Fact]
    public void PageFaultTypesFollowPix()
    {
        Assert.Equal("Transition", TimingPageFaultsOperation.TypeName(0));
        Assert.Equal("DemandZero", TimingPageFaultsOperation.TypeName(1));
        Assert.Equal("CopyOnWrite", TimingPageFaultsOperation.TypeName(2));
        Assert.Equal("GuardPage", TimingPageFaultsOperation.TypeName(3));
        Assert.Equal("HardPageFault", TimingPageFaultsOperation.TypeName(4));
        Assert.Null(TimingPageFaultsOperation.TypeName(5));
        Assert.Equal("Demand-Zero Page Fault", TimingPageFaultsOperation.TypeText(1));
        Assert.Equal("Unknown Page Fault", TimingPageFaultsOperation.TypeText(9));
        Assert.Equal("Title Allocator 100", TimingMemoryOperation.DisplayName(132));
        Assert.Equal("HeapAlloc", TimingMemoryOperation.DisplayName(1));
    }

    [Fact]
    public void DirectStorageRecordsDecodeByType()
    {
        var q = new byte[DirectStorageBlobs.QueueOpSize];
        BitConverter.GetBytes(0x0000615000006150L).CopyTo(q, 8);
        BitConverter.GetBytes(291626700L).CopyTo(q, 16);
        BitConverter.GetBytes(26L).CopyTo(q, 24);
        BitConverter.GetBytes(1L).CopyTo(q, 32);
        BitConverter.GetBytes(65536L).CopyTo(q, 40);
        BitConverter.GetBytes(4232u).CopyTo(q, 80);
        BitConverter.GetBytes(1048576u).CopyTo(q, 84);
        q[92] = 0; q[93] = 1; q[94] = 1; q[96] = 1;
        var (t, o) = DirectStorageBlobs.QueueOp(q, DirectStorageBlobs.InstanceId(2, 3), 2);
        Assert.Equal(291626700, t);
        Assert.Equal(10003, o["instanceId"]!.GetValue<long>());
        Assert.Equal("EnqueueRequest", o["type"]!.GetValue<string>());
        Assert.Equal(26, o["requestId"]!.GetValue<long>());
        Assert.Equal("Buffer", o["destinationType"]!.GetValue<string>());
        Assert.Equal("GDeflate", o["compressionFormat"]!.GetValue<string>());
        Assert.False(o["undecodedBytes"]!.GetValue<bool>());
        q[60] = 7; // a byte no decoded field covers
        Assert.True(DirectStorageBlobs.QueueOp(q, 1, 1).Json["undecodedBytes"]!.GetValue<bool>());

        var p = new byte[DirectStorageBlobs.ProcessingOpSize];
        BitConverter.GetBytes(33L).CopyTo(p, 0);
        BitConverter.GetBytes(100L).CopyTo(p, 16);
        BitConverter.GetBytes(250L).CopyTo(p, 24);
        BitConverter.GetBytes(unchecked((int)0x89240007)).CopyTo(p, 32);
        p[58] = 2;
        var (b, po) = DirectStorageBlobs.ProcessingOp(p, 5000, 1);
        Assert.Equal(100, b);
        Assert.Equal("RequestCompleted", po["type"]!.GetValue<string>());
        Assert.Equal("0x89240007", po["hresult"]!.GetValue<string>());
        Assert.Equal(150, po["durationNs"]!.GetValue<long>());
        Assert.Equal("Submit", DirectStorageBlobs.QueueOpType(6));
        Assert.Equal("GpuDecompress", DirectStorageBlobs.ProcessingOpType(6));
        Assert.Equal("Low", DirectStorageBlobs.Priority(-1));
    }
}

/// <summary>
/// Batch P (T1.13, T1.15, T1.17, T1.18) against captures of fixtures/timing-memory-fixture and
/// fixtures/directstorage-fixture (README files hold the per-round scripts and the capture commands).
/// Every count below was matched record for record against PIX's own P3S queries and its MCP server
/// (tools/probes/timing-p3s-oracle/compare_p.py); the per-round shapes are the fixture scripts.
/// Captures live in PIX_CLI_TIMING_P_FIXTURES (default: the timing-p folder next to PIX_CLI_TIMING_FIXTURES,
/// else &lt;repo&gt;/.local/fixtures/timing-p); tests skip when absent.
/// </summary>
public class TimingBatchPFixtureTests
{
    private static string? Capture(string name)
    {
        string? dir = Environment.GetEnvironmentVariable("PIX_CLI_TIMING_P_FIXTURES");
        if (string.IsNullOrEmpty(dir) && Environment.GetEnvironmentVariable("PIX_CLI_TIMING_FIXTURES") is { Length: > 0 } extra)
            dir = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(extra))!, "timing-p");
        if (string.IsNullOrEmpty(dir))
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && dir == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "PixCli.slnx"))) dir = Path.Combine(d.FullName, ".local", "fixtures", "timing-p");
        string? p = dir == null ? null : Path.Combine(dir, name);
        return p != null && File.Exists(p) ? p : null;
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
        while (true)
        {
            var d = Run(args.Concat(new[] { "--limit", "500" }).Concat(cursor == null ? Array.Empty<string>() : new[] { "--cursor", cursor }).ToArray());
            list.AddRange(d[items]!.AsArray().Select(x => x!));
            cursor = d["nextCursor"]?.GetValue<string>();
            if (cursor == null) return list;
        }
    }

    private static Dictionary<string, long> ByType(JsonNode? n) =>
        n!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<long>());

    [Fact]
    public void PageFaultsMatchPixAndTheScript()
    {
        string? capture = Capture("pagefaults.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var all = Run("timing.page-faults", "--capture", capture, "--view", "summary", "--process", "all", "--range", "all");
        Assert.Equal(8170, all["faults"]!.GetValue<long>());                       // = P3S QueryPageFaultsInThread over every thread
        var byType = ByType(all["byType"]);
        Assert.Equal(4035, byType["Transition"]);
        Assert.Equal(2981, byType["DemandZero"]);
        Assert.Equal(1152, byType["CopyOnWrite"]);
        Assert.Equal(2, byType["GuardPage"]);
        Assert.Equal("FixtureMain", all["threads"]!.AsArray().Single(t => t!["faults"]!.GetValue<long>() == 8162)!["threadName"]!.GetValue<string>());

        var first = Run("timing.page-faults", "--capture", capture, "--range", "all", "--limit", "1")["faults"]![0]!;
        Assert.Equal("0x", first["faultedPageAddress"]!.GetValue<string>()[..2]);
        Assert.Equal(first["type"]!.GetValue<string>(), TimingPageFaultsOperation.TypeName(first["typeValue"]!.GetValue<long>()));

        // The script, per step of every complete round inside the reliable range (14 rounds).
        var events = Run("timing.events", "--capture", capture)["events"]!.AsArray().ToDictionary(e => e!["name"]!.GetValue<string>(), e => e!["eventId"]!.GetValue<long>());
        Dictionary<string, long> Step(JsonNode x) => ByType(Run("timing.page-faults", "--capture", capture, "--view", "summary",
            "--begin-ns", x["beginNs"]!.ToString(), "--end-ns", x["endNs"]!.ToString())["byType"]);
        foreach (var (name, check) in new (string, Action<Dictionary<string, long>>)[]
                 {
                     ("Transition", t => Assert.Equal(128, t["Transition"])),                    // VirtualUnlock-trimmed pages retouched
                     ("CopyOnWrite", t => { Assert.Equal(64, t["DemandZero"]); Assert.Equal(64, t["Transition"]); Assert.Equal(64, t["CopyOnWrite"]); }),
                     ("GuardPage", t => Assert.InRange(t["Transition"], 32, 33)),               // 32 guard pages (+ at most one unrelated fault)
                     ("DemandZero", t => Assert.Equal(46, t["DemandZero"])),                    // 256 fresh pages, clustered by Windows
                 })
        {
            var ex = All("executions", "timing.executions", "--capture", capture, "--event-id", events[name].ToString(), "--side", "cpu");
            Assert.Equal(14, ex.Count);
            foreach (var x in ex) check(Step(x));
        }

        var none = Run("timing.page-faults", "--capture", Capture("pixalloc.wpix") ?? capture);
        if (Capture("pixalloc.wpix") != null) Assert.Equal("not-recorded", none["state"]!.GetValue<string>());
    }

    [Fact]
    public void CustomAllocatorEventsMatchPixAndTheScript()
    {
        string? capture = Capture("pixalloc.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.memory", "--capture", capture);
        Assert.Equal("recorded", d["recording"]!["customAllocators"]!["state"]!.GetValue<string>());
        var allocators = d["allocators"]!.AsArray();
        Assert.Equal(2, allocators.Count);                                          // = MCP tc_query_memory_allocators
        var a = allocators[0]!;
        Assert.Equal("CustomAlloc 1", a["kind"]!.GetValue<string>());
        Assert.Equal("Title Allocator 1", a["displayName"]!.GetValue<string>());
        Assert.Equal(256, a["commitCount"]!.GetValue<long>());
        Assert.Equal(128, a["decommitCount"]!.GetValue<long>());
        Assert.Equal("CustomAlloc 100", allocators[1]!["kind"]!.GetValue<string>());

        // Script: allocator 1, per round r: 16 allocations i = 0..15 at 0x5A0000000000 + (1 << 32) + (r << 20) + i * 0x1000,
        // size 64 * (i + 1), metadata (r << 16) | i; frees of the even i. Allocator 100: 4 x 4096 B, all freed.
        var ev = All("events", "timing.memory", "--capture", capture, "--view", "events", "--allocator", a["procAllocatorId"]!.ToString(), "--range", "all");
        Assert.Equal(384, ev.Count);                                               // = MCP tc_query_raw_memory_events_in_allocator
        foreach (var e in ev)
        {
            long meta = e["flagsValue"]!.GetValue<long>(), round = meta >> 16, i = meta & 0xFFFF;
            Assert.Equal(0x5A0000000000L + (1L << 32) + (round << 20) + i * 0x1000, Convert.ToInt64(e["baseAddress"]!.GetValue<string>(), 16));
            Assert.Equal(64 * (i + 1), e["size"]!.GetValue<long>());
            if (e["isFree"]!.GetValue<bool>()) Assert.Equal(0, i % 2);
        }
        Assert.Equal(16, ev.Select(e => e["flagsValue"]!.GetValue<long>() >> 16).Distinct().Count());
        var b = All("events", "timing.memory", "--capture", capture, "--view", "events", "--kind", "CustomAlloc 100", "--range", "all");
        Assert.Equal(128, b.Count);
        Assert.All(b, e => Assert.Equal(4096, e["size"]!.GetValue<long>()));

        // Pairing = PIX's P3SAnalyzeMemoryAllocations: 8 leaks of 128..1024 B per round.
        var unfreed = All("allocations", "timing.allocations", "--capture", capture, "--allocator", a["procAllocatorId"]!.ToString(), "--pix-events", "false",
            "--range", "all", "--lifetime", "unfreed");
        Assert.Equal(128, unfreed.Count);
        Assert.Equal(73728, unfreed.Sum(x => x["size"]!.GetValue<long>()));

        string? other = Capture("pagefaults.wpix");
        if (other == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var absent = Run("timing.memory", "--capture", other);
        Assert.Equal("not-recorded", absent["state"]!.GetValue<string>());
        Assert.Equal("unknown", absent["recording"]!["customAllocators"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void ResidencyReportsStoredAndNotStoredFamilies()
    {
        string? residency = Capture("residency.wpix"), pressure = Capture("pressure.wpix");
        if (residency == null || pressure == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        // 16 rounds of Evict / MakeResident / EnqueueMakeResident / SetResidencyPriority on 8 objects: PIX stores none (P3S *Stored false).
        foreach (var view in new[] { "operations", "demotions", "migrations", "usage-samples", "snapshots" })
            Assert.Equal("not-stored", Run("timing.gpu-residency", "--capture", residency, "--view", view)["state"]!.GetValue<string>());

        // 2 GiB over the local budget: still only the runtime's command-allocator MakeResident (= P3S and MCP tc_query_residence_operations).
        var ops = Run("timing.gpu-residency", "--capture", pressure, "--range", "all");
        Assert.Equal("stored", ops["state"]!.GetValue<string>());
        var op = ops["operations"]!.AsArray().Single()!;
        Assert.Equal("MakeResident", op["operation"]!.GetValue<string>());
        Assert.Equal("CommandAllocator", op["objectType"]!.GetValue<string>());
        Assert.Equal(1, op["residencyCount"]!.GetValue<long>());
        Assert.Equal(1, op["uniqueIdWithinType"]!.GetValue<long>());
        Assert.Equal(16888, op["pid"]!.GetValue<long>());
        Assert.Equal("not-stored", Run("timing.gpu-residency", "--capture", pressure, "--view", "demotions")["state"]!.GetValue<string>());
        Assert.Equal("not-stored", Run("timing.gpu-residency", "--capture", pressure, "--view", "migrations")["state"]!.GetValue<string>());

        string? ds = Capture("directstorage-ds14.wpix");
        if (ds == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var dsOps = Run("timing.gpu-residency", "--capture", ds, "--range", "all")["operations"]!.AsArray();
        Assert.Equal(3, dsOps.Count);                                              // DirectStorage's own command allocators
        Assert.All(dsOps, o => Assert.Equal("CommandAllocator", o!["objectType"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("directstorage-ds14.wpix", 29984)]
    [InlineData("directstorage-ds13.wpix", 0)]
    public void DirectStorageMatchesPixAndTheScript(string name, long titlePid)
    {
        string? capture = Capture(name);
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var q = Run("timing.directstorage", "--capture", capture);
        var queues = q["queues"]!.AsArray();
        Assert.Equal(4, queues.Count);                                             // = P3S QueryDS14QueueInfos and MCP tc_query_ds14_queues
        Assert.Equal("not-stored", q["legacy"]!["state"]!.GetValue<string>());
        Assert.Equal(new[] { "File", "Memory", "File", "File" }, queues.Select(x => x!["sourceType"]!.GetValue<string>()));
        Assert.Equal("Low", queues[3]!["priority"]!.GetValue<string>());
        Assert.All(queues, x => Assert.Equal(8192, x!["capacity"]!.GetValue<long>()));
        if (titlePid != 0) Assert.All(queues, x => Assert.Equal(titlePid, x!["pid"]!.GetValue<long>()));
        Assert.Equal(4, Run("timing.directstorage", "--capture", capture, "--view", "files")["total"]!.GetValue<int>());
        Assert.Equal("not-stored", Run("timing.directstorage", "--capture", capture, "--view", "status-arrays")["state"]!.GetValue<string>());
        Assert.Equal("not-stored", Run("timing.directstorage", "--capture", capture, "--view", "cancelled")["state"]!.GetValue<string>());

        Dictionary<string, int> Types(string view, int queue, string items) =>
            All(items, "timing.directstorage", "--capture", capture, "--view", view, "--queue", queue.ToString(), "--range", "all")
                .GroupBy(o => o["type"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.Count());
        var file = Types("queue-ops", 1, "queueOps");
        int rounds = file["Submit"];
        Assert.Equal(16, rounds);
        // File queue: 7 requests, status, signal, submit and their completions per round.
        Assert.Equal(7 * rounds, file["EnqueueRequest"]);
        Assert.Equal(rounds, file["StatusCompleted"]);
        var fileProc = Types("processing-ops", 1, "processingOps");
        Assert.Equal(7 * rounds, fileProc["FileIO"]);
        Assert.Equal(rounds, fileProc["GpuDecompress"]);                           // GDeflate request d, decompressed on the GPU
        Assert.Equal(rounds, fileProc["GpuUpload"]);
        Assert.Equal(rounds, fileProc["GpuCopy"]);                                 // request c to a GPU buffer
        // Memory queue: request m + a batch of 2 (EnqueueRequests) + set-event.
        var mem = Types("queue-ops", 2, "queueOps");
        Assert.Equal(3 * rounds, mem["EnqueueRequest"]);
        Assert.Equal(rounds, mem["EnqueueBatch"]);
        Assert.Equal(rounds, mem["SetEventCompleted"]);
        var batch = All("queueOps", "timing.directstorage", "--capture", capture, "--view", "queue-ops", "--queue", "2", "--type", "EnqueueBatch", "--range", "all");
        Assert.All(batch, x => Assert.Equal(2, x["numRequests"]!.GetValue<long>()));
        // Error queue: the end-of-file request fails with E_DSTORAGE_END_OF_FILE; cancel queue: 2 aborted requests.
        var err = All("processingOps", "timing.directstorage", "--capture", capture, "--view", "processing-ops", "--queue", "3", "--type", "RequestCompleted", "--range", "all");
        Assert.Equal(rounds, err.Count);
        Assert.All(err, x => Assert.Equal("0x89240007", x["hresult"]!.GetValue<string>()));
        var cancelled = All("processingOps", "timing.directstorage", "--capture", capture, "--view", "processing-ops", "--queue", "4", "--range", "all");
        Assert.Equal(2 * rounds, cancelled.Count);
        Assert.All(cancelled, x => Assert.Equal("0x800703E3", x["hresult"]!.GetValue<string>()));

        var requests = All("queueOps", "timing.directstorage", "--capture", capture, "--view", "queue-ops", "--queue", "1", "--type", "EnqueueRequest", "--range", "all");
        Assert.Equal(new long[] { 1048576, 65536, 65536, 65536, 65536, 4194304, 4232 }, requests.Take(7).Select(x => x["sourceSize"]!.GetValue<long>()));
        Assert.Equal(1048576, requests[6]["uncompressedSize"]!.GetValue<long>());
        Assert.Equal("GDeflate", requests[6]["compressionFormat"]!.GetValue<string>());
        var summary = Run("timing.directstorage", "--capture", capture, "--view", "summary")["summaries"]![0]!;
        Assert.Equal(0, summary["totalBytesRead"]!.GetValue<long>() % 5509256);   // whole rounds of the file queue's bytes
    }
}
