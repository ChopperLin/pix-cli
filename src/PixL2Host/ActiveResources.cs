using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// PIX's active resource list at one work item (PIX_OP_GET_ACTIVE_RESOURCES_LIST, the request
/// behind the GUI's Pipeline view): request u32 Global ID + PixPipelineStage; response
/// PixPipelineResources2, i32 n + PixGpuResourceBindPoint[n], then optional tails
/// PixRaytracingPipelineStageCounts, i32 + PixOutOfBoundsAccess[], i32 + PixWorkGraphsNode[].
/// Parsed exactly; the blob must be consumed completely.
/// </summary>
internal sealed class ActiveResources
{
    public PixGpuResourceBindPoint[] BindPoints { get; private init; } = Array.Empty<PixGpuResourceBindPoint>();
    public PixRaytracingPipelineStageCounts? RaytracingStageCounts { get; private init; }
    public PixWorkGraphsNode[] WorkGraphNodes { get; private init; } = Array.Empty<PixWorkGraphsNode>();
    public int OutOfBoundsCount { get; private init; }
    public PixOutOfBoundsAccess[] OutOfBounds { get; private init; } = Array.Empty<PixOutOfBoundsAccess>();
    public int BlobBytes { get; private init; }

    public static ActiveResources Get(Session session, uint globalId, PixPipelineStage stage)
    {
        var req = session.Send(PixOpcode.PIX_OP_GET_ACTIVE_RESOURCES_LIST, new BlobBuilder().Append(globalId).Append(stage).ToBlob());
        byte[] blob = req.ResponseBlob ?? Array.Empty<byte>();
        var p = new BlobParser(blob);
        if (!p.ParseStruct<PixPipelineResources2>(out _)) throw Shape("bound resource header", blob);
        if (!p.ParseStruct<int>(out int n) || n < 0) throw Shape("bind point count", blob);
        var bindPoints = new PixGpuResourceBindPoint[n];
        if (n > 0 && !p.ParseStructArray(bindPoints)) throw Shape("bind points", blob);
        PixRaytracingPipelineStageCounts? counts = null;
        int oob = 0;
        var oobAccesses = Array.Empty<PixOutOfBoundsAccess>();
        var nodes = Array.Empty<PixWorkGraphsNode>();
        if (p.BytesRemaining > 0)
        {
            if (!p.ParseStruct<PixRaytracingPipelineStageCounts>(out var c)) throw Shape("raytracing stage counts", blob);
            counts = c;
        }
        if (p.BytesRemaining > 0)
        {
            if (!p.ParseStruct<int>(out oob) || oob < 0) throw Shape("out-of-bounds count", blob);
            oobAccesses = new PixOutOfBoundsAccess[oob];
            if (oob > 0 && !p.ParseStructArray(oobAccesses)) throw Shape("out-of-bounds accesses", blob);
        }
        if (p.BytesRemaining > 0)
        {
            if (!p.ParseStruct<int>(out int w) || w < 0) throw Shape("work graph node count", blob);
            nodes = new PixWorkGraphsNode[w];
            if (w > 0 && !p.ParseStructArray(nodes)) throw Shape("work graph nodes", blob);
        }
        if (p.BytesRemaining != 0)
            throw new HostException("l2.unexpected_shape", $"Active resource list is {blob.Length} bytes; {p.BytesRemaining} bytes remain after the parsed layout.");
        return new ActiveResources { BindPoints = bindPoints, RaytracingStageCounts = counts, WorkGraphNodes = nodes, OutOfBoundsCount = oob, OutOfBounds = oobAccesses, BlobBytes = blob.Length };
    }

    /// <summary>
    /// Bind points at a work item over the stages the GUI's Pipeline view queries: the default
    /// stage (NONE: global state, shader tables, API parameters), then for a DispatchRays each shader
    /// record stage (ray generation, and miss/hit group/callable up to PIX's own record counts,
    /// at most maxPerStage each). Returns (stage label, bind point) pairs in query order.
    /// </summary>
    public static List<(string Query, PixGpuResourceBindPoint BindPoint)> AcrossStages(Session session, uint globalId, int maxPerStage, out ActiveResources first)
    {
        first = Get(session, globalId, new PixPipelineStage { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_NONE, Index = 0 });
        var all = first.BindPoints.Select(b => ("NONE", b)).ToList();
        bool raytracing = first.BindPoints.Any(b => b.Slot.Stage.Type == PixPipelineStageType.PIX_PIPELINE_STAGE_RAYTRACING_SHADER_TABLES);
        if (!raytracing) return all;
        var c = first.RaytracingStageCounts ?? default;
        var stages = new List<PixPipelineStage> { new() { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_RAYGEN_SHADER_RECORD, Index = 0 } };
        for (uint i = 0; i < c.NumMissShaderRecords && i < maxPerStage; i++) stages.Add(new() { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_MISS_SHADER_RECORD, Index = i });
        for (uint i = 0; i < c.NumHitGroupShaderRecords && i < maxPerStage; i++) stages.Add(new() { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_HITGROUP_SHADER_RECORD, Index = i });
        for (uint i = 0; i < c.NumCallableShaderRecords && i < maxPerStage; i++) stages.Add(new() { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_CALLABLE_SHADER_RECORD, Index = i });
        foreach (var st in stages)
        {
            string label = Name(st.Type, "PIX_PIPELINE_STAGE_") + "/" + st.Index;
            all.AddRange(Get(session, globalId, st).BindPoints.Select(b => (label, b)));
        }
        return all;
    }

    private static HostException Shape(string what, byte[] blob) =>
        new("l2.unexpected_shape", $"Active resource list ({blob.Length} bytes) did not parse at the {what}.");

    public static string Text(PixStringContainer s)
    {
        if (s.Value == null) return "";
        int n = (int)Math.Min(s.Length, (uint)s.Value.Length);
        var sb = new StringBuilder(n);
        for (int i = 0; i < n && s.Value[i] != 0; i++) sb.Append((char)s.Value[i]);
        return sb.ToString();
    }

    public static string Name<T>(T value, string prefix) where T : struct, Enum =>
        Enum.IsDefined(typeof(T), value) ? value.ToString().Replace(prefix, "") : Convert.ToInt64(value).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static JsonObject BindPointJson(PixGpuResourceBindPoint b) => new()
    {
        ["stage"] = Name(b.Slot.Stage.Type, "PIX_PIPELINE_STAGE_"),
        ["stageIndex"] = b.Slot.Stage.Index,
        ["binding"] = Name(b.Slot.Binding, "PIX_BINDING_"),
        ["space"] = b.Slot.Space,
        ["index"] = b.Slot.Index,
        ["resourceType"] = Name(b.Desc.Type, "PIX_GPU_RESOURCE_"),
        ["engineResourceId"] = b.Desc.Id,
        ["apiObjectId"] = b.Desc.ApiRef,
        ["sizeBytes"] = b.Desc.SizeBytes,
        ["bound"] = b.Record.Bound != 0,
        ["referenced"] = b.Record.Referenced != 0,
        ["hresult"] = $"0x{b.Record.Hr:X8}",
        ["apiName"] = Text(b.Record.ApiName),
    };

    /// <summary>Marshalled size of a PIX typedef (the size BlobParser consumes for it).</summary>
    public static int Size<T>() => Marshal.SizeOf<T>();
}
