using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Shared helpers for the batch-E timing atoms (T1.4-T1.7). Facts come from PIX's own SQLite
/// virtual tables in PixStorage.dll (ContextSwitch, PixThreadCallstack, FileEvents, CpuMemoryEvent)
/// and plain capture tables (CpuSample, Stacks, Images, Modules, FunctionInformation, ...).
///
/// Observed on 2610.28: a column constraint pushed into the FileEvents virtual table returns wrong
/// rows (WHERE DeviceId=2 yields 2,826,304 rows instead of 54,352). Every filter on a virtual-table
/// column is therefore written as <c>+Column</c>, which SQLite evaluates itself instead of handing it
/// to the extension.
/// </summary>
public static class TimingTrack
{
    /// <summary>KWAIT_REASON names (public Windows enumeration, wdm.h), index = value.</summary>
    private static readonly string[] WaitReasons =
    {
        "Executive", "FreePage", "PageIn", "PoolAllocation", "DelayExecution", "Suspended", "UserRequest",
        "WrExecutive", "WrFreePage", "WrPageIn", "WrPoolAllocation", "WrDelayExecution", "WrSuspended",
        "WrUserRequest", "WrEventPair", "WrQueue", "WrLpcReceive", "WrLpcReply", "WrVirtualMemory", "WrPageOut",
        "WrRendezvous", "WrKeyedEvent", "WrTerminated", "WrProcessInSwap", "WrCpuRateControl", "WrCalloutStack",
        "WrKernel", "WrResource", "WrPushLock", "WrMutex", "WrQuantumEnd", "WrDispatchInt", "WrPreempted",
        "WrYieldExecution", "WrFastMutex", "WrGuardedMutex", "WrRundown", "WrAlertByThreadId", "WrDeferredPreempt",
        "WrPhysicalFault", "WrIoRing",
    };

    /// <summary>Thread-readying adjust reasons as named by PIX's timing MCP server (0 None, 1 Unwait, 2 Boost).</summary>
    private static readonly string[] AdjustReasons = { "None", "Unwait", "Boost" };

    public static string? WaitReasonName(long value) => value >= 0 && value < WaitReasons.Length ? WaitReasons[value] : null;
    public static string? AdjustReasonName(long value) => value >= 0 && value < AdjustReasons.Length ? AdjustReasons[value] : null;

    public static long Pid(long procThreadId) => (long)((ulong)procThreadId >> 32);
    public static long Tid(long procThreadId) => procThreadId & 0xFFFFFFFF;
    public static long Pack(long pid, long tid) => (long)(((ulong)pid << 32) | (ulong)(tid & 0xFFFFFFFF));
    public static string Hex(long v) => "0x" + ((ulong)v).ToString("x", CultureInfo.InvariantCulture);
    public static bool IsKernelAddress(ulong a) => a >= 0xFFFF800000000000UL;

    public static readonly ParameterSpec BeginNs = new("begin-ns", "int", false, "Range start in ns (capture timebase, as timing.* reports). Overrides --range.");
    public static readonly ParameterSpec EndNs = new("end-ns", "int", false, "Range end in ns (inclusive). Overrides --range.");
    public static readonly ParameterSpec ThreadParam = new("thread", "int", false, "procThreadId ((pid << 32) | tid, as timing.info and PIX's MCP report). Alternative: --tid (with optional --pid).");
    public static readonly ParameterSpec TidParam = new("tid", "int", false, "OS thread id; with --pid when the tid alone is ambiguous.");
    public static readonly ParameterSpec PidParam = new("pid", "int", false, "OS process id. Default for process-scoped views: the captured title process (CaptureFacts targetProcessId).");

    /// <summary>Time window: --begin-ns/--end-ns if given, else --range (reliable | all).</summary>
    public static (long Begin, long End, JsonObject Json) Window(OperationContext context, TimingDatabase db)
    {
        var (b, e, name) = TimingCommon.Bound(context, db);
        return (b, e, new JsonObject
        {
            ["name"] = name,
            ["beginNs"] = b == long.MinValue ? null : b,
            ["endNs"] = e == long.MaxValue ? null : e,
        });
    }

    public static long? GetLong(OperationContext context, string name)
    {
        string? raw = context.Args.Get(name);
        if (raw == null) return null;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be an integer, got '{raw}'.");
    }

    public static long TitlePid(TimingDatabase db) =>
        db.Facts().TryGetValue(4, out long pid) ? pid
        : throw new PixCliException(ErrorCodes.TimingQueryFailed, "CaptureFacts has no target process id (id 4).");

    /// <summary>PIX's "Capture Options" string from CaptureData, e.g. "CaptureCpuSamples:2, CaptureFileIO:2".</summary>
    public static Dictionary<string, string> CaptureOptions(TimingDatabase db)
    {
        var rows = db.Rows(@"select v.Value from CaptureData c join Strings n on n.Id = c.NameId join Strings v on v.Id = c.ValueId
                             where n.Value = 'Capture Options'");
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rows.Count == 0 || rows[0]["Value"] is not string s) return d;
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = part.IndexOf(':');
            if (i > 0) d[part[..i]] = part[(i + 1)..];
        }
        return d;
    }

    /// <summary>
    /// Whether a data family was recorded, from PIX's Capture Options (an option is recorded when it
    /// appears with a value other than 0). null = the capture has no Capture Options entry (unknown).
    /// </summary>
    public static JsonObject Recording(TimingDatabase db, params string[] optionNames)
    {
        var opts = CaptureOptions(db);
        bool known = opts.Count > 0;
        bool any = optionNames.Any(n => opts.TryGetValue(n, out var v) && v != "0");
        return new JsonObject
        {
            ["state"] = !known ? "unknown" : any ? "recorded" : "not-recorded",
            ["options"] = new JsonArray(optionNames.Select(n => (JsonNode)JsonValue.Create(n + ":" + (opts.TryGetValue(n, out var v) ? v : "absent"))!).ToArray()),
            ["basis"] = "PIX 'Capture Options' entry in CaptureData",
        };
    }

    public static bool IsRecorded(JsonObject recording) => recording["state"]!.GetValue<string>() != "not-recorded";

    /// <summary>
    /// The result for a data family the capture did not record: explicit state, no total and no
    /// items (never an empty list, AGENTS.md rule 9). null when the family was recorded (or unknown).
    /// </summary>
    public static JsonObject? NotRecorded(JsonObject recording, string itemsName, string what) => IsRecorded(recording) ? null : new JsonObject
    {
        ["state"] = "not-recorded",
        ["total"] = null,
        [itemsName] = null,
        ["recording"] = recording,
        ["note"] = what + " were not recorded in this capture (PIX Capture Options); this is not an empty result. Take a capture with them enabled (timing.capture).",
    };

    /// <summary>
    /// Whether context switches carry callstacks. Observed on 2610.28: CaptureContextSwitchAndReadyThread
    /// is 2 with callstacks (pixtool default) and 1 with --no-callstacks.
    /// </summary>
    public static JsonObject SwitchStacksRecording(TimingDatabase db)
    {
        var opts = CaptureOptions(db);
        string? v = opts.GetValueOrDefault("CaptureContextSwitchAndReadyThread");
        return new JsonObject
        {
            ["state"] = v == null ? (opts.Count == 0 ? "unknown" : "not-recorded") : v == "2" ? "recorded" : v == "1" ? "not-recorded" : "unknown",
            ["option"] = "CaptureContextSwitchAndReadyThread:" + (v ?? "absent"),
            ["basis"] = "observed: 2 = context switches with callstacks, 1 = --no-callstacks",
        };
    }

    /// <summary>A thread of the capture (Threads table), resolved from --thread or --tid [--pid].</summary>
    public sealed record ThreadRef(long RowId, long ProcThreadId, string? Name)
    {
        public long Pid => TimingTrack.Pid(ProcThreadId);
        public long Tid => TimingTrack.Tid(ProcThreadId);
        public JsonObject ToJson() => new()
        {
            ["procThreadId"] = ProcThreadId,
            ["pid"] = Pid,
            ["tid"] = Tid,
            ["threadRowId"] = RowId,
            ["name"] = Name,
        };
    }

    /// <summary>Resolves --thread / --tid [--pid]; returns null when neither is given.</summary>
    public static ThreadRef? ResolveThread(OperationContext context, TimingDatabase db)
    {
        long? packed = GetLong(context, "thread");
        long? tid = GetLong(context, "tid");
        long? pid = GetLong(context, "pid");
        if (packed == null && tid == null) return null;
        var rows = packed != null
            ? db.Rows("select t.Id, t.ProcThreadId, s.Value name from Threads t left join Strings s on s.Id = t.ThreadNameId where t.ProcThreadId = $p order by t.Id", ("$p", packed.Value))
            : db.Rows("select t.Id, t.ProcThreadId, s.Value name from Threads t left join Strings s on s.Id = t.ThreadNameId where (t.ProcThreadId & 4294967295) = $t order by t.Id", ("$t", tid!.Value))
                .Where(r => pid == null || Pid(TimingCommon.L(r["ProcThreadId"])) == pid).ToList();
        if (rows.Count == 0)
            throw new PixCliException(ErrorCodes.TimingThreadNotFound, $"No thread {(packed != null ? "procThreadId " + packed : "tid " + tid + (pid != null ? " in pid " + pid : ""))} in this capture.",
                PixCliException.RecoveryAction("list_threads", "Run timing.info, or timing.context-switches --view threads --pid <pid>, for thread ids."));
        if (rows.Select(r => TimingCommon.L(r["ProcThreadId"])).Distinct().Count() > 1)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"tid {tid} exists in several processes; pass --pid or --thread.",
                null, new JsonObject { ["procThreadIds"] = new JsonArray(rows.Select(r => (JsonNode)TimingCommon.L(r["ProcThreadId"])).ToArray()) });
        var r0 = rows[0];
        return new ThreadRef(TimingCommon.L(r0["Id"]), TimingCommon.L(r0["ProcThreadId"]), r0["name"] is string { Length: > 0 } nm ? nm : null);
    }

    /// <summary>procThreadId → thread name (Threads table; null when unnamed).</summary>
    public static Dictionary<long, string?> ThreadNames(TimingDatabase db) =>
        db.Rows("select t.ProcThreadId p, s.Value name from Threads t left join Strings s on s.Id = t.ThreadNameId")
            .GroupBy(r => TimingCommon.L(r["p"]))
            .ToDictionary(g => g.Key, g => g.Select(r => r["name"] as string).FirstOrDefault(n => !string.IsNullOrEmpty(n)));

    /// <summary>pid → image name (Processes table).</summary>
    public static Dictionary<long, string?> ProcessNames(TimingDatabase db) =>
        db.Rows("select p.ProcessId pid, s.Value name from Processes p left join Strings s on s.Id = p.ImageNameId")
            .GroupBy(r => TimingCommon.L(r["pid"]))
            .ToDictionary(g => g.Key, g => g.Select(r => r["name"] as string).FirstOrDefault(n => !string.IsNullOrEmpty(n)));

    public static string InList(IEnumerable<long> values) => string.Join(",", values.Distinct().Select(v => v.ToString(CultureInfo.InvariantCulture)));

    public static void Label(OperationContext context, string tables)
    {
        context.Provenance["sourceSupport"] = "timing SQLite: officially described, \"not a supported API\"; virtual tables of PixStorage.dll are undocumented and pinned to PIX 2610.28";
        context.Provenance["tables"] = tables;
    }
}
