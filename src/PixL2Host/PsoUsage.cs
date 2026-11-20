using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.7: PIX's Pipeline State History (PIX_OP_GET_PSO_USAGE_HISTORY, GetPsoUsageHistoryRequest):
/// for each pipeline state object (API object id), the Global IDs of the work items that use it.
/// Request: uint count, ulong[count] PSO API object ids. Response: uint n, then per PSO ulong id,
/// uint m, uint[m] Global IDs.
/// </summary>
internal static class PsoUsage
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        var ids = request["psoApiObjectIds"]?.AsArray().Select(v => v!.GetValue<ulong>()).ToList()
            ?? throw new HostException("host.usage", "request.psoApiObjectIds is required.");
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var blob = new BlobBuilder().Append(ids.Count);
        foreach (var id in ids) blob.Append(id);
        var req = session.Send(PixOpcode.PIX_OP_GET_PSO_USAGE_HISTORY, blob.ToBlob());
        byte[] response = req.ResponseBlob ?? Array.Empty<byte>();
        var p = new BlobParser(response);
        if (!p.ParseStruct<uint>(out uint n)) throw new HostException("l2.unexpected_shape", "PSO usage history has no count.");
        long consumed = 4;
        var psos = new JsonArray();
        for (uint i = 0; i < n; i++)
        {
            if (!p.ParseStruct<ulong>(out ulong pso) || !p.ParseStruct<uint>(out uint m))
                throw new HostException("l2.unexpected_shape", $"PSO usage entry {i} did not parse.");
            var gids = new uint[m];
            if (m > 0 && !p.ParseStructArray(gids)) throw new HostException("l2.unexpected_shape", $"Global IDs of PSO usage entry {i} did not parse.");
            consumed += 12 + 4L * m;
            psos.Add(new JsonObject { ["psoApiObjectId"] = pso, ["globalIds"] = new JsonArray(gids.Select(g => (JsonNode)JsonValue.Create(g)!).ToArray()) });
        }
        if (consumed != response.Length)
            throw new HostException("l2.unexpected_shape", $"PSO usage blob is {response.Length} bytes; the parsed layout accounts for {consumed}.");
        return new JsonObject { ["requested"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()), ["psos"] = psos, ["session"] = session.Steps.DeepClone() };
    }
}
