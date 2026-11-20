using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G3.3 / G3.4: raw bytes of one resource at one event from a replay. Textures: one subresource
/// with its placed footprint (row pitch, rows). Buffers: the whole buffer. Bytes are written to
/// the caller-provided path in its run directory; the response carries layout, size and SHA-256.
/// </summary>
internal static class ResourceBytes
{
    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        ulong resourceId = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        string outPath = request["outPath"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.outPath is required.");
        uint subresource = request["subresource"]?.GetValue<uint>() ?? 0;
        bool before = request["beforeEvent"]?.GetValue<bool>() ?? false;

        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string name = e.Name.ToString();
        if (request["expectName"]?.GetValue<string>() is { } expected && expected != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expected}'.");
        if (e.GpuId == 0xFFFFFFFF)
            throw new HostException("event.not_gpu_work", $"Event {index} '{name}' is not a GPU work item; resource contents are read at draws, dispatches, copies, clears and barriers.");

        var resources = PixApiExtensionsGpuCapture.GetD3D12Resources(doc);
        IPixD3D12Resource? res = null;
        for (uint i = 0; i < resources.GetCount(); i++)
        {
            var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource<IPixD3D12Resource>(resources, i);
            if ((ulong)r.GetApiObjectId() == resourceId) { res = r; break; }
        }
        if (res == null) throw new HostException("resource.not_found", $"No resource with apiObjectId {resourceId}.");
        var descPtr = res.GetResourceDesc();
        var dimension = descPtr.Type == PIX_RESOURCE_DESC_TYPE.PIX_RESOURCE_DESC_TYPE_DESC2 && descPtr.Anonymous.Desc2 != null
            ? descPtr.Anonymous.Desc2->Dimension : D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_UNKNOWN;

        using var session = AnalysisSession.Start(doc, request);
        var result = new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId },
            ["resource"] = new JsonObject { ["apiObjectId"] = resourceId, ["name"] = res.GetName().ToString(), ["dimension"] = dimension.ToString() },
            ["beforeEvent"] = before,
        };

        // Whole-texture read (G7.3 DDS export): every listed subresource in this one session, one file each.
        if (request["subresources"] is JsonArray subList && dimension != D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER)
        {
            var items = new JsonArray();
            foreach (var sn in subList)
            {
                uint sub = sn!.GetValue<uint>();
                var p = new PIX_GET_TEXTURE_BYTES_PARAMETERS { BeforeEvent = before, SubresourceIndex = sub, SampleIndex = 0 };
                Guid iid = typeof(IPixTextureSubresource).GUID;
                try
                {
                    session.Analysis.GetTextureBytesFromResource(res, &e, &p, &iid, out object o);
                    var tex = (IPixTextureSubresource)o;
                    var info = tex.GetInfo();
                    var fp = tex.GetSubresource();
                    var data = new byte[tex.GetSizeBytes()];
                    tex.GetData(data);
                    string path = $"{outPath}.sub{sub}.bin";
                    File.WriteAllBytes(path, data);
                    items.Add(new JsonObject
                    {
                        ["subresource"] = sub,
                        ["textureFormat"] = info.TextureFormat.ToString(),
                        ["footprint"] = new JsonObject
                        {
                            ["format"] = fp.PlacedSubresourceFootprint.Footprint.Format.ToString(),
                            ["width"] = fp.PlacedSubresourceFootprint.Footprint.Width,
                            ["height"] = fp.PlacedSubresourceFootprint.Footprint.Height,
                            ["depth"] = fp.PlacedSubresourceFootprint.Footprint.Depth,
                            ["rowPitch"] = fp.PlacedSubresourceFootprint.Footprint.RowPitch,
                            ["rowSizeInBytes"] = fp.RowSizeInBytes,
                            ["numRows"] = fp.NumRows,
                        },
                        ["artifact"] = new JsonObject { ["path"] = path, ["bytes"] = data.LongLength, ["sha256"] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() },
                    });
                }
                catch (COMException ex)
                {
                    string code = (uint)ex.HResult == 0x80004001 ? "resource.format_unsupported" : "api.call_failed";
                    throw new HostException(code, $"Reading subresource {sub} failed (0x{ex.HResult:X8}): {ex.Message}",
                        new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["subresource"] = sub, ["analysis"] = session.Report.DeepClone() });
                }
            }
            result["kind"] = "texture";
            if (descPtr.Type == PIX_RESOURCE_DESC_TYPE.PIX_RESOURCE_DESC_TYPE_DESC2 && descPtr.Anonymous.Desc2 != null)
            {
                var d2 = descPtr.Anonymous.Desc2;
                result["desc"] = new JsonObject
                {
                    ["dimension"] = d2->Dimension.ToString(),
                    ["width"] = d2->Width,
                    ["height"] = d2->Height,
                    ["depthOrArraySize"] = d2->DepthOrArraySize,
                    ["mipLevels"] = d2->MipLevels,
                    ["format"] = d2->Format.ToString(),
                    ["formatValue"] = (int)d2->Format,
                };
            }
            result["subresources"] = items;
            var rep = (JsonObject)session.Report.DeepClone();
            rep["notifications"] = session.Sink.ToJson();
            result["analysis"] = rep;
            return result;
        }

        byte[] bytes;
        try
        {
            if (dimension == D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER)
            {
                var p = new PIX_GET_BUFFER_BYTES_PARAMETERS { BeforeEvent = before };
                Guid iid = typeof(IPixBlob).GUID;
                session.Analysis.GetBufferBytesFromResource(res, &e, &p, &iid, out object o);
                var blob = (IPixBlob)o;
                bytes = Microsoft.PIX.Extension.PixApiExtensions.GetData(blob, blob.GetSizeBytes());
                result["kind"] = "buffer";
            }
            else
            {
                var p = new PIX_GET_TEXTURE_BYTES_PARAMETERS { BeforeEvent = before, SubresourceIndex = subresource, SampleIndex = 0 };
                Guid iid = typeof(IPixTextureSubresource).GUID;
                session.Analysis.GetTextureBytesFromResource(res, &e, &p, &iid, out object o);
                var tex = (IPixTextureSubresource)o;
                var info = tex.GetInfo();
                var sub = tex.GetSubresource();
                bytes = new byte[tex.GetSizeBytes()];
                tex.GetData(bytes);
                result["kind"] = "texture";
                result["subresource"] = subresource;
                result["textureFormat"] = info.TextureFormat.ToString();
                result["footprint"] = new JsonObject
                {
                    ["format"] = sub.PlacedSubresourceFootprint.Footprint.Format.ToString(),
                    ["width"] = sub.PlacedSubresourceFootprint.Footprint.Width,
                    ["height"] = sub.PlacedSubresourceFootprint.Footprint.Height,
                    ["depth"] = sub.PlacedSubresourceFootprint.Footprint.Depth,
                    ["rowPitch"] = sub.PlacedSubresourceFootprint.Footprint.RowPitch,
                    ["offset"] = sub.PlacedSubresourceFootprint.Offset,
                    ["rowSizeInBytes"] = sub.RowSizeInBytes,
                    ["numRows"] = sub.NumRows,
                    ["subresourceSizeInBytes"] = sub.SubresourceSizeInBytes,
                };
            }
        }
        catch (COMException ex)
        {
            string code = (uint)ex.HResult == 0x80004001 ? "resource.format_unsupported" : "api.call_failed";
            throw new HostException(code, $"Reading {dimension} bytes failed (0x{ex.HResult:X8}): {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["analysis"] = session.Report.DeepClone() });
        }

        File.WriteAllBytes(outPath, bytes);
        result["artifact"] = new JsonObject
        {
            ["path"] = outPath,
            ["bytes"] = bytes.LongLength,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        };
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        result["analysis"] = report;
        return result;
    }
}
