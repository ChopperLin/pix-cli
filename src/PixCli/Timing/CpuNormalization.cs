using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// T2.10 CPU normalisation: reference-core-equivalent ("normalized") execution of CPU PIX events, as PIX
/// 2610.28 computes it in managed code (<c>Microsoft.PIX.Normalization</c>: CpuNormalizationService,
/// NormalizedExecutionCalculator, DeliveredPerformanceSeries, NormalizationRunIntervalBuilder, and the
/// PixEventNormalizedExecution metric in NormalizedExecutionMetricQueryInfo). Re-implemented over capture
/// facts: CaptureData "CPU" / "OS" / "OS Build" / "ProcessorDeliveredPerformance" (nominal MHz per logical
/// processor), PhysicalCores efficiency classes, the "CPU Delivered Performance" counter group of the system
/// process (pid 0: "CPU n Delivered Performance" = average delivered performance % over the preceding
/// window, "CPU n Delivered Performance Window" = that window in µs, "CPU n Relative Performance") and
/// context switches. Proven against PIX's MCP <c>tc_query_metric_value</c> (metric type
/// PixEventNormalizedExecution) per execution and in aggregate.
///
/// PIX reads delivered-performance points in 60 s chunks with one neighbour point on each side; the
/// performance intervals it builds are clipped to the chunk and summed, so reading the whole series at once
/// gives the same sums. A chunk whose points do not pair or validate fails the whole calculation (PIX then
/// reports PerformanceDataUnavailable); here the whole series is validated, which is the same check for
/// captures shorter than 60 s (every fixture).
/// </summary>
public sealed class CpuNormalization
{
    public const double MinimumPerformanceCoverageRatio = 0.95;
    public const int MinimumSupportedWindowsBuild = 15063;

    public enum Model { Unknown, HomogeneousFrequency, HeterogeneousRelativePerformance, UnsupportedHeterogeneousThroughput }

    public enum Unavailable
    {
        None, ProcessorNotIdentified, ProcessorModelUnsupported, WindowsBuildUnsupported, ReferencePerformanceUnavailable,
        PerformanceDataUnavailable, IncompletePerformanceCoverage, RelativePerformanceDataUnavailable, NoExecutionTime, ExecutingProcessorUnknown,
    }

    public sealed record Reference(double Value, string Units, string ValueName, string SourceDescription, int? EfficiencyClass)
    {
        public bool IsUsable => Value > 0.0;
    }

    public sealed record ProcessorClass(int EfficiencyClass, bool IsHighestPerformanceClass, IReadOnlyList<int> LogicalProcessors, IReadOnlyList<double> NominalFrequencyMhz, IReadOnlyList<double> RelativePerformance);

    /// <summary>Delivered-performance counter pair of one logical processor, with the scale value (nominal MHz or relative performance %).</summary>
    public sealed record Descriptor(int LogicalProcessor, long ValueCounterId, long WindowCounterId, double NominalPerformanceValue);

    public readonly record struct Point(long EndTimestamp, double DeliveredPerformancePercent, double WindowInMicroseconds);

    public readonly record struct RunInterval(long StartTime, long EndTime, int LogicalProcessor)
    {
        public long Duration => Math.Max(EndTime - StartTime, 0L);
        public bool HasKnownLogicalProcessor => LogicalProcessor != -1;
    }

    public sealed record Result(bool IsAvailable, Unavailable Reason, long ScheduledExecutionTime, long NormalizedExecutionTime, double ThroughputRatio,
        double PerformanceCoverage, int RunIntervalCount, int DistinctLogicalProcessorCount)
    {
        public static Result Fail(Unavailable reason, long scheduled = 0, double coverage = 0) => new(false, reason, scheduled, 0, 0, coverage, 0, 0);
    }

    public sealed record Stall(long OutTime, int OutCore, long InTime, int InCore);

    private readonly TimingDatabase db;
    private readonly Dictionary<int, Point[]?> series = new();

    public string? ProcessorBrand { get; private set; }
    public string Vendor { get; private set; } = "Unknown";
    public bool IsHeterogeneous { get; private set; }
    public Model CpuModel { get; private set; }
    public string? NominalFrequencySource { get; private set; }
    public IReadOnlyDictionary<int, int> EfficiencyClassByLogicalProcessor { get; private set; } = new Dictionary<int, int>();
    public IReadOnlyDictionary<int, double>? NominalFrequencyByLogicalProcessor { get; private set; }
    public IReadOnlyDictionary<int, double>? RelativePerformanceByLogicalProcessor { get; private set; }
    public Reference? Ref { get; private set; }
    public IReadOnlyList<ProcessorClass> ProcessorClasses { get; private set; } = Array.Empty<ProcessorClass>();
    /// <summary>The summary state's reason (CpuNormalizationService.BuildSummaryState).</summary>
    public Unavailable SummaryReason { get; private set; }
    /// <summary>The capture state's reason (BuildState: summary, then delivered-performance counters).</summary>
    public Unavailable CaptureReason { get; private set; }
    public IReadOnlyDictionary<int, Descriptor> CounterByLogicalProcessor { get; private set; } = new Dictionary<int, Descriptor>();
    public bool HasDeliveredPerformanceGroup { get; private set; }

    private CpuNormalization(TimingDatabase db) { this.db = db; }

    public static CpuNormalization Load(TimingDatabase db)
    {
        var n = new CpuNormalization(db);
        n.BuildSummary();
        n.BuildState();
        return n;
    }

    // ---- capture state -------------------------------------------------------------------------

    private string? CaptureData(string name) =>
        db.Rows("select n.Value name, v.Value value from CaptureData c left join Strings n on n.Id = c.NameId left join Strings v on v.Id = c.ValueId order by c.Id")
            .FirstOrDefault(r => string.Equals(r["name"] as string, name, StringComparison.OrdinalIgnoreCase))?["value"] as string;

    private void BuildSummary()
    {
        var ecm = new Dictionary<int, int>();
        foreach (var r in db.Rows("select c.Id, pc.EfficiencyClass e from Cores c join PhysicalCores pc on pc.Id = c.PhysicalCoreId order by c.Id"))
            ecm[(int)TimingCommon.L(r["Id"])] = (int)TimingCommon.L(r["e"]);
        EfficiencyClassByLogicalProcessor = ecm;
        ProcessorBrand = CaptureData("CPU");
        Vendor = ResolveVendor(ProcessorBrand);
        IsHeterogeneous = db.Scalar<long>("select coalesce(max(EfficiencyClass), 0) from PhysicalCores") > 0;
        CpuModel = !IsHeterogeneous ? Model.HomogeneousFrequency
            : Vendor is "Amd" or "Intel" ? Model.HeterogeneousRelativePerformance
            : Vendor == "Unknown" ? Model.Unknown : Model.UnsupportedHeterogeneousThroughput;
        SummaryReason = CpuModel switch
        {
            Model.HomogeneousFrequency or Model.HeterogeneousRelativePerformance => Unavailable.None,
            Model.UnsupportedHeterogeneousThroughput => Unavailable.ProcessorModelUnsupported,
            _ => Unavailable.ProcessorNotIdentified,
        };
        if (SummaryReason != Unavailable.None) return;
        if (!IsSupportedWindowsBuild(CaptureData("OS Build"), CaptureData("OS")))
        {
            SummaryReason = Unavailable.WindowsBuildUnsupported;
            return;
        }
        NominalFrequencyByLogicalProcessor = ParseProvenance(CaptureData("ProcessorDeliveredPerformance"), out string? source);
        NominalFrequencySource = source;
        Reference? reference;
        if (CpuModel == Model.HeterogeneousRelativePerformance)
        {
            RelativePerformanceByLogicalProcessor = LoadRelativePerformance();
            if (RelativePerformanceByLogicalProcessor == null) { SummaryReason = Unavailable.RelativePerformanceDataUnavailable; return; }
            reference = SelectRelativeReference(RelativePerformanceByLogicalProcessor, ecm);
        }
        else
        {
            if (NominalFrequencyByLogicalProcessor == null) { SummaryReason = Unavailable.PerformanceDataUnavailable; return; }
            reference = SelectFrequencyReference(NominalFrequencyByLogicalProcessor, ecm);
        }
        if (reference == null || !reference.IsUsable)
        {
            ProcessorClasses = CreateClasses(ecm, NominalFrequencyByLogicalProcessor ?? new Dictionary<int, double>(), null);
            SummaryReason = CpuModel == Model.HeterogeneousRelativePerformance ? Unavailable.RelativePerformanceDataUnavailable : Unavailable.ReferencePerformanceUnavailable;
            return;
        }
        Ref = reference;
        ProcessorClasses = CreateClasses(ecm, NominalFrequencyByLogicalProcessor ?? new Dictionary<int, double>(), RelativePerformanceByLogicalProcessor);
    }

    private void BuildState()
    {
        CaptureReason = SummaryReason;
        if (SummaryReason != Unavailable.None) return;
        var scale = CpuModel == Model.HeterogeneousRelativePerformance ? RelativePerformanceByLogicalProcessor! : NominalFrequencyByLogicalProcessor!;
        CounterByLogicalProcessor = LoadDescriptors(scale);
        if (CounterByLogicalProcessor.Count == 0) CaptureReason = Unavailable.PerformanceDataUnavailable;
    }

    private sealed record Counter(long Id, string Name, string Definition);

    /// <summary>System-process (pid 0) counters of the "CPU Delivered Performance" group; null when that group is absent.</summary>
    private List<Counter>? DeliveredPerformanceCounters()
    {
        var group = db.Rows("select g.Id from PixCounterGroup g join Strings s on s.Id = g.NameId where s.Value = 'CPU Delivered Performance' order by g.Id");
        if (group.Count == 0) { HasDeliveredPerformanceGroup = false; return null; }
        HasDeliveredPerformanceGroup = true;
        long gid = TimingCommon.L(group[0]["Id"]);
        return db.Rows(@"select c.Id, n.Value name, d.Value def from PixCounterInfo c left join Processes p on p.Id = c.ProcessId
                         left join Strings n on n.Id = c.NameId left join Strings d on d.Id = c.DefinitionId
                         where c.GroupId = $g and p.ProcessId = 0 order by c.Id", ("$g", gid))
            .Where(r => r["name"] is string { Length: > 0 })
            .Select(r => new Counter(TimingCommon.L(r["Id"]), (string)r["name"]!, r["def"] as string ?? "")).ToList();
    }

    private static readonly Regex DeliveredPattern = new(@"^CPU\s+(?<processor>\d+)\s+Delivered\s+Performance$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RelativePattern = new(@"^CPU\s+(?<processor>\d+)\s+Relative\s+Performance$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool Meta(string definition, string key, out string value)
    {
        value = "";
        if (string.IsNullOrWhiteSpace(definition)) return false;
        foreach (string part in definition.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv[1].Trim();
                return value.Length > 0;
            }
        }
        return false;
    }

    private IReadOnlyDictionary<int, double>? LoadRelativePerformance()
    {
        var counters = DeliveredPerformanceCounters();
        if (counters == null) return null;
        var byLp = new Dictionary<int, Counter>();
        foreach (var c in counters)
        {
            var m = RelativePattern.Match(c.Name);
            if (m.Success && (!int.TryParse(m.Groups["processor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lp) || !byLp.TryAdd(lp, c))) return null;
        }
        if (byLp.Count == 0) return null;
        var d = new Dictionary<int, double>();
        foreach (var (lp, c) in byLp)
        {
            var v = CounterValues(c.Id);
            if (v.Count != 1 || !double.IsFinite(v[0].Value) || v[0].Value <= 0 || v[0].Value > 100) return null;
            d[lp] = v[0].Value;
        }
        return d;
    }

    private IReadOnlyDictionary<int, Descriptor> LoadDescriptors(IReadOnlyDictionary<int, double> scale)
    {
        var result = new Dictionary<int, Descriptor>();
        var counters = DeliveredPerformanceCounters();
        if (counters == null) return result;
        var byLp = new Dictionary<int, Counter>();
        var dupLp = new HashSet<int>();
        var windows = new Dictionary<string, Counter>(StringComparer.Ordinal);
        var dupWindows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in counters)
        {
            if (c.Name.EndsWith(" Delivered Performance Window", StringComparison.Ordinal))
            {
                if (!windows.TryAdd(c.Name, c)) { windows.Remove(c.Name); dupWindows.Add(c.Name); }
                continue;
            }
            var m = DeliveredPattern.Match(c.Name);
            if (m.Success && int.TryParse(m.Groups["processor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lp) && !byLp.TryAdd(lp, c))
            {
                byLp.Remove(lp);
                dupLp.Add(lp);
            }
        }
        foreach (var (lp, c) in byLp)
        {
            bool dup = dupLp.Contains(lp);
            bool average = Meta(c.Definition, "ValueSemantics", out string sem) && string.Equals(sem, "PrecedingWindowAverage", StringComparison.OrdinalIgnoreCase);
            bool hasWindow = Meta(c.Definition, "MeasurementWindowCounter", out string windowName);
            bool dupWindow = hasWindow && dupWindows.Contains(windowName);
            if (dup || !average || !hasWindow || dupWindow || !scale.TryGetValue(lp, out double nominal)) continue;
            if (!windows.TryGetValue(windowName, out var w) || w == c) continue;
            if (!(Meta(w.Definition, "ValueSemantics", out string ws) && string.Equals(ws, "PrecedingWindowLength", StringComparison.OrdinalIgnoreCase))) continue;
            result[lp] = new Descriptor(lp, c.Id, w.Id, nominal);
        }
        return result;
    }

    private List<(long Time, double Value)> CounterValues(long counterId) =>
        db.Rows("select Timestamp t, Value v from PixCounters where CounterId = $id order by Timestamp", ("$id", counterId))
            .Select(r => (TimingCommon.L(r["t"]), r["v"] is null ? double.NaN : Convert.ToDouble(r["v"], CultureInfo.InvariantCulture))).ToList();

    /// <summary>The paired, validated delivered-performance points of one logical processor; null = the pairing or validation PIX applies failed.</summary>
    public Point[]? Series(int logicalProcessor)
    {
        if (series.TryGetValue(logicalProcessor, out var cached)) return cached;
        Point[]? points = null;
        if (CounterByLogicalProcessor.TryGetValue(logicalProcessor, out var d))
        {
            var values = CounterValues(d.ValueCounterId);
            var windows = CounterValues(d.WindowCounterId);
            if (values.Count == 0 && windows.Count == 0) points = Array.Empty<Point>();
            else if (TryPair(values, windows, out var p) && Validate(p)) points = p;
        }
        series[logicalProcessor] = points;
        return points;
    }

    private static bool TryPair(List<(long Time, double Value)> values, List<(long Time, double Value)> windows, out Point[] points)
    {
        points = Array.Empty<Point>();
        if (values.Count != windows.Count || values.Count == 0) return false;
        var map = new Dictionary<long, double>(values.Count);
        long last = 0;
        bool any = false;
        foreach (var (t, v) in values)
        {
            if ((any && t <= last) || !double.IsFinite(v) || !map.TryAdd(t, v)) return false;
            last = t;
            any = true;
        }
        var list = new List<Point>(windows.Count);
        any = false;
        last = 0;
        foreach (var (t, w) in windows)
        {
            if ((any && t <= last) || !double.IsFinite(w) || w < 0 || !map.Remove(t, out double v)) return false;
            list.Add(new Point(t, v, w));
            last = t;
            any = true;
        }
        if (map.Count != 0) return false;
        points = list.ToArray();
        return true;
    }

    private static bool Validate(Point[] p)
    {
        for (int i = 0; i < p.Length; i++)
        {
            var x = p[i];
            if (!double.IsFinite(x.DeliveredPerformancePercent) || x.DeliveredPerformancePercent < 0 || !double.IsFinite(x.WindowInMicroseconds) || x.WindowInMicroseconds < 0
                || (i > 0 && x.WindowInMicroseconds <= 0) || (i > 0 && x.EndTimestamp <= p[i - 1].EndTimestamp)) return false;
        }
        return p.Length != 0;
    }

    /// <summary>DeliveredPerformanceSeries.AppendPerformanceIntervals: [begin, end) pieces with performance = delivered % / 100 × scale.</summary>
    private static void AppendIntervals(Point[] points, double nominal, long startTime, long endTime, List<(long S, long E, double V)> results)
    {
        if (endTime <= startTime || points.Length < 2 || !double.IsFinite(nominal) || nominal <= 0) return;
        int lo = 0, hi = points.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (points[mid].EndTimestamp <= startTime) lo = mid + 1; else hi = mid;
        }
        for (int i = Math.Max(lo, 1); i < points.Length; i++)
        {
            var prev = points[i - 1];
            if (prev.EndTimestamp >= endTime) break;
            var cur = points[i];
            if (cur.WindowInMicroseconds <= 0) continue;
            long measuredBegin = cur.WindowInMicroseconds >= 9223372036854776.0 ? long.MinValue
                : cur.EndTimestamp >= long.MinValue + (long)(cur.WindowInMicroseconds * 1000.0) ? cur.EndTimestamp - (long)(cur.WindowInMicroseconds * 1000.0) : long.MinValue;
            long s = Math.Max(Math.Max(measuredBegin, prev.EndTimestamp), startTime);
            long e = Math.Min(cur.EndTimestamp, endTime);
            if (e > s)
            {
                double v = cur.DeliveredPerformancePercent / 100.0 * nominal;
                if (v >= 0) results.Add((s, e, v));
            }
        }
    }

    // ---- calculation ---------------------------------------------------------------------------

    /// <summary>CpuNormalizationService.Calculate(runIntervals) + NormalizedExecutionCalculator.Calculate.</summary>
    public Result Calculate(IReadOnlyList<RunInterval> runs)
    {
        long total = 0;
        bool known = false, unknown = false;
        var lps = new HashSet<int>();
        var runByLp = new Dictionary<int, long>();
        foreach (var r in runs)
        {
            long d = r.Duration;
            total += d;
            if (d <= 0 || !r.HasKnownLogicalProcessor) { if (d > 0) unknown = true; }
            else
            {
                known = true;
                lps.Add(r.LogicalProcessor);
                runByLp[r.LogicalProcessor] = runByLp.GetValueOrDefault(r.LogicalProcessor) + d;
            }
        }
        if (CaptureReason != Unavailable.None)
        {
            return Result.Fail(CaptureReason, total); // PIX reports the capture's reason with the scheduled time of the run intervals
        }
        if (Ref == null || !Ref.IsUsable) return Result.Fail(Unavailable.ReferencePerformanceUnavailable, total);
        if (total <= 0) return Result.Fail(Unavailable.NoExecutionTime, total);
        if (!known | unknown) return Result.Fail(Unavailable.ExecutingProcessorUnknown, total);
        if (CounterByLogicalProcessor.Count == 0) return Result.Fail(Unavailable.PerformanceDataUnavailable, total);

        long covered = 0;
        var coveredByLp = new Dictionary<int, long>();
        var weighted = new Dictionary<int, double>();
        var pieces = new List<(long S, long E, double V)>();
        foreach (var r in runs)
        {
            if (r.Duration <= 0 || !r.HasKnownLogicalProcessor) continue;
            pieces.Clear();
            if (CounterByLogicalProcessor.TryGetValue(r.LogicalProcessor, out var d))
            {
                var pts = Series(r.LogicalProcessor);
                if (pts == null) return Result.Fail(Unavailable.PerformanceDataUnavailable); // PIX: a chunk that fails to pair / validate throws; Calculate reports 0 scheduled time
                AppendIntervals(pts, d.NominalPerformanceValue, r.StartTime, r.EndTime, pieces);
            }
            foreach (var (ps, pe, pv) in pieces)
            {
                long s = Math.Max(ps, r.StartTime), e = Math.Min(pe, r.EndTime), n = e - s;
                if (n > 0 && !(pv < 0))
                {
                    covered += n;
                    coveredByLp[r.LogicalProcessor] = coveredByLp.GetValueOrDefault(r.LogicalProcessor) + n;
                    weighted[r.LogicalProcessor] = weighted.GetValueOrDefault(r.LogicalProcessor) + n * (pv / Ref.Value);
                }
            }
        }
        if (covered == 0) return Result.Fail(Unavailable.PerformanceDataUnavailable, total);
        double coverage = (double)covered / total;
        double normalized = 0;
        foreach (var (lp, run) in runByLp)
        {
            if (!coveredByLp.TryGetValue(lp, out long c) || (double)c / run < MinimumPerformanceCoverageRatio)
                return Result.Fail(Unavailable.IncompletePerformanceCoverage, total, coverage);
            normalized += weighted[lp] * run / c;
        }
        return new Result(true, Unavailable.None, total, (long)Math.Round(normalized, MidpointRounding.AwayFromZero), normalized / total, coverage, runs.Count, lps.Count);
    }

    // ---- run intervals (NormalizationRunIntervalBuilder) ---------------------------------------

    private static int Core(long c) => c < 0 ? -1 : (int)c;

    private static void Add(List<RunInterval> l, long s, long e, int lp)
    {
        if (e > s) l.Add(new RunInterval(s, e, lp));
    }

    /// <summary>TryBuildThreadRunIntervals: the thread is assumed running at the range start; false = PIX's inconsistent-switches cases.</summary>
    public static bool TryBuildThreadRunIntervals(long thread, IReadOnlyList<ContextSwitches.Switch> switches, long rangeStart, long rangeEnd, int lpAtStart, out List<RunInterval> runs)
    {
        var results = new List<RunInterval>();
        runs = results;
        if (rangeEnd <= rangeStart) return true;
        bool running = true;
        long runStart = rangeStart;
        int lp = lpAtStart;
        long last = long.MinValue;
        int i = 0;
        bool SwitchIn(ContextSwitches.Switch s)
        {
            if (running)
            {
                if (s.Timestamp == rangeStart) { runStart = rangeStart; lp = Core(s.Core); return true; }
                return false;
            }
            running = true;
            runStart = Math.Max(s.Timestamp, rangeStart);
            lp = Core(s.Core);
            return true;
        }
        bool SwitchOut(ContextSwitches.Switch s)
        {
            if (!running) return false;
            Add(results, runStart, Math.Min(s.Timestamp, rangeEnd), lp != -1 ? lp : Core(s.Core));
            running = false;
            lp = -1;
            return true;
        }
        while (i < switches.Count)
        {
            long t = switches[i].Timestamp;
            if (t < last) return false;
            last = t;
            ContextSwitches.Switch? outSw = null, inSw = null;
            while (i < switches.Count && switches[i].Timestamp == t)
            {
                var v = switches[i++];
                if (t < rangeStart || t > rangeEnd) continue;
                bool isOut = v.From == thread, isIn = v.To == thread;
                if (isOut == isIn) continue;
                if (isOut) { if (outSw != null) return false; outSw = v; }
                else { if (inSw != null) return false; inSw = v; }
            }
            if (running)
            {
                if (outSw != null && !SwitchOut(outSw)) return false;
                if (inSw != null && !SwitchIn(inSw)) return false;
            }
            else
            {
                if (inSw != null && !SwitchIn(inSw)) return false;
                if (outSw != null && !SwitchOut(outSw)) return false;
            }
        }
        if (!running && last < rangeEnd) return false;
        if (running) Add(results, runStart, rangeEnd, lp);
        return true;
    }

    /// <summary>NormalizationRunIntervalBuilder.Intersect.</summary>
    public static List<RunInterval> Intersect(IReadOnlyList<RunInterval> runs, long start, long end)
    {
        var list = new List<RunInterval>();
        if (end <= start) return list;
        int lo = 0, hi = runs.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (runs[mid].EndTime <= start) lo = mid + 1; else hi = mid;
        }
        for (int i = lo; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.StartTime >= end) break;
            Add(list, Math.Max(r.StartTime, start), Math.Min(r.EndTime, end), r.LogicalProcessor);
        }
        return list;
    }

    /// <summary>P3SDataReaders.GetStallsFromThreadSwitches; OutTime long.MinValue / InTime long.MaxValue = unbounded.</summary>
    public static List<Stall> Stalls(long thread, IReadOnlyList<ContextSwitches.Switch> s)
    {
        var l = new List<Stall>();
        ContextSwitches.Switch? prev = null;
        foreach (var c in s)
        {
            if (prev != null) { if (prev.To != thread) l.Add(new Stall(prev.Timestamp, (int)prev.Core, c.Timestamp, (int)c.Core)); }
            else if (c.From != thread) l.Add(new Stall(long.MinValue, -1, c.Timestamp, (int)c.Core));
            prev = c;
        }
        if (prev != null && prev.To != thread) l.Add(new Stall(prev.Timestamp, (int)prev.Core, long.MaxValue, -1));
        return l;
    }

    /// <summary>NormalizationRunIntervalBuilder.Build (the per-event fallback): run intervals from stalls.</summary>
    public static List<RunInterval> Build(long start, long end, IReadOnlyList<Stall> stalls, int lpAtStart)
    {
        var list = new List<RunInterval>();
        if (end <= start) return list;
        long cur = start;
        int lp = lpAtStart;
        foreach (var st in stalls)
        {
            long a = Math.Max(st.OutTime, start), b = Math.Min(st.InTime, end);
            if (b > a)
            {
                Add(list, cur, a, lp != -1 ? lp : Core(st.OutCore));
                cur = Math.Max(cur, b);
                lp = Core(st.InCore);
            }
        }
        Add(list, cur, end, lp);
        return list;
    }

    // ---- policies ------------------------------------------------------------------------------

    public static string ResolveVendor(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand)) return "Unknown";
        bool Has(string t) => brand.Contains(t, StringComparison.OrdinalIgnoreCase);
        if (Has("AMD") || Has("Ryzen") || Has("Athlon") || Has("EPYC")) return "Amd";
        if (Has("Intel") || Has("Core(TM)") || Has("Xeon") || Has("Pentium") || Has("Celeron")) return "Intel";
        if (Has("Snapdragon") || Has("Cortex") || Has("Ampere") || Has("ARM")) return "Arm";
        return "Other";
    }

    public static string DescribeModel(Model m) => m switch
    {
        Model.HomogeneousFrequency => "Frequency-relative (homogeneous cores)",
        Model.HeterogeneousRelativePerformance => "Windows nominal RelativePerformance, experimental (validated on AMD Ryzen AI Z2 Extreme and Intel Core Ultra 7 256V; suitable for game workloads, but not an exact workload-independent conversion)",
        Model.UnsupportedHeterogeneousThroughput => "Unsupported (heterogeneous cores whose performance classes differ in per-clock throughput)",
        _ => "Unavailable (processor not identified)",
    };

    private static readonly Regex ParenBuild = new(@"\((?<build>\d+)(?:\.\d+)*\)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex FiveDigitBuild = new(@"\b(?<build>\d{5})(?:\.\d+)?\b", RegexOptions.CultureInvariant);

    private static bool TryParseBuild(string? s, out int build)
    {
        build = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var m = ParenBuild.Match(s);
        if (!m.Success) m = FiveDigitBuild.Match(s);
        return m.Success && int.TryParse(m.Groups["build"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out build);
    }

    private static bool IsSupportedWindowsBuild(string? osBuild, string? os) =>
        (TryParseBuild(osBuild, out int b) || TryParseBuild(os, out b)) && b >= MinimumSupportedWindowsBuild;

    private static IReadOnlyDictionary<int, double>? ParseProvenance(string? json, out string? source)
    {
        source = null;
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("Version", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out int v) || v != 1) return null;
            string src = root.TryGetProperty("NominalFrequencySource", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "";
            if (!root.TryGetProperty("Processors", out var procs) || procs.ValueKind != JsonValueKind.Array) return null;
            var d = new Dictionary<int, double>();
            foreach (var p in procs.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) return null;
                if (!p.TryGetProperty("LogicalProcessor", out var lpE) || lpE.ValueKind != JsonValueKind.Number || !lpE.TryGetInt32(out int lp) || lp < 0) return null;
                if (!p.TryGetProperty("NominalFrequencyMhz", out var fE) || fE.ValueKind != JsonValueKind.Number || !fE.TryGetDouble(out double f) || f <= 0) return null;
                if (d.TryGetValue(lp, out double old)) { if (old != f) return null; }
                else d.Add(lp, f);
            }
            if (d.Count == 0) return null;
            source = src;
            return d;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Reference? SelectFrequencyReference(IReadOnlyDictionary<int, double> nominal, IReadOnlyDictionary<int, int> ecm)
    {
        int top = int.MinValue;
        bool any = false;
        foreach (var (lp, f) in nominal)
            if (!(f <= 0) && ecm.TryGetValue(lp, out int c)) { top = Math.Max(top, c); any = true; }
        if (!any) return null;
        double max = 0;
        int n = 0;
        foreach (var (lp, f) in nominal)
            if (!(f <= 0) && ecm.TryGetValue(lp, out int c) && c == top) { n++; if (f > max) max = f; }
        if (max <= 0) return null;
        return new Reference(max, "MHz", "Frequency",
            string.Format(CultureInfo.InvariantCulture, "Nominal frequency of efficiency class {0}, the highest performance class in this capture ({1} logical processor{2})", top, n, n == 1 ? "" : "s"), top);
    }

    private static Reference? SelectRelativeReference(IReadOnlyDictionary<int, double> rel, IReadOnlyDictionary<int, int> ecm)
    {
        if (ecm.Count == 0 || rel.Count != ecm.Count || rel.Keys.Any(k => !ecm.ContainsKey(k))) return null;
        var byClass = new Dictionary<int, double>();
        int top = int.MinValue;
        double max = 0;
        foreach (var (lp, c) in ecm)
        {
            if (!rel.TryGetValue(lp, out double v) || !double.IsFinite(v) || v <= 0 || v > 100) return null;
            if (byClass.TryGetValue(c, out double old) && old != v) return null;
            byClass[c] = v;
            top = Math.Max(top, c);
            max = Math.Max(max, v);
        }
        if (max != 100 || byClass[top] != max) return null;
        var sorted = byClass.OrderBy(kv => kv.Key).ToList();
        for (int i = 1; i < sorted.Count; i++) if (sorted[i].Value < sorted[i - 1].Value) return null;
        int n = rel.Values.Count(v => v == max);
        return new Reference(max, "%", "Relative Performance",
            string.Format(CultureInfo.InvariantCulture, "Maximum Windows RelativePerformance in this capture ({0}; {1} logical processor{2})", max, n, n == 1 ? "" : "s"), top);
    }

    private static IReadOnlyList<ProcessorClass> CreateClasses(IReadOnlyDictionary<int, int> ecm, IReadOnlyDictionary<int, double> nominal, IReadOnlyDictionary<int, double>? rel)
    {
        if (ecm.Count == 0) return Array.Empty<ProcessorClass>();
        int top = ecm.Values.Max();
        return ecm.GroupBy(kv => kv.Value).OrderByDescending(g => g.Key).Select(g => new ProcessorClass(g.Key, g.Key == top,
            g.Select(kv => kv.Key).OrderBy(x => x).ToList(),
            g.Where(kv => nominal.ContainsKey(kv.Key)).Select(kv => nominal[kv.Key]).Distinct().OrderBy(x => x).ToList(),
            rel == null ? new List<double>() : g.Where(kv => rel.ContainsKey(kv.Key)).Select(kv => rel[kv.Key]).Distinct().OrderBy(x => x).ToList())).ToList();
    }
}
