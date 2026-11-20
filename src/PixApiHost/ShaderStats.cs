using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Counters;
using Microsoft.PIX.Extension.ShaderProfiling;

namespace PixApiHost;

/// <summary>
/// G4.5: shader statistics of one work item from one analysis (replay):
/// - invocation counts: the "D3D: Pipeline Statistics" counter group (IA vertices/primitives, VS/HS/DS/GS/PS/CS
///   invocations, clipper, GS primitives) collected for exactly this event (IPixGpuCaptureCounters::CollectCounters).
///   Counters are resolved by group and name inside this session (ids are per session).
/// - instruction statistics: IPixShaderProfilingLive (IsSupported, then ProfilePipeline over [event, event]);
///   PIX's own unsupported reason is returned verbatim.
/// </summary>
internal static class ShaderStats
{
    public const string PipelineStatisticsGroup = "D3D: Pipeline Statistics";

    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        string? expectName = request["expectName"]?.GetValue<string>();
        bool profile = request["profile"]?.GetValue<bool>() ?? true;
        int maxInstructions = request["maxInstructions"]?.GetValue<int>() ?? 256;

        var queue = Queues(doc).FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU) throw new HostException("queue.unsupported", "Shader statistics on the CPU timeline queue are not supported.");
        if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string name = e.Name.ToString() ?? "";
        if (expectName != null && expectName != name) throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");
        if (e.GpuId == 0xFFFFFFFF) throw new HostException("event.not_gpu_work", $"Event {index} '{name}' has no Global ID.");

        using var session = AnalysisSession.Start(doc, request);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Invocation counts.
        var gpuCounters = PixApiExtensionsGpuCaptureAnalysis.GetGpuCounters(session.Analysis);
        var groups = PixApiExtensionsGpuCaptureCounters.GetCounterGroups(gpuCounters);
        IPixGpuCaptureCounterGroup? group = null;
        for (ulong i = 0; i < groups.GetCount() && group == null; i++)
        {
            var g = PixApiExtensions.Get<IPixGpuCaptureCounterGroup>(groups, i);
            if (g.GetName().ToString() == PipelineStatisticsGroup) group = g;
        }
        JsonObject invocations;
        if (group == null)
        {
            invocations = new JsonObject { ["state"] = "unavailable", ["reason"] = $"No counter group named '{PipelineStatisticsGroup}' on the analysis adapter." };
        }
        else
        {
            var members = PixApiExtensionsGpuCaptureCounters.GetCounters(group);
            var counters = new List<IPixGpuCaptureCounter>();
            for (ulong i = 0; i < members.GetCount(); i++) counters.Add(PixApiExtensions.Get<IPixGpuCaptureCounter>(members, i));
            var riid = typeof(IPixGpuCaptureCounterData).GUID;
            gpuCounters.CollectCounters((ulong)counters.Count, counters.ToArray(), &riid, out object dataObj);
            var data = (IPixGpuCaptureCounterData)dataObj;
            var values = new JsonArray();
            foreach (var c in counters.OrderBy(c => c.GetName().ToString(), StringComparer.Ordinal))
            {
                var v = new JsonObject { ["name"] = c.GetName().ToString(), ["counterId"] = (uint)c.GetId() };
                try { v["value"] = PixApiExtensionsGpuCaptureCounters.GetEventData(data, c.GetId(), e); }
                catch (COMException ex) { v["value"] = null; v["error"] = $"0x{ex.HResult:X8}"; }
                values.Add(v);
            }
            invocations = new JsonObject { ["state"] = "available", ["group"] = PipelineStatisticsGroup, ["counters"] = values };
        }
        long countersMs = sw.ElapsedMilliseconds;

        // Instruction statistics (live shader profiling).
        sw.Restart();
        JsonObject profiling;
        var prof = PixApiExtensionsGpuCaptureAnalysis.GetShaderProfiling(session.Analysis);
        bool supported = prof.IsSupported(out string? reason);
        if (!supported)
            profiling = new JsonObject { ["state"] = "unsupported_by_adapter", ["pixReason"] = reason };
        else if (!profile)
            profiling = new JsonObject { ["state"] = "not_requested" };
        else
            profiling = Profile(prof, e, maxInstructions);
        long profilingMs = sw.ElapsedMilliseconds;

        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId },
            ["invocationCounts"] = invocations,
            ["profiling"] = profiling,
            ["statsTimings"] = new JsonObject { ["countersMs"] = countersMs, ["profilingMs"] = profilingMs },
            ["analysis"] = report,
        };
    }

    private static JsonObject Profile(IPixShaderProfilingLive prof, PIX_EVENT_INFO e, int maxInstructions)
    {
        var r = PixApiExtensionsGpuCaptureAnalysis.ProfilePipeline(prof, e, e, null, null);
        var shaders = new JsonArray();
        foreach (var s in PixApiExtensionsShaderProfiling.GetShaders(r))
        {
            var ins = PixApiExtensionsShaderProfiling.GetInstructions(s);
            shaders.Add(new JsonObject
            {
                ["shaderId"] = s.GetId().ToString(),
                ["stage"] = s.GetStage().ToString(),
                ["hash"] = Convert.ToHexString(PixApiExtensionsShaderProfiling.GetHash(s)),
                ["instructionCount"] = ins.Count,
                ["totalSamples"] = ins.Aggregate(0UL, (a, i) => a + i.GetSampleCount()),
                ["instructions"] = new JsonArray(ins.Take(maxInstructions).Select(i => (JsonNode)new JsonObject
                {
                    ["instructionId"] = i.GetId().ToString(),
                    ["offsetBytes"] = i.GetOffsetBytes(),
                    ["samples"] = i.GetSampleCount(),
                    ["stallCount"] = i.GetStallCount(),
                }).ToArray()),
                ["instructionsTruncated"] = ins.Count > maxInstructions,
            });
        }
        return new JsonObject
        {
            ["state"] = "available",
            ["fidelity"] = r.GetFidelity().ToString(),
            ["adapterFamily"] = r.GetAdapterFamily().ToString(),
            ["shaders"] = shaders,
        };
    }

    private static List<IPixGpuCaptureQueueInfo> Queues(IPixGpuCaptureDocument doc)
    {
        if (PixApiExtensionsGpuCapture.GetQueues(doc) is not IPixCollection c)
            throw new HostException("api.unexpected", "GetQueues did not return an IPixCollection.");
        var list = new List<IPixGpuCaptureQueueInfo>();
        for (ulong i = 0; i < c.GetCount(); i++) list.Add(PixApiExtensions.Get<IPixGpuCaptureQueueInfo>(c, i));
        return list;
    }
}
