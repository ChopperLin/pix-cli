using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.4 thread lanes: context switches of one thread or core (wait reason, priorities, readying
/// thread, switch callstack ids), or per-thread lane summaries (running / ready time, wait reasons)
/// for one process. Source: PixStorage's ContextSwitch virtual table + ReadyThread + PixThreadCallstack.
/// </summary>
internal sealed class TimingContextSwitchesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.context-switches",
        "Thread lanes: context switches of a thread (--thread/--tid) or core (--core) with wait reason, priorities, readying thread and switch stack ids; --view threads summarises running/ready time and wait reasons per thread of a process. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "switches (needs --thread/--tid or --core) | threads (per-thread lane summary of --pid).", "switches"),
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            new ParameterSpec("core", "int", false, "Logical core id (switches on that core)."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.4" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "switches";
        if (view is not ("switches" or "threads")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be switches or threads.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "ContextSwitch (virtual), ReadyThread, PixThreadCallstack (virtual), Threads");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
        if (TimingTrack.NotRecorded(recording, view, "Context switches") is { } absent) return absent;
        var (begin, end, window) = TimingTrack.Window(context, db);
        var names = TimingTrack.ThreadNames(db);

        JsonObject result;
        if (view == "threads")
        {
            long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
            var all = ContextSwitches.ForProcess(db, pid, begin, end);
            var ready = ContextSwitches.ReadyInfo(db, all.Select(s => s.ReadyId));
            var threads = all.SelectMany(s => new[] { s.From, s.To }).Where(t => t != 0 && TimingTrack.Pid(t) == pid).Distinct()
                .Select(t => (Thread: t, Summary: ContextSwitches.ThreadSummary(t, all.Where(s => s.From == t || s.To == t).ToList(), begin, end, ready)))
                .OrderByDescending(x => x.Summary["runningNs"]!.GetValue<long>()).ThenBy(x => x.Thread).ToList();
            result = page.Apply(threads, x =>
            {
                var o = new JsonObject
                {
                    ["procThreadId"] = x.Thread,
                    ["pid"] = TimingTrack.Pid(x.Thread),
                    ["tid"] = TimingTrack.Tid(x.Thread),
                    ["name"] = names.TryGetValue(x.Thread, out var n) ? n : null,
                };
                foreach (var kv in x.Summary) o[kv.Key] = kv.Value?.DeepClone();
                return o;
            }, "threads");
            result["pid"] = pid;
            result["switchesInWindow"] = all.Count;
        }
        else
        {
            var thread = TimingTrack.ResolveThread(context, db);
            long? core = TimingTrack.GetLong(context, "core");
            if ((thread == null) == (core == null))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view switches needs exactly one of --thread/--tid or --core.",
                    PixCliException.RecoveryAction("describe_operation", "Run `pix-cli describe timing.context-switches`."));
            var all = thread != null ? ContextSwitches.ForThread(db, thread.ProcThreadId, begin, end) : ContextSwitches.ForCore(db, core!.Value, begin, end);
            result = TimingPaging.ApplyBatch(page, all, slice => ContextSwitches.Decorate(db, slice, names), "switches");
            if (thread != null)
            {
                result["thread"] = thread.ToJson();
                result["summary"] = ContextSwitches.ThreadSummary(thread.ProcThreadId, all, begin, end, ContextSwitches.ReadyInfo(db, all.Select(s => s.ReadyId)));
            }
            else
            {
                result["core"] = core;
                result["summary"] = new JsonObject
                {
                    ["switches"] = all.Count,
                    ["distinctThreads"] = all.SelectMany(s => new[] { s.From, s.To }).Where(t => t != 0).Distinct().Count(),
                    ["idleNs"] = IdleNs(all, begin, end),
                };
            }
        }
        result["state"] = "recorded";
        result["recording"] = recording;
        result["switchStacks"] = TimingTrack.SwitchStacksRecording(db);
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Switches with timestamp in the window, ordered by (timestamp, instanceId). instanceId is the ContextSwitch rowid (= PIX MCP instanceId). " +
                         "Thread 0 is the idle thread. toStackId: stack recorded at the switch (incoming thread); fromStackId: the outgoing thread's stack at its next switch-in; null = no stack recorded. " +
                         "Summary runningNs counts switch-in..switch-out intervals clipped to the window (a window opening with a switch-out runs from its begin; with --range all that leading interval is unknown and not counted).";
        return result;
    }

    /// <summary>Time on a core where the idle thread (procThreadId 0) was switched in, clipped to the window.</summary>
    private static long? IdleNs(IReadOnlyList<ContextSwitches.Switch> s, long begin, long end)
    {
        if (begin == long.MinValue || end == long.MaxValue) return null;
        long idle = 0;
        long? since = s.Count > 0 && s[0].From == 0 ? begin : null;
        foreach (var x in s)
        {
            if (x.To == 0 && since == null) since = x.Timestamp;
            else if (x.From == 0 && since is long t) { idle += x.Timestamp - t; since = null; }
        }
        if (since is long open) idle += end - open;
        return idle;
    }
}
