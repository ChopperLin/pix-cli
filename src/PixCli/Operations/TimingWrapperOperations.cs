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
        "Comparison view: --section events (CPU/GPU count, avg and total duration per PIX event name) or counters (mean/min/max per counter name) for --capture vs --other (default: the same capture with --other-begin-ns/--other-end-ns/--other-range). Joined by name; counter ids are per capture. Wrapper over timing.events / timing.counters / timing.metrics. Paged.",
        "wrapper", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("other", "path", false, "Right-hand timing capture. Default: --capture (compare two windows)."),
            new ParameterSpec("section", "string", false, "events | counters.", "events"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            new ParameterSpec("other-range", "string", false, "Window of the right side (default: same as left)."),
            new ParameterSpec("other-begin-ns", "int", false, "Right-side window start (ns)."),
            new ParameterSpec("other-end-ns", "int", false, "Right-side window end (ns)."),
            new ParameterSpec("sort", "string", false, "name | delta (largest |percentChange| of the average first).", "name"),
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.3" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string left = context.Args.Get("capture") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.");
        string right = context.Args.Get("other") ?? left;
        string section = context.Args.Get("section") ?? "events";
        if (section is not ("events" or "counters")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--section must be events or counters.");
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
            && lw["range"] == rw["range"] && lw["begin-ns"] == rw["begin-ns"] && lw["end-ns"] == rw["end-ns"])
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Both sides are the same capture and window; pass --other or a different --other-* window.");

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
                return new JsonObject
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
                         "Events: executions fully inside each window; gpu sums all queues. No significance test is made: that judgement stays with the caller.";
        return result;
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
