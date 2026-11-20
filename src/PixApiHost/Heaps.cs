using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;
using Microsoft.PIX.Extension.GpuCapture.TileMapping;

namespace PixApiHost;

/// <summary>
/// G3.8: heaps and memory placement from the static capture document (no replay), the same
/// interfaces PIX's own Heap/Resource Mappings views read (CaptureTileMappings):
/// GetD3D12ApiObjects → IPixD3D12Heap (GetHeapDesc, GetPlacedResource → offset, GetTileMappings);
/// GetD3D12Resources → committed (heap properties/flags), placed (heap id, offset), reserved
/// (resource tiling, tile map events). Placement is reconciled in both directions (resource → heap
/// and heap → resource); any disagreement is reported, not resolved.
/// </summary>
internal static class Heaps
{
    public static JsonObject Get(IPixGpuCaptureDocument doc, JsonObject request)
    {
        int maxTileEvents = request["maxTileMapEvents"]?.GetValue<int>() ?? 64;
        int maxOverlaps = request["maxOverlapsPerHeap"]?.GetValue<int>() ?? 1000;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Resource side: placement as each resource reports it.
        var resources = PixApiExtensionsGpuCapture.GetD3D12Resources(doc);
        uint rn = checked((uint)resources.GetCount());
        var placedByResource = new Dictionary<ulong, (ulong Heap, ulong Offset, string? Name)>();
        var minExtent = new Dictionary<ulong, (ulong Bytes, string Basis)>();
        var reserved = new JsonArray();
        var committedByHeapType = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var resourceTypes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (uint i = 0; i < rn; i++)
        {
            var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource<IPixD3D12Resource>(resources, i);
            ulong id = (ulong)r.GetApiObjectId();
            string type = r.GetType().ToString();
            resourceTypes[type] = resourceTypes.GetValueOrDefault(type) + 1;
            switch (r)
            {
                case IPixPlacedD3D12Resource placed:
                    placedByResource[id] = ((ulong)placed.GetHeapId(), placed.GetHeapOffset(), r.GetName().ToString());
                    minExtent[id] = MinimumExtent(r);
                    break;
                case IPixReservedD3D12Resource res:
                    reserved.Add(Reserved(res, id, r.GetName().ToString(), maxTileEvents));
                    break;
                case IPixCommittedD3D12Resource committed:
                    string key;
                    try { key = PixApiExtensionsGpuCaptureResources.GetHeapProperties(committed).Type.ToString(); }
                    catch (COMException ex) { key = $"error 0x{ex.HResult:X8}"; }
                    committedByHeapType[key] = committedByHeapType.GetValueOrDefault(key) + 1;
                    break;
            }
        }
        long resourcesMs = sw.ElapsedMilliseconds;

        // Heap side.
        sw.Restart();
        var objects = PixApiExtensionsGpuCapture.GetD3D12ApiObjects(doc);
        ulong on = objects.GetCount();
        var heaps = new List<JsonObject>();
        var placedByHeap = new Dictionary<ulong, (ulong Heap, ulong Offset)>();
        var duplicates = new JsonArray();
        for (ulong i = 0; i < on; i++)
        {
            var obj = PixApiExtensions.Get<IPixD3D12ApiObject>((IPixCollection)objects, i);
            if (obj is not IPixD3D12Heap heap) continue;
            ulong hid = (ulong)heap.GetApiObjectId();
            var h = new JsonObject { ["apiObjectId"] = hid, ["name"] = heap.GetName().ToString() };
            h["desc"] = Section(() => StructJson.From(PixApiExtensionsGpuCapture.GetHeapDesc(heap)));
            uint pc = heap.GetPlacedResourceCount();
            var placed = new List<JsonObject>();
            for (uint j = 0; j < pc; j++)
            {
                var pr = PixApiExtensionsGpuCapture.GetPlacedResource(heap, j);
                ulong rid = (ulong)pr.GetApiObjectId();
                ulong off = pr.GetHeapOffset();
                if (placedByHeap.ContainsKey(rid)) duplicates.Add(new JsonObject { ["resourceApiObjectId"] = rid, ["heaps"] = new JsonArray(placedByHeap[rid].Heap, hid) });
                placedByHeap[rid] = (hid, off);
                placed.Add(new JsonObject
                {
                    ["apiObjectId"] = rid,
                    ["name"] = pr.GetName().ToString(),
                    ["heapOffset"] = off,
                    ["heapIdReportedByResource"] = (ulong)pr.GetHeapId(),
                    ["certainBytes"] = minExtent.TryGetValue(rid, out var ext) ? ext.Bytes : null,
                    ["certainBytesBasis"] = minExtent.TryGetValue(rid, out var ext2) ? ext2.Basis : "resource not listed by GetD3D12Resources",
                });
            }
            h["placedResourceCount"] = pc;
            h["placedResources"] = new JsonArray(placed.OrderBy(p => p["heapOffset"]!.GetValue<ulong>()).ThenBy(p => p["apiObjectId"]!.GetValue<ulong>()).Cast<JsonNode>().ToArray());
            h["sameOffsetGroups"] = SameOffsetGroups(placed);
            h["provenOverlaps"] = ProvenOverlaps(placed, minExtent, maxOverlaps);
            h["tileMappings"] = Section(() => TileEvents(PixApiExtensionsGpuCaptureTileMapping.GetTileMappings(heap), maxTileEvents));
            heaps.Add(h);
        }
        long heapsMs = sw.ElapsedMilliseconds;

        // Reconciliation of the two placement directions.
        var onlyResourceSide = placedByResource.Keys.Except(placedByHeap.Keys).OrderBy(k => k).ToList();
        var onlyHeapSide = placedByHeap.Keys.Except(placedByResource.Keys).OrderBy(k => k).ToList();
        var disagree = placedByResource.Keys.Intersect(placedByHeap.Keys)
            .Where(k => placedByResource[k].Heap != placedByHeap[k].Heap || placedByResource[k].Offset != placedByHeap[k].Offset)
            .OrderBy(k => k).ToList();

        return new JsonObject
        {
            ["apiObjectCount"] = on,
            ["heapCount"] = heaps.Count,
            ["heaps"] = new JsonArray(heaps.OrderBy(h => h["apiObjectId"]!.GetValue<ulong>()).Cast<JsonNode>().ToArray()),
            ["resourceCount"] = rn,
            ["resourceTypes"] = Counts(resourceTypes),
            ["committedByHeapType"] = Counts(committedByHeapType),
            ["placedResourceCount"] = placedByResource.Count,
            ["reservedResourceCount"] = reserved.Count,
            ["reservedResources"] = reserved,
            ["reconciliation"] = new JsonObject
            {
                ["placedOnResourceSide"] = placedByResource.Count,
                ["placedOnHeapSide"] = placedByHeap.Count,
                ["onlyResourceSide"] = Ids(onlyResourceSide),
                ["onlyHeapSide"] = Ids(onlyHeapSide),
                ["heapOrOffsetDisagree"] = Ids(disagree),
                ["listedInSeveralHeaps"] = duplicates,
                ["consistent"] = onlyResourceSide.Count == 0 && onlyHeapSide.Count == 0 && disagree.Count == 0 && duplicates.Count == 0,
            },
            ["resourcesMs"] = resourcesMs,
            ["heapsMs"] = heapsMs,
        };
    }

    /// <summary>Resources placed at exactly the same heap offset share at least their first byte: aliasing that needs no allocation size.</summary>
    private static JsonArray SameOffsetGroups(List<JsonObject> placed) => new(placed
        .GroupBy(p => p["heapOffset"]!.GetValue<ulong>())
        .Where(g => g.Count() > 1)
        .OrderBy(g => g.Key)
        .Select(g => (JsonNode)new JsonObject
        {
            ["heapOffset"] = g.Key,
            ["resourceApiObjectIds"] = new JsonArray(g.Select(p => p["apiObjectId"]!.GetValue<ulong>()).OrderBy(x => x).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        }).ToArray());

    /// <summary>
    /// Bytes a placed resource certainly occupies from its heap offset. A buffer occupies at least
    /// [offset, offset + Width); a texture's allocation size is not in the PIX API, so only its first
    /// byte is certain. Overlaps found with these extents are proven; overlaps of texture tails are not
    /// detected (the list is a lower bound).
    /// </summary>
    private static unsafe (ulong Bytes, string Basis) MinimumExtent(IPixD3D12Resource r)
    {
        var d = r.GetResourceDesc();
        if (d.Type != PIX_RESOURCE_DESC_TYPE.PIX_RESOURCE_DESC_TYPE_DESC2 || d.Anonymous.Desc2 == null) return (1, "first byte (no resource description)");
        var desc = *d.Anonymous.Desc2;
        return desc.Dimension == D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER && desc.Width > 0
            ? (desc.Width, "buffer width")
            : (1, "first byte (texture allocation size unknown)");
    }

    /// <summary>Pairs of placed resources in one heap whose certainly-occupied byte ranges intersect (sweep by offset).</summary>
    private static JsonObject ProvenOverlaps(List<JsonObject> placed, Dictionary<ulong, (ulong Bytes, string Basis)> minExtent, int max)
    {
        var spans = placed.Select(p =>
        {
            ulong id = p["apiObjectId"]!.GetValue<ulong>(), off = p["heapOffset"]!.GetValue<ulong>();
            var ext = minExtent.TryGetValue(id, out var e) ? e : (1UL, "first byte (resource not listed by GetD3D12Resources)");
            return (Id: id, Start: off, End: off + ext.Item1, Basis: ext.Item2);
        }).OrderBy(s => s.Start).ThenBy(s => s.Id).ToList();
        var pairs = new JsonArray();
        long total = 0;
        var active = new List<(ulong Id, ulong Start, ulong End, string Basis)>();
        foreach (var s in spans)
        {
            active.RemoveAll(a => a.End <= s.Start);
            foreach (var a in active)
            {
                total++;
                if (pairs.Count < max)
                    pairs.Add(new JsonObject
                    {
                        ["a"] = a.Id, ["aRange"] = new JsonArray(a.Start, a.End), ["aBasis"] = a.Basis,
                        ["b"] = s.Id, ["bRange"] = new JsonArray(s.Start, s.End), ["bBasis"] = s.Basis,
                        ["overlapBytes"] = Math.Min(a.End, s.End) - s.Start,
                    });
            }
            active.Add(s);
        }
        return new JsonObject { ["total"] = total, ["truncated"] = total > pairs.Count, ["pairs"] = pairs };
    }

    private static JsonObject Reserved(IPixReservedD3D12Resource res, ulong id, string? name, int maxTileEvents)
    {
        var o = new JsonObject { ["apiObjectId"] = id, ["name"] = name };
        o["tiling"] = Section(() =>
        {
            var t = PixApiExtensionsGpuCaptureTileMapping.GetResourceTiling(res);
            return new JsonObject
            {
                ["numTilesForEntireResource"] = PixApiExtensionsGpuCaptureResources.GetNumTilesForEntireResource(t),
                ["packedMipInfo"] = StructJson.From(PixApiExtensionsGpuCaptureResources.GetPackedMipInfo(t)),
                ["standardTileShapeForNonPackedMips"] = StructJson.From(PixApiExtensionsGpuCaptureResources.GetStandardTileShapeForNonPackedMips(t)),
                ["subresourceTilingCount"] = t.GetSubresourceTilingCount(),
            };
        });
        o["tileMappings"] = Section(() => TileEvents(PixApiExtensionsGpuCaptureTileMapping.GetTileMappings(res), maxTileEvents));
        return o;
    }

    /// <summary>Tile map events of one heap or reserved resource (UpdateTileMappings, CopyTileMappings, PIX's initial mappings).</summary>
    private static JsonObject TileEvents(IPixTileMappings mappings, int max)
    {
        var events = PixApiExtensionsGpuCaptureTileMapping.GetTileMapEvents(mappings);
        ulong n = events.GetCount();
        var list = new JsonArray();
        for (ulong i = 0; i < n && (long)i < max; i++)
        {
            var ev = PixApiExtensions.Get<IPixTileMappingsTileMapEvent>(events, i);
            var o = new JsonObject { ["type"] = ev.GetTileMapEventType().ToString() };
            o["event"] = Section(() =>
            {
                var e = PixApiExtensionsGpuCaptureTileMapping.GetEventInfo(ev);
                return new JsonObject { ["index"] = e.Index, ["name"] = e.Name.ToString(), ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId };
            });
            o["definition"] = Section(() => Definition(ev));
            o["snapshot"] = Section(() =>
            {
                var s = PixApiExtensionsGpuCaptureTileMapping.GetTileMappingsSnapshot(ev);
                ulong tiles = s.GetTileCount();
                ulong mapped = 0;
                var list = new JsonArray();
                for (ulong t = 0; t < tiles; t++)
                {
                    ulong m = s.GetMappedTileCount(t);
                    if (m == 0) continue;
                    mapped++;
                    if (list.Count >= MaxSnapshotTiles) continue;
                    var targets = new JsonArray();
                    for (ulong k = 0; k < m && k < 16; k++)
                    {
                        var mt = PixApiExtensionsGpuCaptureTileMapping.GetMappedTileInfo(s, t, k);
                        targets.Add(new JsonObject
                        {
                            ["mappedObjectId"] = (ulong)mt.GetMappedObjectId(),
                            ["resourceCoordinate"] = StructJson.From(mt.GetResourceCoordinate()),
                            ["heapOffsetInTiles"] = mt.GetHeapOffset(),
                        });
                    }
                    list.Add(new JsonObject { ["tileIndex"] = t, ["mappedTileCount"] = m, ["mappedTo"] = targets });
                }
                return new JsonObject { ["tileCount"] = tiles, ["tilesWithMappings"] = mapped, ["tilesTruncated"] = (long)mapped > MaxSnapshotTiles, ["tiles"] = list };
            });
            list.Add(o);
        }
        return new JsonObject { ["eventCount"] = n, ["eventsTruncated"] = (long)n > max, ["events"] = list };
    }

    private const int MaxSnapshotTiles = 256;

    /// <summary>The API parameters of an UpdateTileMappings / CopyTileMappings event; PIX's initial mappings carry none.</summary>
    private static JsonNode? Definition(IPixTileMappingsTileMapEvent ev)
    {
        switch (ev.GetTileMapEventType())
        {
            case PIX_TILE_MAP_EVENT_TYPE.PIX_TILE_MAP_EVENT_UPDATE:
            {
                var d = PixApiExtensionsGpuCaptureTileMapping.GetTileMapEventDefinition<IPixTileMapEventUpdateDefinition>(ev);
                var regions = new JsonArray();
                for (ulong i = 0; i < d.GetResourceRegionCount() && i < 64; i++) regions.Add(StructJson.From(PixApiExtensionsGpuCaptureTileMapping.GetResourceRegion(d, i)));
                var ranges = new JsonArray();
                for (ulong i = 0; i < d.GetHeapRangeCount() && i < 64; i++) ranges.Add(StructJson.From(PixApiExtensionsGpuCaptureTileMapping.GetHeapRange(d, i)));
                return new JsonObject
                {
                    ["resourceApiObjectId"] = Section(() => JsonValue.Create((ulong)PixApiExtensionsGpuCaptureTileMapping.GetResource(d).GetApiObjectId())),
                    ["heapApiObjectId"] = Section(() => JsonValue.Create((ulong)PixApiExtensionsGpuCaptureTileMapping.GetHeap(d).GetApiObjectId())),
                    ["resourceRegionCount"] = d.GetResourceRegionCount(),
                    ["resourceRegions"] = regions,
                    ["heapRangeCount"] = d.GetHeapRangeCount(),
                    ["heapRanges"] = ranges,
                };
            }
            case PIX_TILE_MAP_EVENT_TYPE.PIX_TILE_MAP_EVENT_COPY:
            {
                var d = PixApiExtensionsGpuCaptureTileMapping.GetTileMapEventDefinition<IPixTileMapEventCopyDefinition>(ev);
                return new JsonObject
                {
                    ["sourceResourceApiObjectId"] = Section(() => JsonValue.Create((ulong)PixApiExtensionsGpuCaptureTileMapping.GetSourceResource(d).GetApiObjectId())),
                    ["sourceStart"] = StructJson.From(d.GetSourceStartCoordinate()),
                    ["destinationResourceApiObjectId"] = Section(() => JsonValue.Create((ulong)PixApiExtensionsGpuCaptureTileMapping.GetDestinationResource(d).GetApiObjectId())),
                    ["destinationStart"] = StructJson.From(d.GetDestinationStartCoordinate()),
                    ["regionSize"] = StructJson.From(d.GetRegionSize()),
                };
            }
            default:
                return null;
        }
    }

    private static JsonNode? Section(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new JsonObject { ["error"] = ex.GetType().Name + ": " + ex.Message, ["hresult"] = $"0x{ex.HResult:X8}" };
        }
    }

    private static JsonObject Counts(SortedDictionary<string, int> d)
    {
        var o = new JsonObject();
        foreach (var kv in d) o[kv.Key] = kv.Value;
        return o;
    }

    private static JsonArray Ids(List<ulong> ids) => new(ids.Take(100).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
}
