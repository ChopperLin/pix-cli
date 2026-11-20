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

    /// <summary>
    /// Several (event, resource, subresource, before/after) reads in ONE analysis session: one
    /// StartAnalysis instead of one per read. Every read is validated (queue, event name, GPU work
    /// item, resource) before the analysis starts. A read PIX refuses (e.g. E_NOTIMPL format) is
    /// reported on its item; a device-removed / hung HRESULT stops the batch and fails the request.
    /// </summary>
    public static unsafe JsonObject GetBatch(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        var reads = request["reads"]?.AsArray() ?? throw new HostException("host.usage", "request.reads is required.");
        if (reads.Count == 0) throw new HostException("host.usage", "request.reads is empty.");
        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");

        var resources = PixApiExtensionsGpuCapture.GetD3D12Resources(doc);
        var wanted = new HashSet<ulong>(reads.Select(r => r!["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "Every read needs apiObjectId.")));
        var byId = new Dictionary<ulong, IPixD3D12Resource>();
        for (uint i = 0; i < resources.GetCount() && byId.Count < wanted.Count; i++)
        {
            var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource<IPixD3D12Resource>(resources, i);
            ulong id = (ulong)r.GetApiObjectId();
            if (wanted.Contains(id)) byId[id] = r;
        }

        var plan = new List<(uint Index, PIX_EVENT_INFO Event, string Name, ulong ResourceId, IPixD3D12Resource Res, D3D12_RESOURCE_DIMENSION Dim, uint Sub, bool Before, string OutPath)>();
        foreach (var rn in reads)
        {
            var r = rn!.AsObject();
            uint index = r["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "Every read needs index.");
            ulong resourceId = r["apiObjectId"]!.GetValue<ulong>();
            string outPath = r["outPath"]?.GetValue<string>() ?? throw new HostException("host.usage", "Every read needs outPath.");
            if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Index {index} is out of range.");
            var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
            string name = e.Name.ToString();
            if (r["expectName"]?.GetValue<string>() is { } expected && expected != name)
                throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expected}'.");
            if (e.GpuId == 0xFFFFFFFF)
                throw new HostException("event.not_gpu_work", $"Event {index} '{name}' is not a GPU work item.");
            if (!byId.TryGetValue(resourceId, out var res)) throw new HostException("resource.not_found", $"No resource with apiObjectId {resourceId}.");
            var descPtr = res.GetResourceDesc();
            var dim = descPtr.Type == PIX_RESOURCE_DESC_TYPE.PIX_RESOURCE_DESC_TYPE_DESC2 && descPtr.Anonymous.Desc2 != null
                ? descPtr.Anonymous.Desc2->Dimension : D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_UNKNOWN;
            plan.Add((index, e, name, resourceId, res, dim, r["subresource"]?.GetValue<uint>() ?? 0, r["beforeEvent"]?.GetValue<bool>() ?? false, outPath));
        }

        using var session = AnalysisSession.Start(doc, request);
        var items = new JsonArray();
        foreach (var p in plan)
        {
            var item = new JsonObject
            {
                ["event"] = new JsonObject { ["index"] = p.Index, ["name"] = p.Name, ["globalId"] = p.Event.GpuId },
                ["resource"] = new JsonObject { ["apiObjectId"] = p.ResourceId, ["name"] = p.Res.GetName().ToString(), ["dimension"] = p.Dim.ToString() },
                ["beforeEvent"] = p.Before,
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var e = p.Event;
            byte[] bytes;
            try
            {
                if (p.Dim == D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER)
                {
                    var bp = new PIX_GET_BUFFER_BYTES_PARAMETERS { BeforeEvent = p.Before };
                    Guid iid = typeof(IPixBlob).GUID;
                    session.Analysis.GetBufferBytesFromResource(p.Res, &e, &bp, &iid, out object o);
                    var blob = (IPixBlob)o;
                    bytes = Microsoft.PIX.Extension.PixApiExtensions.GetData(blob, blob.GetSizeBytes());
                    item["kind"] = "buffer";
                }
                else
                {
                    var tp = new PIX_GET_TEXTURE_BYTES_PARAMETERS { BeforeEvent = p.Before, SubresourceIndex = p.Sub, SampleIndex = 0 };
                    Guid iid = typeof(IPixTextureSubresource).GUID;
                    session.Analysis.GetTextureBytesFromResource(p.Res, &e, &tp, &iid, out object o);
                    var tex = (IPixTextureSubresource)o;
                    var info = tex.GetInfo();
                    var sub = tex.GetSubresource();
                    bytes = new byte[tex.GetSizeBytes()];
                    tex.GetData(bytes);
                    item["kind"] = "texture";
                    item["subresource"] = p.Sub;
                    item["textureFormat"] = info.TextureFormat.ToString();
                    item["footprint"] = new JsonObject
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
                if ((uint)ex.HResult is 0x887A0005 or 0x887A0006 or 0x887A0007)
                    throw new HostException("replay.device_removed", $"Read {items.Count} (event {p.Index}, resource {p.ResourceId}) failed (0x{ex.HResult:X8}): {ex.Message}; the batch stopped.",
                        new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["completedReads"] = items.Count, ["analysis"] = session.Report.DeepClone() });
                item["error"] = new JsonObject
                {
                    ["code"] = (uint)ex.HResult == 0x80004001 ? "resource.format_unsupported" : "api.call_failed",
                    ["hresult"] = $"0x{ex.HResult:X8}",
                    ["message"] = ex.Message,
                };
                item["readMs"] = sw.ElapsedMilliseconds;
                items.Add(item);
                continue;
            }
            File.WriteAllBytes(p.OutPath, bytes);
            item["artifact"] = new JsonObject
            {
                ["path"] = p.OutPath,
                ["bytes"] = bytes.LongLength,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            };
            item["readMs"] = sw.ElapsedMilliseconds;
            items.Add(item);
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject { ["items"] = items, ["analysis"] = report };
    }
}
