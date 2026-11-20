using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.12: PIX's derived Metrics-view series (memory usage, event rate, unfreed allocations per allocator, drive
/// utilisation / bandwidth, CPU usage per core, D3D API object memory, counter rates), recomputed from the timing SQLite
/// facts with PixStorage's native bucket rules (<see cref="MetricSeries"/>). pix-cli derivation over PIX facts.
/// </summary>
internal sealed class TimingMetricSeriesOperation : IOperation
{
    private static readonly string[] Metrics =
    {
        "memory-usage", "memory-event-rate", "memory-leak-size", "device-utilization", "device-bandwidth", "cpu-usage",
        "api-object-memory", "counter-rate-seconds", "counter-rate-gpu-clocks", "title-memory-usage",
    };

    public OperationSpec Spec { get; } = new(
        "timing.metric-series",
        "PIX Metrics-view series that are not PIX events: memory usage / event rate / unfreed allocations per CPU allocator, drive utilisation and bandwidth, " +
        "CPU usage per core, D3D API object memory, counter rates. --view catalog lists the series of the capture; --view points returns one series " +
        "(PIX's 100 ms buckets and per-event points) and its window aggregate (= MCP tc_query_metric_value). pix-cli derivation with PixStorage's rules. Paged.",
        "wrapper", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "catalog | points.", "points"),
            new ParameterSpec("metric", "string", false, "points: " + string.Join(" | ", Metrics) + "."),
            new ParameterSpec("allocator", "int", false, "memory-*: procAllocatorId (timing.memory --view allocators)."),
            new ParameterSpec("kind", "string", false, "memory-* without --allocator: VirtualAlloc | HeapAlloc | CustomAlloc n of --pid (default title process)."),
            new ParameterSpec("device-id", "int", false, "device-*: Win32 device id (timing.file-io --view devices)."),
            new ParameterSpec("core", "int", false, "cpu-usage: logical core."),
            new ParameterSpec("all-processes", "bool", false, "cpu-usage: every non-idle thread instead of --pid's threads.", "false"),
            TimingTrack.PidParam,
            new ParameterSpec("counter-id", "int", false, "counter-rate-*: PixCounterInfo id (timing.counters)."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.12" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "points";
        if (view is not ("catalog" or "points")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be catalog or points.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuMemoryEvent (virtual), MemoryAllocatorInfo, FileEvents (virtual), Win32Device, ContextSwitch (virtual), Cores, ApiObjects, PixCounters (virtual), PixCounterInfo, MemoryUsageSamples, CaptureFacts");
        context.Provenance["derivation"] = "pix-cli derivation over timing SQLite facts with PixStorage's native series rules (P3SQuery*Values, PIX 2610.28), matched against them and MCP tc_query_metric_value";
        return view == "catalog" ? Catalog(context, db, page) : Points(context, db, page);
    }

    // ---- catalog ------------------------------------------------------------------------------------------------------

    private static JsonObject Catalog(OperationContext context, TimingDatabase db, Page page)
    {
        long title = TimingTrack.TitlePid(db);
        var procNames = TimingTrack.ProcessNames(db);
        var items = new List<JsonObject>();
        bool memory = TimingTrack.IsRecorded(TimingTrack.Recording(db, "CaptureVirtualAllocEvents", "CaptureHeapAllocEvents"));
        if (memory)
            foreach (var a in db.Rows("select OSProcessId p, AllocatorId a, CommitCount n, DecommitCount f from MemoryAllocatorInfo order by OSProcessId, AllocatorId"))
            {
                long pid = TimingCommon.L(a["p"]), id = TimingCommon.L(a["a"]);
                string kind = TimingMemoryOperation.KindName(id);
                foreach (var (metric, name, type, units) in new[]
                         {
                             ("memory-leak-size", "Unfreed Allocations", "CpuMemoryLeakSize", "B"),
                             ("memory-event-rate", "Event Rate", "CpuMemoryEventRate", "Events / sec"),
                             ("memory-usage", "Memory Usage", "CpuMemoryUsage", "B"),
                         })
                    items.Add(Item(metric, type, $"{name} - {kind}", units, new JsonObject
                    {
                        ["allocator"] = TimingTrack.Pack(pid, id), ["pid"] = pid, ["process"] = procNames.GetValueOrDefault(pid), ["kind"] = kind,
                        ["commitCount"] = TimingCommon.L(a["n"]), ["decommitCount"] = TimingCommon.L(a["f"]),
                    }));
            }
        if (TimingTrack.IsRecorded(TimingTrack.Recording(db, "CaptureFileIO")))
            foreach (var d in db.Rows("select d.Id, s.Value name from Win32Device d left join Strings s on s.Id = d.NameId order by d.Id"))
            {
                long id = TimingCommon.L(d["Id"]);
                string drive = "Drive " + d["name"];
                items.Add(Item("device-utilization", "Win32DeviceUtilization", drive, "%", new JsonObject { ["deviceId"] = id, ["pixName"] = drive + " Utilization" }));
                items.Add(Item("device-bandwidth", "Win32DeviceBandwidth", drive, "MB/sec", new JsonObject { ["deviceId"] = id, ["pixName"] = drive + " Bandwidth" }));
            }
        if (TimingTrack.IsRecorded(TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread")))
            foreach (var c in db.Rows("select Id from Cores order by Id"))
            {
                long core = TimingCommon.L(c["Id"]);
                string name = "CPU " + core.ToString(CultureInfo.InvariantCulture);
                items.Add(Item("cpu-usage", "CpuUsage", name, "%", new JsonObject { ["core"] = core, ["pid"] = title, ["allProcesses"] = false }));
                items.Add(Item("cpu-usage", "CpuUsage", name, "%", new JsonObject { ["core"] = core, ["allProcesses"] = true }));
            }
        foreach (var p in db.Rows("select OSProcessId p, count(*) n from ApiObjects where AllocationSize > 0 and BaseAddress is not null group by OSProcessId order by OSProcessId"))
            items.Add(Item("api-object-memory", "ApiObjectMemoryUsage", "D3D API Resources and Heaps", "B", new JsonObject
            {
                ["pid"] = TimingCommon.L(p["p"]), ["process"] = procNames.GetValueOrDefault(TimingCommon.L(p["p"])), ["objects"] = TimingCommon.L(p["n"]),
            }));
        var result = page.Apply(items, i => i, "series");
        result["titlePid"] = title;
        result["notListed"] = new JsonObject
        {
            ["counter-rate-seconds / counter-rate-gpu-clocks"] = "every counter of timing.counters (--counter-id); PIX's Metrics tree on PC builds no rate metric, the native query exists",
            ["title-memory-usage"] = "MemoryUsageSamples rows: " + db.Scalar<long>("select count(*) from MemoryUsageSamples").ToString(CultureInfo.InvariantCulture) + " (Xbox title memory samples)",
            ["PixEventDuration and other event metrics"] = "timing.metrics / timing.normalization / timing.event-pivot",
        };
        result["note"] = "One entry per series of PIX's Metrics view (Memory Allocators, Drive Utilization, CPU Usage, Graphics Memory groups); universalId = MCP tc_search_metrics universalId. " +
                         "Series of families the capture did not record are left out (see timing.health / Capture Options).";
        return result;
    }

    private static JsonObject Item(string metric, string type, string name, string units, JsonObject args) => new()
    {
        ["metric"] = metric,
        ["universalId"] = new JsonObject { ["name"] = name, ["type"] = type },
        ["units"] = units,
        ["arguments"] = args,
    };

    // ---- points -------------------------------------------------------------------------------------------------------

    private static JsonObject Points(OperationContext context, TimingDatabase db, Page page)
    {
        string metric = context.Args.Get("metric") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view points needs --metric (" + string.Join(", ", Metrics) + ").");
        if (!Metrics.Contains(metric)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--metric must be one of " + string.Join(", ", Metrics) + ".");
        var sw = Stopwatch.StartNew();
        var (begin, end, window) = Window(context, db);
        var facts = db.Facts();
        JsonObject series;
        List<MetricSeries.Point> points;
        bool positiveOnly = false;
        string rule;
        JsonObject? recording = null;

        switch (metric)
        {
            case "memory-usage" or "memory-event-rate" or "memory-leak-size":
            {
                recording = TimingTrack.Recording(db, "CaptureVirtualAllocEvents", "CaptureHeapAllocEvents");
                if (TimingTrack.NotRecorded(recording, "points", "CPU memory allocation events") is { } absent) return absent;
                var (pid, allocatorId) = TimingMemoryOperation.ResolveAllocator(context, db);
                string kind = TimingMemoryOperation.KindName(allocatorId);
                var events = TimingMemoryOperation.Events(db, pid, allocatorId, long.MinValue, long.MaxValue);
                var (name, type, units) = metric switch
                {
                    "memory-usage" => ("Memory Usage", "CpuMemoryUsage", "B"),
                    "memory-event-rate" => ("Event Rate", "CpuMemoryEventRate", "Events / sec"),
                    _ => ("Unfreed Allocations", "CpuMemoryLeakSize", "B"),
                };
                series = Series(metric, type, $"{name} - {kind}", units);
                series["allocator"] = new JsonObject { ["procAllocatorId"] = TimingTrack.Pack(pid, allocatorId), ["pid"] = pid, ["allocatorId"] = allocatorId, ["kind"] = kind };
                if (metric == "memory-event-rate")
                {
                    points = MetricSeries.MemoryEventRate(events, begin, end);
                    rule = "100 ms buckets [t, t + 100 ms) from the window start rounded up to the window end rounded down (the last bucket may reach past the end); value = allocation events (frees not counted) × 10 per second.";
                }
                else
                {
                    if (!AllocationPairing.Supported(allocatorId))
                        return Unsupported(series, "Memory usage and unfreed bytes need the T1.14 pairing, implemented and verified for VirtualAlloc, HeapAlloc and custom allocators only.");
                    var pieces = AllocationPairing.Pair(events, allocatorId);
                    if (metric == "memory-usage")
                    {
                        points = MetricSeries.MemoryUsage(events, pieces, begin, end);
                        rule = "one point per alloc / free event in the window: live bytes of the allocator after the event over the whole capture (T1.14 pairing; VirtualAlloc counts committed pages, a MEM_RESERVE-only event keeps the value).";
                    }
                    else
                    {
                        points = MetricSeries.MemoryLeakSize(events, pieces, begin, end);
                        positiveOnly = true;
                        rule = "one point per allocation event in the window: its bytes never freed in the capture (timing.allocations outstandingSize); the aggregate counts only points above 0 (PIX's unfreed-allocation summary).";
                    }
                }
                break;
            }
            case "device-utilization" or "device-bandwidth":
            {
                recording = TimingTrack.Recording(db, "CaptureFileIO");
                if (TimingTrack.NotRecorded(recording, "points", "File I/O events") is { } absent) return absent;
                long dev = TimingTrack.GetLong(context, "device-id") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--metric " + metric + " needs --device-id.");
                var name = db.Rows("select s.Value n from Win32Device d left join Strings s on s.Id = d.NameId where d.Id = $d", ("$d", dev));
                if (name.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No Win32 device {dev} in this capture.",
                    PixCliException.RecoveryAction("list_devices", "Run timing.metric-series --view catalog or timing.file-io --view devices."));
                bool bw = metric == "device-bandwidth";
                series = Series(metric, bw ? "Win32DeviceBandwidth" : "Win32DeviceUtilization", "Drive " + name[0]["n"], bw ? "MB/sec" : "%");
                series["deviceId"] = dev;
                // FileEvents is filtered by SQLite, never by the virtual table (constraint push-down is unsafe, survey batch E).
                var ops = db.Rows("select BeginTimestamp b, EndTimestamp e, Size n, TypeId t from FileEvents where +DeviceId = $d and +TypeId in (4, 5)", ("$d", dev))
                    .Select(r => new MetricSeries.DeviceOp(TimingCommon.L(r["b"]), TimingCommon.L(r["e"]), TimingCommon.L(r["n"]), TimingCommon.L(r["t"]))).ToList();
                points = MetricSeries.DeviceUsage(ops, begin, end, bw);
                rule = "1 ms slots from floor(window start) to ceil(window end); a read or write marks the slots it touches (" +
                       (bw ? "adds size / duration in bytes per second, truncated to an integer" : "100 % per slot") +
                       "); a point at every whole 100 ms averages the slots since the previous point (the point at t covers the slots t − 99 ms … t; the first one fewer slots, and it can be timed before the window start, " +
                       "when PIX's aggregate leaves it out)" +
                       (bw ? "; value in MB/s (bytes per second / 1e6)." : ".");
                break;
            }
            case "cpu-usage":
            {
                recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
                if (TimingTrack.NotRecorded(recording, "points", "Context switches") is { } absent) return absent;
                long core = TimingTrack.GetLong(context, "core") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--metric cpu-usage needs --core.");
                if (db.Scalar<long>("select count(*) from Cores where Id = $c", ("$c", core)) == 0)
                    throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No logical core {core} in this capture.");
                bool all = PixtoolAtoms.GetBool(context, "all-processes", false);
                long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
                series = Series(metric, "CpuUsage", "CPU " + core.ToString(CultureInfo.InvariantCulture), "%");
                series["core"] = core;
                series["pid"] = all ? null : pid;
                series["allProcesses"] = all;
                var switches = ContextSwitches.ForCore(db, core, long.MinValue, long.MaxValue);
                var starting = db.Rows("select t.ProcThreadId t from Cores c join Threads t on t.Id = c.StartingThreadId where c.Id = $c", ("$c", core));
                long? startingThread = starting.Count == 0 ? null : TimingCommon.L(starting[0]["t"]);
                points = MetricSeries.CpuUsage(switches, startingThread, begin, end, all ? t => t != 0 : t => t != 0 && TimingTrack.Pid(t) == pid);
                rule = "100 ms buckets [t, t + 100 ms) on the window grid (see memory-event-rate); value = busy ns / 1e6 (% of 100 ms). Between two consecutive switches of the core the time is busy when the earlier switch's incoming thread " +
                       "or the later switch's outgoing thread is counted (a thread of --pid, or any non-idle thread with --all-processes); this equals timing.cpu-usage except where the switch stream lost events. " +
                       "Before the core's first switch: busy when its starting thread (Cores.StartingThreadId) or the switch's outgoing thread is counted; after its last switch: when the incoming thread is counted.";
                break;
            }
            case "api-object-memory":
            {
                long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
                series = Series(metric, "ApiObjectMemoryUsage", "D3D API Resources and Heaps", "B");
                series["pid"] = pid;
                var objects = db.Rows("select Id, CreateTimestamp c, FreeTimestamp f, BaseAddress b, AllocationSize n from ApiObjects where OSProcessId = $p and AllocationSize > 0 and BaseAddress is not null and CreateTimestamp is not null", ("$p", pid))
                    .Select(r => new MetricSeries.ApiObject(TimingCommon.L(r["Id"]), TimingCommon.L(r["c"]), r["f"] is null ? null : TimingCommon.L(r["f"]), TimingCommon.L(r["b"]), TimingCommon.L(r["n"]))).ToList();
                series["objects"] = objects.Count;
                points = MetricSeries.ApiObjectMemory(objects, begin, end);
                rule = "one point per object create / free in the window (ApiObjects CreateTimestamp / FreeTimestamp, every object type with a base address and size): bytes covered by the union of the live objects' " +
                       "[BaseAddress, BaseAddress + AllocationSize) ranges (overlapping placements count once); a point equal to the previous point of the window is not emitted.";
                break;
            }
            case "counter-rate-seconds" or "counter-rate-gpu-clocks":
            {
                long id = TimingTrack.GetLong(context, "counter-id") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--metric " + metric + " needs --counter-id.");
                var meta = db.Rows("select s.Value n, u.Value u from PixCounterInfo i left join Strings s on s.Id = i.NameId left join Strings u on u.Id = i.UnitsId where i.Id = $i", ("$i", id));
                if (meta.Count == 0) throw new PixCliException(ErrorCodes.EventNotFound, $"No counter with id {id}.",
                    PixCliException.RecoveryAction("list_counters", "Run timing.counters without --counter-id for the catalog."));
                bool clocks = metric == "counter-rate-gpu-clocks";
                series = Series(metric, clocks ? "PixCounterRateSclks" : "PixCounterRateSeconds", meta[0]["n"] as string ?? "", (meta[0]["u"] as string) + (clocks ? " / GPU clock" : " / sec"));
                series["counterId"] = id;
                if (clocks)
                {
                    series["state"] = "unavailable";
                    series["total"] = null;
                    series["points"] = null;
                    series["note"] = "PIX divides by the capture's GPU clock frequency fact (CaptureFactLookupId GpuFrequency), which PC timing captures do not store: PixStorage returns +inf for every sample. Not a zero or an empty series.";
                    return series;
                }
                var samples = db.Rows("select rowid id, Timestamp t, Value v from PixCounters where CounterId = $i order by id", ("$i", id))
                    .Select(r => new MetricSeries.CounterSample(TimingCommon.L(r["id"]), TimingCommon.L(r["t"]), Convert.ToDouble(r["v"], CultureInfo.InvariantCulture))).ToList();
                points = MetricSeries.CounterRateSeconds(samples, begin, end);
                rule = "one point per counter sample in the window: value / seconds since the previous sample of the same stored row (PixCounterRange, 5000 samples); the previous time starts at 0 for each row, " +
                       "so the window's first sample inside a row is divided by its own timestamp, and a row's very first sample takes the second sample's rate (PIX's rules, kept as they are).";
                break;
            }
            default: // title-memory-usage
            {
                long rows = db.Scalar<long>("select count(*) from MemoryUsageSamples");
                return new JsonObject
                {
                    ["series"] = Series(metric, "TitleMemoryUsage", "Title memory usage", "B"),
                    ["state"] = rows == 0 ? "not-stored" : "not-yet-implemented",
                    ["total"] = null,
                    ["points"] = null,
                    ["memoryUsageSamples"] = rows,
                    ["note"] = rows == 0
                        ? "PIX computes title memory usage from MemoryUsageSamples (Xbox title memory samples), which this PC capture does not hold. Not a zero or an empty series."
                        : "MemoryUsageSamples has rows but no fixture with them exists; the series is not implemented.",
                };
            }
        }

        var result = page.Apply(points, p => new JsonObject { ["timeNs"] = p.TimeNs, ["value"] = p.Value, ["sourceId"] = p.SourceId }, "points");
        // PIX's range aggregate keeps the points timed inside the window (a device series' first point can precede the start).
        var agg = MetricSeries.Summarise(points.Where(p => p.TimeNs >= begin && p.TimeNs <= end), positiveOnly);
        result["state"] = "computed";
        result["series"] = series;
        result["window"] = window;
        result["aggregate"] = new JsonObject
        {
            ["count"] = agg.Count, ["min"] = agg.Min, ["max"] = agg.Max, ["sum"] = agg.Sum, ["average"] = agg.Average,
            ["basis"] = (positiveOnly ? "points above 0" : "points") + " timed inside the window",
        };
        if (recording != null) result["recording"] = recording;
        result["rule"] = rule;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "pix-cli derivation reproducing PixStorage's native series (PIX 2610.28 P3SQuery*Values; aggregate = P3SQuery*Range = MCP tc_query_metric_value). Times in ns (capture timebase); " +
                         "sourceId = PIX's (memory / counter: the event or sample instance id, else 0). Default window = PIX MCP's: reliable start to min(last event, stop).";
        return result;
    }

    private static JsonObject Series(string metric, string type, string name, string units) => new()
    {
        ["metric"] = metric,
        ["universalId"] = new JsonObject { ["name"] = name, ["type"] = type },
        ["units"] = units,
    };

    private static JsonObject Unsupported(JsonObject series, string why) => new()
    {
        ["state"] = "unsupported-by-adapter",
        ["series"] = series,
        ["total"] = null,
        ["points"] = null,
        ["note"] = why,
    };

    /// <summary>--begin-ns/--end-ns, else --range reliable (PIX MCP's default: reliable start to min(last event, stop)) or all (capture start to last event).</summary>
    private static (long Begin, long End, JsonObject Json) Window(OperationContext context, TimingDatabase db)
    {
        var f = db.Facts();
        long start = f.GetValueOrDefault(1), reliable = f.GetValueOrDefault(2), last = f.GetValueOrDefault(3), stop = f.TryGetValue(24, out long s) ? s : last;
        long? bn = TimingTrack.GetLong(context, "begin-ns"), en = TimingTrack.GetLong(context, "end-ns");
        long b, e;
        string name;
        if (bn != null || en != null)
        {
            b = bn ?? start;
            e = en ?? last;
            name = "explicit";
        }
        else
        {
            name = context.Args.Get("range") ?? "reliable";
            (b, e) = name switch
            {
                "reliable" => (reliable, Math.Max(reliable, Math.Min(last, stop))),
                "all" => (start, last),
                _ => throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--range must be reliable or all."),
            };
        }
        if (e < b) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns must be >= --begin-ns.");
        return (b, e, new JsonObject { ["name"] = name, ["beginNs"] = b, ["endNs"] = e });
    }
}
