using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>Shared statistics for the timing wrappers: computed from atom outputs only.</summary>
internal static class TimingStats
{
    public static JsonObject Summary(IReadOnlyList<double> values, int bins)
    {
        if (values.Count == 0)
            return new JsonObject { ["count"] = 0, ["min"] = null, ["max"] = null, ["mean"] = null, ["sum"] = null, ["stdDev"] = null, ["percentiles"] = null, ["histogram"] = null };
        var v = values.OrderBy(x => x).ToArray();
        double sum = v.Sum(), mean = sum / v.Length;
        double var = v.Length > 1 ? v.Sum(x => (x - mean) * (x - mean)) / (v.Length - 1) : 0;
        double P(double p) => v[Math.Clamp((int)Math.Ceiling(p / 100.0 * v.Length) - 1, 0, v.Length - 1)]; // nearest rank
        JsonArray? hist = null;
        if (bins > 0)
        {
            double lo = v[0], hi = v[^1], width = hi > lo ? (hi - lo) / bins : 1;
            var counts = new long[bins];
            foreach (var x in v) counts[Math.Min(bins - 1, hi > lo ? (int)((x - lo) / width) : 0)]++;
            hist = new JsonArray(Enumerable.Range(0, bins).Select(i => (JsonNode)new JsonObject
            {
                ["from"] = lo + i * width,
                ["to"] = i == bins - 1 ? hi : lo + (i + 1) * width,
                ["count"] = counts[i],
            }).ToArray());
        }
        return new JsonObject
        {
            ["count"] = v.Length,
            ["min"] = v[0],
            ["max"] = v[^1],
            ["mean"] = mean,
            ["sum"] = sum,
            ["stdDev"] = Math.Sqrt(var),
            ["percentiles"] = new JsonObject { ["p50"] = P(50), ["p90"] = P(90), ["p95"] = P(95), ["p99"] = P(99) },
            ["histogram"] = hist,
        };
    }

    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out float f)) return f;
        if (v.TryGetValue(out ulong u)) return u;
        return double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture);
    }

    public static JsonObject Delta(double? left, double? right) => new()
    {
        ["left"] = left,
        ["right"] = right,
        ["delta"] = left is double l && right is double r ? r - l : null,
        ["percentChange"] = left is double l2 && right is double r2 && l2 != 0 ? (r2 - l2) / Math.Abs(l2) * 100.0 : null,
    };
}

/// <summary>
/// Two-sample significance as PIX 2610.28 computes it: RunningStat (Welford mean / sample variance),
/// StatisticalTests.WelchPValue (Welch t, Welch-Satterthwaite df, PIX's closed-form Student approximation)
/// and the guards of TwoRangeComparison.Evaluate (the MCP tool tc_compare_metric "welch-t"). Ported line
/// for line so the p-value equals PIX's to the last bit.
/// </summary>
internal static class TimingSignificance
{
    public sealed record Sample(int Count, double Mean, double Variance, double Min, double Max);

    /// <summary>PIX GUI's small-sample threshold (Comparison view N columns).</summary>
    public const int SmallSampleCount = 20;

    public static Sample Accumulate(IEnumerable<double> values)
    {
        double mean = 0, acc = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
        int n = 0;
        foreach (double x in values)
        {
            if (double.IsNaN(x)) continue;
            n++;
            double next = mean + (x - mean) / n;
            acc += (x - mean) * (x - next);
            mean = next;
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return new Sample(n, n > 0 ? mean : 0, n <= 1 ? 0 : acc / (n - 1), n > 0 ? min : 0, n > 0 ? max : 0);
    }

    public static double WelchPValue(double avgA, double avgB, double varA, double varB, double nA, double nB)
    {
        double a = varA / nA, b = varB / nB;
        double df = (a + b) * (a + b) / (a * a / (nA - 1.0) + b * b / (nB - 1.0));
        double t = (avgA - avgB) / Math.Sqrt(varA / nA + varB / nB);
        return Student(t, df);
    }

    private static double Student(double t, double df)
    {
        t *= t;
        double num = t / df;
        double d = num + 1.0;
        if (num > 1E-06) num = Math.Log(d);
        double num2 = df - 0.5;
        d = 48.0 * num2 * num2;
        num = num2 * num;
        num = (((((-0.4 * num - 3.3) * num - 24.0) * num - 85.5) / (0.8 * num * num + 100.0 + d) + num + 3.0) / d + 1.0) * Math.Sqrt(num);
        return 2.0 * Gauss(0.0 - num);
    }

    private static double Gauss(double z)
    {
        double num;
        if (z == 0.0) num = 0.0;
        else
        {
            double y = Math.Abs(z) / 2.0;
            if (y >= 3.0) num = 1.0;
            else if (y < 1.0)
            {
                double w = y * y;
                num = ((((((((0.000124818987 * w - 0.001075204047) * w + 0.005198775019) * w - 0.019198292004) * w + 0.059054035642) * w - 0.151968751364) * w + 0.319152932694) * w - 0.5319230073) * w + 0.797884560593) * y * 2.0;
            }
            else
            {
                y -= 2.0;
                num = (((((((((((((-4.5255659E-05 * y + 0.00015252929) * y - 1.9538132E-05) * y - 0.000676904986) * y + 0.001390604284) * y - 0.00079462082) * y - 0.002034254874) * y + 0.006549791214) * y - 0.010557625006) * y + 0.011630447319) * y - 0.009279453341) * y + 0.005353579108) * y - 0.002141268741) * y + 0.000535310849) * y + 0.999936657524;
            }
        }
        return z > 0.0 ? (num + 1.0) / 2.0 : (1.0 - num) / 2.0;
    }

    private static JsonObject Side(Sample s) => new()
    {
        ["count"] = s.Count,
        ["mean"] = s.Count > 0 ? s.Mean : null,
        ["stdDev"] = s.Count > 1 ? Math.Sqrt(s.Variance) : null,
        ["min"] = s.Count > 0 ? s.Min : null,
        ["max"] = s.Count > 0 ? s.Max : null,
    };

    /// <summary>TwoRangeComparison.Evaluate: left = baseline, right = comparison; plus a shared-bin histogram of both samples.</summary>
    public static JsonObject Compare(IReadOnlyList<double> left, IReadOnlyList<double> right, int bins)
    {
        var l = Accumulate(left);
        var r = Accumulate(right);
        double delta = r.Mean - l.Mean;
        double? pct = l.Mean != 0 ? delta / Math.Abs(l.Mean) * 100.0 : null;
        double? p;
        string? note;
        if (l.Count < 2 || r.Count < 2) { p = null; note = "insufficient samples for a significance test (need at least 2 per range)"; }
        else if (l.Variance == 0 && r.Variance == 0)
        {
            bool differ = l.Mean != r.Mean;
            p = differ ? 0.0 : 1.0;
            note = differ ? "both ranges constant with different values" : "both ranges constant and equal";
        }
        else
        {
            double v = WelchPValue(l.Mean, r.Mean, l.Variance, r.Variance, l.Count, r.Count);
            if (double.IsNaN(v) || double.IsInfinity(v)) { p = null; note = "significance could not be computed for these samples"; }
            else { p = v; note = null; }
        }
        JsonObject? hist = null;
        if (bins > 0 && l.Count + r.Count > 0)
        {
            double lo = Math.Min(l.Count > 0 ? l.Min : double.PositiveInfinity, r.Count > 0 ? r.Min : double.PositiveInfinity);
            double hi = Math.Max(l.Count > 0 ? l.Max : double.NegativeInfinity, r.Count > 0 ? r.Max : double.NegativeInfinity);
            double width = hi > lo ? (hi - lo) / bins : 1;
            long[] Count(IReadOnlyList<double> v)
            {
                var c = new long[bins];
                foreach (double x in v) if (!double.IsNaN(x)) c[Math.Min(bins - 1, hi > lo ? (int)((x - lo) / width) : 0)]++;
                return c;
            }
            var lc = Count(left);
            var rc = Count(right);
            hist = new JsonObject
            {
                ["bins"] = new JsonArray(Enumerable.Range(0, bins).Select(i => (JsonNode)new JsonObject
                {
                    ["from"] = lo + i * width,
                    ["to"] = i == bins - 1 ? hi : lo + (i + 1) * width,
                    ["left"] = lc[i],
                    ["right"] = rc[i],
                }).ToArray()),
            };
        }
        return new JsonObject
        {
            ["test"] = "welch-t",
            ["left"] = Side(l),
            ["right"] = Side(r),
            ["deltaMean"] = delta,
            ["percentChange"] = pct,
            ["pValue"] = p,
            ["note"] = note,
            ["insufficientSamples"] = l.Count < 2 || r.Count < 2,
            // PIX's Comparison view marks a side's count with a warning icon when 0 < N <= 20 (SmallCountVisibilityConverter, "StatsComparisonSmallEventCount").
            ["smallSample"] = new JsonObject { ["left"] = l.Count > 0 && l.Count <= SmallSampleCount, ["right"] = r.Count > 0 && r.Count <= SmallSampleCount },
            ["histogram"] = hist,
        };
    }
}

/// <summary>T2.2: distribution and summary of one counter (T1.3) or one PIX event's durations (T1.1/T1.2) over a window.</summary>
internal sealed class TimingMetricsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.metrics",
        "Metrics view: count, min, max, mean, sum, stdDev, percentiles and a histogram of one counter's samples (--counter-id / --counter-name) or one PIX event's execution durations (--event-id / --event-name + --side). Wrapper over timing.counters / timing.executions.",
        "wrapper", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("counter-id", "int", false, "Counter id of this capture (timing.counters)."),
            new ParameterSpec("counter-name", "string", false, "Exact counter name; resolved to this capture's id."),
            new ParameterSpec("event-id", "int", false, "PIX event id (timing.events)."),
            new ParameterSpec("event-name", "string", false, "Exact PIX event name; resolved to this capture's id."),
            new ParameterSpec("side", "string", false, "cpu or gpu (with --event-*).", "cpu"),
            new ParameterSpec("bins", "int", false, "Histogram bins (0 = none).", "10"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
        },
        new[] { "T2.2" });

    public JsonNode Execute(OperationContext context)
    {
        string capture = context.Args.Get("capture") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.");
        int bins = context.GetInt("bins", 10, 0, 1000);
        return Compute(context, capture, TimingCompose.WindowArgs(context, capture), context.Args.Get("counter-id"), context.Args.Get("counter-name"),
            context.Args.Get("event-id"), context.Args.Get("event-name"), context.Args.Get("side") ?? "cpu", bins);
    }

    private static JsonObject WindowJson(Dictionary<string, string?> w, JsonNode? atomRange) => new()
    {
        ["name"] = atomRange?.DeepClone(),
        ["beginNs"] = w.GetValueOrDefault("begin-ns") is { } b ? long.Parse(b, CultureInfo.InvariantCulture) : null,
        ["endNs"] = w.GetValueOrDefault("end-ns") is { } e ? long.Parse(e, CultureInfo.InvariantCulture) : null,
    };

    internal static JsonObject Compute(OperationContext context, string capture, Dictionary<string, string?> window,
        string? counterId, string? counterName, string? eventId, string? eventName, string side, int bins)
    {
        int given = new[] { counterId, counterName, eventId, eventName }.Count(x => x != null);
        if (given != 1) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --counter-id, --counter-name, --event-id, --event-name.");

        if (counterId != null || counterName != null)
        {
            if (counterName != null)
            {
                var (cat, _) = TimingCompose.CallAll(context, "timing.counters", "counters", new Dictionary<string, string?> { ["capture"] = capture, ["name-contains"] = counterName });
                var hit = cat.Where(c => c["name"]?.GetValue<string>() == counterName).ToList();
                if (hit.Count != 1)
                    throw new PixCliException(ErrorCodes.EventNotFound, $"{(hit.Count == 0 ? "No" : "More than one")} counter named '{counterName}' in this capture.",
                        PixCliException.RecoveryAction("list_counters", "Run timing.counters for the catalog."));
                counterId = hit[0]["counterId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture);
            }
            var (samples, first) = TimingCompose.CallAll(context, "timing.counters", "samples", window.With("counter-id", counterId));
            var values = samples.Select(s => TimingStats.Num(s["value"])).Where(v => v != null).Select(v => v!.Value).ToList();
            var r = TimingStats.Summary(values, bins);
            r["metric"] = new JsonObject { ["kind"] = "counter", ["counter"] = first["counter"]?.DeepClone(), ["units"] = first["counter"]?["units"]?.DeepClone() };
            r["nonNumericSamples"] = samples.Count - values.Count;
            r["window"] = WindowJson(window, first["range"]);
            r["note"] = "Statistics over the counter's samples with timestamp in the window (unweighted by time). Percentiles are nearest-rank.";
            return r;
        }

        if (side is not ("cpu" or "gpu")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--side must be cpu or gpu.");
        if (eventName != null)
        {
            var (events, _) = TimingCompose.CallAll(context, "timing.events", "events", new Dictionary<string, string?> { ["capture"] = capture, ["name-contains"] = eventName, ["range"] = "all" });
            var hit = events.Where(e => e["name"]?.GetValue<string>() == eventName).ToList();
            if (hit.Count != 1)
                throw new PixCliException(ErrorCodes.EventNotFound, $"{(hit.Count == 0 ? "No" : "More than one")} PIX event named '{eventName}' in this capture.",
                    PixCliException.RecoveryAction("list_events", "Run timing.events."));
            eventId = hit[0]["eventId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture);
        }
        var (exec, head) = TimingCompose.CallAll(context, "timing.executions", "executions", window.With("event-id", eventId).With("side", side));
        var d = exec.Select(e => (double)e["durationNs"]!.GetValue<long>()).ToList();
        var res = TimingStats.Summary(d, bins);
        res["metric"] = new JsonObject { ["kind"] = side + "-event-duration", ["event"] = head["event"]?.DeepClone(), ["units"] = "ns" };
        res["window"] = WindowJson(window, head["range"]);
        res["note"] = "Statistics over the event's executions fully inside the window (timing.executions). Percentiles are nearest-rank.";
        return res;
    }
}

/// <summary>T2.1: what happened in a time range, joined from the timing atoms (events, threads, samples, file I/O, memory, counters).</summary>
internal sealed class TimingRangeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.range",
        "Range details for a window: PIX events, per-thread running/ready time and samples, file I/O and allocation totals, counter summaries of one process. Wrapper over timing.events, timing.context-switches, timing.samples, timing.file-io, timing.memory, timing.counters/metrics.",
        "wrapper", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            TimingTrack.PidParam,
            new ParameterSpec("top", "int", false, "Items listed per section (sections report total and truncated).", "10"),
        },
        new[] { "T2.1" });

    public JsonNode Execute(OperationContext context)
    {
        string capture = context.Args.Get("capture") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.");
        int top = context.GetInt("top", 10, 1, 500);
        var w = TimingCompose.WindowArgs(context, capture);
        string? pid = context.Args.Get("pid");

        JsonObject Section<T>(IReadOnlyList<T> all, Func<T, JsonNode> project) => new()
        {
            ["total"] = all.Count,
            ["truncated"] = all.Count > top,
            ["items"] = new JsonArray(all.Take(top).Select(project).ToArray()),
        };

        var result = new JsonObject();

        var (events, evHead) = TimingCompose.CallAll(context, "timing.events", "events", w.With("sort", "cpu-total"));
        var inRange = events.Where(e => e["cpu"] != null || e["gpu"] != null).ToList();
        result["window"] = evHead["range"]?.DeepClone();
        result["events"] = Section(inRange, e => e.DeepClone());

        var ctx = TimingCompose.Call(context, "timing.context-switches", w.With("view", "threads").With("pid", pid).With("limit", "1"));
        if (ctx["state"]?.GetValue<string>() == "not-recorded") result["threads"] = ctx;
        else
        {
            var (threads, th) = TimingCompose.CallAll(context, "timing.context-switches", "threads", w.With("view", "threads").With("pid", pid));
            var samples = TimingCompose.Call(context, "timing.samples", w.With("pid", pid).With("limit", "1"));
            var byThread = samples["byThread"] as JsonObject;
            var rows = threads.Select(t =>
            {
                var o = t.DeepClone().AsObject();
                string key = t["procThreadId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture);
                o["samples"] = samples["state"]?.GetValue<string>() == "not-recorded" ? null : byThread?[key]?["samples"]?.DeepClone() ?? 0;
                return o;
            }).ToList();
            result["pid"] = th["pid"]?.DeepClone();
            result["threads"] = Section(rows, r => r);
            result["threads"]!["switchesInWindow"] = th["switchesInWindow"]?.DeepClone();
            result["cpuSamples"] = samples["state"]?.GetValue<string>() == "not-recorded" ? samples
                : new JsonObject { ["total"] = samples["total"]?.DeepClone(), ["withStack"] = samples["withStack"]?.DeepClone(), ["sampling"] = samples["sampling"]?.DeepClone() };
        }

        var files = TimingCompose.Call(context, "timing.file-io", w.With("view", "files").With("process", pid ?? "title").With("limit", "1"));
        if (files["state"]?.GetValue<string>() == "not-recorded") result["fileIo"] = files;
        else
        {
            var (all, fh) = TimingCompose.CallAll(context, "timing.file-io", "files", w.With("view", "files").With("process", pid ?? "title"));
            var s = Section(all, f => f.DeepClone());
            s["operations"] = fh["operationsInWindow"]?.DeepClone();
            s["bytesRead"] = all.Sum(f => f["bytesRead"]!.GetValue<long>());
            s["bytesWritten"] = all.Sum(f => f["bytesWritten"]!.GetValue<long>());
            result["fileIo"] = s;
        }

        var allocs = TimingCompose.Call(context, "timing.memory", new Dictionary<string, string?> { ["capture"] = capture, ["view"] = "allocators", ["limit"] = "500" });
        if (allocs["state"]?.GetValue<string>() == "not-recorded") result["memory"] = allocs;
        else
        {
            long p = pid != null ? long.Parse(pid, CultureInfo.InvariantCulture) : TitlePid(context, capture);
            var mine = allocs["allocators"]!.AsArray().Where(a => a!["pid"]!.GetValue<long>() == p).ToList();
            result["memory"] = new JsonObject
            {
                ["pid"] = p,
                ["allocators"] = new JsonArray(mine.Select(a =>
                {
                    var ev = TimingCompose.Call(context, "timing.memory", w.With("view", "events").With("allocator", a!["procAllocatorId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture)).With("limit", "1"));
                    return (JsonNode)new JsonObject { ["procAllocatorId"] = a["procAllocatorId"]!.DeepClone(), ["kind"] = a["kind"]!.DeepClone(), ["summary"] = ev["summary"]?.DeepClone() };
                }).ToArray()),
            };
        }

        var (counters, _) = TimingCompose.CallAll(context, "timing.counters", "counters", new Dictionary<string, string?> { ["capture"] = capture });
        result["counters"] = Section(counters, c =>
        {
            var m = TimingMetricsOperation.Compute(context, capture, w, c["counterId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture), null, null, null, "cpu", 0);
            return new JsonObject
            {
                ["counterId"] = c["counterId"]!.DeepClone(),
                ["name"] = c["name"]?.DeepClone(),
                ["units"] = c["units"]?.DeepClone(),
                ["count"] = m["count"]!.DeepClone(),
                ["min"] = m["min"]?.DeepClone(),
                ["max"] = m["max"]?.DeepClone(),
                ["mean"] = m["mean"]?.DeepClone(),
            };
        });
        result["note"] = "Joined from atom outputs; window membership follows each atom: events fully inside, switches/samples/memory events/counter samples by timestamp, file operations by begin. " +
                         "Thread runningNs/readyNs come from timing.context-switches --view threads. A section with state not-recorded was not captured (not empty).";
        return result;
    }

    private static long TitlePid(OperationContext context, string capture) =>
        TimingCompose.Call(context, "timing.info", new Dictionary<string, string?> { ["capture"] = capture })["facts"]!["targetProcessId"]!.GetValue<long>();
}

/// <summary>T2.3: two captures (or two windows of one capture) side by side: PIX events by name, counters by name.</summary>
internal sealed class TimingCompareOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.compare",
        "Comparison view: --section events (CPU/GPU count, avg and total duration per PIX event name), counters (mean/min/max per counter name) or functions (CPU sample counts per function of a process: exclusive, inclusive, share) for --capture vs --other (default: the same capture with --other-begin-ns/--other-end-ns/--other-range). " +
        "Joined by name; counter ids are per capture. events / counters rows carry PIX's Welch significance test. Wrapper over timing.events / timing.executions / timing.counters / timing.metrics / timing.sample-tree. Paged.",
        "wrapper", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("other", "path", false, "Right-hand timing capture. Default: --capture (compare two windows)."),
            new ParameterSpec("section", "string", false, "events | counters | functions.", "events"),
            new ParameterSpec("pid", "int", false, "functions: process of the left side (default: its title process)."),
            new ParameterSpec("other-pid", "int", false, "functions: process of the right side (default: its title process)."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            new ParameterSpec("other-range", "string", false, "Window of the right side (default: same as left)."),
            new ParameterSpec("other-begin-ns", "int", false, "Right-side window start (ns)."),
            new ParameterSpec("other-end-ns", "int", false, "Right-side window end (ns)."),
            new ParameterSpec("sort", "string", false, "name | delta (largest |percentChange| of the average first).", "name"),
            new ParameterSpec("significance", "bool", false, "Add per row PIX's Welch t-test (N per side, p-value, note) and a shared-bin histogram.", "true"),
            new ParameterSpec("bins", "int", false, "Histogram bins of the significance samples (0 = none).", "10"),
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.3" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string left = context.Args.Get("capture") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.");
        string right = context.Args.Get("other") ?? left;
        string section = context.Args.Get("section") ?? "events";
        if (section is not ("events" or "counters" or "functions")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--section must be events, counters or functions.");
        string sort = context.Args.Get("sort") ?? "name";
        if (sort is not ("name" or "delta")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--sort must be name or delta.");
        var lw = TimingCompose.WindowArgs(context, left);
        bool otherWindow = new[] { "other-range", "other-begin-ns", "other-end-ns" }.Any(k => context.Args.Get(k) != null);
        var rw = otherWindow
            ? new Dictionary<string, string?>
            {
                ["capture"] = right,
                ["range"] = context.Args.Get("other-range"),
                ["begin-ns"] = context.Args.Get("other-begin-ns"),
                ["end-ns"] = context.Args.Get("other-end-ns"),
            }
            : lw.With("capture", right);
        if (string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase)
            && lw["range"] == rw["range"] && lw["begin-ns"] == rw["begin-ns"] && lw["end-ns"] == rw["end-ns"]
            && (section != "functions" || context.Args.Get("pid") == context.Args.Get("other-pid")))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Both sides are the same capture and window; pass --other or a different --other-* window.");

        bool significance = (context.Args.Get("significance") ?? "true") switch
        {
            "true" => true,
            "false" => false,
            _ => throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--significance must be true or false."),
        };
        int bins = context.GetInt("bins", 10, 0, 1000);

        List<JsonObject> rows;
        JsonNode? lwin, rwin;
        if (section == "events")
        {
            var (le, lh) = TimingCompose.CallAll(context, "timing.events", "events", lw);
            var (re, rh) = TimingCompose.CallAll(context, "timing.events", "events", rw);
            lwin = lh["range"]?.DeepClone(); rwin = rh["range"]?.DeepClone();
            rows = Join(le, re, e => e["name"]!.GetValue<string>(), (name, l, r) => new JsonObject
            {
                ["name"] = name,
                ["presence"] = Presence(l, r),
                ["cpu"] = SideDelta(l?["cpu"], r?["cpu"]),
                ["gpu"] = SideDelta(GpuTotal(l?["gpu"]), GpuTotal(r?["gpu"])),
            });
            if (significance)
            {
                // PIX's metric membership (begin in the window) can hold executions no window holds fully: every event of both captures is considered.
                var la = EventIds(context, left);
                var ra = EventIds(context, right);
                var have = rows.Select(o => o["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                JsonObject Sig(string name) => new()
                {
                    ["cpu"] = Significance(context, left, lwin, la.GetValueOrDefault(name), right, rwin, ra.GetValueOrDefault(name), "cpu", bins),
                    ["gpu"] = Significance(context, left, lwin, la.GetValueOrDefault(name), right, rwin, ra.GetValueOrDefault(name), "gpu", bins),
                };
                foreach (var o in rows) o["significance"] = Sig(o["name"]!.GetValue<string>());
                foreach (string name in la.Keys.Union(ra.Keys).Where(n => !have.Contains(n)))
                {
                    var sig = Sig(name);
                    if (sig["cpu"] == null && sig["gpu"] == null) continue;
                    rows.Add(new JsonObject { ["name"] = name, ["presence"] = "begins-only", ["cpu"] = null, ["gpu"] = null, ["significance"] = sig });
                }
                rows = rows.OrderBy(o => o["name"]!.GetValue<string>(), StringComparer.Ordinal).ToList();
            }
        }
        else if (section == "functions")
        {
            var lf = Functions(context, lw.With("pid", context.Args.Get("pid")));
            var rf = Functions(context, rw.With("pid", context.Args.Get("other-pid")));
            lwin = lf.Head["window"]?.DeepClone(); rwin = rf.Head["window"]?.DeepClone();
            double lt = TimingStats.Num(lf.Head["samples"]?["withStack"]) ?? 0, rt = TimingStats.Num(rf.Head["samples"]?["withStack"]) ?? 0;
            double? Share(JsonObject? f, string k, double total) => f == null ? (total > 0 ? 0 : null) : total > 0 ? 100.0 * TimingStats.Num(f[k])!.Value / total : null;
            rows = Join(lf.Items, rf.Items, f => f["key"]!.GetValue<string>(), (key, l, r) => new JsonObject
            {
                ["key"] = key,
                ["module"] = (l ?? r)!["module"]?.DeepClone(),
                ["function"] = (l ?? r)!["function"]?.DeepClone(),
                ["presence"] = Presence(l, r),
                ["exclusive"] = TimingStats.Delta(TimingStats.Num(l?["exclusive"]) ?? 0, TimingStats.Num(r?["exclusive"]) ?? 0),
                ["inclusive"] = TimingStats.Delta(TimingStats.Num(l?["inclusive"]) ?? 0, TimingStats.Num(r?["inclusive"]) ?? 0),
                ["exclusivePercent"] = TimingStats.Delta(Share(l, "exclusive", lt), Share(r, "exclusive", rt)),
                ["inclusivePercent"] = TimingStats.Delta(Share(l, "inclusive", lt), Share(r, "inclusive", rt)),
            });
            if (sort == "delta")
                rows = rows.OrderByDescending(o => Math.Abs(TimingStats.Num(o["exclusivePercent"]?["delta"]) ?? 0)).ThenBy(o => o["key"]!.GetValue<string>(), StringComparer.Ordinal).ToList();
            var fr = page.Apply(rows, r => r, "functions");
            fr["left"] = new JsonObject { ["capture"] = Path.GetFullPath(left), ["window"] = lwin, ["scope"] = lf.Head["scope"]?.DeepClone(), ["samples"] = lf.Head["samples"]?.DeepClone() };
            fr["right"] = new JsonObject { ["capture"] = Path.GetFullPath(right), ["window"] = rwin, ["scope"] = rf.Head["scope"]?.DeepClone(), ["samples"] = rf.Head["samples"]?.DeepClone() };
            fr["note"] = "pix-cli derivation (PIX 2610.28 names a Sampled Functions comparison item in its strings but its Comparison view implements only Metrics and Budgets, so there is no PIX result to match). " +
                         "Rows join timing.sample-tree --view functions of each side by module!function key: exclusive = samples with the function as leaf, inclusive = samples with it on the stack (once per sample), " +
                         "percent = share of that side's samples with a stack (samples.withStack); delta = right - left. A function absent on a side counts 0 there. Sample counts are point observations at the sampling interval; " +
                         "compare shares when the windows differ in length. --sort delta orders by |exclusivePercent delta|.";
            return fr;
        }
        else
        {
            var (lc, _) = TimingCompose.CallAll(context, "timing.counters", "counters", new Dictionary<string, string?> { ["capture"] = left });
            var (rc, _) = TimingCompose.CallAll(context, "timing.counters", "counters", new Dictionary<string, string?> { ["capture"] = right });
            JsonObject Metric(Dictionary<string, string?> win, JsonObject c) =>
                TimingMetricsOperation.Compute(context, win["capture"]!, win, c["counterId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture), null, null, null, "cpu", 0);
            lwin = null; rwin = null;
            rows = Join(lc, rc, c => c["name"]?.GetValue<string>() ?? "", (name, l, r) =>
            {
                var lm = l == null ? null : Metric(lw, l);
                var rm = r == null ? null : Metric(rw, r);
                lwin ??= lm?["window"]?.DeepClone(); rwin ??= rm?["window"]?.DeepClone();
                var o = new JsonObject
                {
                    ["name"] = name,
                    ["presence"] = Presence(l, r),
                    ["units"] = (l ?? r)!["units"]?.DeepClone(),
                    ["counterIds"] = new JsonObject { ["left"] = l?["counterId"]?.DeepClone(), ["right"] = r?["counterId"]?.DeepClone() },
                    ["count"] = TimingStats.Delta(TimingStats.Num(lm?["count"]), TimingStats.Num(rm?["count"])),
                    ["mean"] = TimingStats.Delta(TimingStats.Num(lm?["mean"]), TimingStats.Num(rm?["mean"])),
                    ["min"] = TimingStats.Delta(TimingStats.Num(lm?["min"]), TimingStats.Num(rm?["min"])),
                    ["max"] = TimingStats.Delta(TimingStats.Num(lm?["max"]), TimingStats.Num(rm?["max"])),
                };
                if (significance)
                    o["significance"] = TimingSignificance.Compare(CounterValues(context, lw, l), CounterValues(context, rw, r), bins);
                return o;
            });
        }

        if (sort == "delta")
        {
            double Key(JsonObject o) => Math.Abs(TimingStats.Num(section == "events" ? (o["cpu"]?["avgNs"]?["percentChange"] ?? o["gpu"]?["avgNs"]?["percentChange"]) : o["mean"]?["percentChange"]) ?? -1);
            rows = rows.OrderByDescending(Key).ThenBy(o => o["name"]!.GetValue<string>(), StringComparer.Ordinal).ToList();
        }
        var result = page.Apply(rows, r => r, section);
        result["left"] = new JsonObject { ["capture"] = Path.GetFullPath(left), ["window"] = lwin };
        result["right"] = new JsonObject { ["capture"] = Path.GetFullPath(right), ["window"] = rwin };
        result["note"] = "Rows are joined by exact name (event and counter ids are per capture). delta = right - left; percentChange relative to |left|. " +
                         "Events: executions fully inside each window; gpu sums all queues. " +
                         "significance (PIX's own test, ported from Microsoft.PIX.Analysis.StatisticalTests and the MCP tool tc_compare_metric, equal to it on the fixtures): the samples follow PIX's metric membership, " +
                         "i.e. durations of the executions whose begin lies in the window (PixEventDuration / PixGpuEventDuration; gpu: all queues) or counter samples with timestamp in the window (PixCounter); " +
                         "count, mean, stdDev (n - 1), min, max per side, deltaMean = right - left, two-tailed Welch p-value; pValue null with PIX's note when a side has fewer than 2 samples (insufficientSamples) " +
                         "or the value is not finite; 0 / 1 when both sides are constant; smallSample = PIX's Comparison view warning (0 < N <= 20 on that side). " +
                         "presence begins-only = an event with executions beginning in a window but none fully inside either (significance only). histogram: shared bins over both samples (pix-cli presentation). Interpreting p-values stays with the caller.";
        return result;
    }

    private static double? Bound(JsonNode? win, string key) => TimingStats.Num(win?[key]);

    private static (List<JsonObject> Items, JsonObject Head) Functions(OperationContext context, Dictionary<string, string?> win)
    {
        var w = new Dictionary<string, string?>(win) { ["view"] = "functions" };
        var head = TimingCompose.Call(context, "timing.sample-tree", w.With("limit", "1"));
        if (head["state"]?.GetValue<string>() == "not-recorded")
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"CPU samples were not recorded in {win["capture"]}; --section functions needs them.");
        return TimingCompose.CallAll(context, "timing.sample-tree", "functions", w);
    }

    /// <summary>name → (eventId, has CPU executions, has GPU executions) over the whole capture (timing.events --range all).</summary>
    private static Dictionary<string, JsonObject> EventIds(OperationContext context, string capture)
    {
        var (all, _) = TimingCompose.CallAll(context, "timing.events", "events", new Dictionary<string, string?> { ["capture"] = capture, ["range"] = "all" });
        return all.GroupBy(e => e["name"]!.GetValue<string>(), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    /// <summary>The significance of one side (cpu / gpu) of one event name; null when neither window has an execution beginning in it.</summary>
    private static JsonObject? Significance(OperationContext context, string left, JsonNode? lwin, JsonObject? l, string right, JsonNode? rwin, JsonObject? r, string side, int bins)
    {
        bool Has(JsonObject? e) => e != null && (side == "cpu" ? e["cpu"] != null : GpuTotal(e["gpu"]) != null);
        var ld = Has(l) ? Durations(context, left, lwin, l, side) : new List<double>();
        var rd = Has(r) ? Durations(context, right, rwin, r, side) : new List<double>();
        return ld.Count == 0 && rd.Count == 0 ? null : TimingSignificance.Compare(ld, rd, bins);
    }

    /// <summary>Durations of one event's executions on one side whose begin lies in the window (PIX's PixEventDuration membership): a filter over timing.executions.</summary>
    private static List<double> Durations(OperationContext context, string capture, JsonNode? win, JsonObject? ev, string side)
    {
        if (ev == null) return new List<double>();
        double? b = Bound(win, "beginNs"), e = Bound(win, "endNs");
        var args = new Dictionary<string, string?>
        {
            ["capture"] = capture,
            ["event-id"] = ev["eventId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture),
            ["side"] = side,
            ["range"] = b == null ? "all" : null,
            ["begin-ns"] = b is double bb ? ((long)bb).ToString(CultureInfo.InvariantCulture) : null,
        };
        var (ex, _) = TimingCompose.CallAll(context, "timing.executions", "executions", args);
        return ex.Where(x => e == null || x["beginNs"]!.GetValue<long>() <= e).Select(x => (double)x["durationNs"]!.GetValue<long>()).ToList();
    }

    private static List<double> CounterValues(OperationContext context, Dictionary<string, string?> win, JsonObject? c)
    {
        if (c == null) return new List<double>();
        var (samples, _) = TimingCompose.CallAll(context, "timing.counters", "samples", win.With("counter-id", c["counterId"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture)));
        return samples.Select(x => TimingStats.Num(x["value"])).Where(v => v != null).Select(v => v!.Value).ToList();
    }

    private static string Presence(JsonObject? l, JsonObject? r) => l != null && r != null ? "both" : l != null ? "left-only" : "right-only";

    private static List<JsonObject> Join(List<JsonObject> l, List<JsonObject> r, Func<JsonObject, string> key, Func<string, JsonObject?, JsonObject?, JsonObject> make)
    {
        var lk = l.GroupBy(key).ToDictionary(g => g.Key, g => g.First());
        var rk = r.GroupBy(key).ToDictionary(g => g.Key, g => g.First());
        return lk.Keys.Union(rk.Keys).OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => make(k, lk.GetValueOrDefault(k), rk.GetValueOrDefault(k))).ToList();
    }

    /// <summary>Sums the per-queue GPU statistics of one event (count, total) into one object.</summary>
    private static JsonObject? GpuTotal(JsonNode? gpu)
    {
        if (gpu is not JsonArray a || a.Count == 0) return null;
        long count = a.Sum(x => x!["count"]!.GetValue<long>());
        long total = a.Sum(x => x!["totalNs"]?.GetValue<long>() ?? 0);
        return new JsonObject { ["count"] = count, ["totalNs"] = total, ["avgNs"] = count == 0 ? null : (double)total / count };
    }

    private static JsonObject? SideDelta(JsonNode? l, JsonNode? r)
    {
        if (l == null && r == null) return null;
        return new JsonObject
        {
            ["count"] = TimingStats.Delta(TimingStats.Num(l?["count"]), TimingStats.Num(r?["count"])),
            ["avgNs"] = TimingStats.Delta(TimingStats.Num(l?["avgNs"]), TimingStats.Num(r?["avgNs"])),
            ["totalNs"] = TimingStats.Delta(TimingStats.Num(l?["totalNs"]), TimingStats.Num(r?["totalNs"])),
        };
    }
}
