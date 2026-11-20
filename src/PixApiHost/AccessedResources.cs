using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G2.10: the resources the shaders of one work item actually accessed, including SM 6.6
/// descriptor-heap indexing and dynamically indexed tables (PIX's "Gather Accessed Resources").
/// Official PIX API: StartAnalysis → IPixGpuCaptureAnalysis::GatherAccessedResources (one
/// instrumented pass over the whole capture) → GetAccessedResources on the event's PIX-created
/// IPixResourceViewsAtEvent. The views PIX resolves statically (before the pass) are reported
/// next to the accessed ones, so a binding that only the pass reveals is visible as such.
/// </summary>
internal static class AccessedResources
{
    private const uint NoGpuId = 0xFFFFFFFF;

    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string name = e.Name.ToString();
        if (request["expectName"]?.GetValue<string>() is { } expected && expected != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expected}'.");
        if (e.GpuId == NoGpuId)
            throw new HostException("event.not_gpu_work", $"Event {index} '{name}' is not a GPU work item; accessed resources exist for draws, dispatches and other work items.");

        IPixProgramState state;
        try { state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e); }
        catch (COMException ex)
        {
            throw new HostException("state.unavailable", $"PIX has no program state for event {index} '{name}' (0x{ex.HResult:X8}).", new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }
        D3D12_PROGRAM_TYPE? programType;
        try { programType = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
        catch (COMException) { programType = null; }
        if (programType == null)
            throw new HostException("state.unavailable", $"No GPU program is bound at event {index} '{name}'.");
        var pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);

        var heaps = new SortedDictionary<ulong, JsonObject>();
        var staticViews = Views(PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline), heaps);

        using var session = AnalysisSession.Start(doc, request);
        var sw = Stopwatch.StartNew();
        try { session.Analysis.GatherAccessedResources(); }
        catch (COMException ex)
        {
            throw new HostException("api.call_failed", $"GatherAccessedResources failed (0x{ex.HResult:X8}): {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["analysis"] = session.Report.DeepClone() });
        }
        long gatherMs = sw.ElapsedMilliseconds;

        sw.Restart();
        var views = PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
        try { session.Analysis.GetAccessedResources(views); }
        catch (COMException ex)
        {
            throw new HostException("api.call_failed", $"GetAccessedResources failed (0x{ex.HResult:X8}): {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["analysis"] = session.Report.DeepClone() });
        }
        var accessedViews = Views(views, heaps);
        long readMs = sw.ElapsedMilliseconds;

        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId },
            ["programType"] = programType.ToString(),
            ["staticViews"] = staticViews,
            ["accessedViews"] = accessedViews,
            ["descriptorHeaps"] = new JsonArray(heaps.Values.Select(h => (JsonNode)h.DeepClone()).ToArray()),
            ["accessTimings"] = new JsonObject { ["gatherMs"] = gatherMs, ["readMs"] = readMs },
            ["analysis"] = report,
        };
    }

    private static unsafe JsonArray Views(IPixResourceViews views, SortedDictionary<ulong, JsonObject> heaps)
    {
        var arr = new JsonArray();
        uint n = views.GetCount();
        Guid viewIid = typeof(IPixResourceView).GUID, bindingIid = typeof(IPixResourceBinding).GUID, heapIid = typeof(IPixD3D12DescriptorHeapHeader).GUID;
        for (uint i = 0; i < n; i++)
        {
            PIX_RESOURCE_VIEW_TYPE type;
            views.GetType(i, &type);
            views.GetView(i, &viewIid, out object viewObj);
            var o = new JsonObject { ["slot"] = i, ["viewType"] = type.ToString() };
            if (viewObj is IPixD3D12ResourceView rv)
            {
                o["resource"] = ProgramState.Section(() =>
                {
                    var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource(rv);
                    return r == null ? null : new JsonObject { ["apiObjectId"] = (ulong)r.GetApiObjectId(), ["name"] = r.GetName().ToString() };
                });
            }
            var bindings = new JsonArray();
            if (viewObj is IPixResourceView view)
            {
                var list = PixApiExtensionsGpuCaptureResources.GetResourceBindings(view);
                uint m = list.GetCount();
                for (uint j = 0; j < m && j < 256; j++)
                {
                    PIX_RESOURCE_BINDING_TYPE bt;
                    list.GetViewType(j, &bt);
                    list.GetViewBinding(j, &bindingIid, out object b);
                    var bo = new JsonObject { ["bindingType"] = bt.ToString() };
                    object? heapObj = null;
                    if (b is IPixDynamicHeapResourceBinding dyn)
                    {
                        bo["kind"] = "dynamic-heap";
                        bo["stage"] = ProgramState.Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(dyn)?.ToString()));
                        bo["name"] = dyn.GetName().ToString();
                        bo["descriptorHeapIndex"] = dyn.GetDescriptorHeapIndex();
                        try { dyn.GetDescriptorHeap(&heapIid, out heapObj); }
                        catch (COMException ex) { bo["descriptorHeapError"] = $"0x{ex.HResult:X8}"; }
                    }
                    else if (b is IPixRootParameterResourceBinding rp)
                    {
                        bo["kind"] = "root-parameter";
                        bo["stage"] = ProgramState.Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(rp)?.ToString()));
                        bo["name"] = rp.GetName().ToString();
                        bo["rootParameterIndex"] = rp.GetRootParameterIndex();
                        bo["space"] = rp.GetSpace();
                        bo["register"] = rp.GetIndex();
                        bo["rangeIndex"] = ProgramState.Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetRangeIndex(rp)));
                        bo["descriptorHeapIndex"] = ProgramState.Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetDescriptorHeapIndex(rp)));
                        try { rp.GetDescriptorHeap(&heapIid, out heapObj); }
                        catch (COMException) { /* not a table parameter */ }
                    }
                    else if (b is IPixProgramResourceBinding pb)
                    {
                        bo["kind"] = "program";
                        bo["stage"] = ProgramState.Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(pb)?.ToString()));
                        bo["bindingIndex"] = pb.GetBindingIndex();
                    }
                    else bo["kind"] = "other";
                    if (heapObj is IPixD3D12DescriptorHeapHeader heap)
                    {
                        ulong id = (ulong)heap.GetApiObjectId();
                        bo["descriptorHeapApiObjectId"] = id;
                        if (!heaps.ContainsKey(id))
                        {
                            D3D12_DESCRIPTOR_HEAP_DESC desc;
                            heap.GetDescriptorHeapDesc_StructReturn(&desc);
                            heaps[id] = new JsonObject
                            {
                                ["apiObjectId"] = id,
                                ["name"] = heap.GetName().ToString(),
                                ["type"] = desc.Type.ToString(),
                                ["numDescriptors"] = desc.NumDescriptors,
                            };
                        }
                    }
                    bindings.Add(bo);
                }
            }
            o["bindings"] = bindings;
            arr.Add(o);
        }
        return arr;
    }
}
