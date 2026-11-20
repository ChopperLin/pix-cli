using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G6.3: PIX's DXR Invocations view for one DispatchRays, through PIX's own public
/// WinPixDxrInvocationsRequest (PIX_OP_GET_DXR_INVOCATIONS; request u32 Global ID). Response:
/// u32 invocations in the event, u32 invocations in the log (fewer = PIX truncated its log), then
/// 52-byte packed entries (i32 shader kind, i32 DispatchRaysIndex x/y/z, float ray origin xyz,
/// direction xyz, TMin, TCurrent, u32 ray flags). The entry array must fill the rest of the blob.
/// The full log goes to request.artifactDirectory (raw .bin + .csv); the response carries totals,
/// per-shader-kind counts and one filtered, paged slice ordered by DispatchRaysIndex (PIX's own
/// log order is the GPU's and changes between replays; logPosition keeps it per entry).
/// </summary>
internal static class DxrInvocations
{
    public const int EntryBytes = 52;

    /// <summary>DXIL shader kinds (the values PIX's view filters on).</summary>
    private static readonly Dictionary<int, string> Kinds = new()
    {
        [7] = "RayGeneration", [8] = "Intersection", [9] = "AnyHit", [10] = "ClosestHit", [11] = "Miss", [12] = "Callable",
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        string? kindFilter = request["shaderKind"]?.GetValue<string>();
        int? fx = request["x"]?.GetValue<int>(), fy = request["y"]?.GetValue<int>(), fz = request["z"]?.GetValue<int>();
        int cursor = request["cursor"]?.GetValue<int>() ?? 0;
        int limit = request["limit"]?.GetValue<int>() ?? 100;
        string? artifactDir = request["artifactDirectory"]?.GetValue<string>();
        if (kindFilter != null && !Kinds.ContainsValue(kindFilter))
            throw new HostException("host.usage", $"Unknown shader kind '{kindFilter}'; use {string.Join(", ", Kinds.Values)}.");

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        WinPixDxrInvocationsRequest req;
        try { req = session.Run(new WinPixDxrInvocationsRequest(session.Document, gid, null), "WinPixDxrInvocationsRequest"); }
        catch (HostException ex) when (ex.Details?["hresult"]?.GetValue<string>() == "0x8ABC0047")
        {
            throw new HostException("event.not_dispatch_rays", $"PIX reports Global ID {gid} is not a DispatchRays event (E_PIX_NOT_A_DISPATCH_RAYS_EVENT).", ex.Details);
        }
        byte[] blob = req.ResponseBlob ?? Array.Empty<byte>();
        if (blob.Length < 8) throw new HostException("l2.unexpected_shape", $"DXR invocations blob is {blob.Length} bytes; the header needs 8.");
        uint inEvent = BinaryPrimitives.ReadUInt32LittleEndian(blob);
        uint inLog = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(4));
        int body = blob.Length - 8;
        if (body % EntryBytes != 0)
            throw new HostException("l2.unexpected_shape", $"DXR invocations body is {body} bytes, not a multiple of the {EntryBytes}-byte entry.");
        int n = body / EntryBytes;
        if (n != inLog)
            throw new HostException("l2.unexpected_shape", $"DXR invocations blob holds {n} entries; its header says {inLog} are in the log.");

        // PIX's log order is the GPU's and differs between replays (observed: same capture, different
        // blob hashes); entries are ordered by DispatchRaysIndex (z, y, x), PIX's order within a ray.
        var order = Enumerable.Range(0, n)
            .OrderBy(i => I(blob, i, 12)).ThenBy(i => I(blob, i, 8)).ThenBy(i => I(blob, i, 4)).ThenBy(i => i)
            .ToArray();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var matching = new List<int>();
        foreach (int i in order)
        {
            var e = blob.AsSpan(8 + i * EntryBytes, EntryBytes);
            string kind = KindName(BinaryPrimitives.ReadInt32LittleEndian(e));
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (kindFilter != null && kind != kindFilter) continue;
            if (fx != null && BinaryPrimitives.ReadInt32LittleEndian(e[4..]) != fx) continue;
            if (fy != null && BinaryPrimitives.ReadInt32LittleEndian(e[8..]) != fy) continue;
            if (fz != null && BinaryPrimitives.ReadInt32LittleEndian(e[12..]) != fz) continue;
            matching.Add(i);
        }
        var items = new JsonArray(matching.Skip(cursor).Take(limit).Select(i => (JsonNode)Entry(blob, i)).ToArray());

        JsonObject? artifacts = null;
        if (artifactDir != null)
        {
            Directory.CreateDirectory(artifactDir);
            string bin = Path.Combine(artifactDir, $"gid{gid}-dxr-invocations.bin");
            File.WriteAllBytes(bin, blob);
            string csv = Path.Combine(artifactDir, $"gid{gid}-dxr-invocations.csv");
            using (var w = new StreamWriter(csv, false, new UTF8Encoding(false)))
            {
                w.WriteLine("logPosition,shaderKind,x,y,z,originX,originY,originZ,directionX,directionY,directionZ,tMin,tCurrent,rayFlags");
                foreach (int i in order) w.WriteLine(CsvLine(blob, i));
            }
            artifacts = new JsonObject
            {
                ["raw"] = new JsonObject { ["path"] = bin, ["bytes"] = blob.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(blob)), ["layout"] = "u32 invocationsInEvent, u32 invocationsInLog, then 52-byte entries", ["order"] = "PIX's log order (varies between replays)" },
                ["csv"] = new JsonObject { ["path"] = csv, ["rows"] = n, ["order"] = "DispatchRaysIndex z, y, x; PIX's order within a ray" },
            };
        }

        return new JsonObject
        {
            ["globalId"] = gid,
            ["invocationsInEvent"] = inEvent,
            ["invocationsInLog"] = inLog,
            ["logTruncated"] = inLog < inEvent,
            ["countsByShaderKind"] = new JsonObject(counts.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))),
            ["filter"] = new JsonObject { ["shaderKind"] = kindFilter, ["x"] = fx, ["y"] = fy, ["z"] = fz },
            ["entries"] = new JsonObject
            {
                ["total"] = matching.Count,
                ["cursor"] = cursor,
                ["returned"] = items.Count,
                ["nextCursor"] = cursor + items.Count < matching.Count ? cursor + items.Count : null,
                ["truncated"] = cursor + items.Count < matching.Count,
                ["items"] = items,
            },
            ["artifacts"] = artifacts,
            ["responseBytes"] = blob.Length,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    private static string KindName(int k) => Kinds.TryGetValue(k, out var s) ? s : $"kind{k}";

    private static float F(byte[] blob, int i, int o) => BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(8 + i * EntryBytes + o));
    private static int I(byte[] blob, int i, int o) => BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(8 + i * EntryBytes + o));
    private static uint U(byte[] blob, int i, int o) => BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(8 + i * EntryBytes + o));

    private static JsonObject Entry(byte[] blob, int i) => new()
    {
        ["logPosition"] = i,
        ["shaderKind"] = KindName(I(blob, i, 0)),
        ["dispatchRaysIndex"] = new JsonArray(I(blob, i, 4), I(blob, i, 8), I(blob, i, 12)),
        ["rayOrigin"] = new JsonArray((double)F(blob, i, 16), (double)F(blob, i, 20), (double)F(blob, i, 24)),
        ["rayDirection"] = new JsonArray((double)F(blob, i, 28), (double)F(blob, i, 32), (double)F(blob, i, 36)),
        ["tMin"] = (double)F(blob, i, 40),
        ["tCurrent"] = (double)F(blob, i, 44),
        ["rayFlags"] = U(blob, i, 48),
    };

    private static string CsvLine(byte[] blob, int i)
    {
        var c = CultureInfo.InvariantCulture;
        var parts = new List<string> { i.ToString(c), KindName(I(blob, i, 0)) };
        for (int o = 4; o <= 12; o += 4) parts.Add(I(blob, i, o).ToString(c));
        for (int o = 16; o <= 44; o += 4) parts.Add(F(blob, i, o).ToString("R", c));
        parts.Add(U(blob, i, 48).ToString(c));
        return string.Join(",", parts);
    }
}
