using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G3.8: heaps and memory placement from the official PIX API's static document (no replay):
/// heap descriptions, placed resources with offsets (reconciled heap ↔ resource), committed
/// resources by heap type, reserved resources' tiling, tile map events, and aliasing that the exact
/// facts prove (same offset, or intersecting certainly-occupied byte ranges). Residency is not
/// exposed on this path and is reported as unavailable.
/// </summary>
internal sealed class GpuHeapsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.heaps",
        "Heaps and memory placement: D3D12_HEAP_DESC per heap, placed resources with heap offsets (reconciled both ways), committed resources by heap type, reserved resources' tiling and tile map events, proven aliasing (same offset or overlapping certain byte ranges). --heap-id pages one heap's placed resources. No replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("heap-id", "int", false, "One heap: its placed resources (paged) and proven overlaps."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on the heap's debug name."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G3.8" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        ulong? heapId = GpuShaderReferencesOperation.Optional(context, "heap-id");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = GpuApiInventory.Load(context, run, "gpu.heaps");
        var heaps = data["heaps"]!.AsArray().Select(h => h!.AsObject()).ToList();

        var summary = new JsonObject
        {
            ["heapCount"] = data["heapCount"]!.DeepClone(),
            ["resourceCount"] = data["resourceCount"]!.DeepClone(),
            ["resourceTypes"] = data["resourceTypes"]!.DeepClone(),
            ["committedByHeapType"] = data["committedByHeapType"]!.DeepClone(),
            ["placedResourceCount"] = data["placedResourceCount"]!.DeepClone(),
            ["reservedResourceCount"] = data["reservedResourceCount"]!.DeepClone(),
            ["placementReconciliation"] = data["reconciliation"]!.DeepClone(),
            ["sameOffsetGroups"] = heaps.Sum(h => h["sameOffsetGroups"]!.AsArray().Count),
            ["provenOverlapPairs"] = heaps.Sum(h => h["provenOverlaps"]!["total"]!.GetValue<long>()),
            ["residency"] = new JsonObject
            {
                ["state"] = "unavailable",
                ["reason"] = "The PIX API GPU-capture document (2610.28) exposes no residency (MakeResident/Evict) state, and no L2 GPU-capture request for it was found; residency lanes exist in timing captures (T1.7).",
            },
        };

        JsonObject result;
        if (heapId != null)
        {
            var heap = heaps.FirstOrDefault(h => h["apiObjectId"]!.GetValue<ulong>() == heapId)
                ?? throw new PixCliException(ErrorCodes.ResourceNotFound, $"The PIX API lists no heap {heapId}.",
                    PixCliException.RecoveryAction("list_heaps", "Run gpu.heaps without --heap-id."));
            var placed = heap["placedResources"]!.AsArray().Select(p => p!).ToList();
            result = new JsonObject
            {
                ["heap"] = HeapRow(heap),
                ["placedResources"] = page.Apply(placed, p => p.DeepClone(), "items"),
                ["sameOffsetGroups"] = heap["sameOffsetGroups"]!.DeepClone(),
                ["provenOverlaps"] = heap["provenOverlaps"]!.DeepClone(),
                ["tileMappings"] = heap["tileMappings"]?.DeepClone(),
            };
        }
        else
        {
            IEnumerable<JsonObject> items = heaps;
            if (context.Args.Get("name-contains") is { } nc)
                items = items.Where(h => (h["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
            result = page.Apply(items.ToList(), h => HeapRow(h), "heaps");
            result["reservedResources"] = data["reservedResources"]!.DeepClone();
        }
        result["summary"] = summary;
        result["note"] = "Placement is the PIX API's (heap → placed resource offsets, and each placed resource's own heap id/offset; both directions must agree). "
            + "Aliasing is reported only where exact facts prove it: resources at the same heap offset, or intersecting byte ranges where a buffer certainly occupies [offset, offset+Width) "
            + "and a texture only its first byte (its allocation size is not in the PIX API). The overlap list is therefore a lower bound.";
        return result;
    }

    private static JsonObject HeapRow(JsonObject h) => new()
    {
        ["apiObjectId"] = h["apiObjectId"]!.DeepClone(),
        ["name"] = h["name"]?.DeepClone(),
        ["desc"] = h["desc"]?.DeepClone(),
        ["placedResourceCount"] = h["placedResourceCount"]!.DeepClone(),
        ["sameOffsetGroupCount"] = h["sameOffsetGroups"]!.AsArray().Count,
        ["provenOverlapPairs"] = h["provenOverlaps"]!["total"]!.DeepClone(),
        ["tileMapEvents"] = h["tileMappings"]?["eventCount"]?.DeepClone(),
        ["tileMapEventTypes"] = h["tileMappings"]?["events"] is JsonArray evs
            ? new JsonArray(evs.Select(e => e!["type"]!.GetValue<string>()).Distinct().Select(t => (JsonNode)JsonValue.Create(t)!).ToArray())
            : h["tileMappings"]?.DeepClone(),
    };
}
