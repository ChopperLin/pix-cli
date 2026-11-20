using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T0.4 (and the lists of T0.2): processes, threads and cores of a timing capture, as PIX's lane list
/// shows them. Processes (Processes), threads (Threads with every per-thread count, base priority
/// history ThreadPriorities, affinity history ThreadAffinities), cores (Cores with PhysicalCores
/// EfficiencyClass). Oracle: P3S QueryProcesses / QueryThreads / QueryCoreInfo / QueryPhysicalCoreInfo
/// (tools/probes/timing-p3s-oracle) and MCP tc_query_processes.
/// </summary>
internal sealed class TimingInventoryOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.inventory",
        "Lane list: --view processes (pid, image, lifetime, thread count) | threads (procThreadId, name, lifetime, PIX event / marker / API marker / API object event / context switch / sample counts, max PIX level, base priority and affinity history) | cores (logical core, physical core, efficiency class, switch and sample counts). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "processes | threads | cores.", "processes"),
            new ParameterSpec("pid", "int", false, "threads: only this OS process id."),
            new ParameterSpec("name-contains", "string", false, "processes: image filter; threads: thread-name filter (case-insensitive)."),
            new ParameterSpec("instrumented", "bool", false, "threads: only threads with PIX events, markers or API markers.", "false"),
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "T0.2", "T0.4" });

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "processes";
        if (view is not ("processes" or "threads" or "cores")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be processes, threads or cores.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "Processes, Threads, ThreadPriorities, ThreadAffinities, Cores, PhysicalCores");
        var sw = Stopwatch.StartNew();
        long title = db.Facts().TryGetValue(4, out long tp) ? tp : -1;
        JsonObject result = view switch
        {
            "threads" => Threads(context, db, page),
            "cores" => Cores(db, page),
            _ => Processes(context, db, page, title),
        };
        result["titlePid"] = title < 0 ? null : title;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static JsonObject Processes(OperationContext context, TimingDatabase db, Page page, long title)
    {
        var rows = db.Rows(@"select p.Id, p.ProcessId, s.Value image, p.StartTimestamp, p.EndTimestamp,
                                    (select count(*) from Threads t where t.ProcessRowId = p.Id) threads
                             from Processes p left join Strings s on s.Id = p.ImageNameId order by p.Id");
        if (context.Args.Get("name-contains") is { } nc)
            rows = rows.Where(r => (r["image"] as string ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)).ToList();
        return page.Apply(rows, r => new JsonObject
        {
            ["processRowId"] = TimingCommon.L(r["Id"]),
            ["pid"] = TimingCommon.L(r["ProcessId"]),
            ["image"] = r["image"] as string,
            ["isTitle"] = TimingCommon.L(r["ProcessId"]) == title,
            ["startNs"] = TimingCommon.L(r["StartTimestamp"]),
            ["endNs"] = TimingCommon.L(r["EndTimestamp"]),
            ["threadCount"] = TimingCommon.L(r["threads"]),
        }, "processes");
    }

    private static JsonObject Threads(OperationContext context, TimingDatabase db, Page page)
    {
        long? pid = TimingTrack.GetLong(context, "pid");
        bool instrumented = PixtoolAtoms.GetBool(context, "instrumented", false);
        var rows = db.Rows(@"select t.Id, t.ProcThreadId, s.Value name, t.MaxPixEventLevel, t.StartTimestamp, t.EndTimestamp, t.PixEventCount,
                                    t.ContextSwitchCount, t.SampleCount, t.MarkerCount, t.ApiMarkerCount, t.ApiObjectEventCount
                             from Threads t left join Strings s on s.Id = t.ThreadNameId order by t.Id");
        IEnumerable<Dictionary<string, object?>> q = rows;
        if (pid != null) q = q.Where(r => TimingTrack.Pid(TimingCommon.L(r["ProcThreadId"])) == pid);
        if (instrumented) q = q.Where(r => TimingCommon.L(r["PixEventCount"]) + TimingCommon.L(r["MarkerCount"]) + TimingCommon.L(r["ApiMarkerCount"]) > 0);
        if (context.Args.Get("name-contains") is { } nc) q = q.Where(r => (r["name"] as string ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
        var list = q.ToList();

        // Only the page's histories are read.
        var slice = list.Skip(page.Offset).Take(page.Limit).Select(r => TimingCommon.L(r["Id"])).ToList();
        var prio = slice.Count == 0 ? new() : db.Rows($"select ThreadRowId, Timestamp, BasePriority from ThreadPriorities where ThreadRowId in ({TimingTrack.InList(slice)}) order by ThreadRowId, Timestamp, Id")
            .GroupBy(r => TimingCommon.L(r["ThreadRowId"])).ToDictionary(g => g.Key, g => g.ToList());
        var aff = slice.Count == 0 ? new() : db.Rows($"select ThreadRowId, Timestamp, AffinityMask, AffinityGroup from ThreadAffinities where ThreadRowId in ({TimingTrack.InList(slice)}) order by ThreadRowId, Timestamp, Id")
            .GroupBy(r => TimingCommon.L(r["ThreadRowId"])).ToDictionary(g => g.Key, g => g.ToList());

        var result = page.Apply(list, r =>
        {
            long id = TimingCommon.L(r["Id"]), packed = TimingCommon.L(r["ProcThreadId"]);
            return new JsonObject
            {
                ["threadRowId"] = id,
                ["procThreadId"] = packed,
                ["pid"] = TimingTrack.Pid(packed),
                ["tid"] = TimingTrack.Tid(packed),
                ["name"] = r["name"] is string { Length: > 0 } n ? n : null,
                ["startNs"] = TimingCommon.L(r["StartTimestamp"]),
                ["endNs"] = TimingCommon.L(r["EndTimestamp"]),
                ["maxPixEventLevel"] = TimingCommon.L(r["MaxPixEventLevel"]),
                ["pixEventCount"] = TimingCommon.L(r["PixEventCount"]),
                ["pixMarkerCount"] = TimingCommon.L(r["MarkerCount"]),
                ["apiMarkerCount"] = TimingCommon.L(r["ApiMarkerCount"]),
                ["apiObjectEventCount"] = TimingCommon.L(r["ApiObjectEventCount"]),
                ["contextSwitchCount"] = TimingCommon.L(r["ContextSwitchCount"]),
                ["sampleCount"] = TimingCommon.L(r["SampleCount"]),
                ["basePriority"] = prio.TryGetValue(id, out var p) ? new JsonArray(p.Select(x => (JsonNode)new JsonObject
                {
                    ["timestampNs"] = TimingCommon.L(x["Timestamp"]),
                    ["priority"] = TimingCommon.L(x["BasePriority"]),
                }).ToArray()) : null,
                ["affinity"] = aff.TryGetValue(id, out var a) ? new JsonArray(a.Select(x => (JsonNode)new JsonObject
                {
                    ["timestampNs"] = TimingCommon.L(x["Timestamp"]),
                    ["mask"] = TimingTrack.Hex(TimingCommon.L(x["AffinityMask"])),
                    ["group"] = TimingCommon.L(x["AffinityGroup"]),
                }).ToArray()) : null,
            };
        }, "threads");
        result["pid"] = pid;
        result["note"] = "contextSwitchCount counts switch-ins and switch-outs. basePriority / affinity are PIX's history (one entry per change); null = no history row for the thread.";
        return result;
    }

    private static JsonObject Cores(TimingDatabase db, Page page)
    {
        var rows = db.Rows(@"select c.Id, c.ContextSwitchCount, c.MaxPixEventLevel, c.SampleCount, c.PhysicalCoreId, p.EfficiencyClass, t.ProcThreadId startThread
                             from Cores c left join PhysicalCores p on p.Id = c.PhysicalCoreId left join Threads t on t.Id = c.StartingThreadId order by c.Id");
        var classes = rows.Where(r => r["EfficiencyClass"] != null).Select(r => TimingCommon.L(r["EfficiencyClass"])).Distinct().OrderBy(x => x).ToList();
        var result = page.Apply(rows, r => new JsonObject
        {
            ["core"] = TimingCommon.L(r["Id"]),
            ["physicalCore"] = r["PhysicalCoreId"] == null ? null : TimingCommon.L(r["PhysicalCoreId"]),
            ["efficiencyClass"] = r["EfficiencyClass"] == null ? null : TimingCommon.L(r["EfficiencyClass"]),
            ["contextSwitchCount"] = TimingCommon.L(r["ContextSwitchCount"]),
            ["sampleCount"] = TimingCommon.L(r["SampleCount"]),
            ["maxPixEventLevel"] = TimingCommon.L(r["MaxPixEventLevel"]),
            ["startingProcThreadId"] = r["startThread"] == null ? null : TimingCommon.L(r["startThread"]),
        }, "cores");
        result["physicalCores"] = db.Scalar<long>("select count(*) from PhysicalCores");
        result["efficiencyClasses"] = new JsonArray(classes.Select(c => (JsonNode)c).ToArray());
        result["note"] = "efficiencyClass is Windows' PROCESSOR_RELATIONSHIP.EfficiencyClass (higher = more performant; one class = homogeneous CPU). The thread running at capture start is startingProcThreadId.";
        return result;
    }
}
