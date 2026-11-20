using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// T2.12: the derived (non-event) metric series of PIX's Metrics view, recomputed from the timing
/// SQLite facts with PixStorage's own rules (PIX 2610.28, read from the native <c>P3SQuery*Values</c>
/// exports of PixStorage.dll and matched value for value against them and against PIX's MCP
/// <c>tc_query_metric_value</c>; pix-cli never calls those exports).
/// <list type="bullet">
/// <item>100 ms grid (memory event rate, CPU usage): first point = window start rounded up to a
/// multiple of 100 ms, last = window end rounded down; a point at t covers [t, t + 100 ms) and
/// carries the time t. The last point may reach past the window end.</item>
/// <item>Win32 device utilisation / bandwidth: 1 ms slots from floor(start / 1 ms) to ceil(end / 1 ms);
/// a read or write marks the slots it touches (utilisation: 100 % per slot, bandwidth: + size / duration
/// in bytes per second, truncated to an integer); a point is emitted at every slot index divisible by
/// 100 with the average of the slots since the previous point (so the point at t covers slots
/// t − 99 ms … t, and the first point averages fewer slots). Bandwidth is reported in MB/s (/ 1e6).</item>
/// <item>Memory usage, leak size, API object memory, counter rates: one value per event.</item>
/// </list>
/// The aggregate of a window (PIX's <c>P3SQuery*Range</c>, what MCP <c>tc_query_metric_value</c>
/// returns) is count / min / max / sum / average over the points; for the leak size only the
/// points with a value above zero count (PIX's unfreed-allocation summary).
/// </summary>
internal static class MetricSeries
{
    public readonly record struct Point(long TimeNs, double Value, long SourceId);

    public sealed record Aggregate(long Count, double? Min, double? Max, double? Sum, double? Average);

    public const long GridNs = 100_000_000;

    /// <summary>PixStorage's 100 ms grid: first point time and point count for [start, end].</summary>
    public static (long First, long Count) Grid(long start, long end)
    {
        long first = start / GridNs * GridNs;
        if (first < start) first += GridNs;
        long l = end / GridNs * GridNs;
        long last = l - end == 0 || l < end ? l : l - GridNs;
        long count = (last - first) / GridNs + 1;
        return (first, Math.Max(0, count));
    }

    public static Aggregate Summarise(IEnumerable<Point> points, bool positiveOnly = false)
    {
        long n = 0;
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        foreach (var p in points)
        {
            if (positiveOnly && !(p.Value > 0)) continue;
            n++;
            sum += p.Value;
            if (p.Value < min) min = p.Value;
            if (p.Value > max) max = p.Value;
        }
        return n == 0 ? new Aggregate(0, null, null, null, null) : new Aggregate(n, min, max, sum, sum / n);
    }

    // ---- CPU memory (one allocator; events of the whole capture, time-ordered) --------------------------------------

    /// <summary>"Event Rate": allocation events (frees excluded) per 100 ms bucket [t, t + 100 ms), in events per second.</summary>
    public static List<Point> MemoryEventRate(IReadOnlyList<TimingMemoryOperation.Event> events, long start, long end)
    {
        var (first, count) = Grid(start, end);
        var allocs = events.Where(e => !e.IsFree).Select(e => e.Timestamp).OrderBy(t => t).ToArray();
        var points = new List<Point>((int)Math.Min(count, 1_000_000));
        for (long i = 0; i < count; i++)
        {
            long t = first + i * GridNs;
            long n = CountIn(allocs, t, t + GridNs - 1);
            points.Add(new Point(t, (double)(ulong)(n * 1_000_000_000L) / 100_000_000.0, 0));
        }
        return points;
    }

    /// <summary>"Memory Usage": live bytes of the allocator after each event (the T1.14 pairing), one point per event in [start, end].</summary>
    public static List<Point> MemoryUsage(IReadOnlyList<TimingMemoryOperation.Event> events, IReadOnlyList<AllocationPairing.Piece> pieces, long start, long end)
    {
        var added = new Dictionary<long, long>();
        var freed = new Dictionary<long, long>();
        foreach (var p in pieces)
        {
            added[p.AllocId] = added.GetValueOrDefault(p.AllocId) + p.Size;
            if (p.FreeId is long f) freed[f] = freed.GetValueOrDefault(f) + p.Size;
        }
        long live = 0;
        var points = new List<Point>();
        foreach (var e in events)
        {
            live += e.IsFree ? -freed.GetValueOrDefault(e.InstanceId) : added.GetValueOrDefault(e.InstanceId);
            if (e.Timestamp >= start && e.Timestamp <= end) points.Add(new Point(e.Timestamp, live, e.InstanceId));
        }
        return points;
    }

    /// <summary>"Unfreed Allocations": per allocation event in [start, end], its bytes never freed in the capture (outstandingSize).</summary>
    public static List<Point> MemoryLeakSize(IReadOnlyList<TimingMemoryOperation.Event> events, IReadOnlyList<AllocationPairing.Piece> pieces, long start, long end)
    {
        var unfreed = new Dictionary<long, long>();
        foreach (var p in pieces)
            if (p.FreeId == null) unfreed[p.AllocId] = unfreed.GetValueOrDefault(p.AllocId) + p.Size;
        return events.Where(e => !e.IsFree && e.Timestamp >= start && e.Timestamp <= end)
            .Select(e => new Point(e.Timestamp, unfreed.GetValueOrDefault(e.InstanceId), e.InstanceId)).ToList();
    }

    // ---- Win32 device -------------------------------------------------------------------------------------------------

    public readonly record struct DeviceOp(long Begin, long End, long Size, long Type);

    /// <summary>Drive utilisation (%) or bandwidth (MB/s) of one device: PixStorage's 1 ms slot rule (see the class summary).</summary>
    public static List<Point> DeviceUsage(IReadOnlyList<DeviceOp> ops, long start, long end, bool bandwidth)
    {
        const long Ms = 1_000_000;
        var points = new List<Point>();
        if (end < start || start == end) return points;
        long ms0 = start / Ms;
        long ms1 = end / Ms + (end != end / Ms * Ms ? 1 : 0);
        long n = ms1 - ms0;
        if (n <= 0) return points;
        var slots = new int[n];
        foreach (var op in ops)
        {
            if (op.Type is not (4 or 5)) continue;   // reads and writes only
            if (op.End <= ms0 * Ms || op.Begin >= ms1 * Ms) continue;
            long lo = Math.Max(ms0, op.Begin / Ms);
            long hi = Math.Min(ms1, op.End / Ms + (op.End != op.End / Ms * Ms ? 1 : 0));
            int rate = 0;
            if (bandwidth && op.End != op.Begin)
                rate = unchecked((int)(long)(op.Size * 1_000_000_000.0 / (op.End - op.Begin)));
            for (long m = lo; m < hi; m++)
            {
                if (!bandwidth) { if (slots[m - ms0] == 0) slots[m - ms0] = 100; }
                else slots[m - ms0] = unchecked(slots[m - ms0] + rate);
            }
        }
        double sum = 0, cnt = 0;
        for (long i = 0; i < n; i++)
        {
            long abs = ms0 + i;
            cnt += 1;
            sum += (uint)slots[i];
            if (abs % 100 == 0)
            {
                double v = sum / cnt;
                if (bandwidth) v /= 1_000_000.0;
                points.Add(new Point(abs * Ms, v, 0));
                sum = 0;
                cnt = 0;
            }
        }
        return points;
    }

    // ---- CPU usage ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// "CPU n" usage (%) per 100 ms bucket [t, t + 100 ms): the time between two consecutive switches on the core counts
    /// as busy when the earlier switch's incoming thread or the later switch's outgoing thread is counted (PIX credits a
    /// run to either end of it, which differs from P3SQueryCoreThreadRuns only where the switch stream lost events).
    /// counted: a thread of the process, or with allProcesses every thread but the idle thread (procThreadId 0).
    /// Before the core's first switch the time is busy when the core's starting thread (Cores.StartingThreadId) or that
    /// switch's outgoing thread is counted; after its last switch, when that switch's incoming thread is counted.
    /// </summary>
    public static List<Point> CpuUsage(IReadOnlyList<ContextSwitches.Switch> coreSwitches, long? startingThread, long start, long end, Func<long, bool> counted)
    {
        var (first, count) = Grid(start, end);
        var busy = new List<(long A, long B)>();
        if (coreSwitches.Count > 0 && ((startingThread is long st && counted(st)) || counted(coreSwitches[0].From)))
            busy.Add((long.MinValue, coreSwitches[0].Timestamp));
        for (int i = 1; i < coreSwitches.Count; i++)
        {
            long a = coreSwitches[i - 1].Timestamp, b = coreSwitches[i].Timestamp;
            if (b > a && (counted(coreSwitches[i - 1].To) || counted(coreSwitches[i].From))) busy.Add((a, b));
        }
        if (coreSwitches.Count > 0 && counted(coreSwitches[^1].To)) busy.Add((coreSwitches[^1].Timestamp, long.MaxValue));
        var points = new List<Point>((int)Math.Min(count, 1_000_000));
        int k = 0;
        for (long i = 0; i < count; i++)
        {
            long lo = first + i * GridNs, hi = lo + GridNs;
            while (k < busy.Count && busy[k].B <= lo) k++;
            long run = 0;
            for (int j = k; j < busy.Count && busy[j].A < hi; j++)
                run += Math.Min(hi, busy[j].B) - Math.Max(lo, busy[j].A);
            points.Add(new Point(lo, run / 1_000_000.0, 0));
        }
        return points;
    }

    // ---- D3D API object memory ----------------------------------------------------------------------------------------

    public readonly record struct ApiObject(long Id, long Create, long? Free, long Base, long Size);

    /// <summary>
    /// "D3D API Resources and Heaps": bytes covered by the union of the live objects' [BaseAddress, BaseAddress + AllocationSize)
    /// ranges, evaluated at every create (CreateTimestamp) and free (FreeTimestamp) in [start, end]; a point whose value equals
    /// the previous point of the window is not emitted.
    /// </summary>
    public static List<Point> ApiObjectMemory(IReadOnlyList<ApiObject> objects, long start, long end)
    {
        var events = new List<(long T, int Order, long Id, bool Add, long Lo, long Hi)>();
        foreach (var o in objects)
        {
            if (o.Size <= 0) continue;
            events.Add((o.Create, 1, o.Id, true, o.Base, o.Base + o.Size));
            if (o.Free is long f) events.Add((f, 0, o.Id, false, o.Base, o.Base + o.Size));
        }
        events.Sort((x, y) => x.T != y.T ? x.T.CompareTo(y.T) : x.Order != y.Order ? x.Order.CompareTo(y.Order) : x.Id.CompareTo(y.Id));
        // Elementary segments between all range boundaries; covered bytes kept incrementally.
        var coords = events.SelectMany(e => new[] { e.Lo, e.Hi }).Distinct().OrderBy(x => x).ToArray();
        var depth = new int[Math.Max(0, coords.Length - 1)];
        long covered = 0;
        var points = new List<Point>();
        double? last = null;
        foreach (var e in events)
        {
            for (int i = Array.BinarySearch(coords, e.Lo); i < depth.Length && coords[i] < e.Hi; i++)
            {
                if (e.Add) { if (depth[i]++ == 0) covered += coords[i + 1] - coords[i]; }
                else if (--depth[i] == 0) covered -= coords[i + 1] - coords[i];
            }
            if (e.T < start || e.T > end) continue;
            double v = covered;
            if (last == v) continue;
            points.Add(new Point(e.T, v, 0));
            last = v;
        }
        return points;
    }

    // ---- counter rate -------------------------------------------------------------------------------------------------

    public readonly record struct CounterSample(long RowId, long TimeNs, double Value);

    /// <summary>
    /// Counter value per second of the interval since the previous sample (PIX's PixCounterRateSeconds), per stored
    /// PixCounterRange row (rowid / 5000): the previous time restarts at 0 for each row (so the first sample of a window that
    /// starts inside a row is divided by its own timestamp), and a row's very first sample takes the second sample's rate
    /// (0 when the row holds one sample).
    /// </summary>
    public static List<Point> CounterRateSeconds(IReadOnlyList<CounterSample> samples, long start, long end, int rowSize = 5000)
    {
        var points = new List<Point>();
        foreach (var row in samples.GroupBy(s => s.RowId / rowSize).OrderBy(g => g.Key))
        {
            var r = row.OrderBy(s => s.RowId).ToList();
            long prev = 0;
            for (int i = 0; i < r.Count; i++)
            {
                var s = r[i];
                if (s.TimeNs < start) continue;
                if (s.TimeNs > end) break;
                double v;
                if (i == 0) v = r.Count < 2 ? 0 : Rate(r[1].Value, r[1].TimeNs, s.TimeNs);
                else v = Rate(s.Value, s.TimeNs, prev);
                points.Add(new Point(s.TimeNs, v, s.RowId));
                prev = s.TimeNs;
            }
        }
        return points;
    }

    private static double Rate(double value, long t, long prev) => value / ((t - prev) / 1_000_000_000.0);

    private static long CountIn(long[] sorted, long lo, long hi)
    {
        int a = LowerBound(sorted, lo), b = LowerBound(sorted, hi + 1);
        return b - a;
    }

    private static int LowerBound(long[] a, long x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] < x) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
