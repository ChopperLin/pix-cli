using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// Wrapper: one queue's work items grouped into segments, for frames without (or with few) PIX
/// markers. A segment is a run of consecutive work items with the same enclosing marker path and the
/// same set of bound output views (render targets, depth-stencil, UAVs; PIX API program state, no
/// replay). Work items without a GPU program (barriers, copies, clears, fences, ExecuteIndirect
/// parents) never split a segment: they join the segment of the next work item that has a program.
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
        + "Calls without a GPU program join the next segment. Wrapper over the PIX API program state (cached per capture and queue). Paged by segment.",
        "wrapper", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("queue-id", "int", false, "PIX API queue id (gpu.info). Default: the first non-CPU queue."),
            new ParameterSpec("name-contains", "string", false, "Only segments with an output resource or pipeline state whose name contains this (case-insensitive)."),
            new ParameterSpec("from-global-id", "int", false, "Only segments that end at or after this Global ID."),
            new ParameterSpec("to-global-id", "int", false, "Only segments that start at or before this Global ID."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.1", "G2.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        uint? queueId = context.Args.Get("queue-id") is { } q
            ? (uint.TryParse(q, out uint qv) ? qv : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--queue-id must be an integer, got '{q}'."))
            : null;
        long? from = GlobalIdArg(context, "from-global-id"), to = GlobalIdArg(context, "to-global-id");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = LoadOutputs(context, run, queueId);
        var inventory = GpuApiInventory.Load(context, run, "gpu.resources")["resources"]!.AsArray()
            .ToDictionary(r => r!["apiObjectId"]!.GetValue<ulong>(), r => r!);
        uint qid = data["queue"]!["id"]!.GetValue<uint>();
        var items = data["workItems"]!.AsArray().Select(i => i!.AsObject()).ToList();
        var segments = Segment(items, qid, inventory);
        IEnumerable<JsonObject> list = segments;
        if (context.Args.Get("name-contains") is { } nc)
            list = list.Where(s => s["outputs"]!.AsArray().Any(o => (o?["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase))
                || s["pipelineStates"]!.AsArray().Any(p => (p?["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)));
        if (from != null) list = list.Where(s => s["globalIdRange"]!["last"]!.GetValue<long>() >= from);
        if (to != null) list = list.Where(s => s["globalIdRange"]!["first"]!.GetValue<long>() <= to);
        var selected = list.ToList();
        var result = page.Apply(selected, s => s, "segments");
        result["queue"] = data["queue"]!.DeepClone();
        result["segmentCountAll"] = segments.Count;
        result["workItems"] = items.Count;
        result["workItemsWithViews"] = items.Count(HasProgram);
        result["outputViewsWithUnknownResource"] = data["outputViewsWithUnknownResource"]!.DeepClone();
        result["note"] = Note;
        return result;
    }

    internal const string Note =
        "Segments are a grouping of exact facts, not PIX passes: consecutive work items on this queue with the same enclosing marker path and the same set of bound output views "
        + "(render target, depth-stencil, unordered access; order ignored) from the PIX API program state. Work items whose bound views PIX does not resolve (barriers, copies, clears, "
        + "discards, fences, ExecuteIndirect parents; their draws / dispatches are child work items) join the segment of the next work item with views; trailing ones form a last segment of kind no_program. "
        + "Outputs are compared by resource, not by view subresource (all slices of a texture array, e.g. shadow cascades, are one output). A UAV list includes every UAV the pipeline has bound (descriptor tables), written or not. outputs lists at most 16 per segment (outputCount is exact).";

    private static long? GlobalIdArg(OperationContext context, string name) => context.Args.Get(name) is { } v
        ? (long.TryParse(v, out long g) && g >= 0 ? g : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a Global ID, got '{v}'."))
        : null;

    /// <summary>The host's per-work-item scan, cached per capture, CLI fingerprint, PIX profile and queue.</summary>
    private static JsonObject LoadOutputs(OperationContext context, GpuPixtool.Run run, uint? queueId)
    {
        string cachePath = Path.Combine(context.Workspace.Root, "cache", "gpu-api", run.Capture.Sha256, CacheFingerprint.Current,
            run.Install.Admission!.Profile, $"gpu-work-item-outputs-{queueId?.ToString() ?? "default"}.json");
        if (File.Exists(cachePath))
        {
            context.Provenance["workItemScanCache"] = "hit";
            return JsonNode.Parse(File.ReadAllText(cachePath))!.AsObject();
        }
        var request = new JsonObject { ["op"] = "gpu.work-item-outputs" };
        if (queueId != null) request["queueId"] = queueId;
        var data = GpuApi.Request(context, run, "work-item-outputs", request);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.WriteAllText(cachePath, data.ToJsonString());
        context.Provenance["workItemScanCache"] = "miss";
        return data;
    }

    private static string Call(JsonObject item)
    {
        string name = item["name"]!.GetValue<string>();
        int paren = name.IndexOf('(');
        return (paren >= 0 ? name[..paren] : name).Trim();
    }

    /// <summary>A work item whose bound views PIX resolves (draws, dispatches). Barriers, clears, discards and ExecuteIndirect parents have a program state on 2610.28 but GetResourceViews fails for them (E_FAIL).</summary>
    private static bool HasProgram(JsonObject item) => item["programType"] != null && item["viewsError"] == null;

    private static string Key(JsonObject item) =>
        string.Join("/", item["markerPath"]!.AsArray().Select(m => m!.GetValue<string>())) + "|"
        + string.Join(",", (item["outputs"]?.AsArray() ?? new JsonArray()).Select(o => $"{o!["kind"]}:{o["apiObjectId"]?.ToJsonString() ?? "?"}").OrderBy(s => s, StringComparer.Ordinal));

    internal static List<JsonObject> Segment(List<JsonObject> items, uint queueId, Dictionary<ulong, JsonNode> inventory)
    {
        var segments = new List<List<JsonObject>>();
        var keys = new List<string>();
        var pending = new List<JsonObject>();
        foreach (var it in items)
        {
            if (!HasProgram(it)) { pending.Add(it); continue; }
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
        return segments.Select((s, i) => Json(i, s, queueId, inventory)).ToList();
    }

    private static JsonObject Json(int index, List<JsonObject> items, uint queueId, Dictionary<ulong, JsonNode> inventory)
    {
        var program = items.Where(HasProgram).ToList();
        var calls = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var it in items) calls[Call(it)] = calls.GetValueOrDefault(Call(it)) + 1;
        bool draws = program.Any(p => Call(p).StartsWith("Draw", StringComparison.Ordinal) || Call(p) == "DispatchMesh");
        bool dispatches = program.Any(p => Call(p) is "Dispatch" or "DispatchRays" or "DispatchGraph");
        string kind = program.Count == 0 ? "no_program" : draws && dispatches ? "mixed" : draws ? "draw" : dispatches ? "dispatch" : "other";
        var outputs = program.Count == 0 ? new List<JsonNode>() : program[0]["outputs"]!.AsArray().Select(o => o!).ToList();
        var outJson = new JsonArray(outputs.Take(MaxOutputsListed).Select(o =>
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
        }).ToArray());
        var psos = program.Where(p => p["pipelineState"] is JsonObject)
            .GroupBy(p => (Id: p["pipelineState"]!["apiObjectId"]!.GetValue<ulong>(), Name: p["pipelineState"]!["name"]?.GetValue<string>() ?? ""))
            .Select(g => (g.Key, Count: g.Count(), First: g.First()["globalId"]!.GetValue<long>()))
            .OrderByDescending(g => g.Count).ThenBy(g => g.First).ToList();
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
            ["workItemsWithViews"] = program.Count,
            ["calls"] = new JsonObject(calls.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            ["outputCount"] = outputs.Count,
            ["outputs"] = outJson,
            ["pipelineStateCount"] = psos.Count,
            ["pipelineStates"] = new JsonArray(psos.Take(MaxPsosListed).Select(p => (JsonNode)new JsonObject
            {
                ["apiObjectId"] = p.Key.Id, ["name"] = p.Key.Name, ["workItems"] = p.Count, ["firstGlobalId"] = p.First,
            }).ToArray()),
        };
    }
}
