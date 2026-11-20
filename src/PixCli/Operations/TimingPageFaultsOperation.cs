using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.13 page-fault markers: the PageFaults table (one row per fault: thread, type, time, faulting
/// instruction address, faulted page address). Recorded only with the page-fault capture option
/// (CapturePageFaults, timing.capture --page-faults). Type numbering = PIX's PageFaultQueryType
/// (0 Transition, 1 DemandZero, 2 CopyOnWrite, 3 GuardPage, 4 HardPageFault); display names are the
/// GUI's. Oracle: P3S QueryPageFaultsInThread (tools/probes/timing-p3s-oracle, section pagefaults).
/// </summary>
internal sealed class TimingPageFaultsOperation : IOperation
{
    private static readonly string[] TypeNames = { "Transition", "DemandZero", "CopyOnWrite", "GuardPage", "HardPageFault" };
    private static readonly string[] TypeTexts = { "Transition Page Fault", "Demand-Zero Page Fault", "Copy-On-Write Page Fault", "Guard Page Fault", "Hard Page Fault" };

    public static string? TypeName(long v) => v >= 0 && v < TypeNames.Length ? TypeNames[v] : null;
    public static string TypeText(long v) => v >= 0 && v < TypeTexts.Length ? TypeTexts[v] : "Unknown Page Fault";

    public OperationSpec Spec { get; } = new(
        "timing.page-faults",
        "Page-fault markers: --view faults (each fault: time, thread, type, faulting instruction address, faulted page address) or summary (counts per thread and type). Filters: process, thread, type, page-address range, time window. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "faults | summary.", "faults"),
            new ParameterSpec("process", "string", false, "title (default) | all | <pid>.", "title"),
            TimingTrack.ThreadParam, TimingTrack.TidParam,
            new ParameterSpec("type", "string", false, "Transition | DemandZero | CopyOnWrite | GuardPage | HardPageFault."),
            new ParameterSpec("page-min", "string", false, "Only faulted page addresses >= this (decimal or 0x hex)."),
            new ParameterSpec("page-max", "string", false, "Only faulted page addresses < this (decimal or 0x hex)."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.13" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "faults";
        if (view is not ("faults" or "summary")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be faults or summary.");
        long? type = null;
        if (context.Args.Get("type") is { } ts)
        {
            int i = Array.FindIndex(TypeNames, n => string.Equals(n, ts, StringComparison.OrdinalIgnoreCase));
            if (i < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--type must be one of " + string.Join(", ", TypeNames) + ".");
            type = i;
        }
        ulong? pageMin = Address(context, "page-min"), pageMax = Address(context, "page-max");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "PageFaults, Threads, Strings");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CapturePageFaults");
        if (TimingTrack.NotRecorded(recording, view == "faults" ? "faults" : "threads", "Page faults") is { } absent) return absent;

        var (begin, end, window) = TimingTrack.Window(context, db);
        var thread = TimingTrack.ResolveThread(context, db);
        string process = context.Args.Get("process") ?? "title";
        long? pid = thread != null ? null : process switch
        {
            "all" => null,
            "title" => TimingTrack.TitlePid(db),
            _ => long.TryParse(process, NumberStyles.Integer, CultureInfo.InvariantCulture, out long p) ? p
                : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--process must be title, all or a pid."),
        };
        var where = new List<string> { "Timestamp >= $b", "Timestamp <= $e" };
        var args = new List<(string, object?)> { ("$b", begin), ("$e", end) };
        if (thread != null) { where.Add("ProcThreadId = $t"); args.Add(("$t", thread.ProcThreadId)); }
        else if (pid != null) { where.Add("(ProcThreadId >> 32) = $p"); args.Add(("$p", pid.Value)); }
        if (type != null) { where.Add("FaultType = $ty"); args.Add(("$ty", type.Value)); }
        var faults = db.Rows($"select Id, ProcThreadId, FaultType, Timestamp, FaultingAddress, FaultedPageAddress from PageFaults where {string.Join(" and ", where)} order by Timestamp, Id", args.ToArray())
            .Select(r => new Fault(TimingCommon.L(r["Id"]), TimingCommon.L(r["ProcThreadId"]), TimingCommon.L(r["FaultType"]), TimingCommon.L(r["Timestamp"]),
                TimingCommon.L(r["FaultingAddress"]), TimingCommon.L(r["FaultedPageAddress"])))
            .Where(f => (pageMin == null || (ulong)f.Page >= pageMin) && (pageMax == null || (ulong)f.Page < pageMax))
            .ToList();
        var names = TimingTrack.ThreadNames(db);

        JsonObject result;
        if (view == "faults")
        {
            result = page.Apply(faults, f => new JsonObject
            {
                ["pageFaultId"] = f.Id,
                ["timestampNs"] = f.Timestamp,
                ["procThreadId"] = f.ProcThreadId,
                ["pid"] = TimingTrack.Pid(f.ProcThreadId),
                ["tid"] = TimingTrack.Tid(f.ProcThreadId),
                ["threadName"] = names.GetValueOrDefault(f.ProcThreadId),
                ["type"] = TypeName(f.Type),
                ["typeValue"] = f.Type,
                ["typeText"] = TypeText(f.Type),
                ["faultingAddress"] = TimingTrack.Hex(f.FaultingAddress),
                ["faultedPageAddress"] = TimingTrack.Hex(f.Page),
            }, "faults");
        }
        else
        {
            var rows = faults.GroupBy(f => f.ProcThreadId).OrderBy(g => g.Key).Select(g => new JsonObject
            {
                ["procThreadId"] = g.Key,
                ["pid"] = TimingTrack.Pid(g.Key),
                ["tid"] = TimingTrack.Tid(g.Key),
                ["threadName"] = names.GetValueOrDefault(g.Key),
                ["faults"] = g.Count(),
                ["byType"] = ByType(g),
                ["distinctPages"] = g.Select(f => f.Page).Distinct().Count(),
            }).ToList();
            result = page.Apply(rows, r => r, "threads");
            result["byType"] = ByType(faults);
            result["faults"] = faults.Count;
        }
        result["state"] = "recorded";
        result["recording"] = recording;
        result["window"] = window;
        result["scope"] = thread != null ? new JsonObject { ["thread"] = thread.ToJson() } : new JsonObject { ["pid"] = pid, ["process"] = pid == null ? "all" : process };
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Faults in time order (timestamp, pageFaultId). pageFaultId = PageFaults.Id = PIX's page-fault id. faultingAddress was observed to be the faulting " +
                         "instruction's address and faultedPageAddress the data page touched (fixtures/timing-memory-fixture). Windows resolves demand-zero faults on private " +
                         "memory in clusters, so one DemandZero fault can cover several fresh pages.";
        return result;
    }

    private static JsonObject ByType(IEnumerable<Fault> faults)
    {
        var o = new JsonObject();
        foreach (var g in faults.GroupBy(f => f.Type).OrderBy(g => g.Key)) o[TypeName(g.Key) ?? "type" + g.Key.ToString(CultureInfo.InvariantCulture)] = g.Count();
        return o;
    }

    private static ulong? Address(OperationContext context, string name)
    {
        string? raw = context.Args.Get(name);
        if (raw == null) return null;
        bool ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v)
            : ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        return ok ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a decimal or 0x-hex address, got '{raw}'.");
    }

    private sealed record Fault(long Id, long ProcThreadId, long Type, long Timestamp, long FaultingAddress, long Page);
}
