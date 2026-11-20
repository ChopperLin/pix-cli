using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.18: DirectStorage lanes and tables of a timing capture. PIX 2610.28 stores DirectStorage activity of
/// the PC runtime (observed with DirectStorage 1.2.4, 1.3.0 and 1.4.0-preview2) in the DS14* tables: queues
/// (DS14Queue), files (DS14File), status arrays (DS14StatusArray), queue-side operations (packed in
/// DS14QueueRange: enqueue request / batch / status / signal / set-event, submit, completions) and
/// processing-side operations (packed in DS14ProcessingRange: request start / completion, file I/O, CPU and
/// GPU decompression, GPU upload / copy), cancellations (DS14CancelledRequest) and a per-process activity
/// summary (DS14ActivitySummary). The older DsQueue / DsBatch / DsRange / DsWorkBlock family stayed empty
/// on every PC fixture and is reported as not-stored. Oracle: P3S QueryDS14* and MCP tc_query_ds14_*
/// (tools/probes/timing-p3s-oracle, section ds14).
/// </summary>
internal sealed class TimingDirectStorageOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.directstorage",
        "DirectStorage: --view queues (queues with configuration, lifetime and operation counts) | files | status-arrays | queue-ops (enqueue / submit / completion records of --queue) | processing-ops (request stages: file I/O, decompression, GPU upload / copy, of --queue) | cancelled | summary (per-process activity summary). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "queues | files | status-arrays | queue-ops | processing-ops | cancelled | summary.", "queues"),
            new ParameterSpec("queue", "int", false, "queue-ops / processing-ops / cancelled: queueId from --view queues (default: every queue)."),
            new ParameterSpec("request", "int", false, "queue-ops / processing-ops: only this requestId."),
            new ParameterSpec("type", "string", false, "queue-ops / processing-ops: only this operation type (e.g. EnqueueRequest, FileIO, GpuDecompress)."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.18" });

    private static readonly string[] Ds14Tables = { "DS14Queue", "DS14File", "DS14StatusArray", "DS14QueueRange", "DS14ProcessingRange", "DS14CancelledRequest", "DS14QueueHardware", "DS14ActivitySummary" };
    private static readonly string[] LegacyTables = { "DsQueue", "DsBatch", "DsRange", "DsWorkBlock" };

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "queues";
        if (view is not ("queues" or "files" or "status-arrays" or "queue-ops" or "processing-ops" or "cancelled" or "summary"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be queues, files, status-arrays, queue-ops, processing-ops, cancelled or summary.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, string.Join(", ", Ds14Tables) + ", " + string.Join(", ", LegacyTables) + ", Processes, Strings");
        var sw = Stopwatch.StartNew();
        var rows = new JsonObject();
        foreach (var t in Ds14Tables.Concat(LegacyTables)) rows[t] = db.Scalar<long>($"select count(*) from {t}");
        var legacy = new JsonObject
        {
            ["state"] = LegacyTables.Any(t => rows[t]!.GetValue<long>() > 0) ? "stored" : "not-stored",
            ["note"] = "PIX's older DirectStorage tables (DsQueue, DsBatch, DsRange, DsWorkBlock). Empty with DirectStorage 1.2.4 / 1.3.0 / 1.4.0-preview2 on PC (2610.28); not decoded by pix-cli.",
        };
        if (rows["DS14Queue"]!.GetValue<long>() == 0)
            return new JsonObject
            {
                ["state"] = "not-stored",
                ["total"] = null,
                [ItemsName(view)] = null,
                ["rowsPerTable"] = rows,
                ["legacy"] = legacy,
                ["note"] = "This capture stores no DirectStorage queues (no DirectStorage activity was recorded); this is not an empty result.",
            };

        var pids = db.Rows("select Id, ProcessId from Processes").ToDictionary(r => TimingCommon.L(r["Id"]), r => TimingCommon.L(r["ProcessId"]));
        var strings = new Dictionary<long, string?>();
        string? Str(object? id)
        {
            if (id == null) return null;
            long k = TimingCommon.L(id);
            if (!strings.TryGetValue(k, out var s)) strings[k] = s = db.Scalar<string?>("select Value from Strings where Id = $i", ("$i", k));
            return s;
        }
        long? Pid(object? processRowId) => processRowId == null ? null : pids.TryGetValue(TimingCommon.L(processRowId), out long p) ? p : null;
        long? queueFilter = TimingTrack.GetLong(context, "queue");
        if (queueFilter != null && db.Scalar<long>("select count(*) from DS14Queue where Id = $q", ("$q", queueFilter.Value)) == 0)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No DirectStorage queue {queueFilter} in this capture.",
                PixCliException.RecoveryAction("list_queues", "Run timing.directstorage --view queues."));
        var (begin, end, window) = TimingTrack.Window(context, db);
        JsonObject result;
        switch (view)
        {
            case "queues":
            {
                var counts = (string table) => db.Rows($"select QueueId, sum(Count) n from {table} group by QueueId").ToDictionary(r => TimingCommon.L(r["QueueId"]), r => TimingCommon.L(r["n"]));
                var qo = counts("DS14QueueRange");
                var po = counts("DS14ProcessingRange");
                var hw = db.Rows("select QueueId, HardwareType from DS14QueueHardware order by Id").GroupBy(r => TimingCommon.L(r["QueueId"]))
                    .ToDictionary(g => g.Key, g => new JsonArray(g.Select(r => (JsonNode?)TimingDatabase.ToJson(r["HardwareType"])).ToArray()));
                var list = db.Rows("select * from DS14Queue order by Id");
                result = page.Apply(list, r =>
                {
                    long id = TimingCommon.L(r["Id"]);
                    long prio = TimingCommon.L(r["Priority"]);
                    return new JsonObject
                    {
                        ["queueId"] = id,
                        ["pid"] = Pid(r["ProcessId"]),
                        ["queueHandle"] = TimingTrack.Hex(TimingCommon.L(r["QueueHandle"])),
                        ["name"] = Str(r["NameId"]),
                        ["sourceType"] = DirectStorageBlobs.SourceType(TimingCommon.L(r["SourceType"])),
                        ["capacity"] = TimingCommon.L(r["Capacity"]),
                        ["priority"] = DirectStorageBlobs.Priority(prio),
                        ["priorityValue"] = prio,
                        ["deviceHandle"] = TimingTrack.Hex(TimingCommon.L(r["DeviceHandle"])),
                        ["flags"] = TimingCommon.L(r["Flags"]),
                        ["createNs"] = TimingDatabase.ToJson(r["CreateTimestamp"]),
                        ["closeNs"] = TimingDatabase.ToJson(r["CloseTimestamp"]),
                        ["queueOperationCount"] = qo.GetValueOrDefault(id),
                        ["processingOperationCount"] = po.GetValueOrDefault(id),
                        ["hardwareTypes"] = hw.GetValueOrDefault(id) ?? new JsonArray(),
                    };
                }, "queues");
                result["note"] = "name is null when the capture stores no queue name (NameId null; observed for every fixture queue although the fixture names them). closeNs is the capture's end for a queue still open.";
                break;
            }
            case "files":
                result = page.Apply(db.Rows("select * from DS14File order by Id"), r => new JsonObject
                {
                    ["fileId"] = TimingCommon.L(r["Id"]),
                    ["pid"] = Pid(r["ProcessId"]),
                    ["fileHandle"] = TimingTrack.Hex(TimingCommon.L(r["FileHandle"])),
                    ["path"] = Str(r["PathId"]),
                    ["openNs"] = TimingDatabase.ToJson(r["OpenTimestamp"]),
                    ["closeNs"] = TimingDatabase.ToJson(r["CloseTimestamp"]),
                }, "files");
                result["note"] = "path is null when the capture stores none (PathId null; observed for every fixture file). openNs is the first enqueue that names the file.";
                break;
            case "status-arrays":
            {
                var list = db.Rows("select * from DS14StatusArray order by Id");
                if (list.Count == 0)
                    return NotStored("status-arrays", rows, legacy, "This capture stores no DirectStorage status arrays (DS14StatusArray is empty although the fixture creates two; PIX's own query returns none). Queue operations still carry statusArrayHandle.");
                result = page.Apply(list, r => new JsonObject
                {
                    ["statusArrayId"] = TimingCommon.L(r["Id"]),
                    ["pid"] = Pid(r["ProcessId"]),
                    ["statusArrayHandle"] = TimingTrack.Hex(TimingCommon.L(r["StatusArrayHandle"])),
                    ["name"] = Str(r["NameId"]),
                    ["capacity"] = TimingCommon.L(r["Capacity"]),
                    ["createNs"] = TimingDatabase.ToJson(r["CreateTimestamp"]),
                }, "statusArrays");
                result["note"] = "Not verified field by field: no fixture stores status arrays.";
                break;
            }
            case "cancelled":
            {
                var list = db.Rows("select * from DS14CancelledRequest order by CancellationTimestamp, Id").Where(r => queueFilter == null || TimingCommon.L(r["QueueId"]) == queueFilter).ToList();
                if (rows["DS14CancelledRequest"]!.GetValue<long>() == 0)
                    return NotStored("cancelled", rows, legacy, "This capture stores no cancelled DirectStorage requests (the fixture cancels two requests per round with CancelRequestsWithTag before Submit; PIX stores none).");
                result = page.Apply(list, r => new JsonObject
                {
                    ["id"] = TimingCommon.L(r["Id"]),
                    ["queueId"] = TimingCommon.L(r["QueueId"]),
                    ["requestId"] = TimingDatabase.ToJson(r["RequestId"]),
                    ["timestampNs"] = TimingDatabase.ToJson(r["CancellationTimestamp"]),
                }, "cancelled");
                result["note"] = "Not verified: no fixture stores cancellations.";
                break;
            }
            case "summary":
                result = page.Apply(db.Rows("select * from DS14ActivitySummary order by Id"), r => new JsonObject
                {
                    ["id"] = TimingCommon.L(r["Id"]),
                    ["pid"] = Pid(r["ProcessId"]),
                    ["copyQueueEnabled"] = TimingDatabase.ToJson(r["CopyQueueEnabled"]),
                    ["computeQueueEnabled"] = TimingDatabase.ToJson(r["ComputeQueueEnabled"]),
                    ["numSubmitThreads"] = TimingDatabase.ToJson(r["NumSubmitThreads"]),
                    ["forceMappingLayer"] = TimingDatabase.ToJson(r["ForceMappingLayer"]),
                    ["disableBypassIO"] = TimingDatabase.ToJson(r["DisableBypassIO"]),
                    ["disableTelemetry"] = TimingDatabase.ToJson(r["DisableTelemetry"]),
                    ["totalBytesRead"] = TimingDatabase.ToJson(r["TotalBytesRead"]),
                    ["stagingBufferHighWaterMark"] = TimingDatabase.ToJson(r["StagingBufferHighWaterMark"]),
                    ["timestampNs"] = TimingDatabase.ToJson(r["Timestamp"]),
                }, "summaries");
                result["note"] = "DS14ActivitySummary as stored (one row per process, written when DirectStorage shuts down, so timestampNs can lie after the capture stop). " +
                                 "totalBytesRead equals the fixture's file bytes over every round the process ran, including rounds outside the capture. No PIX oracle reads this table.";
                break;
            default:
            {
                bool queueOps = view == "queue-ops";
                string table = queueOps ? "DS14QueueRange" : "DS14ProcessingRange";
                int size = queueOps ? DirectStorageBlobs.QueueOpSize : DirectStorageBlobs.ProcessingOpSize;
                long? request = TimingTrack.GetLong(context, "request");
                string? type = context.Args.Get("type");
                var items = new List<JsonObject>();
                foreach (var r in db.Rows($"select Id, QueueId, Count, Operations from {table} order by QueueId, Id"))
                {
                    long qid = TimingCommon.L(r["QueueId"]);
                    if (queueFilter != null && qid != queueFilter) continue;
                    var blob = (byte[])r["Operations"]!;
                    long n = TimingCommon.L(r["Count"]);
                    if (blob.Length != n * size)
                        throw new PixCliException(ErrorCodes.TimingQueryFailed, $"{table} row {r["Id"]}: {blob.Length} bytes for {n} records (expected {size} B each).");
                    for (int i = 0; i < n; i++)
                    {
                        var span = new ReadOnlySpan<byte>(blob, i * size, size);
                        long id = DirectStorageBlobs.InstanceId(TimingCommon.L(r["Id"]), i);
                        var (t, o) = queueOps ? DirectStorageBlobs.QueueOp(span, id, qid) : DirectStorageBlobs.ProcessingOp(span, id, qid);
                        if (t < begin || t > end) continue;
                        if (request != null && o["requestId"]?.GetValue<long>() != request) continue;
                        if (type != null && !string.Equals(o["type"]?.GetValue<string>(), type, StringComparison.OrdinalIgnoreCase)) continue;
                        items.Add(o);
                    }
                }
                result = page.Apply(items, o => o, queueOps ? "queueOps" : "processingOps");
                result["undecodedRecords"] = items.Count(o => o["undecodedBytes"]!.GetValue<bool>());
                result["note"] = queueOps
                    ? "Queue-side operations per queue in stored order (= PIX's QueryDS14QueueOpsInQueue), windowed by timestamp. Fields per type; hresult is the completed status entry's HRESULT. " +
                      "Not decoded (zero in every fixture): batch correlation id, cancellation tag, request name, flags, transform type, auto-submit."
                    : "Processing-side operations per queue in stored order (= PIX's QueryDS14ProcessingOpsInQueue), windowed by begin. hresult on RequestCompleted is the request's result " +
                      "(E_DSTORAGE_END_OF_FILE = 0x89240007). Fence fields of AddedToFence / FenceRemoved stages are not decoded (no fixture has them).";
                break;
            }
        }
        result["state"] = "stored";
        result["rowsPerTable"] = rows;
        result["legacy"] = legacy;
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static string ItemsName(string view) => view switch
    {
        "queues" => "queues", "files" => "files", "status-arrays" => "statusArrays", "queue-ops" => "queueOps",
        "processing-ops" => "processingOps", "cancelled" => "cancelled", _ => "summaries",
    };

    private static JsonObject NotStored(string view, JsonObject rows, JsonObject legacy, string note) => new()
    {
        ["state"] = "not-stored",
        ["total"] = null,
        [ItemsName(view)] = null,
        ["rowsPerTable"] = rows,
        ["legacy"] = legacy,
        ["note"] = note + " This is not an empty result.",
    };
}
