using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.11 PIX event pivot columns: per PIX event and thread / process (CPU) or API queue / process
/// (GPU): count, inclusive and exclusive duration, inclusive and exclusive execution and stall
/// (CPU), and the parent paths it ran under.
/// </summary>
internal sealed class TimingEventPivotOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.event-pivot",
        "PIX event pivot: per event × --group-by thread | process | none (CPU) or queue | process | none (GPU): count, inclusive / exclusive duration, CPU inclusive / exclusive execution and stall, " +
        "and the parent paths (outer PIX events) with counts. Executions fully inside the window. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("side", "string", false, "cpu | gpu.", "cpu"),
            new ParameterSpec("group-by", "string", false, "cpu: thread | process | none; gpu: queue | process | none.", "thread (cpu), queue (gpu)"),
            new ParameterSpec("event-id", "int", false, "Only this PIX event (timing.events eventId)."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on event name."),
            new ParameterSpec("sort", "string", false, "inclusive | exclusive | name.", "inclusive"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.11" });

    private sealed class Exec
    {
        public long Begin, End, Level, Owner, EventId;
        public long? Execution, Stall;
        public long ChildDuration, ChildExecution, ChildStall;
        public bool ChildTimesComplete = true;
        public string? Path;
    }

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string side = context.Args.Get("side") ?? "cpu";
        if (side is not ("cpu" or "gpu")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--side must be cpu or gpu.");
        string groupBy = context.Args.Get("group-by") ?? (side == "cpu" ? "thread" : "queue");
        if (!(side == "cpu" ? groupBy is "thread" or "process" or "none" : groupBy is "queue" or "process" or "none"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, side == "cpu" ? "--group-by must be thread, process or none for --side cpu." : "--group-by must be queue, process or none for --side gpu.");
        string sort = context.Args.Get("sort") ?? "inclusive";
        if (sort is not ("inclusive" or "exclusive" or "name")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--sort must be inclusive, exclusive or name.");
        long? onlyEvent = TimingTrack.GetLong(context, "event-id");

        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, side == "cpu" ? "PixCpuExecution (virtual), PixCpuExecutionTimes (virtual), PixEventInfo, Threads" : "PixGpuExecution (virtual), PixEventInfo, ApiCommandQueue");
        var sw = Stopwatch.StartNew();
        var (begin, end, window) = TimingTrack.Window(context, db);
        var names = PixEventStacks.EventNames(db);

        // Executions fully inside the window (as timing.events / timing.executions count them).
        string sql = side == "cpu"
            ? "select e.BeginTimestamp b, e.EndTimestamp en, e.Level l, t.ProcThreadId o, e.EventId ev from PixCpuExecution e join Threads t on t.Id = e.ThreadRowId where e.BeginTimestamp >= $b and e.EndTimestamp <= $e"
            : "select BeginTimestamp b, EndTimestamp en, Level l, ApiCommandQueueId o, EventId ev from PixGpuExecution where BeginTimestamp >= $b and EndTimestamp <= $e";
        var execs = db.Rows(sql, ("$b", begin), ("$e", end)).Select(r => new Exec
        {
            Begin = TimingCommon.L(r["b"]), End = TimingCommon.L(r["en"]), Level = TimingCommon.L(r["l"]), Owner = TimingCommon.L(r["o"]), EventId = TimingCommon.L(r["ev"]),
        }).ToList();

        if (side == "cpu")
        {
            // PixCpuExecutionTimes: PIX's inclusive execution / stall per execution, keyed by (event, begin, end).
            var times = new Dictionary<(long, long, long), Queue<(long Exec, long Stall)>>();
            foreach (var r in db.Rows("select EventId ev, BeginTimestamp b, EndTimestamp e, Execution x, Stall s from PixCpuExecutionTimes where BeginTimestamp >= $b and EndTimestamp <= $e", ("$b", begin), ("$e", end)))
            {
                var k = (TimingCommon.L(r["ev"]), TimingCommon.L(r["b"]), TimingCommon.L(r["e"]));
                if (!times.TryGetValue(k, out var q)) times[k] = q = new Queue<(long, long)>();
                q.Enqueue((TimingCommon.L(r["x"]), TimingCommon.L(r["s"])));
            }
            foreach (var e in execs)
                if (times.TryGetValue((e.EventId, e.Begin, e.End), out var q) && q.Count > 0) { var (x, s) = q.Dequeue(); e.Execution = x; e.Stall = s; }
        }

        // Children: level + 1 on the same thread / queue, overlapping the parent (PIX's pivot rule); parent path from the levels below.
        foreach (var g in execs.GroupBy(e => e.Owner))
        {
            var byLevel = g.GroupBy(e => e.Level).ToDictionary(x => x.Key, x => x.OrderBy(e => e.Begin).ToList());
            foreach (var (level, levelList) in byLevel.OrderBy(kv => kv.Key))
            {
                if (byLevel.TryGetValue(level - 1, out var parents))
                {
                    int pi = 0;
                    foreach (var c in levelList)
                    {
                        while (pi < parents.Count && parents[pi].End < c.Begin) pi++;
                        if (pi < parents.Count && parents[pi].Begin <= c.End)
                        {
                            var p = parents[pi];
                            p.ChildDuration += c.End - c.Begin;
                            if (c.Execution is long cx && c.Stall is long cs) { p.ChildExecution += cx; p.ChildStall += cs; } else p.ChildTimesComplete = false;
                            c.Path = (p.Path == null ? "" : p.Path + " / ") + (names.GetValueOrDefault(p.EventId) ?? "event " + p.EventId);
                        }
                    }
                }
            }
        }

        var queueNames = side == "gpu" ? db.Rows("select q.Id, s.Value name, p.ProcessId p from ApiCommandQueue q left join Strings s on s.Id = q.NameId left join Processes p on p.Id = q.ProcessId")
            .ToDictionary(r => TimingCommon.L(r["Id"]), r => (Name: r["name"] as string, Pid: r["p"] is null ? (long?)null : TimingCommon.L(r["p"]))) : null;
        var threadNames = side == "cpu" ? TimingTrack.ThreadNames(db) : null;
        long? OwnerPid(long owner) => side == "cpu" ? TimingTrack.Pid(owner) : queueNames!.GetValueOrDefault(owner).Pid;

        var filtered = execs.Where(e => onlyEvent == null || e.EventId == onlyEvent);
        if (context.Args.Get("name-contains") is { } nc) filtered = filtered.Where(e => (names.GetValueOrDefault(e.EventId) ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
        var rows = filtered.GroupBy(e => (e.EventId, Group: groupBy switch { "thread" or "queue" => e.Owner, "process" => OwnerPid(e.Owner) ?? -1, _ => 0L }))
            .Select(g =>
            {
                var l = g.ToList();
                var o = new JsonObject
                {
                    ["eventId"] = g.Key.EventId,
                    ["name"] = names.GetValueOrDefault(g.Key.EventId),
                };
                if (groupBy is "thread") o["thread"] = new JsonObject { ["procThreadId"] = g.Key.Group, ["pid"] = TimingTrack.Pid(g.Key.Group), ["tid"] = TimingTrack.Tid(g.Key.Group), ["name"] = threadNames!.GetValueOrDefault(g.Key.Group) };
                if (groupBy is "queue") o["queue"] = new JsonObject { ["queueId"] = g.Key.Group, ["name"] = queueNames!.GetValueOrDefault(g.Key.Group).Name, ["pid"] = queueNames!.GetValueOrDefault(g.Key.Group).Pid };
                if (groupBy is "process") o["pid"] = g.Key.Group < 0 ? null : g.Key.Group;
                o["count"] = l.Count;
                o["minLevel"] = l.Min(e => e.Level);
                long incl = l.Sum(e => e.End - e.Begin);
                o["inclusiveNs"] = incl;
                o["exclusiveNs"] = l.Sum(e => e.End - e.Begin - e.ChildDuration);
                if (side == "cpu")
                {
                    bool complete = l.All(e => e.Execution != null && e.ChildTimesComplete);
                    o["inclusiveExecutionNs"] = l.All(e => e.Execution != null) ? l.Sum(e => e.Execution!.Value) : null;
                    o["inclusiveStallNs"] = l.All(e => e.Stall != null) ? l.Sum(e => e.Stall!.Value) : null;
                    o["exclusiveExecutionNs"] = complete ? l.Sum(e => e.Execution!.Value - e.ChildExecution) : null;
                    o["exclusiveStallNs"] = complete ? l.Sum(e => e.Stall!.Value - e.ChildStall) : null;
                }
                o["parentPaths"] = new JsonArray(l.GroupBy(e => e.Path ?? "").OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).Take(10)
                    .Select(x => (JsonNode)new JsonObject { ["path"] = x.Key.Length == 0 ? null : x.Key, ["count"] = x.Count() }).ToArray());
                return o;
            });
        rows = sort switch
        {
            "name" => rows.OrderBy(o => o["name"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(o => o["eventId"]!.GetValue<long>()),
            "exclusive" => rows.OrderByDescending(o => o["exclusiveNs"]!.GetValue<long>()).ThenBy(o => o["eventId"]!.GetValue<long>()),
            _ => rows.OrderByDescending(o => o["inclusiveNs"]!.GetValue<long>()).ThenBy(o => o["eventId"]!.GetValue<long>()),
        };
        var list = rows.ToList();
        // Stable order within equal keys: event id, then group key.
        var result = page.Apply(list, o => o, "events");
        result["side"] = side;
        result["groupBy"] = groupBy;
        result["window"] = window;
        result["executionsInWindow"] = execs.Count;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "PIX facts: executions (PixCpuExecution / PixGpuExecution, fully inside the window) and, for CPU, PIX's inclusive execution / stall per execution (PixCpuExecutionTimes). " +
                         "pix-cli derivation (PIX pivot rule): exclusive = inclusive - the inclusive values of the direct children (level + 1 on the same thread / queue, overlapping the parent). " +
                         "parentPaths: outer PIX events (outermost first, ' / ' separated), null = top level; at most 10 per row. Execution / stall values are null when PixCpuExecutionTimes lacks a row for an execution.";
        return result;
    }
}
