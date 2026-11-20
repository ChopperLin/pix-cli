using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.4: the GUI's Descriptor Heaps view. PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS (no blob) lists
/// the heaps: uint count, per heap UTF-16 name, ulong API object id, uint descriptor count
/// (DescriptorHeapViewListRequest). PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT with PixOpHeapContent
/// {uint GlobalId, ulong ApiObjectId} returns the heap's contents as they are at that work item, as
/// a data-element grid with UTF-16 names (DescriptorHeapViewContentRequest). PIX sends both
/// without a running analysis; the session starts none unless request.startAnalysis is true.
/// </summary>
internal static class DescriptorHeaps
{
    private const int MaxHeaps = 16;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? false;
        uint? globalId = request["globalId"]?.GetValue<uint>();
        var heapIds = (request["heapIds"] as JsonArray)?.Select(v => v!.GetValue<ulong>()).Distinct().ToList();
        if (heapIds?.Count > MaxHeaps) throw new HostException("host.usage", $"At most {MaxHeaps} heaps per request.");
        if (heapIds?.Count > 0 && globalId == null) throw new HostException("host.usage", "request.globalId is required for heap contents.");
        int start = Math.Max(0, request["descriptorStart"]?.GetValue<int>() ?? 0);
        int count = Math.Clamp(request["descriptorCount"]?.GetValue<int>() ?? 500, 0, 4096);
        var probe = (request["descriptorIndices"] as JsonArray)?.Select(v => v!.GetValue<uint>()).ToHashSet() ?? new HashSet<uint>();
        if (probe.Count > 256) throw new HostException("host.usage", "At most 256 descriptorIndices per request.");

        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var listReq = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS, Array.Empty<byte>()), "PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS");
        var heaps = ParseList(listReq.Chunks);
        long listMs = sw.ElapsedMilliseconds;

        var contents = new JsonArray();
        sw.Restart();
        foreach (ulong id in heapIds ?? new List<ulong>())
        {
            var c = new JsonObject { ["heapApiObjectId"] = id, ["globalId"] = globalId };
            var listed = heaps.FirstOrDefault(h => h["apiObjectId"]!.GetValue<ulong>() == id);
            if (listed == null)
            {
                c["error"] = new JsonObject { ["code"] = "resource.not_found", ["message"] = $"PIX lists no descriptor heap {id}." };
                contents.Add(c);
                continue;
            }
            var blob = new BlobBuilder().Append(new PixOpHeapContent { GlobalId = globalId!.Value, ApiObjectId = id }).ToBlob();
            try
            {
                var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT, blob), $"PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT {id}@{globalId}");
                var elements = GridElements.Parse(r.Chunks, unicodeNames: true, "PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT " + id, out var shape);
                var descriptors = Group(elements);
                c["elementCount"] = elements.Count;
                c["descriptorTotal"] = descriptors.Count;
                c["descriptorStart"] = start;
                c["descriptors"] = new JsonArray(descriptors.Skip(start).Take(count).Select(d => d.DeepClone()).ToArray());
                c["probes"] = new JsonArray(descriptors.Where(d => probe.Contains(d["index"]!.GetValue<uint>())).Select(d => d.DeepClone()).ToArray());
                if (descriptors.Select((d, k) => d["index"]!.GetValue<uint>() != k).Any(x => x))
                    throw new HostException("l2.unexpected_shape", "Descriptor heap rows are not numbered 0..n-1 in order.");
                c["shape"] = shape;
            }
            catch (HostException ex) when (ex.Code is "l2.request_failed" or "feature.unsupported_by_adapter")
            {
                c["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
            }
            contents.Add(c);
        }
        return new JsonObject
        {
            ["heapCount"] = heaps.Count,
            ["heaps"] = new JsonArray(heaps.Cast<JsonNode>().ToArray()),
            ["contents"] = contents,
            ["listMs"] = listMs,
            ["contentMs"] = sw.ElapsedMilliseconds,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    private static readonly System.Text.RegularExpressions.Regex Row = new(@"^(\d+) - (.*)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// PIX's heap grid: one level-0 row per descriptor, named "&lt;index&gt; - &lt;kind&gt;" with the
    /// descriptor's resource reference as value, followed by its fields at level ≥ 1. A level-0
    /// row of another shape, or fields before the first row, fail closed.
    /// </summary>
    private static List<JsonObject> Group(List<GridElements.Element> elements)
    {
        var list = new List<JsonObject>();
        JsonArray? fields = null;
        foreach (var e in elements)
        {
            if (e.Level == 0)
            {
                var m = Row.Match(e.Name);
                if (!m.Success) throw new HostException("l2.unexpected_shape", $"Descriptor heap row '{e.Name}' is not '<index> - <kind>'.");
                fields = new JsonArray();
                var d = new JsonObject
                {
                    ["index"] = uint.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                    ["kind"] = m.Groups[2].Value,
                    ["value"] = e.Value?.DeepClone(),
                    ["valueType"] = e.ValueType,
                };
                if (e.Link.ViewId != PIX_VIEW_ID.PIX_VIEW_NONE) d["link"] = GridElements.NavTarget(e.Link);
                d["fields"] = fields;
                list.Add(d);
            }
            else
            {
                if (fields == null) throw new HostException("l2.unexpected_shape", $"Descriptor heap field '{e.Name}' precedes the first descriptor row.");
                fields.Add(GridElements.ToJson(e));
            }
        }
        return list;
    }

    private static List<JsonObject> ParseList(IReadOnlyList<byte[]> chunks)
    {
        // The list request is not a grid: PIX reads one blob (the final response).
        var nonEmpty = chunks.Where(c => c.Length > 0).ToList();
        if (nonEmpty.Count != 1) throw new HostException("l2.unexpected_shape", $"Descriptor heap list arrived in {nonEmpty.Count} non-empty chunks; expected 1.",
            new JsonObject { ["chunkBytes"] = new JsonArray(chunks.Select(c => (JsonNode)JsonValue.Create(c.Length)!).ToArray()) });
        byte[] blob = nonEmpty[0];
        var p = new BlobParser(blob);
        if (!p.ParseStruct<uint>(out uint n)) throw new HostException("l2.unexpected_shape", "Descriptor heap list has no count.");
        var list = new List<JsonObject>();
        for (uint i = 0; i < n; i++)
        {
            if (!p.ParseUnicodeString(out string name) || !p.ParseStruct<ulong>(out ulong id) || !p.ParseStruct<uint>(out uint count))
                throw new HostException("l2.unexpected_shape", $"Descriptor heap {i} did not parse (offset {p.Offset} of {blob.Length}).");
            list.Add(new JsonObject { ["apiObjectId"] = id, ["name"] = name, ["descriptorCount"] = count });
        }
        if (p.BytesRemaining != 0)
            throw new HostException("l2.unexpected_shape", $"Descriptor heap list is {blob.Length} bytes; {p.BytesRemaining} left after {n} heaps.");
        return list;
    }
}
