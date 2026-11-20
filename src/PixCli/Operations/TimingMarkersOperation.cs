using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.10: PIX markers. Names (PixMarkerInfo; nameId is the id PIX's MCP reports), CPU marker instances
/// decoded from PixCpuMarkerRange (21-byte records; the PixCpuMarker virtual table drops the sub-type)
/// and GPU markers (PixGpuMarker). CPU markers include the CPU-side records PIX writes for GPU PIX
/// events (sub-type GpuBegin / GpuEnd); PIXSetMarker gives Standard. Oracle: MCP tc_query_pix_markers,
/// tc_query_markers_in_thread, tc_query_gpu_markers_in_api_queue.
/// </summary>
internal sealed class TimingMarkersOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.markers",
        "PIX markers: --view names (marker names with CPU / GPU counts) | cpu (CPU marker instances: time, thread, name, colour, sub-type Standard / GpuBegin / GpuEnd) | gpu (GPU marker instances: time, API queue, linked CPU marker). Paged, time-ordered.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "names | cpu | gpu.", "names"),
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            new ParameterSpec("marker-id", "int", false, "cpu / gpu: only this marker name (markerId from --view names)."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive marker-name filter."),
            new ParameterSpec("sub-type", "string", false, "cpu: Standard | GpuBegin | GpuEnd."),
            new ParameterSpec("queue-id", "int", false, "gpu: only this API queue."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.10" });

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "names";
        if (view is not ("names" or "cpu" or "gpu")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be names, cpu or gpu.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "PixMarkerInfo, PixCpuMarkerRange (21-byte records), PixGpuMarker, Threads, Strings");
        TimingBlobs.Label(context);
        var sw = Stopwatch.StartNew();
        var names = db.Rows("select m.Id, m.NameId, s.Value name, m.CpuCount, m.GpuCount from PixMarkerInfo m left join Strings s on s.Id = m.NameId order by m.Id")
            .ToDictionary(r => TimingCommon.L(r["Id"]));
        JsonObject result;
        if (view == "names")
        {
            var decoded = TimingBlobs.CpuMarkers(db).GroupBy(m => m.InfoId).ToDictionary(g => g.Key, g => g.ToList());
            var rows = names.Values.Where(r => NameMatch(context, r["name"] as string)).ToList();
            result = page.Apply(rows, r =>
            {
                long id = TimingCommon.L(r["Id"]);
                var inst = decoded.GetValueOrDefault(id) ?? new();
                return new JsonObject
                {
                    ["markerId"] = id,
                    ["nameId"] = TimingCommon.L(r["NameId"]),
                    ["name"] = r["name"] as string,
                    ["cpuCount"] = TimingCommon.L(r["CpuCount"]),
                    ["gpuCount"] = TimingCommon.L(r["GpuCount"]),
                    ["cpuInstances"] = inst.Count,
                    ["cpuInstancesBySubType"] = new JsonObject(inst.GroupBy(m => TimingBlobs.SubTypeName(m.SubType)).OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count()))),
                };
            }, "markers");
            result["note"] = "cpuCount / gpuCount are PIX's PixMarkerInfo counts (PIX's MCP 'count' = cpuCount; PIX counts no instance of '$END GPU EVENT', the name of unmatched GPU-end records). cpuInstances counts the decoded instances of every sub-type.";
        }
        else if (view == "cpu")
        {
            var (b, e, window) = TimingTrack.Window(context, db);
            var thread = TimingTrack.ResolveThread(context, db);
            long? pid = thread == null ? TimingTrack.GetLong(context, "pid") : null;
            long? markerId = TimingTrack.GetLong(context, "marker-id");
            string? subType = context.Args.Get("sub-type");
            if (subType is not (null or "Standard" or "GpuBegin" or "GpuEnd")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--sub-type must be Standard, GpuBegin or GpuEnd.");
            var threads = TimingBlobs.ThreadRows(db);
            var list = TimingBlobs.CpuMarkers(db, thread == null ? null : "ThreadId = $t", ("$t", thread?.RowId))
                .Where(m => m.Timestamp >= b && m.Timestamp <= e)
                .Where(m => markerId == null || m.InfoId == markerId)
                .Where(m => subType == null || TimingBlobs.SubTypeName(m.SubType) == subType)
                .Where(m => pid == null || TimingTrack.Pid(threads.GetValueOrDefault(m.ThreadRowId)) == pid)
                .Where(m => NameMatch(context, names.GetValueOrDefault(m.InfoId)?["name"] as string))
                .OrderBy(m => m.Timestamp).ThenBy(m => m.InstanceId).ToList();
            result = page.Apply(list, m =>
            {
                long pt = threads.GetValueOrDefault(m.ThreadRowId);
                return new JsonObject
                {
                    ["instanceId"] = m.InstanceId,
                    ["timestampNs"] = m.Timestamp,
                    ["markerId"] = m.InfoId,
                    ["name"] = names.GetValueOrDefault(m.InfoId)?["name"] as string,
                    ["subType"] = TimingBlobs.SubTypeName(m.SubType),
                    ["color"] = TimingBlobs.Color(m.Color),
                    ["procThreadId"] = pt,
                    ["pid"] = TimingTrack.Pid(pt),
                    ["tid"] = TimingTrack.Tid(pt),
                };
            }, "markers");
            result["thread"] = thread?.ToJson();
            result["window"] = window;
            result["note"] = "instanceId = PIX's marker instance id (PixCpuMarker rowid, MCP instanceId; CpuGpuExecutionMap.CpuMarkerId). GpuBegin / GpuEnd markers are PIX's CPU-side records of PIXBeginEvent / PIXEndEvent on a command list or queue; timing.cpu-gpu-links joins them to the GPU executions.";
        }
        else
        {
            var gpuTiming = TimingTrack.Recording(db, "CaptureGpuTiming");
            if (TimingTrack.NotRecorded(gpuTiming, "markers", "GPU timing data (GPU PIX markers)") is { } absent) return absent;
            var (b, e, window) = TimingTrack.Window(context, db);
            long? markerId = TimingTrack.GetLong(context, "marker-id");
            long? queue = TimingTrack.GetLong(context, "queue-id");
            var rows = db.Rows("select Id, MarkerInfoId, CpuMarkerId, ApiCommandQueueId, Timestamp from PixGpuMarker where Timestamp >= $b and Timestamp <= $e order by Timestamp, Id", ("$b", b), ("$e", e))
                .Where(r => markerId == null || TimingCommon.L(r["MarkerInfoId"]) == markerId)
                .Where(r => queue == null || TimingCommon.L(r["ApiCommandQueueId"]) == queue)
                .Where(r => NameMatch(context, names.GetValueOrDefault(TimingCommon.L(r["MarkerInfoId"]))?["name"] as string)).ToList();
            result = page.Apply(rows, r => new JsonObject
            {
                ["instanceId"] = TimingCommon.L(r["Id"]),
                ["timestampNs"] = TimingCommon.L(r["Timestamp"]),
                ["markerId"] = TimingCommon.L(r["MarkerInfoId"]),
                ["name"] = names.GetValueOrDefault(TimingCommon.L(r["MarkerInfoId"]))?["name"] as string,
                ["queueId"] = TimingCommon.L(r["ApiCommandQueueId"]),
                ["cpuMarkerId"] = r["CpuMarkerId"] == null ? null : TimingCommon.L(r["CpuMarkerId"]),
            }, "markers");
            result["recording"] = gpuTiming;
            result["window"] = window;
            result["note"] = "GPU markers are PIXSetMarker calls on a command list or queue (PixGpuMarker). With GPU timing recorded, total 0 means the title set none.";
        }
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static bool NameMatch(OperationContext context, string? name) =>
        context.Args.Get("name-contains") is not { } nc || (name ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase);
}
