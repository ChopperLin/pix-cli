using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.8 wait analysis (thread stalls sublane, Context Switches pivot "Call Stacks by Type",
/// Context Switch Stack Tree): stall intervals of a thread from its switch-out to its next
/// switch-in, with the switch-out wait reason, the readying thread and the stack it blocked in.
/// </summary>
internal sealed class TimingWaitsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.waits",
        "Wait analysis of a thread (--thread/--tid) or all threads of --pid: --view stalls (switch-out → next switch-in: wait reason, duration split into waiting and ready, readying thread, blocked stack id), " +
        "reasons (per wait reason and readying thread totals) or stack-tree (blocked call stacks, top-down, weighted by stalls and stall ns). Stalls are keyed by the switch-in in the window. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "stalls | reasons | stack-tree.", "stalls"),
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            new ParameterSpec("min-ns", "int", false, "Only stalls at least this long.", "0"),
            new ParameterSpec("stacks", "bool", false, "stalls: decode the blocked stack (frames leaf first).", "false"),
            new ParameterSpec("ambiguous-stacks", "string", false, "Switch-ins whose (thread, time) carries two recorded stacks: none (no blocked stack, as PIX's GUI aggregation files them) | first (as timing.context-switches reports it).", "none"),
            CallGraphParams.Frames,
            new ParameterSpec("max-depth", "int", false, "stack-tree: deepest level listed.", "64"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.8" });

    internal sealed record Stall(long Thread, ContextSwitches.Switch? Out, ContextSwitches.Switch In, ContextSwitches.Ready? Ready, long? StackId, bool AmbiguousStack);

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "stalls";
        if (view is not ("stalls" or "reasons" or "stack-tree")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be stalls, reasons or stack-tree.");
        long minNs = TimingTrack.GetLong(context, "min-ns") ?? 0;
        bool decode = PixtoolAtoms.GetBool(context, "stacks", false);
        string framesMode = SampleStacks.FramesParam(context);
        int maxDepth = context.GetInt("max-depth", 64, 1, 4096);
        string ambiguousMode = SampleStacks.AmbiguousParamValue(context);

        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "ContextSwitch (virtual), ReadyThread, PixThreadCallstack (virtual), Stacks, Threads");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
        if (TimingTrack.NotRecorded(recording, view == "stack-tree" ? "nodes" : view, "Context switches") is { } absent) return absent;
        var (begin, end, window) = TimingTrack.Window(context, db);
        var names = TimingTrack.ThreadNames(db);
        var thread = TimingTrack.ResolveThread(context, db);
        long pid = thread?.Pid ?? TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
        var threads = thread != null ? new List<long> { thread.ProcThreadId }
            : ContextSwitches.ForProcess(db, pid, begin, end).SelectMany(s => new[] { s.From, s.To }).Where(t => t != 0 && TimingTrack.Pid(t) == pid).Distinct().OrderBy(t => t).ToList();

        var stalls = new List<Stall>();
        long openAtEnd = 0;
        foreach (long t in threads)
        {
            var (list, open) = Stalls(db, t, begin, end, ambiguousMode == "first");
            stalls.AddRange(list);
            openAtEnd += open;
        }
        stalls = stalls.Where(s => s.Out == null || s.In.Timestamp - s.Out.Timestamp >= minNs).OrderBy(s => s.In.Timestamp).ThenBy(s => s.In.InstanceId).ToList();

        JsonObject result;
        if (view == "reasons")
        {
            var rows = stalls.Where(s => s.Out != null).GroupBy(s => TimingTrack.WaitReasonName(s.Out!.WaitReason) ?? "value " + s.Out.WaitReason)
                .Select(g => new JsonObject
                {
                    ["waitReason"] = g.Key,
                    ["stalls"] = g.Count(),
                    ["stallNs"] = g.Sum(Duration),
                    ["waitingNs"] = g.Sum(s => Waiting(s) ?? 0),
                    ["readyNs"] = g.Sum(s => ReadyNs(s) ?? 0),
                    ["withReadyInfo"] = g.Count(s => s.Ready != null),
                    ["maxStallNs"] = g.Max(Duration),
                    ["readyingThreads"] = new JsonArray(g.Where(s => s.Ready?.ReadyingProcThreadId != null).GroupBy(s => s.Ready!.ReadyingProcThreadId!.Value)
                        .OrderByDescending(x => x.Count()).ThenBy(x => x.Key).Take(10).Select(x => (JsonNode)new JsonObject
                        {
                            ["procThreadId"] = x.Key,
                            ["pid"] = TimingTrack.Pid(x.Key),
                            ["tid"] = TimingTrack.Tid(x.Key),
                            ["name"] = names.GetValueOrDefault(x.Key),
                            ["stalls"] = x.Count(),
                        }).ToArray()),
                })
                .OrderByDescending(o => o["stallNs"]!.GetValue<long>()).ThenBy(o => o["waitReason"]!.GetValue<string>(), StringComparer.Ordinal).ToList();
            result = page.Apply(rows, o => o, "reasons");
        }
        else if (view == "stack-tree")
        {
            var sym = new TimingSymbolizer(db);
            sym.Prefetch(stalls.Select(s => s.StackId).OfType<long>());
            var tree = new StackTree("stalls", "stallNs");
            long noStack = 0;
            foreach (var s in stalls)
            {
                if (s.StackId is not long sid || sym.Decode(TimingTrack.Pid(s.Thread), sid, s.In.Timestamp) is not { } frames) { noStack++; continue; }
                var path = frames.Where(f => framesMode == "all" || !f.Kernel).Reverse().Select(f => (f.Key, (TimingSymbolizer.Frame?)f)).ToList();
                tree.Add(path, new[] { 1L, s.Out == null ? 0 : Duration(s) });
            }
            result = page.Apply(tree.Flatten(maxDepth, 1, stalls.Count - noStack), o => o, "nodes");
            result["stallsWithoutStack"] = noStack;
            result["symbols"] = sym.CaptureSymbolState();
        }
        else
        {
            var sym = decode ? new TimingSymbolizer(db) : null;
            result = TimingPaging.ApplyBatch(page, stalls, slice =>
            {
                sym?.Prefetch(slice.Select(s => s.StackId).OfType<long>());
                return slice.Select(s =>
                {
                    var o = new JsonObject
                    {
                        ["procThreadId"] = s.Thread,
                        ["tid"] = TimingTrack.Tid(s.Thread),
                        ["switchOutInstanceId"] = s.Out?.InstanceId,
                        ["switchOutNs"] = s.Out?.Timestamp,
                        ["switchInInstanceId"] = s.In.InstanceId,
                        ["switchInNs"] = s.In.Timestamp,
                        ["stallNs"] = s.Out == null ? null : Duration(s),
                        ["waitReason"] = s.Out == null ? null : TimingTrack.WaitReasonName(s.Out.WaitReason) ?? "value " + s.Out.WaitReason.ToString(CultureInfo.InvariantCulture),
                        ["outCore"] = s.Out?.Core,
                        ["inCore"] = s.In.Core,
                        ["readyTimestampNs"] = s.Ready?.Timestamp,
                        ["waitingNs"] = Waiting(s),
                        ["readyNs"] = ReadyNs(s),
                        ["readyingProcThreadId"] = s.Ready?.ReadyingProcThreadId,
                        ["readyingName"] = s.Ready?.ReadyingProcThreadId is long rp ? names.GetValueOrDefault(rp) : null,
                        ["switchedInFrom"] = s.In.From,
                        ["blockedStackId"] = s.StackId,
                        ["blockedStackAmbiguous"] = s.AmbiguousStack,
                    };
                    if (sym != null) o["blockedStack"] = s.StackId is long sid && sym.Decode(TimingTrack.Pid(s.Thread), sid, s.In.Timestamp) is { } f
                        ? new JsonArray(f.Select(x => (JsonNode)x.ToJson()).ToArray()) : null;
                    return o;
                });
            }, "stalls");
        }
        result["state"] = "recorded";
        result["scope"] = thread != null ? new JsonObject { ["kind"] = "thread", ["thread"] = thread.ToJson() } : new JsonObject { ["kind"] = "process", ["pid"] = pid, ["threads"] = threads.Count };
        result["window"] = window;
        result["stallsInWindow"] = stalls.Count;
        result["ambiguousStack"] = stalls.Count(s => s.AmbiguousStack);
        result["ambiguousStacks"] = ambiguousMode;
        result["openAtWindowEnd"] = openAtEnd;
        result["recording"] = recording;
        result["switchStacks"] = TimingTrack.SwitchStacksRecording(db);
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "pix-cli derivation over timing.context-switches facts. A stall runs from the thread's switch-out to its next switch-in; it is listed when that switch-in lies in the window " +
                         "(switch-out may precede the window; null = no earlier switch-out recorded). waitReason is the switch-out's; waitingNs = switch-out → ready, readyNs = ready → switch-in (null without ready info). " +
                         "blockedStackId = the stack PIX records at the switch-in (= timing.context-switches fromStackId of the switch-out): where the thread blocked and resumed. " +
                         "openAtWindowEnd counts threads switched out and not back in by the window end. stack-tree weights: stalls, stallNs. " +
                         "A switch-in whose (thread, time) carries two recorded stacks has no blocked stack by default (--ambiguous-stacks none, PIX's GUI aggregation); ambiguousStack counts them.";
        return result;
    }

    private static long Duration(Stall s) => s.In.Timestamp - s.Out!.Timestamp;
    private static long? Waiting(Stall s) => s.Out != null && s.Ready != null ? s.Ready.Timestamp - s.Out.Timestamp : null;
    private static long? ReadyNs(Stall s) => s.Ready != null ? s.In.Timestamp - s.Ready.Timestamp : null;

    /// <summary>Stalls of one thread whose switch-in lies in [begin, end], and whether it is switched out at the end.</summary>
    internal static (List<Stall> Stalls, long OpenAtEnd) Stalls(TimingDatabase db, long thread, long begin, long end, bool firstOfAmbiguous)
    {
        var all = ContextSwitches.ForThread(db, thread, long.MinValue, end);
        var ins = all.Where(s => s.To == thread && s.From != thread && s.Timestamp >= begin).ToList();
        var ready = ContextSwitches.ReadyInfo(db, ins.Select(s => s.ReadyId));
        var keys = ins.Select(s => (TimingTrack.Tid(thread), s.Timestamp)).ToList();
        var stackIds = ContextSwitches.Stacks(db, keys);
        var ambiguous = ContextSwitches.AmbiguousStacks(db, keys);
        var list = new List<Stall>();
        ContextSwitches.Switch? lastOut = null;
        foreach (var s in all)
        {
            if (s.From == thread && s.To != thread) lastOut = s;
            else if (s.To == thread && s.From != thread)
            {
                if (s.Timestamp >= begin)
                {
                    var key = (TimingTrack.Tid(thread), s.Timestamp);
                    bool amb = ambiguous.Contains(key);
                    list.Add(new Stall(thread, lastOut, s, ready.GetValueOrDefault(s.ReadyId),
                        (!amb || firstOfAmbiguous) && stackIds.TryGetValue(key, out long id) ? id : null, amb));
                }
                lastOut = null;
            }
        }
        return (list, lastOut != null && lastOut.Timestamp >= begin ? 1 : 0);
    }
}

/// <summary>T2.9: CPU utilisation per core (title or all processes) and run time per thread × core (Capture Summary widgets).</summary>
internal sealed class TimingCpuUsageOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.cpu-usage",
        "CPU utilisation over the window from context switches: --view cores (per logical core: run ns of the title process and of all processes, usage %, idle) or threads " +
        "(run ns per thread × core for --pid, default title, plus the non-title and idle totals). Needs a bounded window (default reliable range). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "cores | threads.", "cores"),
            TimingTrack.PidParam,
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.9" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "cores";
        if (view is not ("cores" or "threads")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be cores or threads.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "ContextSwitch (virtual), Cores, PhysicalCores, Threads");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
        if (TimingTrack.NotRecorded(recording, view, "Context switches") is { } absent) return absent;
        var (begin, end, window) = TimingTrack.Window(context, db);
        if (begin == long.MinValue || end == long.MaxValue)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "CPU usage needs a bounded window: use --range reliable (default) or --begin-ns and --end-ns.");
        long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
        long span = end - begin;
        var cores = db.Rows("select c.Id, c.PhysicalCoreId p, pc.EfficiencyClass e from Cores c left join PhysicalCores pc on pc.Id = c.PhysicalCoreId order by c.Id");
        var coreRuns = cores.ToDictionary(c => TimingCommon.L(c["Id"]), c => CoreRuns(db, TimingCommon.L(c["Id"]), begin, end));
        var runs = coreRuns.ToDictionary(kv => kv.Key, kv => kv.Value.ByThread);
        var names = TimingTrack.ThreadNames(db);

        JsonObject result;
        if (view == "cores")
        {
            result = page.Apply(cores, c =>
            {
                long id = TimingCommon.L(c["Id"]);
                var r = runs[id];
                long title = r.Where(kv => kv.Key != 0 && TimingTrack.Pid(kv.Key) == pid).Sum(kv => kv.Value);
                long all = r.Where(kv => kv.Key != 0).Sum(kv => kv.Value);
                return new JsonObject
                {
                    ["core"] = id,
                    ["physicalCoreId"] = c["p"] is null ? null : TimingCommon.L(c["p"]),
                    ["efficiencyClass"] = c["e"] is null ? null : TimingCommon.L(c["e"]),
                    ["processRunNs"] = title,
                    ["processUsagePercent"] = Math.Round(100.0 * title / span, 4),
                    ["allProcessesRunNs"] = all,
                    ["allProcessesUsagePercent"] = Math.Round(100.0 * all / span, 4),
                    ["idleNs"] = r.GetValueOrDefault(0),
                    ["switchesInWindow"] = coreRuns[id].Switches,
                    ["runningAtWindowEnd"] = coreRuns[id].Switches == 0 ? null : new JsonObject
                    {
                        ["procThreadId"] = coreRuns[id].OpenThread,
                        ["sinceLastSwitchNs"] = coreRuns[id].OpenNs,
                    },
                    ["notCountedNs"] = span - r.Values.Sum(),
                };
            }, "cores");
        }
        else
        {
            long overall = runs.Values.Sum(r => r.Values.Sum());
            var threadRows = runs.SelectMany(kv => kv.Value.Select(t => (Core: kv.Key, Thread: t.Key, Ns: t.Value)))
                .Where(x => x.Thread != 0 && TimingTrack.Pid(x.Thread) == pid)
                .GroupBy(x => x.Thread)
                .Select(g => (Thread: g.Key, Total: g.Sum(x => x.Ns), Cores: g.Where(x => x.Ns > 0).OrderBy(x => x.Core).ToList()))
                .OrderByDescending(x => x.Total).ThenBy(x => x.Thread).ToList();
            result = page.Apply(threadRows, x => new JsonObject
            {
                ["procThreadId"] = x.Thread,
                ["tid"] = TimingTrack.Tid(x.Thread),
                ["name"] = names.GetValueOrDefault(x.Thread),
                ["runNs"] = x.Total,
                ["shareOfAllRunPercent"] = overall == 0 ? null : Math.Round(100.0 * x.Total / overall, 4),
                ["cores"] = new JsonArray(x.Cores.Select(c => (JsonNode)new JsonObject
                {
                    ["core"] = c.Core,
                    ["runNs"] = c.Ns,
                    ["usagePercent"] = Math.Round(100.0 * c.Ns / span, 4),
                }).ToArray()),
            }, "threads");
            long nonTitle = runs.Values.Sum(r => r.Where(kv => kv.Key != 0 && TimingTrack.Pid(kv.Key) != pid).Sum(kv => kv.Value));
            result["otherProcessesRunNs"] = nonTitle;
            result["idleRunNs"] = runs.Values.Sum(r => r.GetValueOrDefault(0));
            result["allRunNs"] = overall;
        }
        result["state"] = "recorded";
        result["pid"] = pid;
        result["window"] = window;
        result["windowNs"] = span;
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "pix-cli derivation over timing.context-switches facts, with PIX's Capture Summary definitions and PIX's run accounting (P3SQueryCoreThreadRuns, matched thread for thread): " +
                         "a run is credited when it ends at a switch inside the window, to the incoming thread of the core's previous switch (for the first switch in the window: the last switch before it, else the core's starting thread), " +
                         "clipped to the window start; the run open at the window end counts up to the end except for the idle thread (runningAtWindowEnd shows it; notCountedNs = window - counted runs). " +
                         "usage % = run ns / window ns × 100 (process = threads of --pid, PIX's default visible title process; all processes = every non-idle thread). Thread 0 is the idle thread. " +
                         "shareOfAllRunPercent = PIX's thread usage (run / run of all threads incl. idle).";
        return result;
    }

    internal sealed record Runs(Dictionary<long, long> ByThread, int Switches, long? OpenThread, long OpenNs);

    /// <summary>
    /// Run ns per procThreadId on one core within [begin, end], with PIX's accounting: each switch in
    /// the window ends the run of the previous switch's incoming thread (the last switch before the
    /// window for the first one), clipped to begin; the run open at the window end is not counted.
    /// </summary>
    internal static Runs CoreRuns(TimingDatabase db, long core, long begin, long end)
    {
        var s = ContextSwitches.ForCore(db, core, begin, end);
        var d = new Dictionary<long, long>();
        if (s.Count == 0) return new Runs(d, 0, null, 0);
        // The thread on the core when the window opens: the last earlier switch's incoming thread, else the core's starting thread (Cores.StartingThreadId).
        var prior = db.Rows("select ToProcThreadId t from ContextSwitch where +Core = $c and +Timestamp < $b order by Timestamp desc, rowid desc limit 1", ("$c", core), ("$b", begin));
        if (prior.Count == 0)
            prior = db.Rows("select t.ProcThreadId t from Cores c join Threads t on t.Id = c.StartingThreadId where c.Id = $c", ("$c", core));
        if (prior.Count > 0)
        {
            long t = TimingCommon.L(prior[0]["t"]);
            d[t] = d.GetValueOrDefault(t) + (s[0].Timestamp - begin);
        }
        for (int i = 0; i + 1 < s.Count; i++) d[s[i].To] = d.GetValueOrDefault(s[i].To) + (s[i + 1].Timestamp - s[i].Timestamp);
        // The run open at the window end counts up to the end, except for the idle thread (observed PIX accounting).
        if (s[^1].To != 0) d[s[^1].To] = d.GetValueOrDefault(s[^1].To) + (end - s[^1].Timestamp);
        return new Runs(d, s.Count, s[^1].To, end - s[^1].Timestamp);
    }
}
