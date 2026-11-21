using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// Every GPU work item of one queue with what gpu.frame-outline groups by, from the static document
/// (no replay): call name, command list, enclosing marker path, and for items with a GPU program the
/// pipeline state and the resources of the bound output views (render target, depth-stencil,
/// unordered access; GetProgramState → generic pipeline → GetResourceViews) plus the count of other
/// views. Items without a program (barriers, copies, clears, fences, ExecuteIndirect parents) carry
/// programState: null and the reason.
/// </summary>
internal static class WorkItemOutputs
{
    private const uint None = 0xFFFFFFFF;

    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint? queueId = request["queueId"]?.GetValue<uint>();
        var queue = queueId == null
            ? queues.FirstOrDefault(q => q.GetType() != PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            : queues.FirstOrDefault(q => q.GetId() == queueId);
        if (queue == null) throw new HostException("queue.not_found", queueId == null ? "The capture has no GPU queue." : $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Reading events of the CPU timeline queue is not supported: PIX 2610.28 GetEvent crashed on it.");

        uint n = queue.GetEventCount();
        var names = new string[n];
        var parents = new uint[n];
        var isMarker = new bool[n];
        var items = new JsonArray();
        int withProgram = 0, unresolvedViews = 0;
        Guid viewIid = typeof(IPixResourceView).GUID;
        for (uint i = 0; i < n; i++)
        {
            var e = PixApiExtensionsGpuCapture.GetEvent(queue, i);
            if (e.Index != i) throw new HostException("api.inconsistent", $"GetEvent({i}) returned Index {e.Index}.");
            names[i] = e.Name.ToString() ?? "";
            parents[i] = e.ParentIndex;
            isMarker[i] = string.IsNullOrEmpty(e.ApiCallData.ToString());
            if (e.GpuId == None) continue;

            var o = new JsonObject
            {
                ["index"] = i,
                ["globalId"] = e.GpuId,
                ["name"] = names[i],
                ["commandListId"] = e.CommandListId,
                ["markerPath"] = MarkerPath(i, names, parents, isMarker),
            };
            items.Add(o);
            IPixGenericPipeline pipeline;
            try
            {
                var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e);
                if (PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state) is not { } type)
                {
                    o["programState"] = null;
                    o["programStateReason"] = "no GPU program bound";
                    continue;
                }
                o["programType"] = type.ToString();
                pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                o["programState"] = null;
                o["programStateReason"] = ex is COMException ce ? $"0x{ce.HResult:X8}" : ex.GetType().Name;
                continue;
            }
            withProgram++;
            try
            {
                var pso = PixApiExtensionsGpuCaptureResources.GetPipelineState<IPixPipelineState>(pipeline);
                o["pipelineState"] = new JsonObject { ["apiObjectId"] = (ulong)pso.GetApiObjectId(), ["name"] = pso.GetName().ToString() };
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or NullReferenceException)
            {
                o["pipelineState"] = null;
            }
            var outputs = new JsonArray();
            int otherViews = 0;
            try
            {
                var views = PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
                uint vc = views.GetCount();
                for (uint v = 0; v < vc; v++)
                {
                    PIX_RESOURCE_VIEW_TYPE vt;
                    views.GetType(v, &vt);
                    string? kind = vt switch
                    {
                        PIX_RESOURCE_VIEW_TYPE.PIX_RESOURCE_RENDER_TARGET_VIEW => "rtv",
                        PIX_RESOURCE_VIEW_TYPE.PIX_RESOURCE_DEPTH_STENCIL_VIEW => "dsv",
                        PIX_RESOURCE_VIEW_TYPE.PIX_RESOURCE_UNORDERED_ACCESS_VIEW => "uav",
                        _ => null,
                    };
                    if (kind == null) { otherViews++; continue; }
                    views.GetView(v, &viewIid, out object viewObj);
                    ulong? id = null;
                    if (viewObj is IPixD3D12ResourceView rv)
                    {
                        try { id = PixApiExtensionsGpuCaptureResources.GetD3D12Resource(rv) is { } r ? (ulong)r.GetApiObjectId() : null; }
                        catch (Exception ex) when (ex is COMException or InvalidCastException) { unresolvedViews++; }
                    }
                    outputs.Add(new JsonObject { ["kind"] = kind, ["apiObjectId"] = id });
                }
            }
            catch (COMException ce)
            {
                o["viewsError"] = $"0x{ce.HResult:X8}";
            }
            o["outputs"] = outputs;
            o["otherViews"] = otherViews;
        }
        return new JsonObject
        {
            ["queue"] = new JsonObject { ["id"] = queue.GetId(), ["eventCount"] = n },
            ["workItems"] = items,
            ["withProgram"] = withProgram,
            ["outputViewsWithUnknownResource"] = unresolvedViews,
        };
    }

    private static JsonArray MarkerPath(uint index, string[] names, uint[] parents, bool[] isMarker)
    {
        var path = new List<string>();
        for (uint p = parents[index]; p != None && p < names.Length; p = parents[p])
            if (isMarker[p]) path.Add(names[p]);
        path.Reverse();
        return new JsonArray(path.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
    }
}
