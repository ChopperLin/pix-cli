using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace PixL2Host;

/// <summary>
/// Wrapper over two L2 atoms in ONE analysis session: from one texel, walk upstream through the
/// frame. Per node: PIX's pixel history of the texel (PIX_OP_GET_PIXEL_HISTORY), cut to the records
/// before the reading work item; the modifications after the last full-texel record (recreation,
/// clear, copy, resolve) that passed and changed the bytes are the node's contributors; for each
/// contributor PIX's active resource list (PIX_OP_GET_ACTIVE_RESOURCES_LIST) gives its shader
/// resource inputs; a referenced SRV texture whose mip-0 size equals the node's texture size becomes
/// a child node at the same texel, read as it was before the contributor. Inputs of another size
/// are listed, and followed at a scaled texel only when asked. Breadth first, bounded by node count
/// and depth. Facts only: no blend state is read, so "contributor" means "passed and changed bytes",
/// not "visible in the result".
/// </summary>
internal static class PixelTrace
{
    private sealed record Node(int Id, int Depth, ulong ApiObjectId, uint X, uint Y, uint Mip, uint Slice, uint? Before, JsonObject? From);

    /// <summary>Indices of the records before the reader (all records when there is no reader), as a key.</summary>
    private static string Included(List<JsonObject> all, uint? before) => string.Join(",",
        all.Select((r, i) => (r, i)).Where(t => before == null || t.r["globalId"] is not JsonValue g || g.GetValue<uint>() < before).Select(t => t.i));

    private static readonly HashSet<string> FullTexel = new(StringComparer.Ordinal) { "recreation", "clear", "copy", "resolve" };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        ulong rootId = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        uint x = request["x"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.x is required.");
        uint y = request["y"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.y is required.");
        uint mip = request["mip"]?.GetValue<uint>() ?? 0, slice = request["slice"]?.GetValue<uint>() ?? 0;
        uint? before = request["beforeGlobalId"]?.GetValue<uint>();
        int maxNodes = request["maxNodes"]?.GetValue<int>() ?? 16, maxDepth = request["maxDepth"]?.GetValue<int>() ?? 12;
        bool followScaled = request["followScaled"]?.GetValue<bool>() ?? false;
        var skip = (request["skipNameContains"] as JsonArray)?.Select(s => s!.GetValue<string>()).Where(s => s.Length > 0).ToList() ?? new List<string>();

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var table = session.EngineResources();
        var byApi = table.Where(r => r.Type == PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE)
            .GroupBy(r => r.ApiRef).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).ToList());
        if (!byApi.ContainsKey(rootId))
            throw new HostException(table.Any(r => r.ApiRef == rootId) ? "resource.not_texture" : "resource.not_found",
                $"API object {rootId} is not a texture in PIX's engine resource table.");

        var queue = new Queue<Node>();
        var visited = new Dictionary<string, int>(StringComparer.Ordinal);
        var nodes = new JsonArray();
        int nextId = 0, pending = 0, historyQueries = 0;
        long historyMs = 0, bindingsMs = 0;
        // One pixel-history query per texel; nodes of the same texel read at different points cut the same records.
        var histories = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        // (texel, records before the reader) → first node with exactly those records: later ones are the same value with the same writers.
        var sameRecords = new Dictionary<string, int>(StringComparer.Ordinal);
        string Key(ulong id, uint px, uint py, uint m, uint s, uint? b) => $"{id}:{px},{py}@{m},{s}<{b?.ToString() ?? "end"}";
        // The texel's pixel history, queried once per texel (also when a child is about to be created, so that a
        // texel read at two points with the same records before both becomes one node).
        JsonObject History(ulong apiId, uint px, uint py, uint m, uint s)
        {
            string tk = $"{apiId}:{px},{py}@{m},{s}";
            if (histories.TryGetValue(tk, out var hist)) return hist;
            var swh = Stopwatch.StartNew();
            hist = PixelHistory.Query(session, byApi[apiId][0].Id, px, py, 0, m, s, 0);
            historyMs += swh.ElapsedMilliseconds;
            historyQueries++;
            return histories[tk] = hist;
        }
        string RecordsKey(ulong apiId, uint px, uint py, uint m, uint s, uint? b) =>
            $"{apiId}:{px},{py}@{m},{s}#" + Included(History(apiId, px, py, m, s)["records"]!.AsArray().Select(r => r!.AsObject()).ToList(), b);
        var root = new Node(nextId++, 0, rootId, x, y, mip, slice, before, null);
        visited[Key(rootId, x, y, mip, slice, before)] = root.Id;
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            var desc = byApi[node.ApiObjectId][0];
            uint w = Math.Max(1u, desc.Image.Width >> (int)node.Mip), h = Math.Max(1u, desc.Image.Height >> (int)node.Mip);
            var o = new JsonObject
            {
                ["id"] = node.Id,
                ["depth"] = node.Depth,
                ["from"] = node.From,
                ["resource"] = new JsonObject
                {
                    ["apiObjectId"] = node.ApiObjectId,
                    ["queriedEngineId"] = desc.Id,
                    ["engineIdCount"] = byApi[node.ApiObjectId].Count,
                    ["width"] = desc.Image.Width,
                    ["height"] = desc.Image.Height,
                    ["mipLevels"] = desc.Image.MaxMipLevelCount,
                },
                ["texel"] = new JsonObject { ["x"] = node.X, ["y"] = node.Y, ["mip"] = node.Mip, ["slice"] = node.Slice },
                ["beforeGlobalId"] = node.Before,
            };
            nodes.Add(o);
            if (node.X >= w || node.Y >= h)
            {
                o["error"] = new JsonObject { ["code"] = "pixel.out_of_range", ["width"] = w, ["height"] = h };
                continue;
            }

            var history = History(node.ApiObjectId, node.X, node.Y, node.Mip, node.Slice);
            var all = history["records"]!.AsArray().Select(r => r!.AsObject()).ToList();
            // Records before the reading work item. A record without Global ID (recreation) is frame start.
            var records = all.Where(r => node.Before == null || r["globalId"] is not JsonValue g || g.GetValue<uint>() < node.Before).ToList();
            o["historyStatus"] = history["status"]!.DeepClone();
            o["recordsTotal"] = all.Count;
            o["records"] = new JsonArray(records.Select(r => (JsonNode)r.DeepClone()).ToArray());
            string recordsKey = RecordsKey(node.ApiObjectId, node.X, node.Y, node.Mip, node.Slice, node.Before);
            if (sameRecords.TryGetValue(recordsKey, out int same) && same != node.Id)
            {
                o["sameAsNode"] = same;
                o["contributors"] = new JsonArray();
                o["base"] = null;
                o["terminal"] = "same_as_node";
                continue;
            }
            sameRecords[recordsKey] = node.Id;

            int baseAt = records.FindLastIndex(r => FullTexel.Contains(r["modType"]!.GetValue<string>()));
            o["base"] = baseAt < 0 ? null : new JsonObject
            {
                ["recordIndex"] = baseAt,
                ["modType"] = records[baseAt]["modType"]!.DeepClone(),
                ["globalId"] = records[baseAt]["globalId"]?.DeepClone(),
            };
            var contributors = new List<(int Index, JsonObject Record)>();
            for (int i = baseAt + 1; i < records.Count; i++)
            {
                var r = records[i];
                if (r["globalId"] == null || FullTexel.Contains(r["modType"]!.GetValue<string>())) continue;
                if (r["killReason"]!.GetValue<string>() != "none") continue;
                if (r["beforeHex"]!.GetValue<string>() == r["afterHex"]!.GetValue<string>()) continue;
                contributors.Add((i, r));
            }
            var cjson = new JsonArray();
            o["contributors"] = cjson;
            if (contributors.Count == 0)
                o["terminal"] = baseAt < 0 ? "no_records" : records[baseAt]["modType"]!.GetValue<string>() switch
                {
                    "recreation" => "frame_start_content",
                    "clear" => "cleared",
                    var m => m + "_source_not_followed",
                };
            // Latest contributor first: the node budget goes to the writes nearest the result.
            foreach (var (index, rec) in Enumerable.Reverse(contributors))
            {
                uint gid = rec["globalId"]!.GetValue<uint>();
                var c = new JsonObject { ["recordIndex"] = index, ["globalId"] = gid, ["modType"] = rec["modType"]!.DeepClone(), ["stage"] = rec["stage"]!.DeepClone() };
                cjson.Add(c);
                if (node.Depth >= maxDepth)
                {
                    c["inputs"] = null;
                    c["inputsNotRead"] = "max_depth";
                    continue;
                }
                var sw = Stopwatch.StartNew();
                List<(string Query, PixGpuResourceBindPoint BindPoint)> bps;
                try { bps = ActiveResources.AcrossStages(session, gid, 16, out _); }
                catch (HostException ex)
                {
                    c["inputs"] = null;
                    c["inputsError"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message };
                    continue;
                }
                finally { bindingsMs += sw.ElapsedMilliseconds; }
                var psos = bps.Where(b => b.BindPoint.Slot.Binding == PixBufferBinding.PIX_BINDING_PIPELINESTATE).Select(b => b.BindPoint).ToList();
                c["pipelineState"] = psos.Count == 0 ? null
                    : new JsonObject { ["apiObjectId"] = psos[0].Desc.ApiRef, ["name"] = ActiveResources.Text(psos[0].Record.ApiName) };
                var inputs = new JsonArray();
                c["inputs"] = inputs;
                foreach (var (_, b) in bps)
                {
                    if (b.Slot.Binding is not (PixBufferBinding.PIX_BINDING_SRV or PixBufferBinding.PIX_BINDING_UAV)) continue;
                    var inp = new JsonObject
                    {
                        ["stage"] = ActiveResources.Name(b.Slot.Stage.Type, "PIX_PIPELINE_STAGE_"),
                        ["binding"] = ActiveResources.Name(b.Slot.Binding, "PIX_BINDING_"),
                        ["space"] = b.Slot.Space,
                        ["index"] = b.Slot.Index,
                        ["slotLabel"] = GpuResourceManager.GetGpuPipelineSlotName(b.Slot),
                        ["apiObjectId"] = b.Desc.ApiRef,
                        ["apiName"] = ActiveResources.Text(b.Record.ApiName),
                        ["resourceType"] = ActiveResources.Name(b.Desc.Type, "PIX_GPU_RESOURCE_"),
                        ["referenced"] = b.Record.Referenced != 0,
                    };
                    inputs.Add(inp);
                    string? why = null;
                    if (b.Slot.Binding == PixBufferBinding.PIX_BINDING_UAV) why = "uav_not_followed";
                    else if (b.Record.Referenced == 0) why = "not_referenced";
                    else if (b.Desc.Type != PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE || !byApi.ContainsKey(b.Desc.ApiRef)) why = "not_a_texture";
                    else if (skip.Any(s => inp["apiName"]!.GetValue<string>().Contains(s, StringComparison.OrdinalIgnoreCase))) why = "skipped_by_name";
                    if (why != null) { inp["notFollowed"] = why; continue; }
                    var cd = byApi[b.Desc.ApiRef][0];
                    inp["width"] = cd.Image.Width;
                    inp["height"] = cd.Image.Height;
                    uint cx = node.X, cy = node.Y;
                    if (cd.Image.Width != w || cd.Image.Height != h)
                    {
                        if (!followScaled) { inp["notFollowed"] = "size_differs"; continue; }
                        cx = (uint)Math.Min(cd.Image.Width - 1, Math.Floor((node.X + 0.5) * cd.Image.Width / w));
                        cy = (uint)Math.Min(cd.Image.Height - 1, Math.Floor((node.Y + 0.5) * cd.Image.Height / h));
                        inp["coordinateMapping"] = "scaled: floor((x + 0.5) * inputWidth / width), same for y (assumes the input is read at the same normalised position)";
                    }
                    string key = Key(b.Desc.ApiRef, cx, cy, 0, 0, gid);
                    if (visited.TryGetValue(key, out int seen)) { inp["node"] = seen; inp["sameNodeAs"] = "already in the trace"; continue; }
                    bool full = visited.Count >= maxNodes;
                    // Same texel with the same records before this reader as an existing node: the same value and writers.
                    // With the budget spent, only an already-queried texel is checked (no new replay work).
                    string? childRecords = !full || histories.ContainsKey($"{b.Desc.ApiRef}:{cx},{cy}@0,0") ? RecordsKey(b.Desc.ApiRef, cx, cy, 0, 0, gid) : null;
                    if (childRecords != null && sameRecords.TryGetValue(childRecords, out int sameNode))
                    {
                        inp["node"] = sameNode;
                        inp["sameNodeAs"] = "same texel with the same records before this reader";
                        continue;
                    }
                    if (full) { inp["notFollowed"] = "max_nodes"; pending++; continue; }
                    var child = new Node(nextId++, node.Depth + 1, b.Desc.ApiRef, cx, cy, 0, 0, gid,
                        new JsonObject { ["node"] = node.Id, ["contributorGlobalId"] = gid, ["slotLabel"] = inp["slotLabel"]!.DeepClone() });
                    visited[key] = child.Id;
                    sameRecords[childRecords!] = child.Id;
                    inp["node"] = child.Id;
                    queue.Enqueue(child);
                }
            }
        }

        return new JsonObject
        {
            ["nodes"] = nodes,
            ["budget"] = new JsonObject
            {
                ["maxNodes"] = maxNodes, ["maxDepth"] = maxDepth, ["nodes"] = nodes.Count,
                ["inputsNotFollowedForBudget"] = pending, ["followScaled"] = followScaled,
                ["skipNameContains"] = new JsonArray(skip.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            },
            ["timings"] = new JsonObject { ["pixelHistoryMs"] = historyMs, ["pixelHistoryQueries"] = historyQueries, ["bindingsMs"] = bindingsMs },
            ["session"] = session.Steps.DeepClone(),
        };
    }
}
