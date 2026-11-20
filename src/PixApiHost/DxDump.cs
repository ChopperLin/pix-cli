using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.DxDumpFile;

namespace PixApiHost;

/// <summary>
/// D1-D10: the DirectX dump (.dxdmp) document through the official PIX API
/// (IPixFactory::OpenDxDumpFileDocument → IPixDxDumpFileDocument). Static read: no replay, no
/// analysis. pix-cli's product atoms read the same dump through DxDmp.exe; this request is the
/// independent oracle for the facts both expose (bucket, error code, counts, names) and reports,
/// per section, whether the API call returned a collection or failed (the API's own presence signal).
/// </summary>
internal static class DxDump
{
    public static JsonObject Get(string path, JsonObject request)
    {
        int maxItems = request["maxItems"]?.GetValue<int>() ?? 500;
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        IPixDxDumpFileDocument doc;
        try { doc = PixApiExtensionsDxDumpFile.OpenDxDumpFileDocument(factory, path, null!, null!, null!); }
        catch (COMException ex)
        {
            throw new HostException("capture.invalid", $"OpenDxDumpFileDocument failed: {ex.Message}", new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }
        long openMs = sw.ElapsedMilliseconds;

        var o = new JsonObject
        {
            ["openMs"] = openMs,
            ["version"] = doc.GetVersion(),
            ["guid"] = Try(() => PixApiExtensionsDxDumpFile.GetGuid(doc).ToString()),
            ["deviceErrorCode"] = doc.GetDeviceErrorCode().ToString(),
            ["creationTimeUtc"] = Try(() => FileTime(doc.GetCreationTime())),
            ["uploadedToWatson"] = (bool)doc.WasUploadedToWatson(),
            ["liveDebuggingDone"] = (bool)doc.WasLiveDebuggingDone(),
            ["errorBucket"] = Try(() => PixApiExtensionsDxDumpFile.GetErrorBucket(doc)),
            ["documentationLink"] = Try(() => doc.GetDocumentationLink().ToString()),
            ["briefSummary"] = Try(() => PixApiExtensionsDxDumpFile.GetBriefSummary(doc).GetString().ToString()),
            ["detailedSummary"] = Try(() => PixApiExtensionsDxDumpFile.GetDetailedSummary(doc).GetString().ToString()),
            ["gpuStatus"] = Try(() => doc.GetGpuStatus().ToString()),
            ["application"] = Try(() => Application(doc.GetApplicationDescription())),
            ["adapter"] = Try(() => Adapter(doc.GetAdapterInfo())),
            ["os"] = Try(() => StructJson.From(doc.GetOsInfo())),
            ["memory"] = Try(() => StructJson.From(doc.GetSystemMemoryInfo())),
            ["cpu"] = Try(() => StructJson.From(doc.GetCpuInfo())),
            ["cpuPackages"] = Try(() =>
            {
                var a = new JsonArray();
                uint n = doc.GetCpuPackageCount();
                for (uint i = 0; i < n; i++) a.Add(StructJson.From(PixApiExtensionsDxDumpFile.GetCpuPackageInfo(doc, i)));
                return a;
            }),
            ["deviceConfig"] = Try(() => StructJson.From(doc.GetDeviceConfigDesc())),
            ["featureData"] = Try(() => StructJson.From(doc.GetFeatureData())),
            ["driverOptions"] = Try(() => JsonValue.Create(doc.GetConfiguration().ToString())),
            ["driverOptionsRaw"] = Try(() => JsonValue.Create((uint)doc.GetConfiguration())),
            ["dred"] = Dred(doc),
        };

        var sections = new JsonObject
        {
            ["queues"] = Section<IPixPostmortemQueueInfo>(() => PixApiExtensionsDxDumpFile.GetQueues(doc), maxItems, q => Queue(q, maxItems)),
            ["pageFaults"] = Section<IPixPostmortemPageFault>(() => PixApiExtensionsDxDumpFile.GetPageFaults(doc), maxItems, PageFault),
            ["resources"] = Section<IPixPostmortemD3D12Resource>(() => PixApiExtensionsDxDumpFile.GetResources(doc), maxItems, r => Resource(r, maxItems)),
            ["apiObjects"] = Section<IPixD3D12ApiObject>(() => (IPixCollection)PixApiExtensionsDxDumpFile.GetApiObjects(doc), maxItems, obj =>
            {
                return new JsonObject { ["apiObjectId"] = (ulong)obj.GetApiObjectId(), ["name"] = obj.GetName().ToString(), ["type"] = obj.GetApiObjectType().ToString() };
            }),
            ["gpuStateTables"] = Section<IPixGpuStateTable>(() => PixApiExtensionsDxDumpFile.GetGpuStateTables(doc), maxItems, table =>
            {
                return new JsonObject
                {
                    ["id"] = table.GetId(),
                    ["name"] = table.GetName().ToString(),
                    ["columnCount"] = table.GetColumnCount(),
                    ["rowCount"] = Try(() => JsonValue.Create(PixApiExtensionsDxDumpFile.GetRows(table).GetCount())),
                };
            }),
            ["applicationBlobs"] = Section<IPixApplicationBlob>(() => PixApiExtensionsDxDumpFile.GetApplicationBlobs(doc), maxItems, blob =>
            {
                return new JsonObject { ["sizeBytes"] = blob.GetSizeBytes(), ["metadata"] = blob.GetMetadata() };
            }),
            ["journal"] = Section<IPixD3DJournalEntry>(() => PixApiExtensionsDxDumpFile.GetD3DJournalEntries(doc), maxItems, e =>
            {
                return new JsonObject { ["code"] = $"0x{e.GetCode():X8}", ["threadId"] = e.GetThreadID(), ["tickCount"] = e.GetTickCount(), ["message"] = e.GetErrorMessage().ToString() };
            }),
            ["shaderDebuggingData"] = ShaderData(doc),
        };
        o["sections"] = sections;
        return o;
    }

    /// <summary>A section: the API returned a collection (count + first items) or the call failed (HRESULT).</summary>
    private static JsonObject Section<T>(Func<IPixCollection> get, int maxItems, Func<T, JsonNode> item) where T : class
    {
        IPixCollection c;
        try { c = get(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or NullReferenceException)
        {
            return new JsonObject { ["call"] = "failed", ["error"] = Error(ex) };
        }
        if (c == null) return new JsonObject { ["call"] = "null" };
        ulong n = c.GetCount();
        var items = new JsonArray();
        for (ulong i = 0; i < n && i < (ulong)maxItems; i++)
        {
            try { items.Add(item(PixApiExtensions.Get<T>(c, i))); }
            catch (Exception ex) when (ex is COMException or InvalidCastException) { items.Add(new JsonObject { ["index"] = i, ["error"] = Error(ex) }); }
        }
        return new JsonObject { ["call"] = "ok", ["count"] = n, ["items"] = items };
    }

    private static JsonObject Queue(IPixPostmortemQueueInfo q, int maxItems)
    {
        var hw = new JsonArray();
        uint n = q.GetHardwareStatusCount();
        for (uint i = 0; i < n; i++)
        {
            var s = PixApiExtensionsDxDumpFile.GetHardwareStatus(q, i);
            hw.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["name"] = s.Name.ToString(),
                ["description"] = s.Description.ToString(),
                ["severity"] = s.SeverityLevel.ToString(),
                ["value"] = DrPix.Value(s.Value),
            });
        }
        return new JsonObject
        {
            ["id"] = q.GetId(),
            ["name"] = q.GetName().ToString(),
            ["type"] = q.GetType().ToString(),
            ["status"] = q.GetStatus().ToString(),
            ["hardwareStatuses"] = hw,
            ["events"] = Section<IPixPostmortemEvent>(() => PixApiExtensionsDxDumpFile.GetEvents(q), maxItems, Event),
        };
    }

    private static JsonObject Event(IPixPostmortemEvent e)
    {
        var o = new JsonObject
        {
            ["id"] = Try(() => StructJson.From(e.GetId())),
            ["type"] = e.GetType().ToString(),
            ["status"] = e.GetStatus().ToString(),
            ["isGpuWork"] = (bool)e.IsGpuWork(),
        };
        o["name"] = e switch
        {
            IPixPostmortemD3D12ApiEvent api => api.GetName().ToString(),
            IPixPostmortemDriverEvent drv => drv.GetName().ToString(),
            IPixPostmortemPixMarker pix => pix.GetName().ToString(),
            _ => null,
        };
        return o;
    }

    private static JsonObject PageFault(IPixPostmortemPageFault f) => new()
    {
        ["id"] = f.GetId(),
        ["gpuVirtualAddress"] = f.GetGpuVirtualAddress(),
        ["type"] = f.GetType().ToString(),
        ["accessType"] = f.GetAccessType().ToString(),
        ["timestampNs"] = f.GetTimestampInNs(),
    };

    private static JsonObject Resource(IPixPostmortemD3D12Resource r, int maxItems)
    {
        var attributes = new JsonArray();
        ulong na = r.GetAttributeCount();
        for (ulong i = 0; i < na && i < 64; i++)
        {
            var a = PixApiExtensionsDxDumpFile.GetAttribute(r, i);
            attributes.Add(new JsonObject { ["name"] = a.Name.ToString(), ["description"] = a.Description.ToString(), ["value"] = DrPix.Value(a.Value) });
        }
        return new JsonObject
        {
            ["apiObjectId"] = (ulong)r.GetApiObjectId(),
            ["name"] = r.GetName().ToString(),
            ["type"] = r.GetType().ToString(),
            ["gpuVirtualAddress"] = r.GetGpuVirtualAddress(),
            ["sizeBytes"] = r.GetSizeBytes(),
            ["desc"] = Try(() => Requests.ResourceDesc(r)),
            ["attributeCount"] = na,
            ["attributes"] = attributes,
            ["events"] = Section<IPixPostmortemResourceEvent>(() => PixApiExtensionsDxDumpFile.GetEvents(r), maxItems, ev =>
            {
                return new JsonObject { ["type"] = ev.GetType().ToString(), ["timestampNs"] = ev.GetTimestampInNs() };
            }),
        };
    }

    private static JsonObject ShaderData(IPixDxDumpFileDocument doc)
    {
        IPixShaderDebuggingData data;
        try { data = PixApiExtensionsDxDumpFile.GetShaderData(doc); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or NullReferenceException)
        {
            return new JsonObject { ["call"] = "failed", ["error"] = Error(ex) };
        }
        if (data == null) return new JsonObject { ["call"] = "null" };
        var o = new JsonObject { ["call"] = "ok", ["capabilities"] = data.GetCapabilities().ToString() };
        try
        {
            data.GetWaves(typeof(IPixCollection).GUID, out object waves);
            o["waveCount"] = ((IPixCollection)waves).GetCount();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { o["waves"] = new JsonObject { ["call"] = "failed", ["error"] = Error(ex) }; }
        return o;
    }

    private static JsonObject Dred(IPixDxDumpFileDocument doc)
    {
        var o = new JsonObject();
        try { o["version"] = doc.GetDeviceRemovedExtendedData().Version.ToString(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { o["version"] = new JsonObject { ["error"] = Error(ex) }; }
        var nodes = PixApiExtensionsDxDumpFile.TryGetBreadcrumbNodes(doc, out Exception? nodesError);
        o["breadcrumbNodes"] = nodesError != null
            ? new JsonObject { ["call"] = "failed", ["error"] = Error(nodesError) }
            : nodes == null ? new JsonObject { ["call"] = "null" }
            : new JsonObject { ["call"] = "ok", ["count"] = nodes.Count, ["items"] = new JsonArray(nodes.Take(64).Select(n => StructJson.From(n)).ToArray()) };
        var fault = PixApiExtensionsDxDumpFile.TryGetDredPageFault(doc, out Exception? faultError);
        o["pageFault"] = faultError != null
            ? new JsonObject { ["call"] = "failed", ["error"] = Error(faultError) }
            : fault == null ? new JsonObject { ["call"] = "null" }
            : new JsonObject { ["call"] = "ok", ["value"] = StructJson.From(fault.Value) };
        return o;
    }

    private static JsonObject Application(PIX_APPLICATION_DESC d)
    {
        var o = StructJson.From(d.D3DApplicationDesc) as JsonObject ?? new JsonObject();
        o["appId"] = d.AppId.ToString();
        return o;
    }

    /// <summary>DXGI_ADAPTER_DESC3.Description is a fixed WCHAR[128]; the rest serialises field by field.</summary>
    private static unsafe JsonNode Adapter(PIX_POSTMORTEM_ADAPTER_INFO a)
    {
        var o = StructJson.From(a) as JsonObject ?? new JsonObject();
        var desc = a.AdapterDesc;
        string description = new string((char*)&desc.Description).TrimEnd('\0');
        if (o["AdapterDesc"] is JsonObject d) d["Description"] = description;
        return o;
    }

    private static string FileTime(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        long ticks = ((long)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
        return DateTime.FromFileTimeUtc(ticks).ToString("O");
    }

    private static JsonNode? Try(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or NullReferenceException or ArgumentException)
        {
            return new JsonObject { ["error"] = Error(ex) };
        }
    }

    private static JsonNode? Try(Func<string?> f) => Try(() => f() is { } s ? JsonValue.Create(s) : null);

    private static JsonObject Error(Exception ex) => new() { ["type"] = ex.GetType().Name, ["hresult"] = $"0x{ex.HResult:X8}", ["pixError"] = PixErrorName(ex.HResult), ["message"] = ex.Message };

    /// <summary>0x8ABC0006 = E_PIX_GPU_PLUGIN_NOT_FOUND (PIX 2610.28 PixErrorCode): driver-blob sections of a dump with no IHV blob.</summary>
    private static string? PixErrorName(int hr) => (uint)hr == 0x8ABC0006 ? "E_PIX_GPU_PLUGIN_NOT_FOUND" : PerfGate.Name(hr);
}
