using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.9: the Element Details "Linked Items" of PIX: which CPU-side records belong to which GPU PIX
/// event execution. PIX writes a CPU marker for every PIXBeginEvent / PIXEndEvent on a command list or
/// queue (sub-type GpuBegin / GpuEnd) and links it to the GPU execution in CpuGpuExecutionMap
/// (CpuMarkerId = CPU marker instance id, GpuEventId = PixGpuExecution rowid). Matched record for
/// record against P3S QueryCpuMarkersForGpuExecution and QueryGpuExecutionForCpuMarker
/// (tools/probes/timing-p3s-oracle). GPU PIX markers carry their CPU marker in PixGpuMarker.CpuMarkerId
/// (timing.markers --view gpu).
/// </summary>
internal sealed class TimingCpuGpuLinksOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.cpu-gpu-links",
        "CPU <-> GPU correlation: --view executions (each GPU PIX event execution with its CPU begin / end markers: thread, CPU time, CPU-to-GPU latency) | links (every CPU marker <-> GPU execution pair) | unlinked (CPU GpuBegin / GpuEnd markers PIX linked to no GPU execution). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "executions | links | unlinked.", "executions"),
            new ParameterSpec("gpu-execution-id", "int", false, "Only this GPU execution (instanceId of the GPU PIX event execution)."),
            new ParameterSpec("cpu-marker-id", "int", false, "Only this CPU marker (instanceId from timing.markers --view cpu)."),
            new ParameterSpec("event-id", "int", false, "Only executions of this PIX event (eventId from timing.events)."),
            new ParameterSpec("queue-id", "int", false, "Only GPU executions on this API queue."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.9" });

    private sealed record GpuExec(long Id, long Begin, long End, long Level, long Queue, long EventId);

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "executions";
        if (view is not ("executions" or "links" or "unlinked")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be executions, links or unlinked.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuGpuExecutionMap, PixGpuExecution (virtual), PixCpuMarkerRange (21-byte records), PixEventInfo, PixMarkerInfo");
        TimingBlobs.Label(context);
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureGpuTiming");
        if (TimingTrack.NotRecorded(recording, view == "unlinked" ? "markers" : view, "GPU timing data (GPU executions and their CPU links)") is { } absent) return absent;
        var (b, e, window) = TimingTrack.Window(context, db);
        long? gid = TimingTrack.GetLong(context, "gpu-execution-id"), cid = TimingTrack.GetLong(context, "cpu-marker-id");
        long? eventId = TimingTrack.GetLong(context, "event-id"), queue = TimingTrack.GetLong(context, "queue-id");

        var gpu = db.Rows("select rowid id, BeginTimestamp, EndTimestamp, Level, ApiCommandQueueId, EventId from PixGpuExecution")
            .Select(r => new GpuExec(TimingCommon.L(r["id"]), TimingCommon.L(r["BeginTimestamp"]), TimingCommon.L(r["EndTimestamp"]), TimingCommon.L(r["Level"]),
                TimingCommon.L(r["ApiCommandQueueId"]), TimingCommon.L(r["EventId"])))
            .ToDictionary(g => g.Id);
        var markers = TimingBlobs.CpuMarkers(db).ToDictionary(m => m.InstanceId);
        var map = db.Rows("select CpuMarkerId, GpuEventId from CpuGpuExecutionMap").Select(r => (Cpu: TimingCommon.L(r["CpuMarkerId"]), Gpu: TimingCommon.L(r["GpuEventId"]))).ToList();
        var eventNames = db.Rows("select e.Id, s.Value name from PixEventInfo e left join Strings s on s.Id = e.NameId").ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);
        var markerNames = db.Rows("select m.Id, s.Value name from PixMarkerInfo m left join Strings s on s.Id = m.NameId").ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);
        var threads = TimingBlobs.ThreadRows(db);

        // Fail closed when a link points at nothing: the id scheme would be wrong, not the data.
        var dangling = map.Where(m => !gpu.ContainsKey(m.Gpu) || !markers.ContainsKey(m.Cpu)).Take(3).ToList();
        if (dangling.Count > 0)
            throw new PixCliException(ErrorCodes.TimingBlobUnsupported, $"CpuGpuExecutionMap holds ids with no GPU execution or CPU marker (e.g. cpu {dangling[0].Cpu}, gpu {dangling[0].Gpu}); the instance-id scheme differs from PIX 2610.28.",
                PixCliException.RecoveryAction("report_bug", "Re-verify against tools/probes/timing-p3s-oracle (links-gpu)."));

        bool GpuOk(GpuExec g) => g.Begin >= b && g.Begin <= e && (gid == null || g.Id == gid) && (eventId == null || g.EventId == eventId) && (queue == null || g.Queue == queue);

        JsonObject Marker(TimingBlobs.CpuMarker m, GpuExec? g)
        {
            long pt = threads.GetValueOrDefault(m.ThreadRowId);
            var o = new JsonObject
            {
                ["cpuMarkerId"] = m.InstanceId,
                ["subType"] = TimingBlobs.SubTypeName(m.SubType),
                ["name"] = markerNames.GetValueOrDefault(m.InfoId),
                ["timestampNs"] = m.Timestamp,
                ["procThreadId"] = pt,
                ["pid"] = TimingTrack.Pid(pt),
                ["tid"] = TimingTrack.Tid(pt),
            };
            if (g != null) o["cpuToGpuNs"] = (m.SubType == 2 ? g.End : g.Begin) - m.Timestamp;
            return o;
        }

        JsonObject Gpu(GpuExec g) => new()
        {
            ["gpuExecutionId"] = g.Id,
            ["eventId"] = g.EventId,
            ["name"] = eventNames.GetValueOrDefault(g.EventId),
            ["queueId"] = g.Queue,
            ["level"] = g.Level,
            ["beginNs"] = g.Begin,
            ["endNs"] = g.End,
            ["durationNs"] = g.End - g.Begin,
        };

        JsonObject result;
        if (view == "executions")
        {
            var byGpu = map.GroupBy(m => m.Gpu).ToDictionary(x => x.Key, x => x.Select(y => markers[y.Cpu]).ToList());
            var list = gpu.Values.Where(GpuOk).Where(g => cid == null || (byGpu.GetValueOrDefault(g.Id)?.Any(m => m.InstanceId == cid) ?? false))
                .OrderBy(g => g.Begin).ThenBy(g => g.Level).ThenBy(g => g.Id).ToList();
            result = page.Apply(list, g =>
            {
                var ms = byGpu.GetValueOrDefault(g.Id) ?? new();
                var o = Gpu(g);
                var begin = ms.Where(m => m.SubType == 1).ToList();
                var end = ms.Where(m => m.SubType == 2).ToList();
                o["cpuBegin"] = begin.Count == 1 ? Marker(begin[0], g) : null;
                o["cpuEnd"] = end.Count == 1 ? Marker(end[0], g) : null;
                o["linkedMarkers"] = ms.Count;
                return o;
            }, "executions");
            result["note"] = "cpuBegin / cpuEnd = the CPU-side PIXBeginEvent / PIXEndEvent records of this GPU execution (thread and CPU time of the call); cpuToGpuNs = GPU begin (end) minus the CPU marker time. null = PIX linked no such marker (linkedMarkers says how many it linked).";
        }
        else if (view == "links")
        {
            var list = map.Select(m => (M: markers[m.Cpu], G: gpu[m.Gpu])).Where(x => GpuOk(x.G) && (cid == null || x.M.InstanceId == cid))
                .OrderBy(x => x.G.Begin).ThenBy(x => x.G.Level).ThenBy(x => x.G.Id).ThenBy(x => x.M.SubType).ThenBy(x => x.M.InstanceId).ToList();
            result = page.Apply(list, x =>
            {
                var o = Marker(x.M, x.G);
                o["gpu"] = Gpu(x.G);
                return o;
            }, "links");
            result["note"] = "Every row of PIX's CpuGpuExecutionMap, joined to its CPU marker and GPU execution, ordered by GPU begin.";
        }
        else
        {
            var linked = map.Select(m => m.Cpu).ToHashSet();
            var list = markers.Values.Where(m => m.SubType is 1 or 2 && !linked.Contains(m.InstanceId) && m.Timestamp >= b && m.Timestamp <= e && (cid == null || m.InstanceId == cid))
                .OrderBy(m => m.Timestamp).ThenBy(m => m.InstanceId).ToList();
            result = page.Apply(list, m => Marker(m, null), "markers");
            result["note"] = "GpuBegin / GpuEnd CPU markers with no GPU execution in CpuGpuExecutionMap: GPU work PIX did not see in the capture (e.g. command lists recorded before GPU timing started) or end markers PIX could not pair ('$END GPU EVENT').";
        }
        result["linkCount"] = map.Count;
        result["recording"] = recording;
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }
}
