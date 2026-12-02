using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G2.1/G2.2/G2.3/G2.6: program state at one event from the capture document (static, no replay):
/// pipeline state object and its description, global root signature, shaders, and the resource
/// views PIX resolves as bound at that event with their binding locations.
/// Each section fails independently: a failing getter becomes {"error": ...}, never a guess.
/// </summary>
internal static class ProgramState
{
    public static JsonObject At(IPixGpuCaptureDocument doc, IPixGpuCaptureQueueInfo queue, uint index, string? expectName)
    {
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string? name = e.Name.ToString();
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (expectName != null && expectName != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");

        var result = new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId },
        };

        IPixProgramState state;
        try { state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e); }
        catch (COMException ex)
        {
            throw new HostException("state.unavailable", $"PIX has no program state for event {index} '{name}' (0x{ex.HResult:X8}).",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }

        D3D12_PROGRAM_TYPE? programType;
        try { programType = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
        catch (COMException) { programType = null; }
        if (programType == null)
            throw new HostException("state.unavailable", $"No GPU program is bound at event {index} '{name}' (markers and queue-level calls carry no program state).");
        result["programType"] = programType.ToString();
        IPixGenericPipeline pipeline;
        try { pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state); }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            throw new HostException("state.unavailable", $"PIX reports program type {programType} at event {index} but no generic pipeline: {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }

        result["pipelineType"] = Section(() => JsonValue.Create(PixApiExtensionsGpuCaptureResources.GetPipelineType(pipeline).ToString()));
        result["pipelineState"] = Section(() => PipelineState(pipeline));
        result["rootSignature"] = Section(() => RootSignature(PixApiExtensionsGpuCaptureResources.GetGlobalRootSignature(pipeline)));
        result["shaders"] = Section(() => Shaders(pipeline));
        result["resourceViews"] = Section(() => ResourceViews(pipeline));
        return result;
    }

    internal static JsonNode? Section(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new JsonObject { ["error"] = ex.GetType().Name + ": " + ex.Message, ["hresult"] = $"0x{ex.HResult:X8}" };
        }
    }

    private static JsonNode PipelineState(IPixGenericPipeline pipeline)
    {
        var pso = PixApiExtensionsGpuCaptureResources.GetPipelineState<IPixPipelineState>(pipeline);
        var o = new JsonObject
        {
            ["apiObjectId"] = (ulong)pso.GetApiObjectId(),
            ["name"] = pso.GetName().ToString(),
            ["originalDescType"] = pso.GetOriginalDescType().ToString(),
        };
        string type = o["originalDescType"]!.GetValue<string>();
        if (type.Contains("GRAPHICS", StringComparison.Ordinal))
            o["graphics"] = Graphics(PixApiExtensionsGpuCaptureResources.GetGraphicsPipelineStateDesc(pso));
        else if (type.Contains("COMPUTE", StringComparison.Ordinal))
            o["compute"] = StructJson.From(PixApiExtensionsGpuCaptureResources.GetComputePipelineStateDesc(pso));
        return o;
    }

    private static unsafe JsonNode Graphics(D3D12_GRAPHICS_PIPELINE_STATE_DESC d)
    {
        var o = (JsonObject)StructJson.From(d)!;
        var elements = new JsonArray();
        for (uint i = 0; i < d.InputLayout.NumElements && d.InputLayout.pInputElementDescs != null; i++)
        {
            var el = d.InputLayout.pInputElementDescs[i];
            var j = (JsonObject)StructJson.From(el)!;
            j["SemanticName"] = el.SemanticName.ToString();
            elements.Add(j);
        }
        o["InputLayout"] = new JsonObject { ["NumElements"] = d.InputLayout.NumElements, ["elements"] = elements };
        // Shader bytecode blobs and the root signature pointer are process-local; shaders and the
        // root signature are reported in their own sections.
        foreach (var k in new[] { "VS", "PS", "DS", "HS", "GS", "CachedPSO", "StreamOutput" })
            if (o[k] is JsonObject b && b.Count == 0 || o[k] is JsonObject { Count: <= 1 }) o.Remove(k);
        return o;
    }

    internal static JsonNode RootSignature(IPixRootSignature rs)
    {
        var o = new JsonObject
        {
            ["apiObjectId"] = (ulong)rs.GetApiObjectId(),
            ["name"] = rs.GetName().ToString(),
        };
        var desc = PixApiExtensionsGpuCaptureResources.GetVersionedDesc(rs);
        o["version"] = desc.Version.ToString();
        // Version 1.0 and 1.1 descriptors have different parameter layouts; use the matching getter.
        System.Collections.IEnumerable parameters = desc.Version == D3D_ROOT_SIGNATURE_VERSION.D3D_ROOT_SIGNATURE_VERSION_1_0
            ? PixApiExtensionsGpuCaptureResources.GetRootParameters(desc)
            : PixApiExtensionsGpuCaptureResources.GetRootParameters1(desc);
        var arr = (JsonArray)StructJson.From(parameters)!;
        for (int i = 0; i < arr.Count; i++) if (arr[i] is JsonObject p) p.Insert(0, "index", i);
        o["parameters"] = arr;
        return o;
    }

    internal static JsonNode Shaders(IPixGenericPipeline pipeline)
    {
        var shaders = PixApiExtensionsGpuCaptureResources.GetShaders(pipeline);
        var arr = new JsonArray();
        ulong n = shaders.GetCount();
        for (ulong i = 0; i < n; i++)
        {
            var s = PixApiExtensions.Get<IPixShader>(shaders, i);
            arr.Add(new JsonObject
            {
                ["shaderId"] = Convert.ToUInt64(s.GetId()),
                ["stage"] = s.GetStage().ToString(),
                ["entryPoint"] = s.GetEntryPoint().ToString(),
                ["target"] = s.GetTarget().ToString(),
                ["sizeBytes"] = s.GetSize(),
                ["hash"] = Convert.ToHexString(Microsoft.PIX.Extension.Shaders.PixApiExtensionsShaders.GetHash(s)),
            });
        }
        return arr;
    }

    private static unsafe JsonNode ResourceViews(IPixGenericPipeline pipeline)
    {
        var views = PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
        var arr = new JsonArray();
        uint n = views.GetCount();
        Guid viewIid = typeof(IPixResourceView).GUID;
        for (uint i = 0; i < n; i++)
        {
            PIX_RESOURCE_VIEW_TYPE type;
            views.GetType(i, &type);
            views.GetView(i, &viewIid, out object viewObj);
            var o = new JsonObject { ["slot"] = i, ["viewType"] = type.ToString() };
            o["desc"] = Section(() => ViewDesc(viewObj));
            if (viewObj is IPixD3D12ResourceView rv)
            {
                o["resource"] = Section(() => Backing(rv));
                if (BufferLocationOffset(viewObj) is ulong off) o["bufferLocationOffset"] = off;
            }
            if (viewObj is IPixResourceView view)
                o["bindings"] = Section(() => Bindings(view));
            arr.Add(o);
        }
        return arr;
    }

    /// <summary>
    /// U5: the object behind a view. A root CBV / SRV / UAV whose GPU virtual address lies in an
    /// ID3D12Heap (no resource of its own) makes GetD3D12Resource hand back the heap, so the
    /// IPixD3D12Resource cast threw InvalidCastException (DLSSRR-ON Dispatch 2823 root CBV 1:
    /// SetComputeRootConstantBufferView BufferLocation = heap obj#520 + 33,065,984). Asking for the
    /// common IPixD3D12ApiObject interface returns either; a heap is reported as heap-backed with its id.
    /// </summary>
    internal static unsafe JsonObject? Backing(IPixD3D12ResourceView rv)
    {
        Guid iid = typeof(IPixD3D12ApiObject).GUID;
        rv.GetD3D12Resource(&iid, out object obj);
        return BackingObject(obj);
    }

    internal static JsonObject? BackingObject(object? obj) => obj switch
    {
        null => null,
        IPixD3D12Resource r => new JsonObject { ["apiObjectId"] = (ulong)r.GetApiObjectId(), ["name"] = r.GetName().ToString(), ["kind"] = "resource" },
        IPixD3D12Heap h => new JsonObject
        {
            ["apiObjectId"] = (ulong)h.GetApiObjectId(), ["name"] = h.GetName().ToString(), ["kind"] = "heap",
            ["heapBacked"] = true,
            ["note"] = "The GPU virtual address lies in a heap, not in a resource of its own (PIX returned the ID3D12Heap); the offset into the heap is the view's bufferLocationOffset (views) or the DispatchRays start address (shader tables).",
        },
        IPixD3D12ApiObject a => new JsonObject { ["apiObjectId"] = (ulong)a.GetApiObjectId(), ["name"] = a.GetName().ToString(), ["kind"] = "api-object" },
        _ => new JsonObject { ["kind"] = "unknown", ["note"] = "PIX returned an object that is no D3D12 API object." },
    };

    /// <summary>GetBufferLocationOffset of the view kinds that have it (bytes from the start of the backing buffer or heap).</summary>
    internal static ulong? BufferLocationOffset(object view)
    {
        try
        {
            return view switch
            {
                IPixConstantBufferView c => c.GetBufferLocationOffset(),
                IPixBufferResourceView b => b.GetBufferLocationOffset(),
                IPixVertexBufferView v => v.GetBufferLocationOffset(),
                IPixIndexBufferView ix => ix.GetBufferLocationOffset(),
                _ => null,
            };
        }
        catch (COMException) { return null; }
    }

    private static JsonNode? ViewDesc(object view) => view switch
    {
        IPixRenderTargetView rtv => StructJson.SelectViewUnion(StructJson.From(PixApiExtensionsGpuCaptureResources.GetRenderTargetViewDesc(rtv))),
        IPixDepthStencilView dsv => StructJson.SelectViewUnion(StructJson.From(PixApiExtensionsGpuCaptureResources.GetDepthStencilViewDesc(dsv))),
        IPixShaderResourceView srv => StructJson.SelectViewUnion(StructJson.From(PixApiExtensionsGpuCaptureResources.GetShaderResourceViewDesc(srv))),
        IPixUnorderedAccessView uav => StructJson.SelectViewUnion(StructJson.From(PixApiExtensionsGpuCaptureResources.GetUnorderedAccessViewDesc(uav))),
        IPixConstantBufferView cbv => StructJson.From(PixApiExtensionsGpuCaptureResources.GetConstantBufferViewDesc(cbv)),
        IPixVertexBufferView vbv => StructJson.From(PixApiExtensionsGpuCaptureResources.GetVertexBufferViewDesc(vbv)),
        IPixIndexBufferView ibv => StructJson.From(PixApiExtensionsGpuCaptureResources.GetIndexBufferViewDesc(ibv)),
        IPixStaticSampler ss => StructJson.From(PixApiExtensionsGpuCaptureResources.GetSamplerDesc(ss)),
        IPixSampler s => StructJson.From(PixApiExtensionsGpuCaptureResources.GetSamplerDesc(s)),
        IPixRootConstants rc => RootConstants(rc),
        _ => null,
    };

    private static JsonNode RootConstants(IPixRootConstants rc)
    {
        var desc = PixApiExtensionsGpuCaptureResources.GetRootConstantsDesc(rc);
        var o = (JsonObject)StructJson.From(desc)!;
        var values = new JsonArray();
        for (uint i = 0; i < desc.Num32BitValues && i < 64; i++)
        {
            uint v = 0;
            try
            {
                rc.GetValue(i, ref v);
                values.Add(v);
            }
            catch (ArgumentException)
            {
                // Observed on 2610.28 (static document): E_INVALIDARG for every index.
                values.Add(new JsonObject { ["error"] = "E_INVALIDARG from IPixRootConstants::GetValue" });
            }
        }
        o["values"] = values;
        return o;
    }

    internal static unsafe JsonNode Bindings(IPixResourceView view)
    {
        var bindings = PixApiExtensionsGpuCaptureResources.GetResourceBindings(view);
        var arr = new JsonArray();
        uint n = bindings.GetCount();
        Guid iid = typeof(IPixResourceBinding).GUID;
        for (uint i = 0; i < n && i < 64; i++)
        {
            PIX_RESOURCE_BINDING_TYPE bt;
            bindings.GetViewType(i, &bt);
            bindings.GetViewBinding(i, &iid, out object b);
            var o = new JsonObject { ["bindingType"] = bt.ToString() };
            if (b is IPixRootParameterResourceBinding rp)
            {
                o["stage"] = PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(rp)?.ToString();
                o["name"] = rp.GetName().ToString();
                o["rootParameterIndex"] = rp.GetRootParameterIndex();
                o["space"] = rp.GetSpace();
                o["register"] = rp.GetIndex();
                o["rangeIndex"] = PixApiExtensionsGpuCaptureResources.GetRangeIndex(rp);
                o["descriptorHeapIndex"] = PixApiExtensionsGpuCaptureResources.GetDescriptorHeapIndex(rp);
            }
            else if (b is IPixProgramResourceBinding pb)
            {
                o["stage"] = PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(pb)?.ToString();
                o["bindingIndex"] = pb.GetBindingIndex();
            }
            arr.Add(o);
        }
        return arr;
    }
}
