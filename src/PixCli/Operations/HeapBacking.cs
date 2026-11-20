using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// U5: bindings whose GPU virtual address lies inside an ID3D12Heap rather than in a resource of their
/// own (root CBV / SRV / UAV set by address, shader tables). PIX names the heap as the "resource" and
/// computes a size as (resource size − offset) with a heap size of 0, which wraps: 2^64 − offset in
/// PIX_OP_GET_ACTIVE_RESOURCES_LIST (gpu.bindings), 2^32 − offset in the PIX API's
/// D3D12_CONSTANT_BUFFER_VIEW_DESC.SizeInBytes (gpu.state). Observed on DLSSRR-ON Dispatch 2823 root CBV 1:
/// SetComputeRootConstantBufferView BufferLocation = {Offset 33,065,984, obj#520}; L2 sizeBytes
/// 18,446,744,073,676,485,632 = 2^64 − 33,065,984; PIX API SizeInBytes 4,261,901,312 = 2^32 − 33,065,984.
/// The binding is reported heap_backed with the heap id and offset, and resolved to the placed
/// resource(s) whose certain byte range in that heap (gpu.heaps, PIX API) covers the offset.
/// </summary>
internal static class HeapBacking
{
    /// <summary>Sizes at or above this are a negative value wrapped to unsigned, never a real size.</summary>
    public const ulong WrapThreshold = 1UL << 63;

    /// <summary>The heaps inventory (cached, no replay) keyed by heap API object id.</summary>
    public static Dictionary<ulong, JsonObject> Heaps(OperationContext context, GpuPixtool.Run run)
    {
        var data = GpuApiInventory.Load(context, run, "gpu.heaps");
        return data["heaps"]!.AsArray().Select(h => h!.AsObject()).ToDictionary(h => h["apiObjectId"]!.GetValue<ulong>());
    }

    /// <summary>Placed resources of <paramref name="heap"/> whose certain byte range covers <paramref name="offset"/>, with the offset inside each.</summary>
    public static JsonObject Placement(JsonObject heap, ulong offset)
    {
        var covering = new JsonArray();
        int unknownExtent = 0;
        foreach (var p in heap["placedResources"]?.AsArray() ?? new JsonArray())
        {
            ulong start = p!["heapOffset"]!.GetValue<ulong>();
            if (p["certainBytes"] is not JsonValue cb)
            {
                if (start <= offset) unknownExtent++;
                continue;
            }
            ulong end = start + cb.GetValue<ulong>();
            if (offset >= start && offset < end)
                covering.Add(new JsonObject
                {
                    ["apiObjectId"] = p["apiObjectId"]!.DeepClone(),
                    ["name"] = p["name"]?.DeepClone(),
                    ["heapOffset"] = start,
                    ["offsetInResource"] = offset - start,
                    ["certainBytes"] = cb.DeepClone(),
                });
        }
        return new JsonObject
        {
            ["heapApiObjectId"] = heap["apiObjectId"]!.DeepClone(),
            ["heapName"] = heap["name"]?.DeepClone(),
            ["heapOffset"] = offset,
            ["heapSizeBytes"] = heap["desc"]?["SizeInBytes"]?.DeepClone(),
            ["state"] = covering.Count switch { 0 => "no_placed_resource_covers_offset", 1 => "resolved", _ => "aliased" },
            ["placedResources"] = covering,
            ["placedResourcesWithUnknownExtentBelowOffset"] = unknownExtent,
            ["basis"] = "gpu.heaps (PIX API): placed resources of this heap with heapOffset <= offset < heapOffset + certainBytes",
        };
    }

    /// <summary>gpu.bindings (L2) bind points: fix wrapped sizes and resolve heap-backed buffers. Loads the heaps inventory only when a size wrapped.</summary>
    public static void AnnotateBindings(OperationContext context, GpuPixtool.Run run, IEnumerable<JsonObject> bindPoints)
    {
        var wrapped = bindPoints.Where(b => b["resource"]?["sizeBytes"] is JsonValue s && s.TryGetValue(out ulong v) && v >= WrapThreshold).ToList();
        if (wrapped.Count == 0) return;
        var heaps = Heaps(context, run);
        foreach (var b in wrapped)
        {
            var r = b["resource"]!.AsObject();
            ulong raw = r["sizeBytes"]!.GetValue<ulong>();
            ulong offset = unchecked(0UL - raw);
            r["sizeBytes"] = null;
            r["sizeBytesRaw"] = raw;
            r["sizeState"] = "wrapped_negative";
            r["sizeNote"] = "PIX computes the size as (backing size - offset); this value is 2^64 - offset, not a size.";
            if (r["apiObjectId"] is JsonValue idv && heaps.TryGetValue(idv.GetValue<ulong>(), out var heap))
            {
                r["kind"] = "heap";
                r["heapBacked"] = true;
                var placement = Placement(heap, offset);
                placement["offsetBasis"] = "derived: 2^64 - PIX's wrapped size (heap size taken as 0); equals the setter's BufferLocation offset on DLSSRR-ON (gpu.event of SetComputeRootConstantBufferView)";
                r["placement"] = placement;
            }
        }
    }

    /// <summary>gpu.state (PIX API) views: heap-backed views get their placement and the wrapped 32-bit CBV size is labelled.</summary>
    public static void AnnotateViews(OperationContext context, GpuPixtool.Run run, JsonArray? views)
    {
        if (views == null) return;
        var heapViews = views.OfType<JsonObject>().Where(v => v["resource"]?["kind"]?.GetValue<string>() == "heap").ToList();
        if (heapViews.Count == 0) return;
        var heaps = Heaps(context, run);
        foreach (var v in heapViews)
        {
            var r = v["resource"]!.AsObject();
            // Only a computed size wraps: (SizeInBytes + offset) == 0 mod 2^32. Vertex / index buffer views keep the application's own size.
            if (v["desc"]?["SizeInBytes"] is JsonValue size && v["bufferLocationOffset"] is JsonValue o0
                && size.TryGetValue(out ulong sz) && ((sz + o0.GetValue<ulong>()) & 0xFFFFFFFFUL) == 0)
            {
                v["sizeState"] = "wrapped_negative";
                v["sizeNote"] = $"SizeInBytes {sz} is PIX's (backing size - offset) with a heap size of 0, wrapped to 32 bits (2^32 - bufferLocationOffset); a root descriptor has no size of its own.";
            }
            if (v["bufferLocationOffset"] is JsonValue off && heaps.TryGetValue(r["apiObjectId"]!.GetValue<ulong>(), out var heap))
            {
                var placement = Placement(heap, off.GetValue<ulong>());
                placement["offsetBasis"] = "the view's GetBufferLocationOffset (PIX API)";
                r["placement"] = placement;
            }
            else if (v["bufferLocationOffset"] == null)
                r["placement"] = new JsonObject { ["state"] = "unknown", ["reason"] = "PIX gives no buffer location offset for this view kind." };
        }
    }
}
