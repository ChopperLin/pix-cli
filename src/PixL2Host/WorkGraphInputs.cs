using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G6.5: the inputs of one DispatchGraph as PIX's buffer viewer reads them
/// (BufferViewerRequests: for bind points with binding PIX_BINDING_DISPATCHGRAPH_NODE_CPU_INPUT /
/// _MLIR_PROGRAM_CPU_BINDING it sends PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT /
/// _MLIR_CPU_BINDING_DATA with blob u32 Global ID + PixGpuResourceSlot; the response is the raw
/// bytes, without page-table info). Bind points come from PIX_OP_GET_ACTIVE_RESOURCES_LIST at the
/// default stage, as in G6.4. Bytes are written to the run directory; the response carries size,
/// SHA-256 and the first bytes as u32 words.
/// </summary>
internal static class WorkGraphInputs
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        string outDir = request["outDir"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.outDir is required.");
        int maxWords = request["maxWords"]?.GetValue<int>() ?? 64;
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var active = ActiveResources.Get(session, gid, new PixPipelineStage { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_NONE, Index = 0 });
        if (active.WorkGraphNodes.Length == 0)
            throw new HostException("state.not_work_graph", $"PIX lists no work graph nodes at Global ID {gid}; it is not a DispatchGraph.");
        var inputs = new JsonArray();
        int n = 0;
        foreach (var b in active.BindPoints.Where(b => b.Slot.Binding is PixBufferBinding.PIX_BINDING_DISPATCHGRAPH_NODE_CPU_INPUT or PixBufferBinding.PIX_BINDING_DISPATCHGRAPH_MLIR_PROGRAM_CPU_BINDING))
        {
            bool mlir = b.Slot.Binding == PixBufferBinding.PIX_BINDING_DISPATCHGRAPH_MLIR_PROGRAM_CPU_BINDING;
            var op = mlir ? PixOpcode.PIX_OP_VIEW_DISPATCHGRAPH_MLIR_CPU_BINDING_DATA : PixOpcode.PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT;
            var o = ActiveResources.BindPointJson(b);
            o["kind"] = mlir ? "mlir_program_cpu_binding" : "node_cpu_input";
            o["opcode"] = op.ToString();
            var r = session.TrySend(op, new BlobBuilder().Append(gid).Append(b.Slot).ToBlob());
            if (r.Result.Failed)
            {
                o["state"] = "unavailable";
                o["hresult"] = $"0x{r.Result.ErrorCode:X8}";
                o["pixError"] = r.Result.ErrorCodeName;
                o["pixMessage"] = RootSignatureHlsl.ErrorText(r.ResponseBlob);
            }
            else
            {
                byte[] bytes = r.ResponseBlob ?? Array.Empty<byte>();
                string path = Path.Combine(outDir, $"gid{gid}-{o["kind"]}-{b.Slot.Stage.Index}-{b.Slot.Index}-{n++}.bin");
                File.WriteAllBytes(path, bytes);
                var words = new JsonArray();
                for (int i = 0; i + 4 <= bytes.Length && words.Count < maxWords; i += 4) words.Add(BitConverter.ToUInt32(bytes, i));
                o["state"] = bytes.Length == 0 ? "empty" : "present";
                o["bytes"] = bytes.Length;
                o["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                o["path"] = path;
                o["u32"] = words;
                o["u32Truncated"] = bytes.Length / 4 > words.Count;
            }
            inputs.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["nodeCount"] = active.WorkGraphNodes.Length,
            ["inputs"] = inputs,
            ["mlirBindingPresent"] = active.BindPoints.Any(b => b.Slot.Binding == PixBufferBinding.PIX_BINDING_DISPATCHGRAPH_MLIR_PROGRAM_CPU_BINDING),
            ["session"] = session.Steps.DeepClone(),
        };
    }
}
