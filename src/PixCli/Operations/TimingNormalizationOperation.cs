using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.10 CPU normalisation (PIX's "CPU Normalization" summary, the Normalized Execution columns / details
/// and the PixEventNormalizedExecution metric): normalisation model, reference, processor classes and
/// delivered-performance coverage of the capture, and per execution of a CPU PIX event the normalized
/// (reference-core-equivalent) execution time with PIX's availability rules. See <see cref="CpuNormalization"/>.
/// </summary>
internal sealed class TimingNormalizationOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.normalization",
        "CPU normalisation: --view summary (model, processor brand, reference, processor classes, delivered-performance counters per logical processor and their coverage of the window) or " +
        "executions (per execution of one CPU PIX event, --event-id / --event-name, in --pid (default title) with begin in the window: scheduled execution ns, normalized execution ns, " +
        "throughput ratio, delivered-performance coverage, or PIX's unavailable reason; plus count / sum / min / max / average of the available values = PIX's PixEventNormalizedExecution metric). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "summary | executions.", "summary"),
            new ParameterSpec("event-id", "int", false, "executions: PIX event id (timing.events)."),
            new ParameterSpec("event-name", "string", false, "executions: exact PIX event name; resolved to this capture's id."),
            TimingTrack.PidParam,
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.10" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "summary";
        if (view is not ("summary" or "executions")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be summary or executions.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CaptureData, Cores, PhysicalCores, PixCounterGroup, PixCounterInfo, PixCounters (virtual), PixCpuExecution (virtual), ContextSwitch (virtual), Threads");
        var sw = Stopwatch.StartNew();
        var (begin, end, window) = TimingTrack.Window(context, db);
        var n = CpuNormalization.Load(db);
        JsonObject result = view == "summary" ? Summary(page, db, n, begin, end) : Executions(context, page, db, n, begin, end);
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static string Kebab(string s) => string.Concat(s.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static JsonArray Nums(IEnumerable<double> v) => new(v.Select(x => (JsonNode)x).ToArray());

    private static JsonObject Capture(CpuNormalization n) => new()
    {
        ["state"] = n.CaptureReason == CpuNormalization.Unavailable.None ? "available" : "unavailable",
        ["unavailableReason"] = n.CaptureReason == CpuNormalization.Unavailable.None ? null : Kebab(n.CaptureReason.ToString()),
        ["model"] = Kebab(n.CpuModel.ToString()),
        ["modelDescription"] = CpuNormalization.DescribeModel(n.CpuModel),
        ["processorBrand"] = n.ProcessorBrand?.Trim(),
        ["vendor"] = n.Vendor,
        ["heterogeneousCores"] = n.IsHeterogeneous,
        ["reference"] = n.Ref == null ? null : new JsonObject
        {
            ["value"] = n.Ref.Value,
            ["units"] = n.Ref.Units,
            ["valueName"] = n.Ref.ValueName,
            ["efficiencyClass"] = n.Ref.EfficiencyClass,
            ["source"] = n.Ref.SourceDescription,
        },
    };

    private static JsonObject Summary(Page page, TimingDatabase db, CpuNormalization n, long begin, long end)
    {
        var lps = n.EfficiencyClassByLogicalProcessor.Keys.Union(n.CounterByLogicalProcessor.Keys).OrderBy(x => x).ToList();
        var result = page.Apply(lps, lp =>
        {
            n.CounterByLogicalProcessor.TryGetValue(lp, out var d);
            var pts = d == null ? null : n.Series(lp);
            JsonObject? coverage = null;
            if (pts != null && begin != long.MinValue && end != long.MaxValue && end > begin)
            {
                long covered = 0;
                for (int i = 1; i < pts.Length; i++)
                {
                    if (pts[i].WindowInMicroseconds <= 0) continue;
                    long s = Math.Max(Math.Max(pts[i].EndTimestamp - (long)(pts[i].WindowInMicroseconds * 1000.0), pts[i - 1].EndTimestamp), begin);
                    long e = Math.Min(pts[i].EndTimestamp, end);
                    if (e > s) covered += e - s;
                }
                coverage = new JsonObject { ["coveredNs"] = covered, ["windowNs"] = end - begin, ["ratio"] = Math.Round((double)covered / (end - begin), 6) };
            }
            return new JsonObject
            {
                ["logicalProcessor"] = lp,
                ["efficiencyClass"] = n.EfficiencyClassByLogicalProcessor.TryGetValue(lp, out int ec) ? ec : null,
                ["nominalFrequencyMhz"] = n.NominalFrequencyByLogicalProcessor?.TryGetValue(lp, out double f) == true ? f : null,
                ["relativePerformance"] = n.RelativePerformanceByLogicalProcessor?.TryGetValue(lp, out double rp) == true ? rp : null,
                ["deliveredPerformance"] = d == null ? new JsonObject { ["state"] = "absent" } : new JsonObject
                {
                    ["state"] = pts == null ? "invalid" : pts.Length == 0 ? "empty" : "usable",
                    ["valueCounterId"] = d.ValueCounterId,
                    ["windowCounterId"] = d.WindowCounterId,
                    ["scaleValue"] = d.NominalPerformanceValue,
                    ["points"] = pts?.Length,
                    ["firstPointNs"] = pts is { Length: > 0 } ? pts[0].EndTimestamp : null,
                    ["lastPointNs"] = pts is { Length: > 0 } ? pts[^1].EndTimestamp : null,
                    ["coverageOfWindow"] = coverage,
                },
            };
        }, "logicalProcessors");
        result["normalization"] = Capture(n);
        result["nominalFrequencySource"] = n.NominalFrequencySource;
        result["deliveredPerformanceGroup"] = n.HasDeliveredPerformanceGroup ? "present" : "absent";
        result["logicalProcessorsWithDeliveredPerformance"] = n.CounterByLogicalProcessor.Count;
        result["processorClasses"] = new JsonArray(n.ProcessorClasses.Select(c => (JsonNode)new JsonObject
        {
            ["efficiencyClass"] = c.EfficiencyClass,
            ["isHighestPerformanceClass"] = c.IsHighestPerformanceClass,
            ["isReference"] = n.Ref?.EfficiencyClass == c.EfficiencyClass,
            ["logicalProcessors"] = new JsonArray(c.LogicalProcessors.Select(x => (JsonNode)x).ToArray()),
            ["nominalFrequencyMhz"] = Nums(c.NominalFrequencyMhz),
            ["relativePerformance"] = Nums(c.RelativePerformance),
            ["relativePerformanceUse"] = c.RelativePerformance.Count > 0 ? "used" : n.CpuModel == CpuNormalization.Model.HeterogeneousRelativePerformance ? "unavailable" : "not-used",
        }).ToArray());
        result["note"] = "PIX facts: CaptureData CPU / OS / ProcessorDeliveredPerformance (nominal MHz per logical processor), PhysicalCores efficiency classes, the system process's \"CPU Delivered Performance\" counters. " +
                         "pix-cli applies PIX 2610.28's normalisation policy (Microsoft.PIX.Normalization) to them: model (homogeneous cores: frequency-relative; heterogeneous AMD / Intel: Windows RelativePerformance), " +
                         "reference = highest efficiency class's maximum nominal frequency (or RelativePerformance 100), processor classes as the CPU Normalization widget lists them. " +
                         "deliveredPerformance: the counter pair PIX pairs for the processor (state absent = no pair, invalid = points do not pair or validate, so PIX reports PerformanceDataUnavailable); " +
                         "coverageOfWindow = window time covered by its measurement windows (each point covers max(previous point, end - window) .. end).";
        return result;
    }

    private sealed record Exec(long Id, long Thread, long Begin, long End, long Level);

    private static JsonObject Executions(OperationContext context, Page page, TimingDatabase db, CpuNormalization n, long begin, long end)
    {
        long? eventId = TimingTrack.GetLong(context, "event-id");
        string? eventName = context.Args.Get("event-name");
        if ((eventId == null) == (eventName == null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view executions needs exactly one of --event-id or --event-name.");
        var ev = eventId != null
            ? db.Rows("select e.Id, s.Value name from PixEventInfo e left join Strings s on s.Id = e.NameId where e.Id = $id", ("$id", eventId.Value))
            : db.Rows("select e.Id, s.Value name from PixEventInfo e join Strings s on s.Id = e.NameId where s.Value = $n", ("$n", eventName));
        if (ev.Count != 1)
            throw new PixCliException(ErrorCodes.EventNotFound, ev.Count == 0 ? "No such PIX event in this capture." : $"More than one PIX event named '{eventName}'.",
                PixCliException.RecoveryAction("list_events", "Run timing.events."));
        long id = TimingCommon.L(ev[0]["Id"]);
        long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
        var recording = TimingTrack.Recording(db, "CaptureContextSwitchAndReadyThread");
        if (TimingTrack.NotRecorded(recording, "executions", "Context switches") is { } absent) return absent;

        // PIX's metric: executions of the event in the process whose start lies in the window (QueryExecutionsInPixEvent + StartTime filter).
        var execs = db.Rows(@"select e.rowid id, t.ProcThreadId p, e.BeginTimestamp b, e.EndTimestamp en, e.Level lvl from PixCpuExecution e join Threads t on t.Id = e.ThreadRowId
                              where e.EventId = $id and e.BeginTimestamp >= $b and e.BeginTimestamp <= $e", ("$id", id), ("$b", begin), ("$e", end))
            .Select(r => new Exec(TimingCommon.L(r["id"]), TimingCommon.L(r["p"]), TimingCommon.L(r["b"]), TimingCommon.L(r["en"]), TimingCommon.L(r["lvl"])))
            .Where(x => TimingTrack.Pid(x.Thread) == pid).ToList();

        var rows = new List<(Exec E, CpuNormalization.Result? R, string Path)>();
        foreach (var g in execs.GroupBy(x => x.Thread).OrderBy(g => g.Key))
        {
            var list = g.OrderBy(x => x.Begin).ThenBy(x => x.Id).ToList();
            long s0 = list[0].Begin, e0 = list.Max(x => x.End);
            var switches = ContextSwitches.ForThread(db, g.Key, s0, e0);
            int lp0 = ContextSwitches.CoreForThreadAt(db, g.Key, s0) is long c ? (int)c : -1;
            if (CpuNormalization.TryBuildThreadRunIntervals(g.Key, switches, s0, e0, lp0, out var runs))
            {
                foreach (var x in list) rows.Add((x, n.Calculate(CpuNormalization.Intersect(runs, x.Begin, x.End)), "thread-run-intervals"));
                continue;
            }
            foreach (var x in list) // PIX's per-event fallback: run intervals from the event's stalls
            {
                var st = CpuNormalization.Stalls(g.Key, ContextSwitches.ForThread(db, g.Key, x.Begin, x.End));
                if (st.Any(z => z.OutTime == long.MinValue || z.InTime == long.MaxValue)) { rows.Add((x, null, "event-stalls-unbounded")); continue; }
                int lp = ContextSwitches.CoreForThreadAt(db, g.Key, x.Begin) is long cc ? (int)cc : -1;
                rows.Add((x, n.Calculate(CpuNormalization.Build(x.Begin, x.End, st, lp)), "event-stalls"));
            }
        }
        rows = rows.OrderBy(r => r.E.Begin).ThenBy(r => r.E.Id).ToList();
        var names = TimingTrack.ThreadNames(db);
        var result = page.Apply(rows, r => new JsonObject
        {
            ["executionRowId"] = r.E.Id,
            ["procThreadId"] = r.E.Thread,
            ["threadName"] = names.GetValueOrDefault(r.E.Thread),
            ["beginNs"] = r.E.Begin,
            ["endNs"] = r.E.End,
            ["durationNs"] = r.E.End - r.E.Begin,
            ["level"] = r.E.Level,
            ["state"] = r.R?.IsAvailable == true ? "available" : "unavailable",
            ["unavailableReason"] = r.R == null ? "unbounded-stall" : r.R.IsAvailable ? null : Kebab(r.R.Reason.ToString()),
            ["scheduledExecutionNs"] = r.R?.ScheduledExecutionTime,
            ["normalizedExecutionNs"] = r.R?.IsAvailable == true ? r.R.NormalizedExecutionTime : null,
            ["throughputRatio"] = r.R?.IsAvailable == true ? Math.Round(r.R.ThroughputRatio, 9) : null,
            ["deliveredPerformanceCoverage"] = r.R != null && (r.R.IsAvailable || r.R.Reason == CpuNormalization.Unavailable.IncompletePerformanceCoverage) ? Math.Round(r.R.PerformanceCoverage, 9) : null,
            ["runIntervals"] = r.R?.IsAvailable == true ? r.R.RunIntervalCount : null,
            ["distinctLogicalProcessors"] = r.R?.IsAvailable == true ? r.R.DistinctLogicalProcessorCount : null,
            ["runIntervalSource"] = r.Path,
        }, "executions");
        var ok = rows.Where(r => r.R?.IsAvailable == true).Select(r => r.R!.NormalizedExecutionTime).ToList();
        result["event"] = new JsonObject { ["eventId"] = id, ["name"] = TimingDatabase.ToJson(ev[0]["name"]) };
        result["pid"] = pid;
        result["normalization"] = Capture(n);
        result["metric"] = new JsonObject
        {
            ["name"] = "PixEventNormalizedExecution",
            ["units"] = "ns",
            ["count"] = ok.Count,
            ["sum"] = ok.Count == 0 ? null : ok.Sum(),
            ["min"] = ok.Count == 0 ? null : ok.Min(),
            ["max"] = ok.Count == 0 ? null : ok.Max(),
            ["average"] = ok.Count == 0 ? null : (double)ok.Sum() / ok.Count,
        };
        result["unavailableByReason"] = new JsonObject(rows.Where(r => r.R?.IsAvailable != true)
            .GroupBy(r => r.R == null ? "unbounded-stall" : Kebab(r.R.Reason.ToString())).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count())));
        result["recording"] = recording;
        result["note"] = "pix-cli derivation with PIX 2610.28's normalisation (Microsoft.PIX.Normalization), matched against PIX's own PixEventNormalizedExecution metric (MCP tc_query_metric_value) per execution and in aggregate. " +
                         "Executions: the event's executions in --pid whose begin lies in the window (PIX's metric membership; timing.executions lists those fully inside). " +
                         "Run intervals: the thread's switch-in .. switch-out pieces inside the execution, on the core it ran on (runIntervalSource thread-run-intervals; PIX's per-event stall path when the thread's switches are inconsistent). " +
                         "normalized = sum over logical processors of run ns x (delivered % / 100 x scale / reference) over the covered part, scaled up to the processor's whole run time; " +
                         "throughputRatio = normalized / scheduled; deliveredPerformanceCoverage = covered / scheduled. Unavailable reasons are PIX's: incomplete-performance-coverage when any processor the execution ran on has under 95 % coverage " +
                         "(coverage still reported, as the GUI shows it), performance-data-unavailable, executing-processor-unknown, no-execution-time, and the capture-level reasons of --view summary. " +
                         "metric = count / sum / min / max / average of the available values (unavailable executions are left out, as PIX's metric does).";
        return result;
    }
}
