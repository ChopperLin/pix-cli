using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;
using Windows.Win32.Foundation;

namespace PixApiHost;

/// <summary>
/// IPixD3D12DescriptorHeap as documented in PixApiPipelineInterfaces.h (2610.28). PixApiCsExt does
/// not project it, so it is declared here with the header's GUID and vtable order; the struct
/// return uses the same hidden-pointer form CsWin32 uses for IPixD3D12Resource::GetResourceDesc.
/// </summary>
[ComImport]
[Guid("5C2BD258-758D-4D87-9FF5-13DCCAB9E68D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPixD3D12DescriptorHeapHeader : IPixD3D12ApiObject
{
    [PreserveSig] new PCWSTR GetName();
    [PreserveSig] new PIX_API_OBJECT_ID GetApiObjectId();
    [PreserveSig] new PIX_API_OBJECT_TYPE GetApiObjectType();
    [PreserveSig] unsafe D3D12_DESCRIPTOR_HEAP_DESC* GetDescriptorHeapDesc_StructReturn(D3D12_DESCRIPTOR_HEAP_DESC* retVal);
}

/// <summary>
/// G2.4 (official part): the descriptor heaps the views bound at one event come from, with each
/// heap's D3D12_DESCRIPTOR_HEAP_DESC and every binding's heap index. Static capture document (no
/// replay): GetProgramState → GetResourceViews → GetBindings → IPixRootParameterResourceBinding /
/// IPixDynamicHeapResourceBinding → GetDescriptorHeap. Bindings without a heap (root descriptors,
/// IA/OM views) are listed with descriptorHeap = null and the reason.
/// Observed on 2610.28 (fixture draw and dispatch): GetDescriptorHeapIndex is set for descriptor
/// table bindings, but GetDescriptorHeap answers 0x80070490 (not found) for every binding, both on
/// the static document and with a running analysis; the heap identity then comes from L2.
/// </summary>
internal static class DescriptorHeapBindings
{
    public static JsonObject Run(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        object queues = PixApiExtensionsGpuCapture.GetQueues(doc);
        if (queues is not IPixCollection c) throw new HostException("api.unexpected", "GetQueues returned " + queues.GetType().FullName);
        IPixGpuCaptureQueueInfo? queue = null;
        for (ulong i = 0; i < c.GetCount(); i++)
        {
            var q = PixApiExtensions.Get<IPixGpuCaptureQueueInfo>(c, i);
            if (q.GetId() == queueId) queue = q;
        }
        if (queue == null) throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU) throw new HostException("queue.unsupported", "Program state on the CPU timeline queue is not supported.");
        if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        return Get(doc, queue, index, request["expectName"]?.GetValue<string>());
    }

    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, IPixGpuCaptureQueueInfo queue, uint index, string? expectName)
    {
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string? name = e.Name.ToString();
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (expectName != null && expectName != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");

        IPixProgramState state;
        try { state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e); }
        catch (COMException ex)
        {
            throw new HostException("state.unavailable", $"PIX has no program state for event {index} '{name}' (0x{ex.HResult:X8}).");
        }
        D3D12_PROGRAM_TYPE? programType;
        try { programType = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
        catch (COMException) { programType = null; }
        if (programType == null)
            throw new HostException("state.unavailable", $"No GPU program is bound at event {index} '{name}'.");
        var pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);

        var heaps = new SortedDictionary<ulong, JsonObject>();
        var bindings = new JsonArray();
        var views = PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
        uint n = views.GetCount();
        Guid viewIid = typeof(IPixResourceView).GUID, bindingIid = typeof(IPixResourceBinding).GUID, heapIid = typeof(IPixD3D12DescriptorHeapHeader).GUID;
        for (uint i = 0; i < n; i++)
        {
            PIX_RESOURCE_VIEW_TYPE type;
            views.GetType(i, &type);
            views.GetView(i, &viewIid, out object viewObj);
            JsonObject? resource = null;
            if (viewObj is IPixD3D12ResourceView rv)
            {
                try
                {
                    var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource(rv);
                    if (r != null) resource = new JsonObject { ["apiObjectId"] = (ulong)r.GetApiObjectId(), ["name"] = r.GetName().ToString() };
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException) { resource = new JsonObject { ["error"] = ex.GetType().Name + ": " + ex.Message }; }
            }
            // Sampler description as the PIX API reports it, so the CLI can set it beside PIX's descriptor-heap view (U16).
            JsonNode? samplerDesc = null;
            if (viewObj is IPixSampler sampler && viewObj is not IPixStaticSampler)
                samplerDesc = ProgramState.Section(() => StructJson.From(PixApiExtensionsGpuCaptureResources.GetSamplerDesc(sampler)));
            if (viewObj is not IPixResourceView view) continue;
            var list = PixApiExtensionsGpuCaptureResources.GetResourceBindings(view);
            uint m = list.GetCount();
            for (uint j = 0; j < m; j++)
            {
                PIX_RESOURCE_BINDING_TYPE bt;
                list.GetViewType(j, &bt);
                list.GetViewBinding(j, &bindingIid, out object b);
                var o = new JsonObject
                {
                    ["slot"] = i,
                    ["viewType"] = type.ToString(),
                    ["resource"] = resource?.DeepClone(),
                    ["bindingType"] = bt.ToString(),
                };
                if (samplerDesc != null) o["samplerDesc"] = samplerDesc.DeepClone();
                object? heapObj = null;
                string? noHeap = null;
                if (b is IPixRootParameterResourceBinding rp)
                {
                    o["kind"] = "root-parameter";
                    o["stage"] = PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(rp)?.ToString();
                    o["rootParameterIndex"] = rp.GetRootParameterIndex();
                    o["space"] = rp.GetSpace();
                    o["register"] = rp.GetIndex();
                    o["rangeIndex"] = PixApiExtensionsGpuCaptureResources.GetRangeIndex(rp);
                    o["descriptorHeapIndex"] = PixApiExtensionsGpuCaptureResources.GetDescriptorHeapIndex(rp);
                    try { rp.GetDescriptorHeap(&heapIid, out heapObj); }
                    catch (COMException ex) { noHeap = $"GetDescriptorHeap failed (0x{ex.HResult:X8})"; }
                }
                else if (b is IPixDynamicHeapResourceBinding dyn)
                {
                    o["kind"] = "dynamic-heap";
                    o["stage"] = PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(dyn)?.ToString();
                    o["name"] = dyn.GetName().ToString();
                    o["descriptorHeapIndex"] = dyn.GetDescriptorHeapIndex();
                    try { dyn.GetDescriptorHeap(&heapIid, out heapObj); }
                    catch (COMException ex) { noHeap = $"GetDescriptorHeap failed (0x{ex.HResult:X8})"; }
                }
                else
                {
                    o["kind"] = b is IPixProgramResourceBinding ? "program" : "other";
                    noHeap = "binding kind carries no descriptor heap";
                }

                if (heapObj is IPixD3D12DescriptorHeapHeader heap)
                {
                    ulong id = (ulong)heap.GetApiObjectId();
                    o["descriptorHeapApiObjectId"] = id;
                    if (!heaps.ContainsKey(id))
                    {
                        D3D12_DESCRIPTOR_HEAP_DESC desc;
                        heap.GetDescriptorHeapDesc_StructReturn(&desc);
                        heaps[id] = new JsonObject
                        {
                            ["apiObjectId"] = id,
                            ["name"] = heap.GetName().ToString(),
                            ["apiObjectType"] = heap.GetApiObjectType().ToString(),
                            ["desc"] = new JsonObject
                            {
                                ["Type"] = desc.Type.ToString(),
                                ["NumDescriptors"] = desc.NumDescriptors,
                                ["Flags"] = desc.Flags.ToString(),
                                ["NodeMask"] = desc.NodeMask,
                            },
                        };
                    }
                }
                else
                {
                    o["descriptorHeapApiObjectId"] = null;
                    o["noDescriptorHeap"] = noHeap ?? (heapObj == null ? "GetDescriptorHeap returned no object" : "returned object is not IPixD3D12DescriptorHeap");
                }
                bindings.Add(o);
            }
        }
        return new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId },
            ["programType"] = programType.ToString(),
            ["descriptorHeaps"] = new JsonArray(heaps.Values.Cast<JsonNode>().ToArray()),
            ["bindings"] = bindings,
        };
    }
}
