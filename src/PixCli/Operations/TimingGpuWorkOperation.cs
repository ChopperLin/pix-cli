using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.8: the API queue sublanes and the GPU Work / GPU Executions / D3D API Markers tables.
/// queues: ApiCommandQueue (+ type, process, adapter, counts) and HardwareAdapter / HardwareCommandQueue.
/// executions: ExecuteCommandLists executions (ApiQueueExecution) with their command lists
/// (ApiQueueExecutionCommandList, 32-byte records). work: GPU work items (GpuWorkRange, 36-byte records).
/// api-markers: the D3D API calls recorded on CPU threads (GpuApiMarkerRange, 16-byte records), each
/// with the GPU work it produced. Oracle: MCP tc_query_api_queues, tc_query_gpu_work_in_api_queue,
/// tc_query_api_markers_in_range; P3S QueryGpuApiExecutionInApiQueue, QueryCommandListInApiQueue,
/// QueryCommandListApiMarkers (tools/probes/timing-p3s-oracle).
/// </summary>
internal sealed class TimingGpuWorkOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.gpu-work",
        "GPU work in a timing capture: --view queues (API queues, adapters, hardware queues) | executions (ExecuteCommandLists: submit / begin / end, thread, frame token, command lists) | work (GPU work items: hardware queue, overlap level, execution, command list, API marker, begin / end) | api-markers (D3D API calls on CPU threads and the GPU work each produced). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "queues | executions | work | api-markers.", "queues"),
            new ParameterSpec("queue-id", "int", false, "executions / work: only this API queue (queueId from --view queues)."),
            new ParameterSpec("level", "int", false, "work: only this overlap (parallel) level."),
            new ParameterSpec("execution-id", "int", false, "work: only the work of this ExecuteCommandLists execution."),
            new ParameterSpec("api-marker-id", "int", false, "work: only the work of this API marker."),
            new ParameterSpec("name-contains", "string", false, "work / api-markers: API call name filter (case-insensitive)."),
            TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.8" });

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "queues";
        if (view is not ("queues" or "executions" or "work" or "api-markers")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be queues, executions, work or api-markers.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "ApiCommandQueue, HardwareAdapter, HardwareCommandQueue, ApiQueueExecution, ApiQueueExecutionCommandList, GpuWorkRange, GpuApiMarkerRange (packed records)");
        TimingBlobs.Label(context);
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureGpuTiming");
        if (view != "queues" && TimingTrack.NotRecorded(recording, view == "api-markers" ? "apiMarkers" : view, "GPU timing data (GPU work, executions, API markers)") is { } absent) return absent;
        JsonObject result = view switch
        {
            "executions" => Executions(context, db, page),
            "work" => Work(context, db, page),
            "api-markers" => ApiMarkers(context, db, page),
            _ => Queues(db, page),
        };
        if (view != "queues") result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static long? N(object? v) => v == null ? null : TimingCommon.L(v);

    private static JsonObject Queues(TimingDatabase db, Page page)
    {
        var rows = db.Rows(@"select q.Id, t.Value type, p.ProcessId pid, q.HardwareAdapterId, a.Value adapter, n.Value name, q.BeginTimestamp, q.EndTimestamp,
                                    q.ExecutionCount, q.WorkCount, q.MaxExecutionLevel, q.MaxWorkLevel, q.MarkerCount, q.ApiExecutionCount, q.CommandListCount
                             from ApiCommandQueue q left join Strings t on t.Id = q.TypeId left join Processes p on p.Id = q.ProcessId
                             left join HardwareAdapter ha on ha.Id = q.HardwareAdapterId left join Strings a on a.Id = ha.NameId
                             left join Strings n on n.Id = q.NameId order by q.Id");
        var result = page.Apply(rows, r => new JsonObject
        {
            ["queueId"] = TimingCommon.L(r["Id"]),
            ["name"] = r["name"] as string,
            ["type"] = r["type"] as string,
            ["pid"] = N(r["pid"]),
            ["adapterId"] = N(r["HardwareAdapterId"]),
            ["adapter"] = r["adapter"] as string,
            ["beginNs"] = N(r["BeginTimestamp"]),
            ["endNs"] = N(r["EndTimestamp"]),
            ["gpuExecutionCount"] = N(r["ExecutionCount"]),
            ["gpuWorkCount"] = N(r["WorkCount"]),
            ["gpuMarkerCount"] = N(r["MarkerCount"]),
            ["apiExecutionCount"] = N(r["ApiExecutionCount"]),
            ["commandListCount"] = N(r["CommandListCount"]),
            ["maxGpuExecutionLevel"] = N(r["MaxExecutionLevel"]),
            ["maxGpuWorkLevel"] = N(r["MaxWorkLevel"]),
        }, "queues");
        var hw = db.Rows("select h.Id, h.AdapterId, s.Value name from HardwareCommandQueue h left join Strings s on s.Id = h.NameId order by h.Id")
            .GroupBy(r => TimingCommon.L(r["AdapterId"])).ToDictionary(g => g.Key, g => g.ToList());
        result["adapters"] = new JsonArray(db.Rows("select a.Id, s.Value name from HardwareAdapter a left join Strings s on s.Id = a.NameId order by a.Id").Select(a =>
        {
            long id = TimingCommon.L(a["Id"]);
            return (JsonNode)new JsonObject
            {
                ["adapterId"] = id,
                ["name"] = a["name"] as string,
                ["hardwareQueues"] = new JsonArray((hw.GetValueOrDefault(id) ?? new()).Select(h => (JsonNode)new JsonObject
                {
                    ["hardwareQueueId"] = TimingCommon.L(h["Id"]),
                    ["name"] = h["name"] as string,
                }).ToArray()),
            };
        }).ToArray());
        result["note"] = "gpuExecutionCount = PIX GPU event executions on the queue; apiExecutionCount = ExecuteCommandLists executions. null = PIX stored no value for a queue without work (PIX's MCP prints 0). Adapter names are stored as the driver reported them.";
        return result;
    }

    private static JsonObject Executions(OperationContext context, TimingDatabase db, Page page)
    {
        var (b, e, window) = TimingTrack.Window(context, db);
        long? queue = TimingTrack.GetLong(context, "queue-id");
        var threads = TimingBlobs.ThreadRows(db);
        var rows = db.Rows("select Id, ApiCommandQueueId, ThreadId, SubmitTimestamp, BeginTimestamp, EndTimestamp, FrameToken from ApiQueueExecution where BeginTimestamp >= $b and BeginTimestamp <= $e order by BeginTimestamp, Id",
                ("$b", b), ("$e", e))
            .Where(r => queue == null || TimingCommon.L(r["ApiCommandQueueId"]) == queue).ToList();
        var slice = rows.Skip(page.Offset).Take(page.Limit).Select(r => TimingCommon.L(r["Id"])).ToList();
        var lists = slice.Count == 0 ? new() : TimingBlobs.CommandLists(db, $"ApiQueueExecutionId in ({TimingTrack.InList(slice)})")
            .GroupBy(c => c.ExecutionId).ToDictionary(g => g.Key, g => g.ToList());
        var work = slice.Count == 0 ? new() : TimingBlobs.GpuWorkItems(db).Where(w => slice.Contains(w.ExecutionId))
            .GroupBy(w => (w.ExecutionId, w.CommandListIndex)).ToDictionary(g => g.Key, g => g.ToList());
        var names = TimingBlobs.Strings(db, lists.Values.SelectMany(l => l).Select(c => c.NameId));
        var result = page.Apply(rows, r =>
        {
            long id = TimingCommon.L(r["Id"]), pt = threads.GetValueOrDefault(TimingCommon.L(r["ThreadId"]));
            long submit = TimingCommon.L(r["SubmitTimestamp"]), begin = TimingCommon.L(r["BeginTimestamp"]), end = TimingCommon.L(r["EndTimestamp"]);
            long token = TimingCommon.L(r["FrameToken"]);
            return new JsonObject
            {
                ["executionId"] = id,
                ["queueId"] = TimingCommon.L(r["ApiCommandQueueId"]),
                ["procThreadId"] = pt,
                ["pid"] = TimingTrack.Pid(pt),
                ["tid"] = TimingTrack.Tid(pt),
                ["submitNs"] = submit,
                ["beginNs"] = begin,
                ["endNs"] = end,
                ["durationNs"] = end - begin,
                ["submitToBeginNs"] = begin - submit,
                ["frameToken"] = token == 0 ? null : token,
                ["commandLists"] = new JsonArray((lists.GetValueOrDefault(id) ?? new()).Select(c =>
                {
                    var w = work.GetValueOrDefault((c.ExecutionId, c.Index));
                    return (JsonNode)new JsonObject
                    {
                        ["commandListId"] = c.InstanceId,
                        ["index"] = c.Index,
                        ["beginNs"] = c.Begin,
                        ["endNs"] = c.End,
                        ["parallelLevel"] = c.ParallelLevel,
                        ["name"] = c.NameId == 0 ? null : names.GetValueOrDefault(c.NameId),
                        ["gpuWorkCount"] = w?.Count ?? 0,
                        ["firstApiMarkerId"] = w == null ? null : w.Min(x => x.ApiMarkerId),
                        ["lastApiMarkerId"] = w == null ? null : w.Max(x => x.ApiMarkerId),
                    };
                }).ToArray()),
            };
        }, "executions");
        result["window"] = window;
        result["note"] = "One execution per ExecuteCommandLists call (executions start in the window). frameToken null = 0 (no GPU frame record; PC captures store none). commandListId / index are PIX's (index = the work items' commandListIndex); first/lastApiMarkerId = the command list's first and last API call, equal to PIX's QueryCommandListApiMarkers.";
        return result;
    }

    private static JsonObject Work(OperationContext context, TimingDatabase db, Page page)
    {
        var (b, e, window) = TimingTrack.Window(context, db);
        long? queue = TimingTrack.GetLong(context, "queue-id"), level = TimingTrack.GetLong(context, "level");
        long? exec = TimingTrack.GetLong(context, "execution-id"), marker = TimingTrack.GetLong(context, "api-marker-id");
        var apiNames = ApiMarkerNames(db);
        var hw = db.Rows("select h.Id, s.Value name from HardwareCommandQueue h left join Strings s on s.Id = h.NameId").ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);
        var list = TimingBlobs.GpuWorkItems(db)
            .Where(w => w.Begin >= b && w.Begin <= e)
            .Where(w => queue == null || w.ApiQueueId == queue)
            .Where(w => level == null || w.ParallelLevel == level)
            .Where(w => exec == null || w.ExecutionId == exec)
            .Where(w => marker == null || w.ApiMarkerId == marker)
            .Where(w => context.Args.Get("name-contains") is not { } nc || (apiNames.GetValueOrDefault(w.ApiMarkerId) ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.Begin).ThenBy(w => w.InstanceId).ToList();
        var result = page.Apply(list, w => new JsonObject
        {
            ["gpuWorkId"] = w.InstanceId,
            ["name"] = apiNames.GetValueOrDefault(w.ApiMarkerId),
            ["queueId"] = w.ApiQueueId,
            ["hardwareQueueId"] = w.HardwareQueueId,
            ["hardwareQueue"] = hw.GetValueOrDefault(w.HardwareQueueId),
            ["parallelLevel"] = w.ParallelLevel,
            ["executionId"] = w.ExecutionId,
            ["commandListIndex"] = w.CommandListIndex,
            ["apiMarkerId"] = w.ApiMarkerId,
            ["beginNs"] = w.Begin,
            ["endNs"] = w.End,
            ["durationNs"] = w.End - w.Begin,
        }, "work");
        result["window"] = window;
        result["note"] = "GPU work items whose begin lies in the window, time-ordered. parallelLevel = PIX's overlap level (sublane) on the queue; name = the API call (API marker) that produced the work.";
        return result;
    }

    private static JsonObject ApiMarkers(OperationContext context, TimingDatabase db, Page page)
    {
        var (b, e, window) = TimingTrack.Window(context, db);
        var thread = TimingTrack.ResolveThread(context, db);
        long? pid = thread == null ? TimingTrack.GetLong(context, "pid") : null;
        var threads = TimingBlobs.ThreadRows(db);
        var markers = TimingBlobs.ApiMarkers(db, thread == null ? null : "ThreadId = $t", ("$t", thread?.RowId));
        var names = TimingBlobs.Strings(db, markers.Select(m => m.NameId));
        var list = markers
            .Where(m => m.Timestamp >= b && m.Timestamp <= e)
            .Where(m => pid == null || TimingTrack.Pid(threads.GetValueOrDefault(m.ThreadRowId)) == pid)
            .Where(m => context.Args.Get("name-contains") is not { } nc || (names.GetValueOrDefault(m.NameId) ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Timestamp).ThenBy(m => m.InstanceId).ToList();
        var slice = list.Skip(page.Offset).Take(page.Limit).Select(m => m.InstanceId).ToHashSet();
        var work = slice.Count == 0 ? new() : TimingBlobs.GpuWorkItems(db).Where(w => slice.Contains(w.ApiMarkerId)).GroupBy(w => w.ApiMarkerId).ToDictionary(g => g.Key, g => g.ToList());
        var result = page.Apply(list, m =>
        {
            long pt = threads.GetValueOrDefault(m.ThreadRowId);
            var w = work.GetValueOrDefault(m.InstanceId);
            return new JsonObject
            {
                ["apiMarkerId"] = m.InstanceId,
                ["timestampNs"] = m.Timestamp,
                ["name"] = names.GetValueOrDefault(m.NameId),
                ["procThreadId"] = pt,
                ["pid"] = TimingTrack.Pid(pt),
                ["tid"] = TimingTrack.Tid(pt),
                ["gpuWork"] = new JsonArray((w ?? new()).OrderBy(x => x.InstanceId).Select(x => (JsonNode)new JsonObject
                {
                    ["gpuWorkId"] = x.InstanceId,
                    ["queueId"] = x.ApiQueueId,
                    ["executionId"] = x.ExecutionId,
                    ["beginNs"] = x.Begin,
                    ["endNs"] = x.End,
                }).ToArray()),
            };
        }, "apiMarkers");
        result["thread"] = thread?.ToJson();
        result["window"] = window;
        result["note"] = "API markers are the D3D12 calls PIX recorded on CPU threads (name = the call). gpuWork = the GPU work items PIX attributes to the call (empty for calls that produce no GPU work, e.g. Present).";
        return result;
    }

    /// <summary>apiMarkerId → API call name, over every API marker of the capture.</summary>
    private static Dictionary<long, string?> ApiMarkerNames(TimingDatabase db)
    {
        var markers = TimingBlobs.ApiMarkers(db);
        var names = TimingBlobs.Strings(db, markers.Select(m => m.NameId));
        return markers.ToDictionary(m => m.InstanceId, m => names.GetValueOrDefault(m.NameId));
    }
}
