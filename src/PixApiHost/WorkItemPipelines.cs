using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// The pipeline state object bound at each shader work item of one queue (draws, dispatches,
/// ExecuteIndirect, mesh / ray / graph dispatches), from the static document (no replay):
/// GetProgramState → generic pipeline → pipeline state (API object id and debug name). Used by
/// gpu.match to pair PSOs across captures through work items that are paired by tree position.
/// A work item whose program state PIX does not give stays on its item with the reason.
/// </summary>
internal static class WorkItemPipelines
{
    private const uint None = 0xFFFFFFFF;

    private static readonly HashSet<string> ShaderWork = new(StringComparer.Ordinal)
    {
        "DrawInstanced", "DrawIndexedInstanced", "Dispatch", "DispatchRays", "DispatchMesh", "ExecuteIndirect", "DispatchGraph",
    };

    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint? queueId = request["queueId"]?.GetValue<uint>();
        var queue = queueId == null
            ? queues.FirstOrDefault(q => q.GetType() != PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            : queues.FirstOrDefault(q => q.GetId() == queueId);
        if (queue == null) throw new HostException("queue.not_found", queueId == null ? "The capture has no GPU queue." : $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Reading events of the CPU timeline queue is not supported: PIX 2610.28 GetEvent crashed on it.");

        var items = new JsonArray();
        int unavailable = 0;
        uint n = queue.GetEventCount();
        for (uint i = 0; i < n; i++)
        {
            var e = PixApiExtensionsGpuCapture.GetEvent(queue, i);
            if (e.Index != i) throw new HostException("api.inconsistent", $"GetEvent({i}) returned Index {e.Index}.");
            if (e.GpuId == None) continue;
            string name = e.Name.ToString() ?? "";
            int paren = name.IndexOf('(');
            string call = (paren >= 0 ? name[..paren] : name).Trim();
            if (!ShaderWork.Contains(call)) continue;
            var o = new JsonObject { ["index"] = i, ["globalId"] = e.GpuId, ["name"] = name };
            try
            {
                var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e);
                D3D12_PROGRAM_TYPE? type;
                try { type = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
                catch (COMException) { type = null; }
                o["programType"] = type?.ToString();
                if (type == null) throw new HostException("state.unavailable", "no GPU program bound");
                var pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
                var pso = PixApiExtensionsGpuCaptureResources.GetPipelineState<IPixPipelineState>(pipeline);
                o["pipelineState"] = new JsonObject { ["apiObjectId"] = (ulong)pso.GetApiObjectId(), ["name"] = pso.GetName().ToString() };
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or HostException or NullReferenceException)
            {
                unavailable++;
                o["pipelineState"] = null;
                o["unavailable"] = ex is COMException ce ? $"0x{ce.HResult:X8}: {ex.Message}" : ex.GetType().Name + ": " + ex.Message;
            }
            items.Add(o);
        }
        return new JsonObject
        {
            ["queue"] = new JsonObject { ["id"] = queue.GetId(), ["eventCount"] = n },
            ["workItems"] = items,
            ["unavailable"] = unavailable,
        };
    }
}
