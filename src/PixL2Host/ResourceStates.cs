using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G3.9: PIX's Resource History view for one resource (GpuResourceHistoryRequest,
/// PIX_OP_GET_RESOURCE_HISTORY on the engine resource id: u32 n, PixGpuResourceReadWriteRecord[n],
/// PixResourceHistoryResultStatus). Per record: queue, Global ID, read / write, binding slot, the
/// state or enhanced-barrier layout PIX tracked, the barrier decoded by the record's binding kind
/// (PixBarrier is a union; HistoryItem selects the member the same way), memcopy / destroy
/// caption, and PIX's own state-compatibility verdict (D3D12Type.IsStateValidForBinding /
/// IsLayoutValidForBinding, as HistoryItem computes "Resource State Incompatible").
/// </summary>
internal static class ResourceStates
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        ulong apiObjectId = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var matches = session.EngineResources().Where(r => r.ApiRef == apiObjectId).OrderBy(r => r.Id).ToList();
        if (matches.Count == 0)
            throw new HostException("resource.not_found", $"PIX's engine resource table has no resource with API object id {apiObjectId}.");
        var doc = session.Document;
        var d3d = doc.D3d12Type;
        var results = new JsonArray();
        foreach (var desc in matches)
        {
            var req = session.Run(new GpuResourceHistoryRequest(doc, desc.Id, true, null), $"PIX_OP_GET_RESOURCE_HISTORY {desc.Id}");
            var history = req.History ?? Array.Empty<PixGpuResourceReadWriteRecord>();
            var work = doc.GpuWorkCollection;
            var records = new JsonArray();
            foreach (var h in history)
            {
                var ctx = doc.GetEngineContextById(h.EngineContext);
                bool legacy = h.BarrierStateType != PixResourceBarrierStateType.PIX_RESOURCE_BARRIER_STATE_TYPE_ENHANCED_BARRIER_LAYOUT;
                var workType = work == null || work.Count <= h.GpuId ? GlobalWorkType.GWT_DISPATCH : work[h.GpuId].WorkType;
                bool? compatible = d3d == null ? null
                    : legacy ? d3d.IsStateValidForBinding(h.D3D12BaseResourceState, h.Slot.Binding, h.Slot.Stage, workType)
                    : ctx != null && d3d.IsLayoutValidForBinding(ctx.ContextType, desc, h.D3D12BaseResourceState, h.Slot.Binding, h.Slot.Stage, workType);
                records.Add(new JsonObject
                {
                    ["engineContext"] = h.EngineContext,
                    ["queue"] = ctx?.Name,
                    ["queueKind"] = ctx?.ContextType.ToString().Replace("PIX_CONTEXT_TYPE_", ""),
                    ["globalId"] = h.GpuId,
                    ["eventIndex"] = h.EventIndex,
                    ["timelineIndex"] = h.TimelineIndex,
                    ["eventName"] = ActiveResources.Text(h.EventName),
                    ["access"] = h.Read == 1 && h.Written == 1 ? "read_write" : h.Read == 1 ? "read" : h.Written == 1 ? "write" : "unreferenced",
                    ["caption"] = h.Caption switch
                    {
                        PixResourceHistoryCaption.PIX_RESOURCE_HISTORY_CAPTION_NONE => null,
                        PixResourceHistoryCaption.PIX_RESOURCE_HISTORY_CAPTION_MEMCOPY => "memcopy",
                        PixResourceHistoryCaption.PIX_RESOURCE_HISTORY_CAPTION_DESTROY => "destroy",
                        _ => ((int)h.Caption).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                    ["engineResourceId"] = h.GpuResourceId,
                    ["apiObjectId"] = h.ApiRef,
                    ["stage"] = ActiveResources.Name(h.Slot.Stage.Type, "PIX_PIPELINE_STAGE_"),
                    ["stageIndex"] = h.Slot.Stage.Index,
                    ["binding"] = ActiveResources.Name(h.Slot.Binding, "PIX_BINDING_"),
                    ["space"] = h.Slot.Space,
                    ["index"] = h.Slot.Index,
                    ["bindingLabel"] = GpuResourceManager.PipelineStageToString(h.Slot.Stage) + " " + GpuResourceManager.GetGpuPipelineSlotName(h.Slot),
                    ["referenced"] = h.Referenced != 0,
                    ["apiName"] = ActiveResources.Text(h.ApiName),
                    ["state"] = Bindings.State(h.D3D12BaseResourceState, h.BarrierStateType, h.D3D12SubresourceStateCount, h.Slot.Binding, d3d),
                    ["stateCompatibleWithBinding"] = compatible,
                    ["barrier"] = Barrier(h.Slot.Binding, h.Barrier, d3d),
                });
            }
            results.Add(new JsonObject
            {
                ["engineResourceId"] = desc.Id,
                ["type"] = ActiveResources.Name(desc.Type, "PIX_GPU_RESOURCE_"),
                ["sizeBytes"] = desc.SizeBytes,
                ["status"] = req.Status == PixResourceHistoryResultStatus.PIX_RESOURCE_HISTORY_FULL ? "full" : req.Status == PixResourceHistoryResultStatus.PIX_RESOURCE_HISTORY_PARTIAL ? "partial" : ((int)req.Status).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["recordCount"] = records.Count,
                ["records"] = records,
            });
        }
        return new JsonObject
        {
            ["apiObjectId"] = apiObjectId,
            ["engineResources"] = results,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>The PixBarrier member HistoryItem reads for the record's binding kind; null for non-barrier bindings.</summary>
    private static JsonObject? Barrier(PixBufferBinding binding, PixBarrier b, D3D12Type? d3d)
    {
        string Sync(uint v) => d3d?.BarrierSyncToString(v, false) ?? v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string Access(uint v) => d3d?.BarrierAccessToString(v, false) ?? v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string Layout(uint v) => d3d?.BarrierLayoutToString(v) ?? v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string State(uint v) => d3d?.ResourceStateToString(v, false, false) ?? v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject Enhanced(uint sb, uint sa, uint ab, uint aa) => new()
        {
            ["syncBefore"] = sb, ["syncBeforeText"] = Sync(sb), ["syncAfter"] = sa, ["syncAfterText"] = Sync(sa),
            ["accessBefore"] = ab, ["accessBeforeText"] = Access(ab), ["accessAfter"] = aa, ["accessAfterText"] = Access(aa),
        };
        switch (binding)
        {
            case PixBufferBinding.PIX_BINDING_TRANSITION_BARRIER:
            {
                var t = b.TransitionBarrier;
                return new JsonObject
                {
                    ["kind"] = "transition", ["apiObjectId"] = t.ApiRef,
                    ["subresource"] = t.subresource == uint.MaxValue ? "all" : t.subresource.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["stateBefore"] = t.StateBefore, ["stateBeforeText"] = State(t.StateBefore),
                    ["stateAfter"] = t.StateAfter, ["stateAfterText"] = State(t.StateAfter),
                };
            }
            case PixBufferBinding.PIX_BINDING_ALIASING_BARRIER:
                return new JsonObject { ["kind"] = "aliasing", ["apiObjectIdBefore"] = b.AliasingBarrier.ApiRefBefore, ["apiObjectIdAfter"] = b.AliasingBarrier.ApiRefAfter };
            case PixBufferBinding.PIX_BINDING_UAV_BARRIER:
                return new JsonObject { ["kind"] = "uav", ["apiObjectId"] = b.UAVBarrier.ApiRef };
            case PixBufferBinding.PIX_BINDING_GLOBAL_BARRIER:
            {
                var g = b.GlobalBarrier;
                var o = Enhanced(g.SyncBefore, g.SyncAfter, g.AccessBefore, g.AccessAfter);
                o["kind"] = "global";
                return o;
            }
            case PixBufferBinding.PIX_BINDING_TEXTURE_BARRIER:
            {
                var t = b.TextureBarrier;
                var o = Enhanced(t.SyncBefore, t.SyncAfter, t.AccessBefore, t.AccessAfter);
                o["kind"] = "texture";
                o["apiObjectId"] = t.ApiRef;
                o["layoutBefore"] = t.LayoutBefore; o["layoutBeforeText"] = Layout(t.LayoutBefore);
                o["layoutAfter"] = t.LayoutAfter; o["layoutAfterText"] = Layout(t.LayoutAfter);
                var s = t.Subresources;
                o["subresources"] = s.IndexOrFirstMipLevel == uint.MaxValue ? "all" : new JsonObject
                {
                    ["firstMip"] = s.IndexOrFirstMipLevel, ["mipCount"] = s.NumMipLevels, ["firstArraySlice"] = s.FirstArraySlice,
                    ["arraySliceCount"] = s.NumArraySlices, ["firstPlane"] = s.FirstPlane, ["planeCount"] = s.NumPlanes,
                };
                o["flags"] = t.Flags;
                return o;
            }
            case PixBufferBinding.PIX_BINDING_BUFFER_BARRIER:
            {
                var u = b.BufferBarrier;
                var o = Enhanced(u.SyncBefore, u.SyncAfter, u.AccessBefore, u.AccessAfter);
                o["kind"] = "buffer";
                o["apiObjectId"] = u.ApiRef;
                o["offset"] = u.offset;
                o["size"] = u.Size;
                return o;
            }
            case PixBufferBinding.PIX_BINDING_BARRIER_TRANSITION_OR_UAV:
            case PixBufferBinding.PIX_BINDING_BARRIER_ALIASING_BEFORE:
            case PixBufferBinding.PIX_BINDING_BARRIER_ALIASING_AFTER:
            {
                // Legacy ResourceBarrier API-parameter bindings: PIX's history view decodes no
                // member for them. The union is reported raw, plus its transition reading, labelled.
                var t = b.TransitionBarrier;
                string raw = Raw(b);
                var o = new JsonObject
                {
                    ["kind"] = binding == PixBufferBinding.PIX_BINDING_BARRIER_TRANSITION_OR_UAV ? "transition_or_uav"
                        : binding == PixBufferBinding.PIX_BINDING_BARRIER_ALIASING_BEFORE ? "aliasing_before" : "aliasing_after",
                    ["decodedByPix"] = false,
                };
                // Observed on 2610.28 (fixture): the union is all zero for legacy ResourceBarrier records;
                // the record's state is then the state after the barrier (before/after: gpu.event parameters).
                if (raw.All(ch => ch == '0'))
                {
                    o["details"] = "empty (PIX fills no barrier union for this binding)";
                    return o;
                }
                o["raw"] = raw;
                o["asTransition"] = new JsonObject
                {
                    ["apiObjectId"] = t.ApiRef,
                    ["subresource"] = t.subresource == uint.MaxValue ? "all" : t.subresource.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["stateBefore"] = t.StateBefore, ["stateBeforeText"] = State(t.StateBefore),
                    ["stateAfter"] = t.StateAfter, ["stateAfterText"] = State(t.StateAfter),
                };
                return o;
            }
            default:
                return null;
        }
    }

    private static string Raw(PixBarrier b)
    {
        int n = System.Runtime.InteropServices.Marshal.SizeOf<PixBarrier>();
        var bytes = new byte[n];
        var h = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { System.Runtime.InteropServices.Marshal.StructureToPtr(b, h.AddrOfPinnedObject(), false); }
        finally { h.Free(); }
        return Convert.ToHexString(bytes);
    }
}
