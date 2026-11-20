using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

internal static class TimingCommon
{
    public static readonly ParameterSpec Capture = new("capture", "path", true, "Timing capture (.wpix, SQLite). Opened read-only.");
    public static readonly ParameterSpec Range = new("range", "string", false,
        "reliable (default): [captureFirstReliableTime, captureStopTime] as the PIX blog recommends; all: no time bound.", "reliable");

    public static TimingDatabase Open(OperationContext context, string operation)
    {
        string path = context.Args.Get("capture")
            ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.",
                PixCliException.RecoveryAction("describe_operation", $"Run `pix-cli describe {operation}`."));
        var install = context.AdmittedInstall;
        var capture = CaptureFile.Identify(path);
        context.Provenance["capture"] = capture.ToKey();
        context.Provenance["decoder"] = "PixStorage.dll " + TimingDatabase.ExtensionEntryPoint + " (described by Microsoft, not a supported API)";
        return TimingDatabase.Open(capture, install);
    }

    /// <summary>
    /// Returns the [begin, end] bound: --begin-ns/--end-ns when given ("explicit"), else --range
    /// (reliable, or (long.MinValue, long.MaxValue) for all).
    /// </summary>
    public static (long Begin, long End, string Name) Bound(OperationContext context, TimingDatabase db)
    {
        long? bn = TimingTrack.GetLong(context, "begin-ns"), en = TimingTrack.GetLong(context, "end-ns");
        if (bn != null || en != null)
        {
            if ((en ?? long.MaxValue) < (bn ?? long.MinValue)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns must be >= --begin-ns.");
            return (bn ?? long.MinValue, en ?? long.MaxValue, "explicit");
        }
        string range = context.Args.Get("range") ?? "reliable";
        return range switch
        {
            "reliable" => db.ReliableRange() is var (b, e) ? (b, e, "reliable") : default,
            "all" => (long.MinValue, long.MaxValue, "all"),
            _ => throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--range must be reliable or all."),
        };
    }

    public static long L(object? v) => Convert.ToInt64(v, CultureInfo.InvariantCulture);

    public static JsonObject Stats(long count, long total, long min, long max) => new()
    {
        ["count"] = count,
        ["totalNs"] = count == 0 ? null : total,
        ["avgNs"] = count == 0 ? null : (double)total / count,
        ["minNs"] = count == 0 ? null : min,
        ["maxNs"] = count == 0 ? null : max,
    };
}

/// <summary>T0.1/T0.2: capture facts, processes, threads with PIX events, API queues, counter count.</summary>
internal sealed class TimingInfoOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.info", "Timing capture facts (time range, tick rate, target PID), processes, threads with PIX events, API queues.",
        "atom", "none", "timing-sqlite", new[] { TimingCommon.Capture }, new[] { "T0.1", "T0.2" });

    public JsonNode Execute(OperationContext context)
    {
        using var db = TimingCommon.Open(context, Spec.Name);
        var facts = db.Facts();
        var known = new JsonObject();
        foreach (var (id, name) in TimingDatabase.KnownFacts)
            known[name] = facts.TryGetValue(id, out long v) ? v : null;
        var raw = new JsonObject();
        if (context.Detail) foreach (var (id, v) in facts.OrderBy(f => f.Key)) raw[id.ToString(CultureInfo.InvariantCulture)] = v;

        var processes = db.Rows("select p.Id, p.ProcessId, s.Value name, p.StartTimestamp, p.EndTimestamp from Processes p left join Strings s on s.Id = p.ImageNameId order by p.Id");
        long targetPid = facts.TryGetValue(4, out long tp) ? tp : -1;
        var threads = db.Rows(@"select t.Id, t.ProcThreadId, s.Value name, t.PixEventCount, t.MarkerCount, t.ProcessRowId
                                from Threads t left join Strings s on s.Id = t.ThreadNameId
                                where t.PixEventCount > 0 or t.MarkerCount > 0 order by t.PixEventCount desc");
        var queues = db.Rows(@"select q.Id, s.Value name, q.ExecutionCount, q.WorkCount, q.CommandListCount, q.MarkerCount
                               from ApiCommandQueue q left join Strings s on s.Id = q.NameId order by q.Id");

        return new JsonObject
        {
            ["facts"] = known,
            ["factsRaw"] = context.Detail ? raw : null,
            ["timestampUnit"] = facts.TryGetValue(12, out long tps) && tps == 1_000_000_000 ? "ns" : "ticks (see facts.ticksPerSecond)",
            ["targetProcess"] = processes.Where(p => TimingCommon.L(p["ProcessId"]) == targetPid)
                .Select(p => (JsonNode)new JsonObject { ["pid"] = targetPid, ["image"] = TimingDatabase.ToJson(p["name"]) }).FirstOrDefault(),
            ["processCount"] = processes.Count,
            ["threadCount"] = db.Scalar<long>("select count(*) from Threads"),
            ["coreCount"] = db.Scalar<long>("select count(*) from Cores"),
            ["physicalCoreCount"] = db.Scalar<long>("select count(*) from PhysicalCores"),
            ["inventory"] = "Process, thread and core lists: timing.inventory --view processes | threads | cores.",
            ["health"] = TimingHealth.Summary(db),
            ["pixEventThreads"] = new JsonArray(threads.Select(t =>
            {
                long packed = TimingCommon.L(t["ProcThreadId"]);
                return (JsonNode)new JsonObject
                {
                    ["threadRowId"] = TimingCommon.L(t["Id"]),
                    ["pid"] = packed >> 32,          // observed packing: (pid << 32) | tid
                    ["tid"] = packed & 0xFFFFFFFF,
                    ["name"] = TimingDatabase.ToJson(t["name"]),
                    ["pixEventCount"] = TimingCommon.L(t["PixEventCount"]),
                };
            }).ToArray()),
            ["apiQueues"] = new JsonArray(queues.Select(q => (JsonNode)new JsonObject
            {
                ["queueId"] = TimingCommon.L(q["Id"]),
                ["name"] = TimingDatabase.ToJson(q["name"]),
                ["executionCount"] = TimingDatabase.ToJson(q["ExecutionCount"]),
                ["commandListCount"] = TimingDatabase.ToJson(q["CommandListCount"]),
            }).ToArray()),
            ["pixEventNames"] = db.Scalar<long>("select count(*) from PixEventInfo"),
            ["counters"] = db.Scalar<long>("select count(*) from PixCounterInfo"),
        };
    }
}

/// <summary>T1.1/T1.2: PIX event statistics per name, CPU and GPU, within the selected range.</summary>
internal sealed class TimingEventsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.events",
        "Per PIX event name: CPU and GPU execution count/total/avg/min/max (ns), CPU execution vs stall, nesting level. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            TimingCommon.Range,
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on event name."),
            TimingTrack.BeginNs,
            TimingTrack.EndNs,
            new ParameterSpec("sort", "string", false, "name | cpu-total | gpu-total (descending totals).", "name"),
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "T1.1", "T1.2" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        var (begin, end, rangeName) = TimingCommon.Bound(context, db);
        var p = new[] { ("$b", (object?)begin), ("$e", (object?)end) };

        var info = db.Rows(@"select e.Id, s.Value name, e.Count, e.GpuCount, e.MinCpuLevel, e.MinGpuLevel
                             from PixEventInfo e join Strings s on s.Id = e.NameId");
        var cpu = db.Rows(@"select EventId, count(*) n, sum(EndTimestamp - BeginTimestamp) total,
                                   min(EndTimestamp - BeginTimestamp) mn, max(EndTimestamp - BeginTimestamp) mx
                            from PixCpuExecution where BeginTimestamp >= $b and EndTimestamp <= $e group by EventId", p)
            .ToDictionary(r => TimingCommon.L(r["EventId"]));
        var cpuTimes = db.Rows(@"select EventId, sum(Execution) exec, sum(Stall) stall
                                 from PixCpuExecutionTimes where BeginTimestamp >= $b and EndTimestamp <= $e group by EventId", p)
            .ToDictionary(r => TimingCommon.L(r["EventId"]));
        var gpu = db.Rows(@"select EventId, ApiCommandQueueId q, count(*) n, sum(EndTimestamp - BeginTimestamp) total,
                                   min(EndTimestamp - BeginTimestamp) mn, max(EndTimestamp - BeginTimestamp) mx
                            from PixGpuExecution where BeginTimestamp >= $b and EndTimestamp <= $e group by EventId, ApiCommandQueueId", p)
            .GroupBy(r => TimingCommon.L(r["EventId"])).ToDictionary(g => g.Key, g => g.ToList());
        var queueNames = db.Rows("select q.Id, s.Value name from ApiCommandQueue q left join Strings s on s.Id = q.NameId")
            .ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);

        const long NoLevel = int.MaxValue; // PIX uses 2147483647 for "never at this side"
        var items = info.Select(e =>
        {
            long id = TimingCommon.L(e["Id"]);
            var o = new JsonObject
            {
                ["eventId"] = id,
                ["name"] = TimingDatabase.ToJson(e["name"]),
                ["cpuLevel"] = TimingCommon.L(e["MinCpuLevel"]) == NoLevel ? null : TimingCommon.L(e["MinCpuLevel"]),
                ["gpuLevel"] = TimingCommon.L(e["MinGpuLevel"]) == NoLevel ? null : TimingCommon.L(e["MinGpuLevel"]),
            };
            if (cpu.TryGetValue(id, out var c))
            {
                var s = TimingCommon.Stats(TimingCommon.L(c["n"]), TimingCommon.L(c["total"]), TimingCommon.L(c["mn"]), TimingCommon.L(c["mx"]));
                if (cpuTimes.TryGetValue(id, out var t))
                {
                    s["executionNs"] = TimingCommon.L(t["exec"]);
                    s["stallNs"] = TimingCommon.L(t["stall"]);
                }
                o["cpu"] = s;
            }
            else o["cpu"] = null;
            if (gpu.TryGetValue(id, out var g))
            {
                o["gpu"] = new JsonArray(g.Select(r =>
                {
                    long q = TimingCommon.L(r["q"]);
                    var s = TimingCommon.Stats(TimingCommon.L(r["n"]), TimingCommon.L(r["total"]), TimingCommon.L(r["mn"]), TimingCommon.L(r["mx"]));
                    s["queueId"] = q;
                    s["queue"] = queueNames.TryGetValue(q, out var qn) ? qn : null;
                    return (JsonNode)s;
                }).ToArray());
            }
            else o["gpu"] = null;
            return o;
        });

        if (context.Args.Get("name-contains") is { } nc)
            items = items.Where(o => (o["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));

        string sort = context.Args.Get("sort") ?? "name";
        static long CpuTotal(JsonObject o) => o["cpu"]?["totalNs"]?.GetValue<long>() ?? -1;
        static long GpuTotal(JsonObject o) => o["gpu"] is JsonArray a ? a.Sum(x => x!["totalNs"]?.GetValue<long>() ?? 0) : -1;
        items = sort switch
        {
            "name" => items.OrderBy(o => o["name"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(o => o["eventId"]!.GetValue<long>()),
            "cpu-total" => items.OrderByDescending(CpuTotal).ThenBy(o => o["eventId"]!.GetValue<long>()),
            "gpu-total" => items.OrderByDescending(GpuTotal).ThenBy(o => o["eventId"]!.GetValue<long>()),
            _ => throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--sort must be name, cpu-total or gpu-total."),
        };

        var result = page.Apply(items.ToList(), o => o, "events");
        result["range"] = new JsonObject { ["name"] = rangeName, ["beginNs"] = rangeName == "all" || begin == long.MinValue ? null : begin, ["endNs"] = rangeName == "all" || end == long.MaxValue ? null : end };
        result["note"] = "Statistics count executions fully inside the range. cpu/gpu null = no execution of that kind in range.";
        return result;
    }
}

/// <summary>T1.1/T1.2: individual executions of one PIX event, in time order.</summary>
internal sealed class TimingExecutionsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.executions",
        "Individual CPU or GPU executions of one PIX event (begin/end/duration ns, level, thread or queue), time-ordered. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("event-id", "int", true, "eventId from timing.events."),
            new ParameterSpec("side", "string", true, "cpu or gpu."),
            TimingCommon.Range,
            TimingTrack.BeginNs,
            TimingTrack.EndNs,
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "T1.1", "T1.2" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        long eventId = context.GetInt("event-id", -1, 0, int.MaxValue);
        if (eventId < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--event-id is required.");
        string side = context.Args.Get("side") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--side is required (cpu or gpu).");
        if (side is not ("cpu" or "gpu")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--side must be cpu or gpu.");

        using var db = TimingCommon.Open(context, Spec.Name);
        var name = db.Rows("select s.Value name from PixEventInfo e join Strings s on s.Id = e.NameId where e.Id = $id", ("$id", eventId));
        if (name.Count == 0)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No PIX event with eventId {eventId}.",
                PixCliException.RecoveryAction("list_events", "Run timing.events to list eventIds."));
        var (begin, end, rangeName) = TimingCommon.Bound(context, db);

        string sql = side == "cpu"
            ? @"select rowid id, BeginTimestamp b, EndTimestamp e, Level lvl, ThreadRowId owner from PixCpuExecution
                where EventId = $id and BeginTimestamp >= $b and EndTimestamp <= $e order by BeginTimestamp, Level"
            : @"select rowid id, BeginTimestamp b, EndTimestamp e, Level lvl, ApiCommandQueueId owner from PixGpuExecution
                where EventId = $id and BeginTimestamp >= $b and EndTimestamp <= $e order by BeginTimestamp, Level";
        var rows = db.Rows(sql, ("$id", eventId), ("$b", begin), ("$e", end));

        var result = page.Apply(rows, r => new JsonObject
        {
            ["executionRowId"] = TimingCommon.L(r["id"]),
            ["beginNs"] = TimingCommon.L(r["b"]),
            ["endNs"] = TimingCommon.L(r["e"]),
            ["durationNs"] = TimingCommon.L(r["e"]) - TimingCommon.L(r["b"]),
            ["level"] = TimingCommon.L(r["lvl"]),
            [side == "cpu" ? "threadRowId" : "queueId"] = TimingCommon.L(r["owner"]),
        }, "executions");
        result["event"] = new JsonObject { ["eventId"] = eventId, ["name"] = TimingDatabase.ToJson(name[0]["name"]), ["side"] = side };
        result["range"] = rangeName;
        return result;
    }
}

/// <summary>T1.3: counter catalog, or the samples of one counter.</summary>
internal sealed class TimingCountersOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.counters",
        "Counter catalog (id, name, group, units, description); with --counter-id, that counter's samples in time order. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("counter-id", "int", false, "Counter id from the catalog. Ids differ between captures; never hardcode them."),
            new ParameterSpec("name-contains", "string", false, "Catalog filter on counter name."),
            TimingCommon.Range,
            TimingTrack.BeginNs,
            TimingTrack.EndNs,
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "T1.3" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);

        if (context.Args.Get("counter-id") is null)
        {
            var catalog = db.Rows(@"select c.Id, n.Value name, g.Value grp, u.Value units, d.Value description, c.MinValue, c.MaxValue
                                    from PixCounterInfo c
                                    left join Strings n on n.Id = c.NameId
                                    left join PixCounterGroup pg on pg.Id = c.GroupId
                                    left join Strings g on g.Id = pg.NameId
                                    left join Strings u on u.Id = c.UnitsId
                                    left join Strings d on d.Id = c.DescriptionId
                                    order by c.Id");
            if (context.Args.Get("name-contains") is { } nc)
                catalog = catalog.Where(r => (r["name"] as string ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)).ToList();
            return page.Apply(catalog, r => new JsonObject
            {
                ["counterId"] = TimingCommon.L(r["Id"]),
                ["name"] = TimingDatabase.ToJson(r["name"]),
                ["group"] = TimingDatabase.ToJson(r["grp"]),
                ["units"] = TimingDatabase.ToJson(r["units"]),
                ["description"] = context.Detail ? TimingDatabase.ToJson(r["description"]) : null,
            }, "counters");
        }

        long counterId = context.GetInt("counter-id", -1, 0, int.MaxValue);
        var meta = db.Rows(@"select n.Value name, u.Value units from PixCounterInfo c left join Strings n on n.Id = c.NameId
                             left join Strings u on u.Id = c.UnitsId where c.Id = $id", ("$id", counterId));
        if (meta.Count == 0)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No counter with id {counterId}.",
                PixCliException.RecoveryAction("list_counters", "Run timing.counters without --counter-id for the catalog."));
        var (begin, end, rangeName) = TimingCommon.Bound(context, db);
        var samples = db.Rows("select Timestamp t, Value v from PixCounters where CounterId = $id and Timestamp >= $b and Timestamp <= $e order by Timestamp",
            ("$id", counterId), ("$b", begin), ("$e", end));
        var result = page.Apply(samples, r => new JsonObject { ["timestampNs"] = TimingCommon.L(r["t"]), ["value"] = TimingDatabase.ToJson(r["v"]) }, "samples");
        result["counter"] = new JsonObject { ["counterId"] = counterId, ["name"] = TimingDatabase.ToJson(meta[0]["name"]), ["units"] = TimingDatabase.ToJson(meta[0]["units"]) };
        result["range"] = rangeName;
        return result;
    }
}
