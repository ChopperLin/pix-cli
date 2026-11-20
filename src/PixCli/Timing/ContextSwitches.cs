using System.Text.Json.Nodes;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Context switches from PixStorage's <c>ContextSwitch</c> virtual table (rowid = the instance id
/// PIX's timing MCP server reports), readying info from <c>ReadyThread</c> and switch callstacks
/// from <c>PixThreadCallstack</c>. Observed stack semantics (matched PIX's MCP server on the fixture):
/// the stack recorded at a switch belongs to the incoming thread (toStackId); a thread's
/// switch-out stack (fromStackId) is the stack recorded at its next switch-in; the readying stack is
/// the readying thread's stack at the ready timestamp.
/// </summary>
public static class ContextSwitches
{
    public sealed record Switch(long InstanceId, long Core, long Timestamp, long From, long To, long ReadyId, long FromPriority, long ToPriority, long WaitReason);

    public sealed record Ready(long Id, long Timestamp, long Core, long AdjustReason, long AdjustIncrement, long? ReadyingProcThreadId);

    private const string Columns = "rowid id, Core, Timestamp, FromProcThreadId, ToProcThreadId, ReadyThreadId, FromThreadPriority, ToThreadPriority, FromThreadWaitReason";

    public static List<Switch> Query(TimingDatabase db, string where, long begin, long end, params (string, object?)[] p)
    {
        var parameters = p.Concat(new (string, object?)[] { ("$b", begin), ("$e", end) }).ToArray();
        return db.Rows($"select {Columns} from ContextSwitch where ({where}) and +Timestamp >= $b and +Timestamp <= $e order by Timestamp, id", parameters)
            .Select(r => new Switch(TimingCommon.L(r["id"]), TimingCommon.L(r["Core"]), TimingCommon.L(r["Timestamp"]),
                TimingCommon.L(r["FromProcThreadId"]), TimingCommon.L(r["ToProcThreadId"]), TimingCommon.L(r["ReadyThreadId"]),
                TimingCommon.L(r["FromThreadPriority"]), TimingCommon.L(r["ToThreadPriority"]), TimingCommon.L(r["FromThreadWaitReason"]))).ToList();
    }

    public static List<Switch> ForThread(TimingDatabase db, long procThreadId, long begin, long end) =>
        Query(db, "+FromProcThreadId = $t or +ToProcThreadId = $t", begin, end, ("$t", procThreadId));

    public static List<Switch> ForCore(TimingDatabase db, long core, long begin, long end) =>
        Query(db, "+Core = $c", begin, end, ("$c", core));

    public static List<Switch> ForProcess(TimingDatabase db, long pid, long begin, long end) =>
        Query(db, "(+FromProcThreadId >> 32) = $p or (+ToProcThreadId >> 32) = $p", begin, end, ("$p", pid));

    /// <summary>
    /// The core running the thread at time t, as PIX's QueryCoreForThreadAtTime answers (matched on 1,005 random
    /// (thread, time) probes of the oracle capture, which has switches lost in recording): the thread's first switch
    /// at or after t decides (a switch-out: its core; a switch-in: not running); with no later switch, its last switch
    /// before t (a switch-in: its core). So the running interval is (switch-in, switch-out]. null = not running (PIX:
    /// core 0xFFFFFFFF).
    /// </summary>
    public static long? CoreForThreadAt(TimingDatabase db, long procThreadId, long t)
    {
        var next = db.Rows("select Core c, FromProcThreadId f, ToProcThreadId t from ContextSwitch where (+FromProcThreadId = $p or +ToProcThreadId = $p) and +Timestamp >= $t order by Timestamp, rowid limit 1",
            ("$p", procThreadId), ("$t", t));
        if (next.Count == 1)
            return TimingCommon.L(next[0]["f"]) == procThreadId && TimingCommon.L(next[0]["t"]) != procThreadId ? TimingCommon.L(next[0]["c"]) : null;
        var prior = db.Rows("select Core c, FromProcThreadId f, ToProcThreadId t from ContextSwitch where (+FromProcThreadId = $p or +ToProcThreadId = $p) and +Timestamp < $t order by Timestamp desc, rowid desc limit 1",
            ("$p", procThreadId), ("$t", t));
        return prior.Count == 1 && TimingCommon.L(prior[0]["t"]) == procThreadId && TimingCommon.L(prior[0]["f"]) != procThreadId ? TimingCommon.L(prior[0]["c"]) : null;
    }

    public static Dictionary<long, Ready> ReadyInfo(TimingDatabase db, IEnumerable<long> readyIds)
    {
        var d = new Dictionary<long, Ready>();
        foreach (var chunk in readyIds.Where(i => i > 0).Distinct().Chunk(500))
        {
            foreach (var r in db.Rows($@"select r.Id, r.Timestamp, r.Core, r.AdjustReason, r.AdjustIncrement, t.ProcThreadId
                                         from ReadyThread r left join Threads t on t.Id = r.ReadyingThreadRowId where r.Id in ({TimingTrack.InList(chunk)})"))
            {
                d[TimingCommon.L(r["Id"])] = new Ready(TimingCommon.L(r["Id"]), TimingCommon.L(r["Timestamp"]), TimingCommon.L(r["Core"]),
                    TimingCommon.L(r["AdjustReason"]), TimingCommon.L(r["AdjustIncrement"]), r["ProcThreadId"] is null ? null : TimingCommon.L(r["ProcThreadId"]));
            }
        }
        return d;
    }

    /// <summary>StackId per (tid, timestamp) for the given keys, from PixThreadCallstack.</summary>
    public static Dictionary<(long Tid, long Ts), long> Stacks(TimingDatabase db, ICollection<(long Tid, long Ts)> keys)
    {
        var d = new Dictionary<(long, long), long>();
        if (keys.Count == 0) return d;
        var want = keys.ToHashSet();
        long min = keys.Min(k => k.Ts), max = keys.Max(k => k.Ts);
        string tids = TimingTrack.InList(keys.Select(k => k.Tid));
        foreach (var r in db.Rows($"select OSThreadId t, Timestamp ts, StackId s from PixThreadCallstack where +OSThreadId in ({tids}) and +Timestamp >= $a and +Timestamp <= $z order by rowid",
                     ("$a", min), ("$z", max)))
        {
            var k = (TimingCommon.L(r["t"]), TimingCommon.L(r["ts"]));
            if (want.Contains(k)) d.TryAdd(k, TimingCommon.L(r["s"])); // several stacks at one (tid, ts) happen; PIX takes the first
        }
        return d;
    }

    /// <summary>
    /// The (tid, timestamp) keys that carry more than one PixThreadCallstack row. Observed on 2610.28
    /// (fixture-timing-full.wpix, main thread: 69 samples, 6 switch-ins): PIX's per-item MCP queries
    /// take the first stack, while its GUI aggregation (P3SQueryAggregateStackSamples /
    /// P3SQueryAggregateContextSwitchStacks) files such items under stack 0 (no stack).
    /// </summary>
    public static HashSet<(long Tid, long Ts)> AmbiguousStacks(TimingDatabase db, ICollection<(long Tid, long Ts)> keys)
    {
        var amb = new HashSet<(long, long)>();
        if (keys.Count == 0) return amb;
        var want = keys.ToHashSet();
        var seen = new HashSet<(long, long)>();
        long min = keys.Min(k => k.Ts), max = keys.Max(k => k.Ts);
        foreach (var r in db.Rows($"select OSThreadId t, Timestamp ts from PixThreadCallstack where +OSThreadId in ({TimingTrack.InList(keys.Select(k => k.Tid))}) and +Timestamp >= $a and +Timestamp <= $z",
                     ("$a", min), ("$z", max)))
        {
            var k = (TimingCommon.L(r["t"]), TimingCommon.L(r["ts"]));
            if (want.Contains(k) && !seen.Add(k)) amb.Add(k);
        }
        return amb;
    }

    /// <summary>Full JSON for a page of switches: names, wait reason, ready info, stack ids.</summary>
    public static List<JsonObject> Decorate(TimingDatabase db, IReadOnlyList<Switch> page, Dictionary<long, string?> threadNames)
    {
        var ready = ReadyInfo(db, page.Select(s => s.ReadyId));

        // fromStackId: the outgoing thread's next switch-in after this switch.
        var fromThreads = page.Select(s => s.From).Distinct().ToList();
        var nextIn = new Dictionary<long, List<long>>();
        if (fromThreads.Count > 0)
        {
            long minTs = page.Min(s => s.Timestamp);
            foreach (var r in db.Rows($"select ToProcThreadId t, Timestamp ts from ContextSwitch where +ToProcThreadId in ({TimingTrack.InList(fromThreads)}) and +Timestamp > $m order by Timestamp",
                         ("$m", minTs)))
            {
                long t = TimingCommon.L(r["t"]);
                if (!nextIn.TryGetValue(t, out var list)) nextIn[t] = list = new List<long>();
                list.Add(TimingCommon.L(r["ts"]));
            }
        }
        long? NextSwitchIn(long thread, long ts)
        {
            if (!nextIn.TryGetValue(thread, out var list)) return null;
            int i = list.BinarySearch(ts + 1);
            if (i < 0) i = ~i;
            return i < list.Count ? list[i] : null;
        }

        var keys = new HashSet<(long, long)>();
        foreach (var s in page)
        {
            keys.Add((TimingTrack.Tid(s.To), s.Timestamp));
            if (NextSwitchIn(s.From, s.Timestamp) is long n) keys.Add((TimingTrack.Tid(s.From), n));
            if (ready.TryGetValue(s.ReadyId, out var rd) && rd.ReadyingProcThreadId is long rp) keys.Add((TimingTrack.Tid(rp), rd.Timestamp));
        }
        var stacks = Stacks(db, keys);
        long? StackAt(long thread, long? ts) => ts is long t && stacks.TryGetValue((TimingTrack.Tid(thread), t), out long id) ? id : null;

        return page.Select(s =>
        {
            JsonObject? readyJson = null;
            if (ready.TryGetValue(s.ReadyId, out var rd))
            {
                readyJson = new JsonObject
                {
                    ["readyThreadId"] = rd.Id,
                    ["timestampNs"] = rd.Timestamp,
                    ["readyBeforeSwitchNs"] = s.Timestamp - rd.Timestamp,
                    ["core"] = rd.Core,
                    ["readyingProcThreadId"] = rd.ReadyingProcThreadId,
                    ["readyingPid"] = rd.ReadyingProcThreadId is long rp ? TimingTrack.Pid(rp) : null,
                    ["readyingTid"] = rd.ReadyingProcThreadId is long rt ? TimingTrack.Tid(rt) : null,
                    ["adjustReason"] = TimingTrack.AdjustReasonName(rd.AdjustReason) ?? rd.AdjustReason.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["adjustIncrement"] = rd.AdjustIncrement,
                    ["readyingStackId"] = rd.ReadyingProcThreadId is long rs ? StackAt(rs, rd.Timestamp) : null,
                };
            }
            return new JsonObject
            {
                ["instanceId"] = s.InstanceId,
                ["timestampNs"] = s.Timestamp,
                ["core"] = s.Core,
                ["from"] = ThreadJson(s.From, threadNames, s.FromPriority),
                ["to"] = ThreadJson(s.To, threadNames, s.ToPriority),
                ["fromWaitReason"] = TimingTrack.WaitReasonName(s.WaitReason),
                ["fromWaitReasonValue"] = s.WaitReason,
                ["ready"] = readyJson,
                ["toStackId"] = StackAt(s.To, s.Timestamp),
                ["fromStackId"] = StackAt(s.From, NextSwitchIn(s.From, s.Timestamp)),
            };
        }).ToList();
    }

    private static JsonObject ThreadJson(long procThreadId, Dictionary<long, string?> names, long priority) => new()
    {
        ["procThreadId"] = procThreadId,
        ["pid"] = TimingTrack.Pid(procThreadId),
        ["tid"] = TimingTrack.Tid(procThreadId),
        ["name"] = names.TryGetValue(procThreadId, out var n) ? n : null,
        ["idle"] = procThreadId == 0,
        ["priority"] = priority,
    };

    /// <summary>
    /// Thread lane summary within [begin, end]: time running (switch-in to switch-out, clipped to the
    /// window; a window that opens with a switch-out counts as running from its begin), time ready
    /// (ready timestamp to switch-in, clipped) and the wait reasons of its switch-outs.
    /// </summary>
    public static JsonObject ThreadSummary(long thread, IReadOnlyList<Switch> switches, long begin, long end, Dictionary<long, Ready>? ready)
    {
        long running = 0, readyNs = 0, ins = 0, outs = 0;
        long? runningSince = null;
        bool first = true;
        var reasons = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var s in switches)
        {
            if (s.To == thread && s.From != thread)
            {
                ins++;
                runningSince = s.Timestamp;
                if (ready != null && ready.TryGetValue(s.ReadyId, out var r))
                    readyNs += Math.Max(0, s.Timestamp - Math.Max(r.Timestamp, begin));
            }
            else if (s.From == thread && s.To != thread)
            {
                outs++;
                long start = runningSince ?? (first && begin != long.MinValue ? begin : s.Timestamp);
                running += s.Timestamp - start;
                runningSince = null;
                string key = TimingTrack.WaitReasonName(s.WaitReason) ?? "value " + s.WaitReason;
                reasons[key] = reasons.TryGetValue(key, out long c) ? c + 1 : 1;
            }
            first = false;
        }
        bool openAtEnd = runningSince != null;
        if (runningSince is long since && end != long.MaxValue) running += end - since;
        return new JsonObject
        {
            ["switchIns"] = ins,
            ["switchOuts"] = outs,
            ["runningNs"] = running,
            ["readyNs"] = ready == null ? null : readyNs,
            ["runningAtWindowEnd"] = openAtEnd,
            ["waitReasons"] = new JsonObject(reasons.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
        };
    }
}
