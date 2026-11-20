using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T0.3: the Capture Details view (every CaptureData pair: stop time, target, PIX version, OS, CPU,
/// memory, machine, GPUs, capture options) and capture health: lost ETW events / buffers
/// (CaptureStats), data PIX dropped per lane and family (DroppedData), TruncatedData and capture
/// messages (Messages). Oracle: P3SQueryDroppedDataCounts, QueryCaptureFacts, QueryNextCaptureData,
/// QueryNextCaptureMessages (tools/probes/timing-p3s-oracle) and MCP tc_query_capture_facts.
/// </summary>
internal sealed class TimingHealthOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.health",
        "Capture Details (OS, CPU, GPU, machine, PIX version, stop time, capture options) and data health: lost ETW events/buffers, dropped data per family and lane, truncation, capture messages, with a complete/incomplete verdict. --view summary | dropped (paged lanes) | messages (paged).",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "summary | dropped | messages.", "summary"),
            new ParameterSpec("type", "int", false, "dropped: only this DroppedData type (see summary.health.dropped)."),
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "T0.3" });

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "summary";
        if (view is not ("summary" or "dropped" or "messages")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be summary, dropped or messages.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CaptureData, CaptureFacts, CaptureStats, DroppedData, TruncatedData, Messages");
        var sw = Stopwatch.StartNew();
        JsonObject result = view switch
        {
            "dropped" => DroppedLanes(context, db, page),
            "messages" => Messages(db, page),
            _ => Summary(context, db),
        };
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static JsonObject Summary(OperationContext context, TimingDatabase db)
    {
        var meta = db.Rows(@"select c.Id, n.Value name, v.Value value from CaptureData c
                             left join Strings n on n.Id = c.NameId left join Strings v on v.Id = c.ValueId order by c.Id");
        var metadata = new JsonArray();
        foreach (var r in meta)
        {
            string? name = r["name"] as string, value = r["value"] as string;
            var o = new JsonObject { ["name"] = name, ["value"] = value };
            // The per-processor nominal-frequency JSON is large; it is the input of CPU normalisation (T2.10).
            if (name == "ProcessorDeliveredPerformance" && !context.Detail && value != null)
                o["value"] = new JsonObject { ["omitted"] = true, ["bytes"] = value.Length, ["reason"] = "large; pass --detail for the raw JSON" };
            metadata.Add(o);
        }

        var facts = db.Facts();
        var known = new JsonObject();
        foreach (var (id, n) in TimingDatabase.KnownFacts) known[n] = facts.TryGetValue(id, out long v) ? v : null;
        known["processorCount"] = facts.TryGetValue(5, out long pc) ? pc : null;   // observed: id 5 = P3S CaptureFacts.ProcessorCount = Cores rows

        var stats = db.Rows("select Id, Timestamp, EventCount, ByteCount, LostEtwEventCount, LostEtwBufferCount from CaptureStats order by Id");
        var dropped = TimingHealth.DroppedByType(db);
        var truncated = db.Rows("select Id, Count from TruncatedData order by Id");
        long messages = db.Scalar<long>("select count(*) from Messages");
        return new JsonObject
        {
            ["metadata"] = metadata,
            ["facts"] = known,
            ["health"] = new JsonObject
            {
                ["summary"] = TimingHealth.Summary(db),
                ["lostEtw"] = TimingHealth.LostEtw(db),
                ["checkpoints"] = context.Detail ? new JsonArray(stats.Select(r => (JsonNode)new JsonObject
                {
                    ["id"] = TimingCommon.L(r["Id"]),
                    ["timestampNs"] = TimingCommon.L(r["Timestamp"]),
                    ["eventCount"] = TimingCommon.L(r["EventCount"]),
                    ["byteCount"] = TimingCommon.L(r["ByteCount"]),
                    ["lostEtwEvents"] = TimingCommon.L(r["LostEtwEventCount"]),
                    ["lostEtwBuffers"] = TimingCommon.L(r["LostEtwBufferCount"]),
                }).ToArray()) : null,
                ["dropped"] = new JsonObject
                {
                    ["total"] = dropped.Sum(d => d.Count),
                    ["byType"] = new JsonArray(dropped.Select(d => (JsonNode)TimingHealth.DroppedJson(d)).ToArray()),
                    ["note"] = "DroppedData rows per lane (laneId is an OS thread id for most rows; --view dropped pages them). family = PIX's DroppedDataCounts field; null = type not mapped.",
                },
                ["truncated"] = new JsonObject
                {
                    ["rows"] = new JsonArray(truncated.Select(r => (JsonNode)new JsonObject { ["id"] = TimingCommon.L(r["Id"]), ["count"] = TimingCommon.L(r["Count"]) }).ToArray()),
                    ["note"] = "TruncatedData raw rows; PIX's managed code never reads them and their meaning is not established.",
                },
                ["messages"] = messages,
            },
        };
    }

    private static JsonObject DroppedLanes(OperationContext context, TimingDatabase db, Page page)
    {
        long? type = TimingTrack.GetLong(context, "type");
        var rows = db.Rows("select Id, LaneId, Type, Count, BeginTimestamp, EndTimestamp from DroppedData" + (type != null ? " where Type = $t" : "") + " order by Id",
            ("$t", type));
        // laneId → thread when exactly one thread of the capture has that OS tid.
        var byTid = db.Rows("select ProcThreadId from Threads").Select(r => TimingCommon.L(r["ProcThreadId"]))
            .GroupBy(TimingTrack.Tid).ToDictionary(g => g.Key, g => g.Distinct().ToList());
        var result = page.Apply(rows, r =>
        {
            long lane = TimingCommon.L(r["LaneId"]);
            return new JsonObject
            {
                ["id"] = TimingCommon.L(r["Id"]),
                ["laneId"] = lane,
                ["procThreadId"] = byTid.TryGetValue(lane, out var t) && t.Count == 1 ? t[0] : null,
                ["type"] = TimingCommon.L(r["Type"]),
                ["family"] = TimingHealth.FamilyName(TimingCommon.L(r["Type"])),
                ["dropped"] = TimingCommon.L(r["Count"]),
                ["beginNs"] = TimingCommon.L(r["BeginTimestamp"]),
                ["endNs"] = TimingCommon.L(r["EndTimestamp"]),
            };
        }, "dropped");
        result["note"] = "procThreadId is set when exactly one thread of the capture has tid = laneId; null otherwise (no such thread, or ambiguous).";
        return result;
    }

    private static JsonObject Messages(TimingDatabase db, Page page)
    {
        var rows = db.Rows("select m.Id, m.Timestamp, s.Value text from Messages m left join Strings s on s.Id = m.MessageId order by m.Id");
        return page.Apply(rows, r => new JsonObject
        {
            ["id"] = TimingCommon.L(r["Id"]),
            ["timestampNs"] = TimingCommon.L(r["Timestamp"]),
            ["text"] = r["text"] as string,
        }, "messages");
    }
}
