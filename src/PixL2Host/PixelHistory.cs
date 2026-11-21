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
/// G3.7: PIX's pixel history (PIX_OP_GET_PIXEL_HISTORY, the GUI's "Pixel History" view) for one
/// texture texel. The engine takes the engine resource id, so the API object id is mapped through
/// PIX_OP_PREFETCH_ALL_RESOURCES (PixGpuResourceDesc.Id / ApiRef). One ApiRef can have several
/// engine ids; the first texel is queried on each and the answers are compared, never assumed equal.
/// Records carry the raw before/after texel (16 bytes, little endian) and PIX's format for it.
/// </summary>
internal static class PixelHistory
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        ulong apiObjectId = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        var pixels = request["pixels"]?.AsArray().Select(p => (X: p!["x"]!.GetValue<uint>(), Y: p["y"]!.GetValue<uint>())).ToList()
            ?? throw new HostException("host.usage", "request.pixels is required.");
        uint z = request["z"]?.GetValue<uint>() ?? 0, mip = request["mip"]?.GetValue<uint>() ?? 0;
        uint slice = request["slice"]?.GetValue<uint>() ?? 0, sample = request["sample"]?.GetValue<uint>() ?? 0;

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var resources = session.EngineResources();
        var matches = resources.Where(r => r.ApiRef == apiObjectId).OrderBy(r => r.Id).ToList();
        if (matches.Count == 0)
            throw new HostException("resource.not_found", $"PIX's engine resource table has no resource with API object id {apiObjectId}.");
        var images = matches.Where(r => r.Type == PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE).ToList();
        if (images.Count == 0)
            throw new HostException("resource.not_texture", $"API object {apiObjectId} is a {matches[0].Type} in PIX's engine; pixel history needs a texture.");
        var primary = images[0];
        uint width = Math.Max(1u, primary.Image.Width >> (int)mip), height = Math.Max(1u, primary.Image.Height >> (int)mip);

        var results = new JsonArray();
        JsonObject? equivalence = null;
        foreach (var (x, y) in pixels)
        {
            if (x >= width || y >= height)
            {
                results.Add(new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "pixel.out_of_range", ["width"] = width, ["height"] = height });
                continue;
            }
            var history = Query(session, primary.Id, x, y, z, mip, slice, sample);
            if (equivalence == null)
            {
                var others = new JsonArray();
                bool same = true;
                foreach (var other in images.Skip(1))
                {
                    var h = Query(session, other.Id, x, y, z, mip, slice, sample);
                    bool eq = h.ToJsonString() == history.ToJsonString();
                    same &= eq;
                    others.Add(new JsonObject { ["engineId"] = other.Id, ["sameHistory"] = eq });
                }
                equivalence = new JsonObject { ["checkedAt"] = new JsonObject { ["x"] = x, ["y"] = y }, ["allSame"] = same, ["others"] = others };
            }
            history["x"] = x;
            history["y"] = y;
            results.Add(history);
        }

        return new JsonObject
        {
            ["resource"] = new JsonObject
            {
                ["apiObjectId"] = apiObjectId,
                ["engineIds"] = new JsonArray(matches.Select(m => (JsonNode)JsonValue.Create(m.Id)!).ToArray()),
                ["queriedEngineId"] = primary.Id,
                ["width"] = primary.Image.Width,
                ["height"] = primary.Image.Height,
                ["depth"] = primary.Image.Depth,
                ["mipLevels"] = primary.Image.MaxMipLevelCount,
                ["samples"] = primary.Image.MultisampleFragments,
                ["engineFormat"] = FormatName(primary.FormatX),
            },
            ["subresource"] = new JsonObject { ["z"] = z, ["mip"] = mip, ["slice"] = slice, ["sample"] = sample },
            ["engineIdEquivalence"] = equivalence,
            ["pixels"] = results,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    internal static JsonObject Query(Session session, ulong engineId, uint x, uint y, uint z, uint mip, uint slice, uint sample)
    {
        var args = new PixOpGetPixelHistory { GpuResourceId = engineId, X = x, Y = y, Z = z, mipLevel = mip, Slice = slice, Sample = sample };
        var req = session.Send(PixOpcode.PIX_OP_GET_PIXEL_HISTORY, new BlobBuilder().Append(args).ToBlob());
        var p = new BlobParser(req.ResponseBlob);
        if (!p.ParseStruct<PixelHistoryHeader>(out var header)) throw new HostException("l2.unexpected_shape", "Pixel history has no header.");
        var records = new PixelModificationRecord[header.NumRecords];
        if (!p.ParseStructArray(records)) throw new HostException("l2.unexpected_shape", "Pixel modification records did not parse.");
        return new JsonObject
        {
            ["status"] = header.ResultStatus switch
            {
                PixPixelHistoryResultStatus.PIX_PIXEL_HISTORY_FULL => "full",
                PixPixelHistoryResultStatus.PIX_PIXEL_HISTORY_PARTIAL => "partial",
                var s => s.ToString(),
            },
            ["records"] = new JsonArray(records.Select(r => (JsonNode)new JsonObject
            {
                ["modType"] = r.ModType.ToString().Replace("PIX_PIXEL_MODIFICATION_TYPE_", "").ToLowerInvariant(),
                ["globalId"] = r.ModType == PixelModType.PIX_PIXEL_MODIFICATION_TYPE_RECREATION ? null : r.GpuId,
                ["engineContext"] = r.EngineContext,
                ["timelineIndex"] = r.TimelineIndex,
                ["format"] = FormatName(r.PixelFormatX),
                ["beforeHex"] = Hex(r.Before),
                ["afterHex"] = Hex(r.After),
                ["killReason"] = r.KillReason.ToString().Replace("PIX_PIXEL_KILL_REASON_", "").ToLowerInvariant(),
                ["stage"] = r.Slot.Stage.Type.ToString().Replace("PIX_PIPELINE_STAGE_", ""),
                ["slot"] = new JsonObject { ["space"] = r.Slot.Space, ["index"] = r.Slot.Index },
                ["texel"] = new JsonObject { ["x"] = r.X, ["y"] = r.Y, ["z"] = r.Z, ["mip"] = r.mipLevel, ["slice"] = r.Slice, ["sample"] = r.Sample },
            }).ToArray()),
        };
    }

    /// <summary>PixUInt128 as the texel's bytes in memory order (lo then hi, little endian).</summary>
    private static string Hex(PixUInt128 v)
    {
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b, v.lo);
        BitConverter.TryWriteBytes(b[8..], v.hi);
        return Convert.ToHexString(b);
    }

    private static string FormatName(int dxgi) =>
        Enum.IsDefined(typeof(Microsoft.PIX.DXGI_FORMAT), dxgi) ? ((Microsoft.PIX.DXGI_FORMAT)dxgi).ToString() : $"DXGI_FORMAT_{dxgi}";
}
