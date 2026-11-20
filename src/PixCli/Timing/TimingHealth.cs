using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Data health of a timing capture: lost ETW events/buffers (CaptureStats), data PIX dropped per lane
/// (DroppedData), truncation (TruncatedData) and capture messages (Messages). Lets atoms and Skills say
/// "incomplete" instead of silently reporting fewer records (AGENTS.md rule 9).
/// </summary>
public static class TimingHealth
{
    /// <summary>
    /// DroppedData.Type → PIX's DroppedDataCounts field. Proven by summing DroppedData.Count per type and
    /// matching P3SQueryDroppedDataCounts on three 2610.28 captures (fixture-timing, fixture-timing-full,
    /// oracle-timing). Other types are reported as unmapped, never guessed.
    /// </summary>
    private static readonly Dictionary<long, string> Families = new()
    {
        [3] = "ContextSwitch",
        [7] = "CpuSample",
        [8] = "FileData",
    };

    public static string? FamilyName(long type) => Families.TryGetValue(type, out var n) ? n : null;

    public sealed record Dropped(long Type, long Records, long Count, long Lanes, long First, long Last);

    public static List<Dropped> DroppedByType(TimingDatabase db) =>
        db.Rows("select Type, count(*) n, sum(Count) c, count(distinct LaneId) lanes, min(BeginTimestamp) b, max(EndTimestamp) e from DroppedData group by Type order by Type")
            .Select(r => new Dropped(TimingCommon.L(r["Type"]), TimingCommon.L(r["n"]), TimingCommon.L(r["c"]), TimingCommon.L(r["lanes"]), TimingCommon.L(r["b"]), TimingCommon.L(r["e"])))
            .ToList();

    /// <summary>
    /// Lost ETW events and buffers. CaptureStats holds cumulative checkpoints (EventCount and ByteCount
    /// never decrease, observed), so the totals are the maxima. Matched P3S CaptureFacts LostEtwEvents /
    /// LostEtwBuffers on the fixtures (all 0). null fields = no checkpoint rows (unknown).
    /// </summary>
    public static JsonObject LostEtw(TimingDatabase db)
    {
        var r = db.Rows("select count(*) n, max(LostEtwEventCount) ev, max(LostEtwBufferCount) buf, max(EventCount) events, max(ByteCount) bytes from CaptureStats")[0];
        long n = TimingCommon.L(r["n"]);
        return new JsonObject
        {
            ["state"] = n == 0 ? "unknown" : "recorded",
            ["lostEvents"] = n == 0 ? null : TimingCommon.L(r["ev"]),
            ["lostBuffers"] = n == 0 ? null : TimingCommon.L(r["buf"]),
            ["checkpoints"] = n,
            ["eventsWritten"] = n == 0 ? null : TimingCommon.L(r["events"]),
            ["bytesWritten"] = n == 0 ? null : TimingCommon.L(r["bytes"]),
            ["basis"] = "CaptureStats (cumulative checkpoints; totals = maxima)",
        };
    }

    public static JsonObject DroppedJson(Dropped d) => new()
    {
        ["type"] = d.Type,
        ["family"] = FamilyName(d.Type),
        ["dropped"] = d.Count,
        ["records"] = d.Records,
        ["lanes"] = d.Lanes,
        ["firstNs"] = d.First,
        ["lastNs"] = d.Last,
    };

    /// <summary>Verdict plus the families that are known to be incomplete.</summary>
    public static JsonObject Summary(TimingDatabase db)
    {
        var lost = LostEtw(db);
        var dropped = DroppedByType(db);
        var incomplete = new JsonArray();
        if ((lost["lostEvents"]?.GetValue<long>() ?? 0) > 0 || (lost["lostBuffers"]?.GetValue<long>() ?? 0) > 0) incomplete.Add("etw (lost events or buffers: every family may miss records)");
        foreach (var d in dropped.Where(d => d.Count > 0))
            incomplete.Add((FamilyName(d.Type) ?? "unmapped type " + d.Type.ToString(CultureInfo.InvariantCulture)) + ": " + d.Count.ToString(CultureInfo.InvariantCulture) + " dropped on " + d.Lanes.ToString(CultureInfo.InvariantCulture) + " lanes");
        long truncated = db.Scalar<long>("select coalesce(sum(Count), 0) from TruncatedData");
        return new JsonObject
        {
            ["verdict"] = lost["state"]!.GetValue<string>() == "unknown" ? "unknown" : incomplete.Count > 0 ? "incomplete" : "complete",
            ["incomplete"] = incomplete,
            ["lostEtwEvents"] = lost["lostEvents"]?.DeepClone(),
            ["lostEtwBuffers"] = lost["lostBuffers"]?.DeepClone(),
            ["droppedTotal"] = dropped.Sum(d => d.Count),
            ["truncatedCount"] = truncated,
            ["note"] = "verdict covers lost ETW data and PIX's per-lane dropped data; TruncatedData is reported raw (its meaning is not established). Details: timing.health.",
        };
    }
}
