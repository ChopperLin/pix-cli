using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.12: PIX's Root constants viewer. The root-constant bindings at a work item come from the
/// active resource list (PIX_BINDING_ROOT_CONSTANT bind points, as the GUI's Pipeline view lists
/// them); for each, ViewRootConstantsRequest (PIX_OP_VIEW_ROOT_CONSTANTS: u32 Global ID,
/// PixPipelineStage, u64 root signature API object id, u32 root parameter index) returns PIX's
/// default data-element grid, whose first top-level row holds the values (RootConstantsViewerCtrl).
/// </summary>
internal static class RootConstants
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? true;
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        var all = ActiveResources.AcrossStages(session, gid, 16, out _);
        var d3d = session.Document.D3d12Type;
        var constants = new JsonArray();
        foreach (var (query, b) in all.Where(x => x.BindPoint.Slot.Binding == PixBufferBinding.PIX_BINDING_ROOT_CONSTANT))
        {
            var o = new JsonObject { ["binding"] = Bindings.Json(b, query, d3d) };
            var blob = new BlobBuilder().Append(gid).Append(b.Slot.Stage).Append(b.Record.Rs.RSApiObjectId).Append(b.Record.Rs.ParameterIndex).ToBlob();
            string what = $"PIX_OP_VIEW_ROOT_CONSTANTS {gid}/{b.Slot.Stage.Type}/{b.Record.Rs.RSApiObjectId}/{b.Record.Rs.ParameterIndex}";
            try
            {
                var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_VIEW_ROOT_CONSTANTS, blob), what);
                var elements = GridElements.Parse(r.Chunks, unicodeNames: true, what, out var shape, stateFlags: true);
                o["elements"] = new JsonArray(elements.Select(e =>
                {
                    var j = GridElements.ToJson(e);
                    j["setAtEvent"] = e.SetState;
                    return (JsonNode)j;
                }).ToArray());
                o["shape"] = shape;
            }
            catch (HostException ex) when (ex.Code is "l2.request_failed" or "feature.unsupported_by_adapter")
            {
                o["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
            }
            constants.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["bindPointCount"] = all.Count,
            ["rootConstants"] = constants,
            ["session"] = session.Steps.DeepClone(),
        };
    }
}
