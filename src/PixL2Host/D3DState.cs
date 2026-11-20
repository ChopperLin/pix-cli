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
/// G2.11: PIX's State view (GpuD3DStateRequest, PIX_OP_GET_D3D_STATE: u32 Global ID + u32
/// EnableInternalFeatures, sent as 0 like a default GUI) at a work item and at the work item PIX
/// compares it with. The response is PIX's default data-element grid (UTF-16 names, typed value,
/// u32 setState, u32 isHardwareValue, PixNavLink). PIX's classification is reproduced exactly
/// (StateView.CreateD3DStateItem): elements are paired by position; "modified" when the previous
/// element is missing or its value differs, otherwise "redundant_write" when setState is set.
/// </summary>
internal static class D3DState
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        uint? given = request["previousGlobalId"]?.GetValue<uint>();
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var doc = session.Document;
        // PIX's own choice of comparison point (StateView: Selection.GetPreviousGpuId, the
        // queue's previous Global ID; the work item itself
        // when there is none).
        uint pixPrev = session.OnUi(() =>
        {
            var work = doc.GpuWorkCollection;
            if (work == null || work.Count <= gid || work[gid]?.EngineContext == null) return uint.MaxValue;
            return doc.GetEventData(work[gid].EngineContext)?.GetPreviousGpuId(doc, gid, false) ?? uint.MaxValue;
        }, "previous Global ID");
        uint prev = given ?? (pixPrev == uint.MaxValue ? gid : pixPrev);
        var current = Get(session, gid, out var currentShape);
        var previous = prev == gid ? current : Get(session, prev, out _);
        var previousByPath = Paths(previous).GroupBy(x => x.Path).ToDictionary(g => g.Key, g => g.Select(x => x.Element).ToList());

        var items = new JsonArray();
        var seen = new Dictionary<string, int>();
        foreach (var (i, path, e) in Paths(current))
        {
            // PIX's verdict pairs elements by position.
            var p = i < previous.Count ? previous[i] : null;
            bool pixDiffers = p == null || string.IsNullOrEmpty(p.Name) || e.Value == null || !SameValue(e, p);
            string? pixState = pixDiffers ? "modified" : e.SetState ? "redundant_write" : null;
            // The plain comparison pairs elements by path (the n-th occurrence of the same path).
            int k = seen.GetValueOrDefault(path);
            seen[path] = k + 1;
            var atPath = previousByPath.TryGetValue(path, out var list) && k < list.Count ? list[k] : null;
            var o = new JsonObject
            {
                ["index"] = i,
                ["level"] = e.Level,
                ["path"] = path,
                ["name"] = e.Name,
                ["value"] = e.Value?.DeepClone(),
                ["valueType"] = e.ValueType,
                ["setAtEvent"] = e.SetState,
                ["hardwareValue"] = e.IsHardwareValue,
                ["pixState"] = pixState,
            };
            if (prev != gid)
            {
                o["previousAtPath"] = atPath == null ? "absent" : SameValue(e, atPath) ? "same" : "different";
                if (atPath != null && !SameValue(e, atPath)) o["previousValue"] = atPath.Value?.DeepClone();
            }
            if (e.Link.ViewId != PIX_VIEW_ID.PIX_VIEW_NONE) o["link"] = GridElements.NavTarget(e.Link);
            items.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["previousGlobalId"] = prev,
            ["previousSource"] = given != null ? "caller" : pixPrev == uint.MaxValue ? "none (PIX compares the work item with itself)" : "pix: previous Global ID on the queue",
            ["elementCount"] = current.Count,
            ["previousElementCount"] = previous.Count,
            ["elements"] = items,
            ["shape"] = currentShape,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>Element index, slash-joined path of names from the root, element.</summary>
    private static List<(int Index, string Path, GridElements.Element Element)> Paths(List<GridElements.Element> elements)
    {
        var list = new List<(int, string, GridElements.Element)>();
        var names = new List<string>();
        for (int i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            int level = (int)e.Level;
            while (names.Count > level) names.RemoveAt(names.Count - 1);
            if (names.Count != level) throw new HostException("l2.unexpected_shape", $"D3D state element {i} '{e.Name}' jumps to level {level} after level {names.Count - 1}.");
            names.Add(e.Name);
            list.Add((i, string.Join("/", names), e));
        }
        return list;
    }

    private static List<GridElements.Element> Get(Session session, uint gid, out JsonObject shape)
    {
        var blob = new BlobBuilder().Append(gid).Append(0u).ToBlob();
        var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_D3D_STATE, blob), $"PIX_OP_GET_D3D_STATE {gid}");
        return GridElements.Parse(r.Chunks, unicodeNames: true, "PIX_OP_GET_D3D_STATE " + gid, out shape, stateFlags: true);
    }

    /// <summary>PIX compares the boxed values (object.Equals): same type and same value.</summary>
    private static bool SameValue(GridElements.Element a, GridElements.Element b) =>
        a.ValueType == b.ValueType && (a.Value?.ToJsonString() ?? "null") == (b.Value?.ToJsonString() ?? "null");
}
