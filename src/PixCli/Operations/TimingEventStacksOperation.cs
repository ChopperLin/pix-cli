using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.12 event attribution ("PIX Event Stack" column): the CPU PIX events enclosing each CPU sample,
/// context switch or CPU memory event of one thread, or arbitrary timestamps on it.
/// </summary>
internal sealed class TimingEventStacksOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.event-stacks",
        "PIX event stack (enclosing CPU PIX events, outermost first) of each --for samples | switches | memory | timestamps item of one thread (--thread/--tid). " +
        "Samples also carry PIX's own attribution (PixSampleEnclosingEvent) and its agreement with the executions path. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            new ParameterSpec("for", "string", false, "samples | switches (the thread's switch-ins and switch-outs) | memory (CPU memory events on the thread) | timestamps (--at).", "samples"),
            new ParameterSpec("at", "string", false, "timestamps: comma-separated ns values."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.12" });

    private sealed record Item(string Kind, long? Id, long Timestamp, JsonObject? Extra);

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string what = context.Args.Get("for") ?? "samples";
        if (what is not ("samples" or "switches" or "memory" or "timestamps")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--for must be samples, switches, memory or timestamps.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "PixCpuExecution (virtual), PixSampleEnclosingEvent (virtual), CpuSample, ContextSwitch (virtual), CpuMemoryEvent (virtual), Threads");
        var sw = Stopwatch.StartNew();
        var thread = TimingTrack.ResolveThread(context, db)
            ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--thread or --tid is required (PIX event stacks are per thread).",
                PixCliException.RecoveryAction("list_threads", "Run timing.info for the threads with PIX events."));
        var (begin, end, window) = TimingTrack.Window(context, db);
        long ptid = thread.ProcThreadId;

        List<Item> items;
        JsonObject? recording = null;
        switch (what)
        {
            case "samples":
                recording = CpuSamples.Recording(db);
                if (TimingTrack.NotRecorded(recording, "items", "CPU samples") is { } a1) return a1;
                items = CpuSamples.Query(db, new CpuSamples.Scope(thread, null, new JsonObject()), begin, end)
                    .Select(s => new Item("sample", null, s.Timestamp, new JsonObject { ["core"] = s.Core })).ToList();
                break;
            case "switches":
                recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
                if (TimingTrack.NotRecorded(recording, "items", "Context switches") is { } a2) return a2;
                items = ContextSwitches.ForThread(db, ptid, begin, end)
                    .Select(s => new Item(s.To == ptid ? "switch-in" : "switch-out", s.InstanceId, s.Timestamp, new JsonObject { ["core"] = s.Core })).ToList();
                break;
            case "memory":
                recording = TimingTrack.Recording(db, "CaptureVirtualAllocEvents", "CaptureHeapAllocEvents");
                if (TimingTrack.NotRecorded(recording, "items", "CPU memory allocation events") is { } a3) return a3;
                items = db.Rows("select rowid id, Timestamp t, AllocatorId a, IsFree f, Size n from CpuMemoryEvent where +OSProcessId = $p and +OSThreadId = $t and +Timestamp >= $b and +Timestamp <= $e order by Timestamp, id",
                        ("$p", thread.Pid), ("$t", thread.Tid), ("$b", begin), ("$e", end))
                    .Select(r => new Item(TimingCommon.L(r["f"]) != 0 ? "free" : "alloc", TimingCommon.L(r["id"]), TimingCommon.L(r["t"]), new JsonObject
                    {
                        ["procAllocatorId"] = TimingTrack.Pack(thread.Pid, TimingCommon.L(r["a"])),
                        ["allocatorKind"] = TimingMemoryOperation.KindName(TimingCommon.L(r["a"])),
                        ["size"] = TimingCommon.L(r["n"]),
                    })).ToList();
                break;
            default:
                string at = context.Args.Get("at") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--for timestamps needs --at <ns,ns,...>.");
                items = at.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x =>
                        long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v
                        : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--at value '{x}' is not an integer."))
                    .Where(t => t >= begin && t <= end).Distinct().OrderBy(t => t).Select(t => new Item("timestamp", null, t, null)).ToList();
                break;
        }

        long lo = items.Count == 0 ? 0 : items.Min(i => i.Timestamp), hi = items.Count == 0 ? 0 : items.Max(i => i.Timestamp);
        var stacks = PixEventStacks.Load(db, new[] { ptid }, lo, hi);
        Dictionary<long, List<PixEventStacks.Frame>>? pix = null;
        if (what == "samples" && items.Count > 0)
            pix = PixEventStacks.SampleEnclosingEvents(db, ptid, lo, hi, stacks.Names);

        long withStack = 0, agree = 0, disagree = 0;
        var computed = items.Select(i =>
        {
            var st = stacks.At(ptid, i.Timestamp);
            if (st.Count > 0) withStack++;
            bool? equal = null;
            if (pix != null)
            {
                var p = pix.GetValueOrDefault(i.Timestamp) ?? new List<PixEventStacks.Frame>();
                equal = p.Count == st.Count && p.Zip(st).All(z => z.First.Level == z.Second.Level && z.First.EventId == z.Second.EventId && z.First.Begin == z.Second.Begin && z.First.End == z.Second.End);
                if (equal == true) agree++; else disagree++;
            }
            return (Item: i, Stack: st, Equal: equal);
        }).ToList();

        var result = page.Apply(computed, x =>
        {
            var o = new JsonObject
            {
                ["kind"] = x.Item.Kind,
                ["instanceId"] = x.Item.Id,
                ["timestampNs"] = x.Item.Timestamp,
                ["pixEventStack"] = PixEventStacks.ToJson(x.Stack),
                ["path"] = PixEventStacks.Path(x.Stack),
                ["pixAttributionEqual"] = x.Equal,
            };
            if (x.Item.Extra != null) foreach (var kv in x.Item.Extra) o[kv.Key] = kv.Value?.DeepClone();
            return o;
        }, "items");
        result["state"] = recording == null ? "recorded" : recording["state"]!.GetValue<string>() == "unknown" ? "unknown" : "recorded";
        result["thread"] = thread.ToJson();
        result["for"] = what;
        result["window"] = window;
        result["pixEventLevels"] = stacks.Levels(ptid);
        result["withPixEventStack"] = withStack;
        result["pixAttribution"] = pix == null ? null : new JsonObject
        {
            ["source"] = "PixSampleEnclosingEvent (PixStorage virtual table: PIX's own sample attribution)",
            ["equal"] = agree,
            ["different"] = disagree,
        };
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "pixEventStack: CPU PIX events of this thread enclosing the timestamp, outermost first, null = none (PIX GUI rule: per level the execution with the greatest begin <= t whose end >= t, both inclusive; stop at the first level without one). " +
                         "Fact source: PixCpuExecution (= timing.executions); executionRowId is that table's rowid. For samples pixAttributionEqual compares with PIX's own PixSampleEnclosingEvent rows. " +
                         "switches: switch-in / switch-out of this thread at the switch time; memory: alloc / free events issued on this thread (all its process's allocators).";
        return result;
    }
}
