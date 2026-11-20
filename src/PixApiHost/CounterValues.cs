using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Counters;

namespace PixApiHost;

/// <summary>
/// G0.1 counter columns through the PIX API: IPixGpuCaptureCounters::CollectCounters for counters
/// named by the caller (resolved by name in this session; ids are per session), then the per-event
/// values of one queue (GetQueueData; PIX_EVENT_COUNTER_NONE = no value for that event).
/// </summary>
internal static class CounterValues
{
    private const ulong None = ulong.MaxValue; // PIX_EVENT_COUNTER_NONE

    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        var names = request["counters"] is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
        if (names.Count == 0) throw new HostException("host.usage", "request.counters (names) is required.");
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "GPU counters are not collected for the CPU timeline queue.");

        using var session = AnalysisSession.Start(doc, request);
        var gpuCounters = PixApiExtensionsGpuCaptureAnalysis.GetGpuCounters(session.Analysis);
        var all = PixApiExtensionsGpuCaptureCounters.GetCounters(gpuCounters);
        var byName = new Dictionary<string, IPixGpuCaptureCounter>(StringComparer.Ordinal);
        for (ulong i = 0; i < all.GetCount(); i++)
        {
            var c = PixApiExtensions.Get<IPixGpuCaptureCounter>(all, i);
            byName.TryAdd(c.GetName().ToString() ?? "", c);
        }
        var picked = names.Select(n => byName.TryGetValue(n, out var c) ? c
            : throw new HostException("counter.not_found", $"No GPU counter named '{n}' in this session's catalog.", new JsonObject { ["kind"] = "counter", ["name"] = n })).ToArray();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var data = PerfGate.Collect("CollectCounters", () => PixApiExtensionsGpuCaptureCounters.CollectCounters(gpuCounters, picked), session);
        long collectMs = sw.ElapsedMilliseconds;

        var collected = PixApiExtensionsGpuCaptureCounters.GetCollectedCounters(data);
        var columns = new JsonArray();
        for (ulong i = 0; i < collected.GetCount(); i++)
        {
            var c = PixApiExtensions.Get<IPixGpuCaptureCounter>(collected, i);
            columns.Add(new JsonObject { ["name"] = c.GetName().ToString(), ["dataTypeRaw"] = (uint)c.GetDataType() });
        }
        ulong count = PixApiExtensionsGpuCaptureCounters.GetQueueDataCount(data, queue);
        var events = new JsonArray();
        for (ulong i = 0; i < count; i++)
        {
            var values = new JsonObject();
            bool any = false;
            foreach (var c in picked)
            {
                ulong v = PixApiExtensionsGpuCaptureCounters.GetQueueData(data, c.GetId(), queue, i);
                values[c.GetName().ToString() ?? ""] = v == None ? null : JsonValue.Create(v);
                any |= v != None;
            }
            if (any) events.Add(new JsonObject { ["index"] = i, ["values"] = values });
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject
        {
            ["queue"] = new JsonObject { ["id"] = queue.GetId(), ["name"] = queue.GetName().ToString(), ["eventCount"] = queue.GetEventCount() },
            ["collectedCounters"] = columns,
            ["queueDataCount"] = count,
            ["collectCountersMs"] = collectMs,
            ["events"] = events,
            ["analysis"] = report,
        };
    }
}
