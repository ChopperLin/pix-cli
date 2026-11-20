using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.5 "Calculate hot path": the critical path of one CPU PIX event execution, as PIX's timeline computes
/// it (<see cref="HotPath"/>): run blocks across threads with start / end reasons, readying events and
/// contention. Input is a PIX event execution (PixCpuExecution rowid, re-verified on every call) or an
/// explicit (thread, begin, end) window, the three values the GUI passes.
/// </summary>
internal sealed class TimingHotPathOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.hot-path",
        "Critical path (PIX timeline \"Calculate hot path\") of one CPU PIX event execution (--execution, the PixCpuExecution rowid from timing.executions, optionally checked with --event-name) " +
        "or of an explicit window (--thread/--tid + --begin-ns + --end-ns): run blocks across threads with core, start reason (switch-in, contention, first block), end reason (switch-out, readies, last block), " +
        "readying event, readied / contending switch. Re-implementation of PIX's managed HotPath over timing.context-switches facts. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("execution", "int", false, "executionRowId of a CPU execution (timing.executions --side cpu)."),
            new ParameterSpec("event-name", "string", false, "With --execution: the expected PIX event name (fails if the execution belongs to another event)."),
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            new ParameterSpec("begin-ns", "int", false, "Window start (ns) with --thread/--tid instead of --execution."),
            new ParameterSpec("end-ns", "int", false, "Window end (ns) with --thread/--tid instead of --execution."),
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.5" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "PixCpuExecution (virtual), ContextSwitch (virtual), ReadyThread, Threads, CaptureFacts");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
        if (TimingTrack.NotRecorded(recording, "blocks", "Context switches") is { } absent) return absent;

        long? execution = TimingTrack.GetLong(context, "execution");
        long ptid, begin, end;
        JsonObject? exec = null;
        TimingTrack.ThreadRef? thread;
        if (execution != null)
        {
            if (context.Args.Get("thread") != null || context.Args.Get("tid") != null || context.Args.Get("begin-ns") != null || context.Args.Get("end-ns") != null)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass either --execution or --thread/--tid with --begin-ns and --end-ns, not both.");
            var rows = db.Rows(@"select e.rowid id, e.EventId ev, s.Value name, e.BeginTimestamp b, e.EndTimestamp en, e.Level lvl, t.Id trow, t.ProcThreadId p, tn.Value tname
                                 from PixCpuExecution e left join PixEventInfo i on i.Id = e.EventId left join Strings s on s.Id = i.NameId
                                 left join Threads t on t.Id = e.ThreadRowId left join Strings tn on tn.Id = t.ThreadNameId where e.rowid = $r", ("$r", execution.Value));
            if (rows.Count == 0 || rows[0]["p"] is null)
                throw new PixCliException(ErrorCodes.EventNotFound, $"No CPU PIX event execution with executionRowId {execution}.",
                    PixCliException.RecoveryAction("list_executions", "Run timing.executions --side cpu --event-id <id> for executionRowIds."));
            var r = rows[0];
            string? name = r["name"] as string;
            if (context.Args.Get("event-name") is { } expected && !string.Equals(expected, name, StringComparison.Ordinal))
                throw new PixCliException(ErrorCodes.EventNotFound, $"Execution {execution} belongs to PIX event '{name}', not '{expected}'.");
            ptid = TimingCommon.L(r["p"]);
            begin = TimingCommon.L(r["b"]);
            end = TimingCommon.L(r["en"]);
            thread = new TimingTrack.ThreadRef(TimingCommon.L(r["trow"]), ptid, r["tname"] is string { Length: > 0 } tn ? tn : null);
            exec = new JsonObject
            {
                ["executionRowId"] = execution,
                ["eventId"] = TimingCommon.L(r["ev"]),
                ["name"] = name,
                ["level"] = TimingCommon.L(r["lvl"]),
                ["beginNs"] = begin,
                ["endNs"] = end,
                ["durationNs"] = end - begin,
            };
        }
        else
        {
            thread = TimingTrack.ResolveThread(context, db)
                ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass --execution, or --thread/--tid with --begin-ns and --end-ns.",
                    PixCliException.RecoveryAction("describe_operation", "Run `pix-cli describe timing.hot-path`."));
            ptid = thread.ProcThreadId;
            begin = TimingTrack.GetLong(context, "begin-ns") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--begin-ns is required with --thread/--tid.");
            end = TimingTrack.GetLong(context, "end-ns") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns is required with --thread/--tid.");
            if (end < begin) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns must not be before --begin-ns.");
        }

        var path = HotPath.Calculate(db, ptid, begin, end);
        var names = TimingTrack.ThreadNames(db);
        JsonObject result;
        if (path.Blocks == null)
        {
            result = new JsonObject
            {
                ["state"] = "unavailable",
                ["reason"] = path.Failure,
                ["detail"] = path.FailureDetail,
                ["blocks"] = null,
                ["total"] = null,
            };
        }
        else
        {
            var blocks = path.Blocks;
            result = page.Apply(blocks, b => BlockJson(b, names), "blocks");
            result["state"] = "computed";
            result["summary"] = new JsonObject
            {
                ["blocks"] = blocks.Count,
                ["threads"] = blocks.Select(b => b.ProcThreadId).Distinct().Count(),
                ["onTargetThreadNs"] = blocks.Where(b => b.ProcThreadId == ptid).Sum(b => b.EndTime - b.StartTime),
                ["onOtherThreadsNs"] = blocks.Where(b => b.ProcThreadId != ptid).Sum(b => b.EndTime - b.StartTime),
                ["uncoveredNs"] = (end - begin) - blocks.Sum(b => b.EndTime - b.StartTime),
            };
        }
        result["execution"] = exec;
        result["thread"] = thread.ToJson();
        result["window"] = new JsonObject { ["beginNs"] = begin, ["endNs"] = end };
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Blocks in time order. Re-implementation of PIX 2610.28's managed HotPath.TryCalculatePath (what the timeline's \"Calculate hot path\" runs), proven equal to it block for block on the fixtures; " +
                         "inputs are timing.context-switches facts (switch instance ids = PIX MCP instanceId, ready info from ReadyThread). Path search walks back from the target thread's last run block: " +
                         "a block that started on a switch-in readied by another thread continues on the readying thread (that block ends with reason readies at the ready time); otherwise on the previous block of the same thread " +
                         "and the previous same-process block on the same core. Gaps >= 30 us between consecutive blocks are filled with contention blocks (an equal or higher priority thread running on the core) or the readying thread. " +
                         "start.reason first-block / end.reason last-block = the window edge; clipped = trimmed to the neighbour block. uncoveredNs = window time no block covers (e.g. waits readied by DPCs or the idle thread). " +
                         "state unavailable = PIX's own failure for this input (E_NOTIMPL: the thread is not running at the window edges).";
        return result;
    }

    private static JsonObject? SwitchRef(HotPath.Cs? s, Dictionary<long, string?> names) => s == null || s.InstanceId == 0 ? null : new JsonObject
    {
        ["instanceId"] = s.InstanceId,
        ["timestampNs"] = s.Timestamp,
        ["core"] = s.Core,
        ["fromProcThreadId"] = s.From,
        ["toProcThreadId"] = s.To,
        ["toName"] = names.GetValueOrDefault(s.To),
    };

    private static JsonObject BlockJson(HotPath.Block b, Dictionary<long, string?> names) => new()
    {
        ["procThreadId"] = b.ProcThreadId,
        ["pid"] = TimingTrack.Pid(b.ProcThreadId),
        ["tid"] = TimingTrack.Tid(b.ProcThreadId),
        ["name"] = names.GetValueOrDefault(b.ProcThreadId),
        ["core"] = b.Core,
        ["startNs"] = b.StartTime,
        ["endNs"] = b.EndTime,
        ["durationNs"] = b.EndTime - b.StartTime,
        ["start"] = new JsonObject
        {
            ["reason"] = Kebab(b.Start.Reason.ToString()),
            ["clipped"] = b.Start.IsClipped,
            ["switchInInstanceId"] = b.Start.SwitchIn.InstanceId == 0 ? null : b.Start.SwitchIn.InstanceId,
            ["readying"] = b.Start.ReadyingEvent == null ? null : new JsonObject
            {
                ["timestampNs"] = b.Start.ReadyingEvent.Timestamp,
                ["procThreadId"] = b.Start.ReadyingEvent.ProcThreadId,
                ["name"] = names.GetValueOrDefault(b.Start.ReadyingEvent.ProcThreadId),
            },
            ["contendingReadiedSwitch"] = SwitchRef(b.Start.ContendingReadiedSwitch, names),
        },
        ["end"] = new JsonObject
        {
            ["reason"] = Kebab(b.End.Reason.ToString()),
            ["clipped"] = b.End.IsClipped,
            ["switchOutInstanceId"] = b.End.SwitchOut.InstanceId == 0 ? null : b.End.SwitchOut.InstanceId,
            ["switchOutWaitReason"] = b.End.SwitchOut.InstanceId == 0 ? null : TimingTrack.WaitReasonName(b.End.SwitchOut.WaitReason),
            ["readiedSwitch"] = SwitchRef(b.End.ReadiedSwitch, names),
        },
    };

    private static string Kebab(string s) => string.Concat(s.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
