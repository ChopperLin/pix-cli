using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// Wrapper: one queue's work items grouped into segments, for frames without (or with few) PIX
/// markers. A segment is a run of consecutive work items with the same enclosing marker path and the
/// same set of bound output views (render targets, depth-stencil, UAVs; PIX API program state, no
/// replay). Non-shader calls with readable inherited views can anchor a segment. Calls with no readable views
/// join the next segment. An unreadable shader event has its own segment and carries its reason.
/// Per segment: Global ID and event ranges, command lists, call counts, the output resources with
/// names / format / size, and the pipeline states used. Exact facts grouped; no pass semantics.
/// </summary>
internal sealed class GpuFrameOutlineOperation : IOperation
{
    private const int MaxOutputsListed = 16, MaxPsosListed = 8;

    public OperationSpec Spec { get; } = new(
        "gpu.frame-outline",
        "Frame outline of one GPU queue without replay: consecutive work items with the same marker path and the same bound output views (RTV / DSV / UAV) form a segment; "
        + "per segment Global ID / event ranges, command lists, call counts, output resources (name, format, size) and pipeline states. "
        + "Calls with unavailable views join the next segment unless they are shader events. Wrapper over the PIX API program state (cached per capture and queue). Paged by segment.",
        "wrapper", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("queue-id", "int", false, "PIX API queue id (gpu.info). Default: the first non-CPU queue."),
            new ParameterSpec("name-contains", "string", false, "Only segments with an output resource or pipeline state whose name contains this (case-insensitive)."),
            new ParameterSpec("from-global-id", "int", false, "Inclusive start of a window-local state scan."),
            new ParameterSpec("to-global-id", "int", false, "Inclusive end of a window-local state scan."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.1", "G2.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        var bounds = Bounds(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, items, unresolved) = Scan(context, run, bounds.From, bounds.To, false);
        uint qid = queue["id"]!.GetValue<uint>();
        var (from, to) = bounds;
        var inventory = items.Count == 0 ? new Dictionary<ulong, JsonNode>() : GpuApiInventory.Load(context, run, "gpu.resources")["resources"]!.AsArray()
            .ToDictionary(r => r!["apiObjectId"]!.GetValue<ulong>(), r => r!);
        var search = context.Args.Get("name-contains");
        var segments = Segment(items, qid, inventory, search);
        var selected = segments.Where(s => search == null || s["matchCount"]!.GetValue<int>() > 0).ToList();
        var result = page.Apply(selected, s => s, "segments");
        result["queue"] = queue.DeepClone();
        result["scope"] = from == null && to == null ? "complete_queue" : "window_local";
        result["fromGlobalId"] = from;
        result["toGlobalId"] = to;
        result["segmentCountAll"] = segments.Count;
        result["workItems"] = items.Count;
        result["workItemsWithViews"] = items.Count(HasViews);
        result["outputViewsWithUnknownResource"] = unresolved;
        result["note"] = Note;
        return result;
    }

    internal static (long? From, long? To) Bounds(OperationContext context)
    {
        long? from = GlobalIdArg(context, "from-global-id"), to = GlobalIdArg(context, "to-global-id");
        if (from > to) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--from-global-id must be at most --to-global-id.");
        return (from, to);
    }

    private const int ShardSize = 256, HostBatchSize = 2048;

    internal static (JsonObject Queue, List<JsonObject> Items, int UnknownViews) Scan(OperationContext context,
        GpuPixtool.Run run, long? from, long? to, bool shaders)
    {
        uint? queueId = GpuApi.ParseQueueId(context);
        var (queue, events) = GpuApi.LoadEvents(context, run, queueId);
        uint qid = queue["id"]!.GetValue<uint>();
        string prefix = shaders ? "shader-index" : "outline";
        string cacheDir = Path.Combine(context.Workspace.Root, "cache", "gpu-api", run.Capture.Sha256,
            CacheFingerprint.Current, run.Install.Admission!.Profile);

        var allItems = events.Where(e => (!shaders || GpuFrameOverviewOperation.ShaderCall(GpuMarkerWorkOperation.CallName(e.Name))) && e.GlobalId.HasValue).ToList();
        bool InWindow(GpuEvent e) => e.GlobalId is long gid && (from == null || gid >= from) && (to == null || gid <= to);
        bool Complete(JsonObject d, IReadOnlyList<GpuEvent> expected) => d["queue"]?["id"]?.GetValue<uint>() == qid
            && d["outputViewsWithUnknownResource"] is JsonValue
            && d["workItems"] is JsonArray rows && rows.Count == expected.Count && rows.Zip(expected).All(pair =>
                pair.First?["index"]?.GetValue<int>() == pair.Second.Index && pair.First?["globalId"]?.GetValue<long>() == pair.Second.GlobalId
                && pair.First?["name"]?.GetValue<string>() == pair.Second.Name);

        var byIndex = new Dictionary<int, JsonObject>();
        var pending = new List<(IReadOnlyList<GpuEvent> Events, string CachePath)>();
        int hits = 0, units = 0;

        int shardId = 0;
        foreach (var shard in allItems.Chunk(ShardSize))
        {
            var matching = shard.Where(InWindow).ToList();
            if (matching.Count == 0) { shardId++; continue; }

            units++;
            string shardPath = Path.Combine(cacheDir, $"{prefix}-v3-{qid}-b{shardId}.json");
            if (StaticCaptureCache.TryLoad(shardPath, d => Complete(d, shard), out var cached))
            {
                hits++;
                var keep = matching.Select(e => e.Index).ToHashSet();
                foreach (var row in cached!["workItems"]!.AsArray())
                {
                    var obj = row!.AsObject();
                    int idx = obj["index"]!.GetValue<int>();
                    if (keep.Contains(idx)) byIndex[idx] = obj;
                }
            }
            else if (matching.Count == shard.Length)
            {
                pending.Add((shard, shardPath));
            }
            else
            {
                string windowPath = Path.Combine(cacheDir, $"{prefix}-v3-win-{qid}-{from}-{to}-b{shardId}.json");
                if (StaticCaptureCache.TryLoad(windowPath, d => Complete(d, matching), out var winCached))
                {
                    hits++;
                    foreach (var row in winCached!["workItems"]!.AsArray())
                    {
                        var obj = row!.AsObject();
                        byIndex[obj["index"]!.GetValue<int>()] = obj;
                    }
                }
                else
                {
                    pending.Add((matching, windowPath));
                }
            }
            shardId++;
        }

        // Batch pending shard/window units up to HostBatchSize events per PIX API host call.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int completedCount = byIndex.Count;
        int? lastCompletedIndex = byIndex.Count > 0 ? byIndex.Keys.Max() : null;
        int cursor = 0;
        while (cursor < pending.Count)
        {
            var batchUnits = new List<(IReadOnlyList<GpuEvent> Events, string CachePath)>();
            var batchEvents = new List<GpuEvent>();
            while (cursor < pending.Count && (batchEvents.Count == 0 || batchEvents.Count + pending[cursor].Events.Count <= HostBatchSize))
            {
                batchUnits.Add(pending[cursor]);
                batchEvents.AddRange(pending[cursor].Events);
                cursor++;
            }
            int batchStart = batchEvents[0].Index;
            try
            {
                var remaining = run.Timeout - timer.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new PixCliException(ErrorCodes.ApiHostTimeout, "Outline scan time budget exhausted.");
                var data = GpuApi.Request(context, run, $"work-item-outputs-{batchStart}", new JsonObject
                {
                    ["op"] = "gpu.work-item-outputs", ["queueId"] = qid, ["includeShaders"] = shaders,
                    ["indices"] = new JsonArray(batchEvents.Select(e => (JsonNode)JsonValue.Create(e.Index)!).ToArray()),
                }, remaining);
                if (!Complete(data, batchEvents))
                    throw new PixCliException(ErrorCodes.Internal, "Incomplete work-item state batch from the PIX API host.");

                var rows = data["workItems"]!.AsArray();
                int offset = 0;
                foreach (var unit in batchUnits)
                {
                    var unitRows = new JsonArray();
                    int unitUnknown = 0;
                    for (int k = 0; k < unit.Events.Count; k++)
                    {
                        var obj = rows[offset + k]!.AsObject();
                        unitRows.Add(obj.DeepClone());
                        byIndex[obj["index"]!.GetValue<int>()] = obj;
                        unitUnknown += UnknownViewCount(obj);
                    }
                    offset += unit.Events.Count;
                    var unitDoc = new JsonObject
                    {
                        ["queue"] = data["queue"]!.DeepClone(),
                        ["workItems"] = unitRows,
                        ["outputViewsWithUnknownResource"] = unitUnknown,
                    };
                    StaticCaptureCache.Publish(unit.CachePath, unitDoc, d => Complete(d, unit.Events));
                    completedCount += unit.Events.Count;
                    lastCompletedIndex = unit.Events[^1].Index;
                }
            }
            catch (PixCliException ex)
            {
                var details = ex.Details?.DeepClone().AsObject() ?? new JsonObject();
                details["stage"] = "work-item state scan";
                details["completedWorkItems"] = completedCount;
                details["lastCompletedEventIndex"] = lastCompletedIndex;
                details["nextEventIndex"] = batchStart;
                details["queueId"] = qid;
                throw new PixCliException(ex.Code, ex.Message, PixCliException.RecoveryAction("resume_outline",
                    "Repeat the same request to reuse completed blocks. gpu.frame-overview remains available."), details, ex);
            }
        }

        var items = allItems.Where(InWindow).Select(e => byIndex[e.Index]).ToList();
        int unresolved = items.Sum(UnknownViewCount);
        context.Provenance["workItemScanCache"] = units == 0 ? "empty_window" : hits == units ? "hit" : hits > 0 ? "partial_hit" : "miss";
        return (queue, items, unresolved);
    }

    private static int UnknownViewCount(JsonObject item) =>
        item["outputs"] is JsonArray outputs ? outputs.Count(o => o?["apiObjectId"] == null) : 0;

    internal const string Note =
        "Segments group static bindings by marker hierarchy and output resource identity. Empty static views can omit bindless shader writes. "
        + "programGlobalIdRange covers shader calls; workItemsWithViews also counts inherited state on other calls. Calls without readable views join the next segment or trail the queue. "
        + "Window-local boundaries cover only the selected work items. Outputs list 16 members and pipelineStates lists 8; searches cover all members.";

    private static long? GlobalIdArg(OperationContext context, string name) => context.Args.Get(name) is { } v
        ? (long.TryParse(v, out long g) && g >= 0 ? g : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a Global ID, got '{v}'."))
        : null;

    private static string Call(JsonObject item) => GpuMarkerWorkOperation.CallName(item["name"]!.GetValue<string>());
    private static bool Shader(JsonObject item) => GpuFrameOverviewOperation.ShaderCall(Call(item));
    private static bool HasViews(JsonObject item) => item["outputs"] is JsonArray && item["viewsError"] == null && item["programStateReason"] == null;

    private static string Key(JsonObject item) =>
        item["markerPath"]!.ToJsonString() + "|" + (HasViews(item)
            ? string.Join(",", item["outputs"]!.AsArray().Select(o => $"{o!["kind"]}:{o["apiObjectId"]?.ToJsonString() ?? "?"}").OrderBy(s => s, StringComparer.Ordinal))
            : "unavailable@" + item["index"]);

    internal static List<JsonObject> Segment(List<JsonObject> items, uint queueId, Dictionary<ulong, JsonNode> inventory, string? search = null)
    {
        var segments = new List<List<JsonObject>>();
        var keys = new List<string>();
        var pending = new List<JsonObject>();
        foreach (var it in items)
        {
            if (!HasViews(it) && !Shader(it)) { pending.Add(it); continue; }
            string key = Key(it);
            if (segments.Count > 0 && keys[^1] == key)
            {
                segments[^1].AddRange(pending);
                segments[^1].Add(it);
            }
            else
            {
                segments.Add(new List<JsonObject>(pending) { it });
                keys.Add(key);
            }
            pending.Clear();
        }
        if (pending.Count > 0) { segments.Add(new List<JsonObject>(pending)); keys.Add("no_program"); }
        return segments.Select((s, i) => Json(i, s, queueId, inventory, search)).ToList();
    }

    private static JsonObject Json(int index, List<JsonObject> items, uint queueId, Dictionary<ulong, JsonNode> inventory, string? search)
    {
        var program = items.Where(Shader).ToList();
        var views = items.Where(HasViews).ToList();
        var calls = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var it in items) calls[Call(it)] = calls.GetValueOrDefault(Call(it)) + 1;
        bool draws = program.Any(p => Call(p).StartsWith("Draw", StringComparison.Ordinal) || Call(p) == "DispatchMesh");
        bool dispatches = program.Any(p => Call(p) is "Dispatch" or "DispatchRays" or "DispatchGraph");
        string kind = program.Count == 0 ? "no_program" : draws && dispatches ? "mixed" : draws ? "draw" : dispatches ? "dispatch" : "other";
        var outputs = views.Count == 0 ? new List<JsonNode>() : views[0]["outputs"]!.AsArray().Select(o => o!).ToList();
        var outJson = outputs.Select(o =>
        {
            var j = new JsonObject { ["kind"] = o["kind"]!.DeepClone(), ["apiObjectId"] = o["apiObjectId"]?.DeepClone() };
            if (o["apiObjectId"] is JsonValue v && inventory.TryGetValue(v.GetValue<ulong>(), out var r))
            {
                j["name"] = r["name"]?.DeepClone();
                j["format"] = r["desc"]?["Format"]?.DeepClone();
                j["width"] = r["desc"]?["Width"]?.DeepClone();
                j["height"] = r["desc"]?["Height"]?.DeepClone();
            }
            return (JsonNode)j;
        }).ToList();
        var psos = program.Where(p => p["pipelineState"] is JsonObject)
            .GroupBy(p => (Id: p["pipelineState"]!["apiObjectId"]!.GetValue<ulong>(), Name: p["pipelineState"]!["name"]?.GetValue<string>() ?? ""))
            .Select(g => (g.Key, Count: g.Count(), First: g.First()["globalId"]!.GetValue<long>()))
            .OrderByDescending(g => g.Count).ThenBy(g => g.First).ToList();
        var pipelines = psos.Select(p => (JsonNode)new JsonObject
        {
            ["apiObjectId"] = p.Key.Id, ["name"] = p.Key.Name, ["workItems"] = p.Count, ["firstGlobalId"] = p.First,
        }).ToList();
        var matches = search == null ? new List<JsonNode>() : outJson.Concat(pipelines).Where(o =>
            o["name"]?.GetValue<string>()?.Contains(search, StringComparison.OrdinalIgnoreCase) == true).ToList();
        var missing = program.Where(p => !HasViews(p)).ToList();
        bool unknown = missing.Count > 0;
        return new JsonObject
        {
            ["index"] = index,
            ["queueId"] = queueId,
            ["kind"] = kind,
            ["markerPath"] = items[^1]["markerPath"]!.DeepClone(),
            ["globalIdRange"] = new JsonObject { ["first"] = items[0]["globalId"]!.DeepClone(), ["last"] = items[^1]["globalId"]!.DeepClone() },
            ["eventIndexRange"] = new JsonObject { ["first"] = items[0]["index"]!.DeepClone(), ["last"] = items[^1]["index"]!.DeepClone() },
            ["programGlobalIdRange"] = program.Count == 0 ? null
                : new JsonObject { ["first"] = program[0]["globalId"]!.DeepClone(), ["last"] = program[^1]["globalId"]!.DeepClone() },
            ["commandListIds"] = new JsonArray(items.Select(i => i["commandListId"]!.GetValue<long>()).Distinct().Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["workItems"] = items.Count,
            ["workItemsWithViews"] = views.Count,
            ["shaderWorkItems"] = program.Count,
            ["staticViewStatus"] = unknown ? missing[0]["viewStatus"]?.GetValue<string>() ?? "unavailable" : views.Count > 0 ? "available" : "no_readable_views",
            ["unavailableShaderEvents"] = new JsonArray(missing.Select(p => (JsonNode)new JsonObject
            {
                ["globalId"] = p["globalId"]!.DeepClone(), ["name"] = p["name"]!.DeepClone(),
                ["programType"] = p["programType"]?.DeepClone(), ["reason"] = (p["programStateReason"] ?? p["viewsError"])?.DeepClone(),
            }).ToArray()),
            ["calls"] = new JsonObject(calls.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            ["outputCount"] = unknown ? null : outputs.Count,
            ["outputs"] = unknown ? null : new JsonArray(outJson.Take(MaxOutputsListed).ToArray()),
            ["outputsTruncated"] = outputs.Count > MaxOutputsListed,
            ["pipelineStateCount"] = psos.Count,
            ["pipelineStates"] = new JsonArray(pipelines.Take(MaxPsosListed).ToArray()),
            ["pipelineStatesTruncated"] = pipelines.Count > MaxPsosListed,
            ["matches"] = search == null ? null : new JsonArray(matches.Take(24).Select(m => m.DeepClone()).ToArray()),
            ["matchCount"] = matches.Count,
            ["matchesTruncated"] = matches.Count > 24,
        };
    }
}
