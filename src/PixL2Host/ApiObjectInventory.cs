using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G1.3: the GUI's API Objects table, every D3D12 object PIX recorded (queues, allocators, command
/// lists, PSOs, root signatures, descriptor heaps, fences, heaps, resources, device, ...), through
/// PIX's own public GetApiObjsRequest (PIX_OP_GET_API_OBJECTS). Response layout (2610.28): uint
/// count, then per object ApiObjType, UTF-16 name, ApiObjInfo {ulong id, ulong address, uint size};
/// resources add ApiObjInfoResource {width, height, depthOrArraySize, mipLevels} + UTF-16
/// dimension. The blob is re-walked here and must be consumed exactly.
/// Optional details (the GUI's object details panel): PIX_OP_GET_API_OBJECT with blob = ulong
/// object id, answered as a data-element grid with ASCII names (GpuApiObjectRequest).
/// Both are requests PIX's GUI sends without a running analysis (RequiresAnalysisRunning = false
/// for the details); the session does not start one unless request.startAnalysis is true.
/// </summary>
internal static class ApiObjectInventory
{
    private const int MaxDetailIds = 64;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? false;
        var detailIds = (request["detailIds"] as JsonArray)?.Select(v => v!.GetValue<ulong>()).Distinct().ToList() ?? new List<ulong>();
        if (detailIds.Count > MaxDetailIds) throw new HostException("host.usage", $"At most {MaxDetailIds} detail ids per request.");

        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var req = session.Run(new GetApiObjsRequest(session.Document, null), "GetApiObjsRequest");
        long listMs = sw.ElapsedMilliseconds;
        byte[] blob = req.ResponseBlob ?? throw new HostException("l2.unexpected_shape", "GetApiObjsRequest succeeded without a response blob.");
        var objects = Walk(blob);
        if (req.ApiObjs == null || req.ApiObjs.Count != objects.Count)
            throw new HostException("l2.unexpected_shape", $"PIX parsed {req.ApiObjs?.Count} objects, this host {objects.Count}.");
        for (int i = 0; i < objects.Count; i++)
        {
            var pix = req.ApiObjs[i];
            if (pix.ApiObjId != objects[i]["apiObjectId"]!.GetValue<ulong>() || pix.ApiName != objects[i]["name"]!.GetValue<string>())
                throw new HostException("l2.unexpected_shape", $"Object {i}: PIX's parse ({pix.ApiObjId}, '{pix.ApiName}') differs from this host's.");
            objects[i]["typeLabel"] = pix.Type; // PIX's own display label, e.g. "D3D12 Command Queue"
        }

        var details = new JsonArray();
        sw.Restart();
        foreach (ulong id in detailIds)
        {
            var d = new JsonObject { ["apiObjectId"] = id };
            if (!objects.Any(o => o["apiObjectId"]!.GetValue<ulong>() == id))
            {
                d["error"] = new JsonObject { ["code"] = "resource.not_found", ["message"] = $"PIX's API object table has no object {id}." };
                details.Add(d);
                continue;
            }
            try
            {
                var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_API_OBJECT, new BlobBuilder().Append(id).ToBlob()), "PIX_OP_GET_API_OBJECT " + id);
                var elements = GridElements.Parse(r.Chunks, unicodeNames: false, "PIX_OP_GET_API_OBJECT " + id, out var shape);
                d["fields"] = new JsonArray(elements.Select(e => (JsonNode)GridElements.ToJson(e)).ToArray());
                d["shape"] = shape;
            }
            catch (HostException ex) when (ex.Code is "l2.request_failed" or "feature.unsupported_by_adapter")
            {
                d["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
            }
            details.Add(d);
        }

        return new JsonObject
        {
            ["count"] = objects.Count,
            ["objects"] = new JsonArray(objects.Cast<JsonNode>().ToArray()),
            ["details"] = details,
            ["listMs"] = listMs,
            ["detailsMs"] = sw.ElapsedMilliseconds,
            ["blobBytes"] = blob.Length,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>Exact walk of the PIX_OP_GET_API_OBJECTS blob; every byte must be accounted for.</summary>
    private static List<JsonObject> Walk(byte[] blob)
    {
        var p = new BlobParser(blob);
        if (!p.ParseStruct<uint>(out uint n)) throw new HostException("l2.unexpected_shape", "API object table has no count.");
        int infoSize = Marshal.SizeOf<ApiObjInfo>(), resSize = Marshal.SizeOf<ApiObjInfoResource>();
        var list = new List<JsonObject>((int)Math.Min(n, 1_000_000));
        for (uint i = 0; i < n; i++)
        {
            if (!p.ParseStruct<ApiObjType>(out var type) || !p.ParseUnicodeString(out string name) || p.BytesRemaining < infoSize || !p.ParseStruct<ApiObjInfo>(out var info))
                throw Shape(blob, p, $"object {i} did not parse");
            var o = new JsonObject
            {
                ["apiObjectId"] = info.ApiObjId,
                ["name"] = name,
                ["type"] = Enum.IsDefined(type) ? type.ToString().Replace("API_OBJ_TYPE_", "") : null,
                ["typeValue"] = (int)type,
                ["address"] = info.Address,
                ["sizeBytes"] = info.SizeBytes,
            };
            if (type == ApiObjType.API_OBJ_TYPE_RESOURCE)
            {
                if (p.BytesRemaining < resSize || !p.ParseStruct<ApiObjInfoResource>(out var res) || !p.ParseUnicodeString(out string dimension))
                    throw Shape(blob, p, $"resource fields of object {i} did not parse");
                o["resource"] = new JsonObject
                {
                    ["dimension"] = dimension,
                    ["width"] = res.Width,
                    ["height"] = res.Height,
                    ["depthOrArraySize"] = res.DepthOrArraySize,
                    ["mipLevels"] = res.MipLevels,
                };
            }
            list.Add(o);
        }
        if (p.BytesRemaining != 0) throw Shape(blob, p, $"{p.BytesRemaining} bytes left after {n} objects");
        return list;
    }

    private static HostException Shape(byte[] blob, BlobParser p, string why) =>
        new("l2.unexpected_shape", $"API object table ({blob.Length} bytes): {why} at offset {p.Offset}.",
            new JsonObject { ["bytes"] = blob.Length, ["offset"] = p.Offset });
}
