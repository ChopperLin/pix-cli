using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// CPU timer samples: plain table <c>CpuSample(Core, Timestamp, ProcThreadId)</c>; a sample's
/// callstack is the <c>PixThreadCallstack</c> entry of its thread at the same timestamp (matched
/// PIX's MCP server sample for sample on the fixture). Samples without such an entry have no
/// stack (e.g. threads outside the title process unless --stacks-for-all-processes was captured).
/// </summary>
public static class CpuSamples
{
    public sealed record Sample(long Timestamp, long Core, long ProcThreadId)
    {
        public long Pid => TimingTrack.Pid(ProcThreadId);
        public long Tid => TimingTrack.Tid(ProcThreadId);
    }

    public sealed record Scope(TimingTrack.ThreadRef? Thread, long? Pid, JsonObject Json);

    /// <summary>--thread/--tid → one thread; else --pid (default: the title process) → all its threads.</summary>
    public static Scope ResolveScope(OperationContext context, TimingDatabase db)
    {
        var thread = TimingTrack.ResolveThread(context, db);
        if (thread != null) return new Scope(thread, null, new JsonObject { ["kind"] = "thread", ["thread"] = thread.ToJson() });
        long pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
        return new Scope(null, pid, new JsonObject { ["kind"] = "process", ["pid"] = pid, ["image"] = TimingTrack.ProcessNames(db).GetValueOrDefault(pid) });
    }

    public static List<Sample> Query(TimingDatabase db, Scope scope, long begin, long end)
    {
        string where = scope.Thread != null ? "ProcThreadId = $t" : "(ProcThreadId >> 32) = $t";
        long key = scope.Thread?.ProcThreadId ?? scope.Pid!.Value;
        return db.Rows($"select Core, Timestamp, ProcThreadId from CpuSample where {where} and Timestamp >= $b and Timestamp <= $e order by Timestamp, Core",
                ("$t", key), ("$b", begin), ("$e", end))
            .Select(r => new Sample(TimingCommon.L(r["Timestamp"]), TimingCommon.L(r["Core"]), TimingCommon.L(r["ProcThreadId"]))).ToList();
    }

    /// <summary>Stack id per sample (null = no stack recorded at that sample).</summary>
    public static Dictionary<(long Tid, long Ts), long> StackIds(TimingDatabase db, IReadOnlyCollection<Sample> samples) =>
        samples.Count == 0 ? new() : ContextSwitches.Stacks(db, samples.Select(s => (s.Tid, s.Timestamp)).ToList());

    /// <summary>Timer sampling configuration (ProfileSourceConfig; interval in 100 ns units as ETW reports it).</summary>
    public static JsonArray ProfileSources(TimingDatabase db) => new(db.Rows(
            "select c.Source, c.Timestamp, c.OldInterval, c.NewInterval, s.Value d from ProfileSourceConfig c left join Strings s on s.Id = c.DescriptionId order by c.Timestamp, c.Source")
        .Select(r => (JsonNode)new JsonObject
        {
            ["source"] = TimingCommon.L(r["Source"]),
            ["timestampNs"] = TimingCommon.L(r["Timestamp"]),
            ["interval100ns"] = TimingCommon.L(r["NewInterval"]),
            ["intervalNs"] = TimingCommon.L(r["NewInterval"]) * 100,
            ["description"] = r["d"] as string,
        }).ToArray());

    public static JsonObject Recording(TimingDatabase db) => TimingTrack.Recording(db, "CaptureCpuSamples");

    public static JsonObject ByThread(IEnumerable<Sample> samples, Dictionary<(long, long), long> stacks, Dictionary<long, string?> names)
    {
        var o = new JsonObject();
        foreach (var g in samples.GroupBy(s => s.ProcThreadId).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
        {
            o[g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["tid"] = TimingTrack.Tid(g.Key),
                ["name"] = names.GetValueOrDefault(g.Key),
                ["samples"] = g.Count(),
                ["withStack"] = g.Count(s => stacks.ContainsKey((s.Tid, s.Timestamp))),
            };
        }
        return o;
    }
}
