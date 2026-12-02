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
        var ancestors = new Dictionary<uint, (uint Parent, string? Marker)>();
        JsonArray PathFor(uint parent, uint child)
        {
            var path = new List<string>();
            while (parent != None)
            {
                if (parent >= child) throw new HostException("api.inconsistent", $"Invalid parent {parent} for event {child}.");
                if (!ancestors.TryGetValue(parent, out var node))
                {
                    var ancestor = PixApiExtensionsGpuCapture.GetEvent(queue, parent);
                    node = (ancestor.ParentIndex, string.IsNullOrEmpty(ancestor.ApiCallData.ToString()) ? ancestor.Name.ToString() : null);
                    ancestors[parent] = node;
                }
                if (node.Marker != null) path.Add(node.Marker);
                child = parent;
                parent = node.Parent;
            }
            path.Reverse();
            return new JsonArray(path.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        }
        var indices = request["indices"]?.AsArray() ?? throw new HostException("host.usage", "Work item indices required.");
        var items = new JsonArray();
        bool includeShaders = request["includeShaders"]?.GetValue<bool>() == true;
        var shaderSets = new Dictionary<ulong, JsonNode?>();
        int withProgram = 0, unresolvedViews = 0;
        Guid viewIid = typeof(IPixResourceView).GUID;
        foreach (var index in indices)
        {
            uint i = index!.GetValue<uint>();
            if (i >= n) throw new HostException("event.not_found", $"No event at index {i}.");
            var e = PixApiExtensionsGpuCapture.GetEvent(queue, i);
            if (e.Index != i) throw new HostException("api.inconsistent", $"GetEvent({i}) returned Index {e.Index}.");
            if (e.GpuId == None) continue;

            var o = new JsonObject
            {
                ["index"] = i,
                ["globalId"] = e.GpuId,
                ["name"] = e.Name.ToString(),
                ["commandListId"] = e.CommandListId,
                ["markerPath"] = PathFor(e.ParentIndex, i),
            };
            items.Add(o);
            IPixGenericPipeline pipeline;
            try
            {
                var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e);
                if (PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state) is not { } type)
                {
                    o["programState"] = null;
                    o["viewStatus"] = "absent_program";
                    o["programStateReason"] = "no GPU program bound";
                    continue;
                }
                o["programType"] = type.ToString();
                pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or NullReferenceException)
            {
                o["programState"] = null;
                o["viewStatus"] = "unavailable";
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
            if (includeShaders)
            {
                if (o["pipelineState"]?["apiObjectId"] is JsonValue value)
                {
                    ulong id = value.GetValue<ulong>();
                    if (!shaderSets.TryGetValue(id, out var shaders))
                        shaderSets[id] = shaders = ProgramState.Section(() => ProgramState.Shaders(pipeline));
                    o["shaders"] = shaders?.DeepClone();
                }
                else o["shaders"] = ProgramState.Section(() => ProgramState.Shaders(pipeline));
                continue;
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
                        catch (Exception ex) when (ex is COMException or InvalidCastException) { }
                    }
                    if (id == null) unresolvedViews++;
                    outputs.Add(new JsonObject { ["kind"] = kind, ["apiObjectId"] = id });
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or NullReferenceException)
            {
                o["viewsError"] = ex is COMException ce ? $"0x{ce.HResult:X8}" : ex.GetType().Name;
                o["viewStatus"] = "unavailable";
                continue;
            }
            o["viewStatus"] = "available";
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

}
