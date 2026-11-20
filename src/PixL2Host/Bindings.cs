using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.9: PIX's Pipeline view at one work item, binding by binding (PIX_OP_GET_ACTIVE_RESOURCES_LIST
/// at the default stage, plus each shader-record stage of a DispatchRays). Per bind point: slot,
/// resource, PIX's Bound / Referenced / dynamic-index / invalid-descriptor facts, shader-side and
/// API names, the resource state or enhanced-barrier layout PIX tracked for the binding, the
/// root-signature source and the out-of-bounds descriptor-heap accesses of its stage. Labels
/// (slot and stage names, state text) are PIX's own helpers, the ones the GUI shows.
/// </summary>
internal static class Bindings
{
    /// <summary>HRESULT PIX sets on a record that needs a running analysis (E_PIX_ANALYSIS_NOT_RUNNING).</summary>
    public const int AnalysisNotRunning = unchecked((int)0x8ABC0024);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        int maxPerStage = request["maxRecordsPerStage"]?.GetValue<int>() ?? 16;
        // The list answers without a replay (fixture, 2610.28); records PIX can complete only with
        // a running analysis carry E_PIX_ANALYSIS_NOT_RUNNING or an unresolved dynamic index.
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? true;
        // The GUI's "Gather Accessed Resources" (PIX_OP_GATHER_ACCESSED_RESOURCES, no request blob):
        // one instrumented pass, after which the list carries the heap-indexed (bindless) resources.
        bool gather = request["gatherAccessed"]?.GetValue<bool>() ?? false;
        if (gather && !analysis) throw new HostException("host.usage", "gatherAccessed needs a running analysis (startAnalysis).");
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        long gatherMs = -1;
        if (gather)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            session.Send(PixOpcode.PIX_OP_GATHER_ACCESSED_RESOURCES, null!);
            gatherMs = sw.ElapsedMilliseconds;
        }
        var all = ActiveResources.AcrossStages(session, gid, maxPerStage, out var first);
        var d3d = session.Document.D3d12Type;
        var oob = first.OutOfBounds;
        var items = new JsonArray(all.Select(x => (JsonNode)Json(x.BindPoint, x.Query, d3d)).ToArray());
        return new JsonObject
        {
            ["globalId"] = gid,
            ["analysisRunning"] = analysis,
            ["accessedResourcesGathered"] = gather,
            ["gatherMs"] = gather ? gatherMs : null,
            ["bindPointCount"] = items.Count,
            ["bindPoints"] = items,
            ["outOfBoundsAccesses"] = new JsonArray(oob.Select(a => (JsonNode)new JsonObject
            {
                ["stage"] = ActiveResources.Name(a.Stage, "PIX_PIPELINE_STAGE_"),
                ["ilInstructionOrdinal"] = a.ILInstructionOrdinal,
                ["heap"] = a.Type switch
                {
                    PixOutOfBoundsAccessType.PIX_OUTOFBOUNDS_RESOURCE_DESCRIPTOR_HEAP => "resource",
                    PixOutOfBoundsAccessType.PIX_OUTOFBOUNDS_SAMPLER_DESCRIPTOR_HEAP => "sampler",
                    _ => ((int)a.Type).ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            }).ToArray()),
            ["raytracingStageCounts"] = first.RaytracingStageCounts is { } c
                ? new JsonObject { ["miss"] = c.NumMissShaderRecords, ["hitGroup"] = c.NumHitGroupShaderRecords, ["callable"] = c.NumCallableShaderRecords }
                : null,
            ["workGraphNodeCount"] = first.WorkGraphNodes.Length,
            ["blobBytes"] = first.BlobBytes,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    public static JsonObject Json(PixGpuResourceBindPoint b, string query, D3D12Type? d3d)
    {
        var r = b.Record;
        bool ok = r.Hr >= 0;
        bool fromRs = r.Rs.Source == PixGpuResourceSource.PIX_FROM_RS;
        var o = new JsonObject
        {
            ["query"] = query,
            ["stage"] = ActiveResources.Name(b.Slot.Stage.Type, "PIX_PIPELINE_STAGE_"),
            ["stageIndex"] = b.Slot.Stage.Index,
            ["stageLabel"] = GpuResourceManager.PipelineStageToString(b.Slot.Stage),
            ["binding"] = ActiveResources.Name(b.Slot.Binding, "PIX_BINDING_"),
            ["space"] = b.Slot.Space,
            ["index"] = b.Slot.Index,
            ["slotLabel"] = GpuResourceManager.GetGpuPipelineSlotName(b.Slot),
            ["resource"] = b.Desc.Id == ulong.MaxValue && b.Desc.ApiRef == 0 ? null : new JsonObject
            {
                ["type"] = ActiveResources.Name(b.Desc.Type, "PIX_GPU_RESOURCE_"),
                ["apiObjectId"] = b.Desc.ApiRef,
                ["engineResourceId"] = b.Desc.Id == ulong.MaxValue ? null : b.Desc.Id,
                ["sizeBytes"] = b.Desc.SizeBytes,
            },
            ["bound"] = r.Bound != 0,
            ["referenced"] = r.Referenced != 0,
            // PIX's PixGpuResourceRecordExtension: only a root-signature-sourced record with a
            // succeeded HRESULT carries a dynamic-index verdict.
            ["dynamicIndex"] = ok && fromRs ? r.Rs.DynamicIndex switch
            {
                PixDynamicIndex.PIX_STATIC_INDEX => "static",
                PixDynamicIndex.PIX_DYNAMIC_INDEX_RESOLVED => "dynamic_resolved",
                PixDynamicIndex.PIX_DYNAMIC_INDEX_UNRESOLVED => "dynamic_unresolved",
                _ => ((int)r.Rs.DynamicIndex).ToString(System.Globalization.CultureInfo.InvariantCulture),
            } : null,
            // The GUI marks a binding invalid exactly when its record HRESULT failed.
            ["invalid"] = !ok,
            ["hresult"] = $"0x{r.Hr:X8}",
            ["needsAnalysis"] = r.Hr == AnalysisNotRunning,
            ["shaderName"] = ActiveResources.Text(r.ShaderName),
            ["apiName"] = ActiveResources.Text(r.ApiName),
            ["state"] = BindingState(r, b.Slot.Binding, d3d),
            ["rootSignatureSource"] = fromRs ? new JsonObject
            {
                ["rootSignatureApiObjectId"] = r.Rs.RSApiObjectId,
                ["parameterIndex"] = r.Rs.ParameterIndex,
                ["rangeIndex"] = r.Rs.RangeIndex,
                ["tableOffsetDwords"] = r.Rs.TableOffsetDW,
                ["descriptorHeapApiObjectId"] = r.Rs.DescriptorHeapObjectId,
                ["descriptorHeapIndex"] = r.Rs.DescriptorHeapIndex,
            } : null,
        };
        var dr = r.DescriptorRange;
        if (dr.NumDescriptors != 0 || dr.RangeType != PixBufferBinding.PIX_BINDING_NONE)
            o["descriptorRange"] = new JsonObject
            {
                ["resourceType"] = ActiveResources.Name(dr.ResourceType, "PIX_BINDING_"),
                ["rangeType"] = ActiveResources.Name(dr.RangeType, "PIX_BINDING_"),
                ["numDescriptors"] = dr.NumDescriptors,
                ["baseShaderRegister"] = dr.BaseShaderRegister,
                ["registerSpace"] = dr.RegisterSpace,
                ["offsetInDescriptorsFromTableStart"] = dr.OffsetInDescriptorsFromTableStart,
            };
        return o;
    }

    /// <summary>
    /// The per-binding state field of the active resource list. PIX's Pipeline view shows it only
    /// for non-Windows D3D12 types (TexturePropertyList.D3D12PanelEntry returns nothing for
    /// D3D12Windows), and on PC captures the engine leaves it at kind unknown / value 0: the raw
    /// value is kept, labelled, and the per-event state comes from the resource history (G3.9).
    /// </summary>
    private static JsonObject BindingState(PixGpuResourceRecord r, PixBufferBinding binding, D3D12Type? d3d)
    {
        var o = State(r.D3D12BaseResourceState, r.BarrierStateType, r.D3D12SubresourceStateCount, binding, d3d);
        o["status"] = d3d is D3D12Windows ? "not_shown_by_pix_on_windows" : "reported";
        return o;
    }

    /// <summary>
    /// The state PIX tracked for a binding: legacy D3D12_RESOURCE_STATES or an enhanced-barrier
    /// D3D12_BARRIER_LAYOUT, with PIX's own text. "unknown" is PIX's "state inferred from binding"
    /// (no matching barrier found; the GUI appends '*').
    /// </summary>
    public static JsonObject State(uint value, PixResourceBarrierStateType type, uint subresourceStateCount, PixBufferBinding binding, D3D12Type? d3d) => new()
    {
        ["kind"] = type switch
        {
            PixResourceBarrierStateType.PIX_RESOURCE_BARRIER_STATE_TYPE_LEGACY_RESOURCE_STATE => "resource_state",
            PixResourceBarrierStateType.PIX_RESOURCE_BARRIER_STATE_TYPE_ENHANCED_BARRIER_LAYOUT => "barrier_layout",
            PixResourceBarrierStateType.PIX_RESOURCE_BARRIER_STATE_TYPE_UNKNOWN => "unknown",
            _ => ((int)type).ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
        ["value"] = value,
        ["text"] = d3d?.BarrierStateToString(value, type, false, binding == PixBufferBinding.PIX_BINDING_RTV),
        ["subresourceStateCount"] = subresourceStateCount,
    };
}
