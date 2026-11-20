using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Occupancy;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Timing;

namespace PixApiHost;

/// <summary>
/// G5.2: occupancy (IPixGpuCaptureAnalysis::GetOccupancy). The catalog (occupancy types with
/// max slots, pipeline stages, timing-pass support) needs a started analysis only; points need
/// CollectOccupancy (standalone replay) or CollectTiming(collectAdditionalDataSources) (timing pass).
/// Every (type, stage) series is reported with its exact point count; all points go to a CSV
/// artifact, a bounded prefix inline.
/// </summary>
internal static class Occupancy
{
    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        bool collect = request["collect"]?.GetValue<bool>() ?? false;
        string source = request["source"]?.GetValue<string>() ?? "standalone";
        if (source is not ("standalone" or "timing-pass")) throw new HostException("host.usage", "request.source must be standalone or timing-pass.");
        int maxInline = request["maxInlinePoints"]?.GetValue<int>() ?? 100;
        var ev = EventScope.Resolve(queues, request);

        using var session = AnalysisSession.Start(doc, request);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var occupancy = PerfGate.Collect("GetOccupancy", () => PixApiExtensionsGpuCaptureAnalysis.GetOccupancy(session.Analysis), session);
        var types = PerfGate.Collect("GetOccupancyTypes", () => occupancy.GetOccupancyTypes(), session);
        var stages = PerfGate.Collect("GetOccupancyStages", () => occupancy.GetOccupancyStages(), session);
        var result = new JsonObject
        {
            ["types"] = TypesJson(types),
            ["stages"] = StagesJson(stages),
            ["supportedInTimingPass"] = (bool)occupancy.IsSupportedInTimingPass(),
            ["catalogMs"] = sw.ElapsedMilliseconds,
        };

        if (collect)
        {
            sw.Restart();
            IPixGpuCaptureOccupancyData data;
            if (source == "standalone")
            {
                data = PerfGate.Collect("CollectOccupancy", () => occupancy.CollectOccupancy(), session);
            }
            else
            {
                var timing = PerfGate.Collect("CollectTiming(collectAdditionalDataSources=true)",
                    () => PixApiExtensionsGpuCaptureAnalysis.CollectTiming<IPixGpuCaptureTiming>(session.Analysis, true), session);
                if (!timing.HasOccupancyData())
                    throw new HostException("perf.data_absent", "The timing pass collected no occupancy data (IPixGpuCaptureTiming::HasOccupancyData is FALSE).",
                        new JsonObject { ["supportedInTimingPass"] = (bool)occupancy.IsSupportedInTimingPass() });
                data = PerfGate.Collect("GetOccupancyData", () => timing.GetOccupancyData(), session);
            }
            result["collectMs"] = sw.ElapsedMilliseconds;
            result["source"] = source;
            sw.Restart();
            result["series"] = Series(data, ev, maxInline, PerfGate.ArtifactPath(request, "occupancy-points.csv"), result);
            result["readMs"] = sw.ElapsedMilliseconds;
        }
        if (ev != null) result["event"] = ev.Value.Json;
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        result["analysis"] = report;
        return result;
    }

    private static JsonArray Series(IPixGpuCaptureOccupancyData data, EventScope.Event? ev, int maxInline, string? csvPath, JsonObject result)
    {
        var types = data.GetOccupancyTypes();
        var stages = data.GetOccupancyStages();
        result["collectedTypes"] = TypesJson(types);
        result["collectedStages"] = StagesJson(stages);
        var series = new JsonArray();
        var csv = csvPath == null ? null : new StreamWriter(csvPath, false, new UTF8Encoding(false));
        try
        {
            csv?.WriteLine("scope,typeId,stageId,timeNanoseconds,slots");
            foreach (var t in types)
            foreach (var s in stages)
            {
                foreach (string scope in ev == null ? new[] { "global" } : new[] { "global", "event" })
                {
                    var o = new JsonObject { ["scope"] = scope, ["typeId"] = t.GetId(), ["typeName"] = t.GetName().ToString(), ["stageId"] = s.GetId(), ["stageName"] = s.GetName().ToString() };
                    List<PIX_OCCUPANCY_POINT> points;
                    try
                    {
                        points = scope == "global" ? data.GetPoints(t, s) : data.GetEventPoints(t, s, ev!.Value.Info);
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
                    {
                        o["state"] = "error";
                        o["error"] = PerfGate.Error(ex);
                        series.Add(o);
                        continue;
                    }
                    o["state"] = points.Count == 0 ? "empty" : "ok";
                    o["pointCount"] = points.Count;
                    if (points.Count > 0)
                    {
                        o["firstTimeNanoseconds"] = points[0].TimeNanoseconds;
                        o["lastTimeNanoseconds"] = points[^1].TimeNanoseconds;
                        o["maxSlots"] = points.Max(p => p.Slots);
                    }
                    o["points"] = new JsonArray(points.Take(maxInline).Select(p => (JsonNode)new JsonArray(p.TimeNanoseconds, p.Slots)).ToArray());
                    o["pointsTruncated"] = points.Count > maxInline;
                    if (csv != null)
                        foreach (var p in points)
                            csv.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{scope},{t.GetId()},{s.GetId()},{p.TimeNanoseconds},{p.Slots}"));
                    series.Add(o);
                }
            }
        }
        finally { csv?.Dispose(); }
        result["pointsCsv"] = csvPath;
        return series;
    }

    private static JsonArray TypesJson(List<IPixGpuCaptureOccupancyType> types) => new(types.Select(t => (JsonNode)new JsonObject
    {
        ["id"] = t.GetId(),
        ["name"] = t.GetName().ToString(),
        ["description"] = t.GetDescription().ToString(),
        ["maxSlots"] = t.GetMaxSlots(),
    }).ToArray());

    private static JsonArray StagesJson(List<IPixGpuCaptureOccupancyStage> stages) => new(stages.Select(s => (JsonNode)new JsonObject
    {
        ["id"] = s.GetId(),
        ["name"] = s.GetName().ToString(),
        ["abbreviation"] = s.GetAbbreviation().ToString(),
    }).ToArray());
}

/// <summary>Optional single-event scope: queue + index re-resolved in this document, name verified (rule 5).</summary>
internal static class EventScope
{
    public readonly record struct Event(PIX_EVENT_INFO Info, JsonObject Json);

    public static Event? Resolve(List<IPixGpuCaptureQueueInfo> queues, JsonObject request, string indexKey = "index", string nameKey = "expectName")
    {
        if (request[indexKey] == null) return null;
        uint index = request[indexKey]!.GetValue<uint>();
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required with an event index.");
        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Events of the CPU timeline queue are not read (GetEvent crashed on it in PIX 2610.28).");
        if (index >= queue.GetEventCount())
            throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string name = e.Name.ToString() ?? "";
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (request[nameKey]?.GetValue<string>() is { } expected && expected != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expected}'.");
        return new Event(e, new JsonObject
        {
            ["queueId"] = queueId,
            ["index"] = index,
            ["name"] = name,
            ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId,
        });
    }
}
