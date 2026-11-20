using System.Text.Json.Nodes;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// T1.12 event attribution: the stack of CPU PIX events enclosing a timestamp on one thread,
/// from <c>PixCpuExecution</c> (the table behind timing.executions). PIX's own rule
/// (<c>PixEventStackCache</c> in Microsoft.PIX.TimingCaptures, 2610.28): walk the levels from 0
/// upwards; at each level take the execution with the greatest begin &lt;= t and keep it when its end
/// &gt;= t (both ends inclusive); stop at the first level without one. PixStorage's
/// <c>PixSampleEnclosingEvent</c> virtual table gives the same attribution for CPU samples and is used
/// as PIX's own answer for them.
/// </summary>
public sealed class PixEventStacks
{
    public sealed record Execution(long InstanceId, long Begin, long End, long Level, long EventId);

    public sealed record Frame(long Level, long EventId, string? Name, long Begin, long End, long? InstanceId)
    {
        public JsonObject ToJson() => new()
        {
            ["level"] = Level,
            ["eventId"] = EventId,
            ["name"] = Name,
            ["beginNs"] = Begin,
            ["endNs"] = End,
            ["executionRowId"] = InstanceId,
        };
    }

    private readonly Dictionary<long, Execution[][]> byThread = new();
    private readonly Dictionary<long, string?> names;

    public Dictionary<long, string?> Names => names;

    private PixEventStacks(Dictionary<long, string?> names) => this.names = names;

    /// <summary>PixEventInfo id → name.</summary>
    public static Dictionary<long, string?> EventNames(TimingDatabase db) =>
        db.Rows("select e.Id, s.Value name from PixEventInfo e left join Strings s on s.Id = e.NameId")
            .ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);

    /// <summary>
    /// Loads the CPU executions of the given threads (procThreadIds) that overlap [begin, end]
    /// (every row of those threads' Threads rows; a procThreadId can own several rows).
    /// </summary>
    public static PixEventStacks Load(TimingDatabase db, IEnumerable<long> procThreadIds, long begin, long end)
    {
        var s = new PixEventStacks(EventNames(db));
        foreach (long ptid in procThreadIds.Distinct())
        {
            var rows = db.Rows(@"select e.rowid id, e.BeginTimestamp b, e.EndTimestamp en, e.Level lvl, e.EventId ev from PixCpuExecution e
                                 where +e.ThreadRowId in (select Id from Threads where ProcThreadId = $p) and +e.EndTimestamp >= $b and +e.BeginTimestamp <= $e
                                 order by e.Level, e.BeginTimestamp, e.rowid", ("$p", ptid), ("$b", begin), ("$e", end));
            var execs = rows.Select(r => new Execution(TimingCommon.L(r["id"]), TimingCommon.L(r["b"]), TimingCommon.L(r["en"]), TimingCommon.L(r["lvl"]), TimingCommon.L(r["ev"]))).ToList();
            int levels = execs.Count == 0 ? 0 : (int)execs.Max(e => e.Level) + 1;
            var arr = new Execution[levels][];
            for (int l = 0; l < levels; l++) arr[l] = execs.Where(e => e.Level == l).ToArray();
            s.byThread[ptid] = arr;
        }
        return s;
    }

    public int Levels(long procThreadId) => byThread.TryGetValue(procThreadId, out var a) ? a.Length : 0;

    /// <summary>The enclosing PIX events at <paramref name="t"/>, outermost first; empty when none.</summary>
    public List<Frame> At(long procThreadId, long t)
    {
        var result = new List<Frame>();
        if (!byThread.TryGetValue(procThreadId, out var levels)) return result;
        for (int l = 0; l < levels.Length; l++)
        {
            var list = levels[l];
            int lo = 0, hi = list.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (list[mid].Begin <= t) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found < 0 || list[found].End < t) break;
            var e = list[found];
            result.Add(new Frame(e.Level, e.EventId, names.GetValueOrDefault(e.EventId), e.Begin, e.End, e.InstanceId));
        }
        return result;
    }

    public static JsonArray? ToJson(List<Frame> stack) => stack.Count == 0 ? null : new JsonArray(stack.Select(f => (JsonNode)f.ToJson()).ToArray());

    /// <summary>"Outer / Inner" display path, as the GUI's PIX Event Stack column joins names.</summary>
    public static string? Path(List<Frame> stack) => stack.Count == 0 ? null : string.Join(" / ", stack.Select(f => f.Name ?? ("event " + f.EventId)));

    /// <summary>
    /// PIX's own attribution of CPU samples (PixStorage virtual table PixSampleEnclosingEvent; the
    /// hidden columns ProcThreadId, StartTime, EndTime are its required constraints). Keyed by sample
    /// timestamp; each list is outermost first.
    /// </summary>
    public static Dictionary<long, List<Frame>> SampleEnclosingEvents(TimingDatabase db, long procThreadId, long begin, long end, Dictionary<long, string?> names)
    {
        var d = new Dictionary<long, List<Frame>>();
        foreach (var r in db.Rows("select Timestamp t, Level l, EventId ev, BeginTimestamp b, EndTimestamp e from PixSampleEnclosingEvent where ProcThreadId = $p and StartTime = $b and EndTime = $e",
                     ("$p", procThreadId), ("$b", begin), ("$e", end)))
        {
            long t = TimingCommon.L(r["t"]), ev = TimingCommon.L(r["ev"]);
            if (!d.TryGetValue(t, out var list)) d[t] = list = new List<Frame>();
            list.Add(new Frame(TimingCommon.L(r["l"]), ev, names.GetValueOrDefault(ev), TimingCommon.L(r["b"]), TimingCommon.L(r["e"]), null));
        }
        foreach (var list in d.Values) list.Sort((a, b) => a.Level.CompareTo(b.Level));
        return d;
    }
}
