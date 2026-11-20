using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G1.3: PIX's API Objects table, the full inventory (queues, command allocators and lists, PSOs,
/// root signatures, descriptor heaps, fences, heaps, resources, device, ...) with PIX's per-object
/// details on request. L2 (PIX_OP_GET_API_OBJECTS / PIX_OP_GET_API_OBJECT), no replay. The
/// resources and heaps the official PIX API lists (gpu.objects) are cross-checked by id and name.
/// </summary>
internal sealed class GpuObjectInventoryOperation : IOperation
{
    private const int MaxDetailIds = 16;

    public OperationSpec Spec { get; } = new(
        "gpu.object-inventory",
        "Every D3D12 API object PIX recorded (queues, allocators, command lists, PSOs, root signatures, descriptor heaps, fences, heaps, resources, device, ...) with type, debug name and resource dimensions; --api-object-id adds PIX's object details (creation parameters). Resources and heaps are cross-checked against the official PIX API. L2 (PIX internal request, build-pinned). No replay. Paged.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("type", "string", false, "PIX object type, e.g. command_queue, fence, descriptor_heap, root_signature, gfx_pipeline_state, compute_pipeline_state, resource, heap (case-insensitive)."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on the debug name."),
            new ParameterSpec("api-object-id", "list", false, $"Only these objects, each with PIX's details panel (max {MaxDetailIds})."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.3" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_API_OBJECTS (GetApiObjsRequest) / PIX_OP_GET_API_OBJECT");
        var page = Page.From(context);
        var ids = GpuPixtool.SplitList(context.Args.Get("api-object-id"))
            .Select(s => ulong.TryParse(s, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id entries must be integers, got '{s}'."))
            .Distinct().ToList();
        if (ids.Count > MaxDetailIds) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxDetailIds} --api-object-id values per call.");
        string? type = context.Args.Get("type")?.ToUpperInvariant();

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        JsonObject inventory;
        JsonArray? details = null;
        if (ids.Count > 0)
        {
            // Details always come from a fresh host run (the inventory rides along in the same session).
            inventory = GpuL2.Request(context, run, "object-inventory", new JsonObject
            {
                ["op"] = "gpu.api-object-inventory",
                ["detailIds"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            });
            details = inventory["details"]!.AsArray();
            Cache(context, run, inventory, write: true);
        }
        else
        {
            inventory = Cache(context, run, null, write: false) ?? Cache(context, run, GpuL2.Request(context, run, "object-inventory", new JsonObject { ["op"] = "gpu.api-object-inventory" }), write: true)!;
        }

        var all = inventory["objects"]!.AsArray().Select(o => o!.AsObject()).ToList();
        IEnumerable<JsonObject> items = all;
        if (type != null) items = items.Where(o => string.Equals(o["type"]?.GetValue<string>(), type, StringComparison.Ordinal));
        if (context.Args.Get("name-contains") is { } nc) items = items.Where(o => (o["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
        if (ids.Count > 0) items = items.Where(o => ids.Contains(o["apiObjectId"]!.GetValue<ulong>()));
        var list = items.OrderBy(o => o["apiObjectId"]!.GetValue<ulong>()).ToList();
        if (ids.Count > 0 && list.Count < ids.Count)
        {
            var missing = ids.Where(i => !all.Any(o => o["apiObjectId"]!.GetValue<ulong>() == i)).ToList();
            if (missing.Count > 0)
                throw new PixCliException(ErrorCodes.ResourceNotFound, $"PIX's API object table has no object {string.Join(", ", missing)}.",
                    PixCliException.RecoveryAction("list_objects", "Run gpu.object-inventory without --api-object-id to list ids."));
        }

        var result = page.Apply(list, o =>
        {
            var row = Row(o);
            if (details?.FirstOrDefault(d => d!["apiObjectId"]!.GetValue<ulong>() == o["apiObjectId"]!.GetValue<ulong>()) is { } d)
            {
                if (d["error"] is { } err) row["detailsError"] = err.DeepClone();
                else row["details"] = d["fields"]!.DeepClone();
            }
            return row;
        }, "objects");

        var byType = new JsonObject();
        foreach (var g in all.GroupBy(o => o["type"]?.GetValue<string>() ?? $"unknown({o["typeValue"]})").OrderBy(g => g.Key, StringComparer.Ordinal))
            byType[g.Key] = g.Count();
        result["countsByType"] = byType;
        result["objectCountAll"] = all.Count;
        result["apiCrossCheck"] = CrossCheck(context, run, all);
        context.Provenance["supportingSources"] = new JsonArray(JsonValue.Create("pix-api: GetD3D12ApiObjects (official), to cross-check resources and heaps"));
        result["session"] = inventory["session"]?.DeepClone();
        result["keyNote"] = "Object ids are PIX API object ids (gpu.resources, gpu.state, gpu.pso-usage use the same ids). Names are debug names and may be empty; "
            + "details are PIX's own detail rows (level = nesting depth, verbatim display values; links name the object or engine resource they point to).";
        return result;
    }

    private static JsonObject Row(JsonObject o)
    {
        var row = new JsonObject
        {
            ["apiObjectId"] = o["apiObjectId"]!.DeepClone(),
            ["type"] = o["type"]?.DeepClone(),
            ["typeLabel"] = o["typeLabel"]?.DeepClone(),
            ["name"] = o["name"]?.DeepClone(),
        };
        if (o["resource"] is JsonObject r) row["resource"] = r.DeepClone();
        // PIX's table carries address and size columns; on 2610.28 both read 0 for every object observed
        // (fixture 17/17, DLSSRR-OFF 92,675/92,675), so they are passed through raw and labelled.
        row["addressRaw"] = o["address"]?.DeepClone();
        row["sizeBytesRaw"] = o["sizeBytes"]?.DeepClone();
        return row;
    }

    /// <summary>The official PIX API lists resources and heaps (G1.3 partial): both views must agree on ids and names.</summary>
    private static JsonObject CrossCheck(OperationContext context, GpuPixtool.Run run, List<JsonObject> l2)
    {
        var api = GpuApiInventory.Load(context, run, "gpu.api-objects")["objects"]!.AsArray()
            .ToDictionary(o => o!["apiObjectId"]!.GetValue<ulong>(), o => o!);
        var l2Subset = l2.Where(o => o["type"]?.GetValue<string>() is "RESOURCE" or "HEAP").ToDictionary(o => o["apiObjectId"]!.GetValue<ulong>());
        var onlyApi = api.Keys.Except(l2Subset.Keys).OrderBy(k => k).ToList();
        var onlyL2 = l2Subset.Keys.Except(api.Keys).OrderBy(k => k).ToList();
        var typeOrName = api.Keys.Intersect(l2Subset.Keys).Where(k =>
        {
            string apiType = api[k]["type"]?.GetValue<string>() ?? "";
            string l2Type = l2Subset[k]["type"]!.GetValue<string>();
            return apiType != "PIX_API_OBJECT_TYPE_" + l2Type || (api[k]["name"]?.GetValue<string>() ?? "") != (l2Subset[k]["name"]?.GetValue<string>() ?? "");
        }).OrderBy(k => k).ToList();
        static JsonArray Ids(List<ulong> ids) => new(ids.Take(50).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return new JsonObject
        {
            ["source"] = "pix-api GetD3D12ApiObjects (official; lists resources and heaps only on 2610.28)",
            ["apiObjects"] = api.Count,
            ["l2ResourcesAndHeaps"] = l2Subset.Count,
            ["onlyInApi"] = Ids(onlyApi),
            ["onlyInL2"] = Ids(onlyL2),
            ["typeOrNameDiffers"] = Ids(typeOrName),
            ["consistent"] = onlyApi.Count == 0 && onlyL2.Count == 0 && typeOrName.Count == 0,
        };
    }

    /// <summary>G1.3 for wrappers: the whole-capture object inventory (cached), or, with ids, a fresh run that adds PIX's detail rows.</summary>
    internal static JsonObject Load(OperationContext context, GpuPixtool.Run run, IReadOnlyCollection<ulong>? detailIds = null)
    {
        if (detailIds is { Count: > 0 })
            return Cache(context, run, GpuL2.Request(context, run, "object-inventory", new JsonObject
            {
                ["op"] = "gpu.api-object-inventory",
                ["detailIds"] = new JsonArray(detailIds.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            }), write: true)!;
        return Cache(context, run, null, write: false) ?? Cache(context, run, GpuL2.Request(context, run, "object-inventory", new JsonObject { ["op"] = "gpu.api-object-inventory" }), write: true)!;
    }

    /// <summary>The inventory is immutable per capture and build: cached like the PIX API inventories.</summary>
    private static JsonObject? Cache(OperationContext context, GpuPixtool.Run run, JsonObject? data, bool write)
    {
        string path = Path.Combine(context.Workspace.Root, "cache", "gpu-l2", run.Capture.Sha256, PixCli.Tools.CacheFingerprint.Current, run.Install.Admission!.Profile, "api-object-inventory.json");
        if (!write)
        {
            if (!File.Exists(path)) return null;
            context.Provenance["l2Cache"] = "hit";
            return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        }
        var copy = data!.DeepClone().AsObject();
        copy.Remove("details");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, copy.ToJsonString());
        context.Provenance["l2Cache"] ??= "miss";
        return data;
    }
}
