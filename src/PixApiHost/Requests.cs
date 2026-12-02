using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;

namespace PixApiHost;

/// <summary>
/// Request handlers. Every PIX type is referenced only from here, so nothing from PixApiCsExt is
/// loaded before <c>Program.PrepareRuntime</c> has installed the resolver for the admitted install.
/// Each request opens its own document: no state survives between requests (AGENTS.md rule 5).
/// </summary>
internal static class Requests
{
    private const uint None = 0xFFFFFFFF;

    public static JsonObject Execute(JsonObject request)
    {
        string op = request["op"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.op is required.");
        // Capture-free requests (connection to the local machine): no document is opened.
        if (op == "connection.processes") return Connection.Processes();
        if (op == "connection.system-monitor") return SystemMonitor.Run(request);
        if (op == "connection.d3d-settings") return DeviceSettings.D3DSettings();
        if (op == "connection.power-states") return DeviceSettings.ConnectionPowerStates();
        if (op == "connection.launch-capture") return LaunchCapture.Run(request);
        string capture = request["capture"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.capture is required.");
        if (!Path.IsPathFullyQualified(capture))
            throw new HostException("host.usage", "request.capture must be an absolute path (pixapi treats relative paths as missing).");

        var timings = new JsonObject();
        var sw = Stopwatch.StartNew();
        // DX dump documents (.dxdmp): static read, no GPU capture format check, no analysis.
        if (op == "dxdump.document") return DxDump.Get(capture, request);
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        if (op.StartsWith("timing.", StringComparison.Ordinal)) return TimingSymbols.Execute(factory, op, capture, request, timings);
        string format = CheckFormat(factory, capture);
        timings["factoryAndFormatMs"] = sw.ElapsedMilliseconds;

        sw.Restart();
        var doc = PixApiExtensions.OpenGpuCaptureDocument<IPixGpuCaptureDocument>(factory, capture, null, null);
        timings["openMs"] = sw.ElapsedMilliseconds;

        sw.Restart();
        JsonObject data = op switch
        {
            "gpu.document" => Document(doc),
            "gpu.queue-events" => QueueEvents(doc, request),
            "gpu.queue-event-lists" => new JsonObject { ["lists"] = new JsonArray(request["queueIds"]!.AsArray()
                .Select(id => (JsonNode)QueueEvents(doc, new JsonObject { ["queueId"] = id!.DeepClone() })).ToArray()) },
            "gpu.resources" => Resources(doc),
            "gpu.api-objects" => ApiObjects(doc),
            "gpu.program-state" => ProgramStateRequest(doc, request),
            "gpu.replay-check" => ReplayCheck(doc, request),
            "gpu.timing" => Timing(doc, request),
            "gpu.resource-bytes" => ResourceBytes.Get(doc, Queues(doc), request),
            "gpu.resource-bytes-batch" => ResourceBytes.GetBatch(doc, Queues(doc), request),
            "gpu.shader-code" => ShaderCode.Get(doc, request),
            "gpu.resource-history" => ResourceHistory.Get(doc, Queues(doc), request),
            "gpu.counter-catalog" => Counters.Catalog(doc, request),
            "gpu.shader-stats" => ShaderStats.Get(doc, request),
            "gpu.descriptor-heap-bindings" => DescriptorHeapBindings.Run(doc, request),
            "gpu.heaps" => Heaps.Get(doc, request),
            "gpu.occupancy" => Occupancy.Get(doc, Queues(doc), request),
            "gpu.hf-counters" => HighFrequencyCounters.Get(doc, request),
            "gpu.drpix" => DrPix.Get(doc, Queues(doc), request),
            "gpu.counter-values" => CounterValues.Get(doc, Queues(doc), request),
            "gpu.raytracing-state" => RaytracingState.Get(doc, Queues(doc), request),
            "gpu.work-graph-state" => WorkGraphState.Get(doc, Queues(doc), request),
            "gpu.accessed-resources" => AccessedResources.Get(doc, Queues(doc), request),
            "gpu.screenshot" => DeviceSettings.Screenshot(doc, request),
            "gpu.power-states" => DeviceSettings.AnalysisPowerStates(doc, request),
            "gpu.shader-analysis" => ShaderAnalysis.Get(doc, Queues(doc), request),
            "gpu.work-item-pipelines" => WorkItemPipelines.Get(doc, Queues(doc), request),
            "gpu.work-item-outputs" => WorkItemOutputs.Get(doc, Queues(doc), request),
            _ => throw new HostException("host.usage", $"Unknown request op '{op}'."),
        };
        timings["requestMs"] = sw.ElapsedMilliseconds;
        data["fileFormat"] = format;
        data["timings"] = timings;
        return data;
    }

    private static string CheckFormat(IPixFactory factory, string capture)
    {
        var converter = PixApiExtensions.CreatePixCaptureFileConverter<IPixCaptureFileConverter>(factory);
        var format = converter.GetGpuCaptureFileFormat(capture);
        return format switch
        {
            PIX_GPU_CAPTURE_FILE_FORMAT.PIX_GPU_CAPTURE_FILE_FORMAT_2026 => "2026",
            PIX_GPU_CAPTURE_FILE_FORMAT.PIX_GPU_CAPTURE_FILE_FORMAT_PRE2026 =>
                throw new HostException("capture.needs_migration", "The PIX API reports a pre-2026 GPU capture format; migrate it first."),
            PIX_GPU_CAPTURE_FILE_FORMAT.PIX_GPU_CAPTURE_FILE_FORMAT_NO_FILE =>
                throw new HostException("capture.not_found", $"The PIX API cannot find {capture}."),
            PIX_GPU_CAPTURE_FILE_FORMAT.PIX_GPU_CAPTURE_FILE_FORMAT_INVALID_OR_CORRUPT =>
                throw new HostException("capture.invalid", "The PIX API reports the file as invalid or corrupt."),
            _ => throw new HostException("capture.invalid", $"Unrecognised GPU capture format value {(int)format}."),
        };
    }

    /// <summary>G0.8: file info string pairs, capture device, queue inventory. No replay.</summary>
    private static JsonObject Document(IPixGpuCaptureDocument doc)
    {
        var fi = PixApiExtensionsGpuCapture.GetFileInfo<IPixGpuCaptureFileInfo>(doc);
        var pairs = new JsonArray();
        ulong n = fi.GetNumFileInfoStringPairs();
        for (ulong i = 0; i < n; i++)
        {
            PixApiExtensionsGpuCapture.GetFileInfoStringPair(fi, i, out var name, out var value);
            pairs.Add(new JsonObject { ["name"] = Str(name), ["value"] = Str(value) });
        }
        var queues = new JsonArray();
        foreach (var q in Queues(doc))
        {
            queues.Add(new JsonObject
            {
                ["id"] = q.GetId(),
                ["name"] = Str(q.GetName()),
                ["type"] = QueueType(q),
                ["adapterId"] = q.GetAdapterId(),
                ["adapterName"] = Str(q.GetAdapterName()),
                ["eventCount"] = q.GetEventCount(),
            });
        }
        return new JsonObject
        {
            ["captureDevice"] = Str(fi.GetCaptureDevice()),
            ["fileSize"] = fi.GetFileSize(),
            ["captureTimeUtc"] = PixApiExtensionsGpuCapture.GetCaptureDateTime(fi)?.ToUniversalTime().ToString("O"),
            ["hasApplicationDescription"] = (bool)doc.HasApplicationDescription(),
            ["fileInfo"] = pairs,
            ["queues"] = queues,
        };
    }

    /// <summary>
    /// G0.1 / G1.1 / G1.2: events of one queue. Default queue: the first non-CPU queue.
    /// CPU queues are refused: GetEvent on the "CPU Timeline" queue crashed the process
    /// (0xC0000005) on a real game capture (PIX 2610.28).
    /// </summary>
    private static JsonObject QueueEvents(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint? queueId = request["queueId"]?.GetValue<uint>();
        bool apiCallData = request["includeApiCallData"]?.GetValue<bool>() ?? false;
        HashSet<uint>? only = request["indices"] is JsonArray ix ? ix.Select(v => v!.GetValue<uint>()).ToHashSet() : null;

        var queue = SelectGpuQueue(Queues(doc), queueId);

        uint count = queue.GetEventCount();
        var events = new JsonArray();
        for (uint i = 0; i < count; i++)
        {
            if (only != null && !only.Contains(i)) continue;
            var e = PixApiExtensionsGpuCapture.GetEvent(queue, i);
            if (e.Index != i)
                throw new HostException("api.inconsistent", $"GetEvent({i}) returned Index {e.Index}.");
            var o = new JsonObject
            {
                ["index"] = e.Index,
                ["parent"] = e.ParentIndex == None ? -1 : (long)e.ParentIndex,
                ["name"] = Str(e.Name),
                ["globalId"] = e.GpuId == None ? null : e.GpuId,
                ["commandListId"] = e.CommandListId,
            };
            if (apiCallData) o["apiCallData"] = Str(e.ApiCallData);
            events.Add(o);
        }
        return new JsonObject
        {
            ["queue"] = new JsonObject { ["id"] = queue.GetId(), ["name"] = Str(queue.GetName()), ["type"] = QueueType(queue), ["eventCount"] = count },
            ["events"] = events,
        };
    }

    /// <summary>G3.1: every D3D12 resource in the capture with its creation-time description. No replay.</summary>
    private static JsonObject Resources(IPixGpuCaptureDocument doc)
    {
        var resources = PixApiExtensionsGpuCapture.GetD3D12Resources(doc);
        ulong n = resources.GetCount();
        var list = new JsonArray();
        for (ulong i = 0; i < n; i++)
        {
            var r = Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetD3D12Resource<IPixD3D12Resource>(resources, checked((uint)i));
            var o = new JsonObject
            {
                ["apiObjectId"] = (ulong)r.GetApiObjectId(),
                ["name"] = Str(r.GetName()),
                ["type"] = r.GetType().ToString(),
                ["desc"] = ResourceDesc(r),
                ["initialBarrierStateType"] = r.GetInitialBarrierStateType().ToString(),
            };
            try { o["initialState"] = StructJson.From(Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetInitialState(r)); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { o["initialState"] = null; }
            try { o["clearValue"] = ClearValue(Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetClearValue(r)); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { o["clearValue"] = null; }
            if (r is IPixPlacedD3D12Resource placed)
                o["placement"] = new JsonObject { ["heapId"] = (ulong)placed.GetHeapId(), ["heapOffset"] = placed.GetHeapOffset() };
            list.Add(o);
        }
        return new JsonObject { ["count"] = n, ["resources"] = list };
    }

    /// <summary>Starts and stops one analysis (replay) and reports PIX's own verdict and timings.</summary>
    private static JsonObject ReplayCheck(IPixGpuCaptureDocument doc, JsonObject request)
    {
        using var session = AnalysisSession.Start(doc, request);
        var report = (JsonObject)session.Report.DeepClone();
        report["started"] = true;
        report["notifications"] = session.Sink.ToJson();
        return report;
    }

    /// <summary>
    /// G5.1: per-event GPU timing of one queue from a replay (CollectTiming). Only events with
    /// timing data are listed; PIX_EVENT_TIMING_NONE fields become null.
    /// </summary>
    private static JsonObject Timing(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint? queueId = request["queueId"]?.GetValue<uint>();
        var all = Queues(doc);
        var queue = queueId == null
            ? all.FirstOrDefault(q => q.GetType() != PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            : all.FirstOrDefault(q => q.GetId() == queueId);
        if (queue == null) throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "GPU timing is not available for the CPU timeline queue.");

        using var session = AnalysisSession.Start(doc, request);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool additional = request["collectAdditionalDataSources"]?.GetValue<bool>() ?? false;
        var timing = PerfGate.Collect("CollectTiming", () => Microsoft.PIX.Extension.GpuCapture.Analysis.PixApiExtensionsGpuCaptureAnalysis.CollectTiming<IPixGpuCaptureTiming>(
            session.Analysis, additional), session);
        long collectMs = sw.ElapsedMilliseconds;

        const ulong NoTiming = ulong.MaxValue; // PIX_EVENT_TIMING_NONE
        static JsonNode? T(ulong v) => v == NoTiming ? null : JsonValue.Create(v);
        ulong count = Microsoft.PIX.Extension.GpuCapture.Analysis.Timing.PixApiExtensionsGpuCaptureTiming.GetQueueDataCount(timing, queue);
        var events = new JsonArray();
        for (ulong i = 0; i < count; i++)
        {
            var t = Microsoft.PIX.Extension.GpuCapture.Analysis.Timing.PixApiExtensionsGpuCaptureTiming.GetQueueData(timing, queue, i);
            if (t.TopStart == NoTiming && t.TopDuration == NoTiming && t.EopStart == NoTiming && t.EopDuration == NoTiming) continue;
            events.Add(new JsonObject
            {
                ["index"] = i,
                ["topStart"] = T(t.TopStart),
                ["topDuration"] = T(t.TopDuration),
                ["eopStart"] = T(t.EopStart),
                ["eopDuration"] = T(t.EopDuration),
            });
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject
        {
            ["queue"] = new JsonObject { ["id"] = queue.GetId(), ["name"] = Str(queue.GetName()), ["type"] = QueueType(queue), ["eventCount"] = queue.GetEventCount() },
            ["queueDataCount"] = count,
            ["collectTimingMs"] = collectMs,
            ["collectAdditionalDataSources"] = additional,
            ["hasOccupancyData"] = (bool)timing.HasOccupancyData(),
            ["hasHighFrequencyCounterData"] = (bool)timing.HasHighFrequencyCounterData(),
            ["events"] = events,
            ["analysis"] = report,
        };
    }

    private static JsonObject ProgramStateRequest(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        var queue = Queues(doc).FirstOrDefault(q => q.GetId() == queueId)
            ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Program state on the CPU timeline queue is not supported.");
        if (index >= queue.GetEventCount())
            throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        return ProgramState.At(doc, queue, index, request["expectName"]?.GetValue<string>());
    }

    /// <summary>PIX_RESOURCE_DESC is a tagged union holding a pointer owned by the resource object.</summary>
    internal static unsafe JsonNode? ResourceDesc(IPixD3D12Resource r)
    {
        var d = r.GetResourceDesc();
        if (d.Type == PIX_RESOURCE_DESC_TYPE.PIX_RESOURCE_DESC_TYPE_DESC2 && d.Anonymous.Desc2 != null)
            return StructJson.From(*d.Anonymous.Desc2);
        return new JsonObject { ["unsupportedDescType"] = d.Type.ToString() };
    }

    /// <summary>D3D12_CLEAR_VALUE is a union: depth-stencil for depth formats, colour otherwise.</summary>
    private static JsonNode? ClearValue(object? clear)
    {
        if (clear == null) return null;
        var json = StructJson.From(clear) as JsonObject;
        if (json == null) return null;
        string format = json["Format"]?.GetValue<string>() ?? "";
        var anon = json["Anonymous"] as JsonObject;
        bool depth = format.StartsWith("DXGI_FORMAT_D", StringComparison.Ordinal);
        return new JsonObject
        {
            ["format"] = format,
            [depth ? "depthStencil" : "color"] = anon?[depth ? "DepthStencil" : "Color"]?.DeepClone(),
        };
    }

    /// <summary>G1.3: every API object (heaps, queues, PSOs, root signatures, ...). No replay.</summary>
    private static JsonObject ApiObjects(IPixGpuCaptureDocument doc)
    {
        var objects = PixApiExtensionsGpuCapture.GetD3D12ApiObjects(doc);
        ulong n = objects.GetCount();
        var list = new JsonArray();
        for (ulong i = 0; i < n; i++)
        {
            var obj = PixApiExtensions.Get<IPixD3D12ApiObject>((IPixCollection)objects, i);
            list.Add(new JsonObject
            {
                ["apiObjectId"] = (ulong)obj.GetApiObjectId(),
                ["name"] = Str(obj.GetName()),
                ["type"] = obj.GetApiObjectType().ToString(),
            });
        }
        return new JsonObject { ["count"] = n, ["objects"] = list };
    }

    internal static IPixGpuCaptureQueueInfo SelectGpuQueue(List<IPixGpuCaptureQueueInfo> all, uint? queueId)
    {
        var queue = queueId == null
            ? all.FirstOrDefault(q => q.GetType() != PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            : all.FirstOrDefault(q => q.GetId() == queueId);
        if (queue == null)
            throw new HostException("queue.not_found", queueId == null ? "The capture has no GPU queue." : $"No queue with id {queueId}.",
                new JsonObject { ["queues"] = new JsonArray(all.Select(q => (JsonNode)new JsonObject { ["id"] = q.GetId(), ["name"] = Str(q.GetName()), ["type"] = QueueType(q) }).ToArray()) });
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Reading events of the CPU timeline queue is not supported: PIX 2610.28 GetEvent crashed on it.");
        return queue;
    }

    private static List<IPixGpuCaptureQueueInfo> Queues(IPixGpuCaptureDocument doc)
    {
        object queues = PixApiExtensionsGpuCapture.GetQueues(doc);
        if (queues is not IPixCollection c)
            throw new HostException("api.unexpected", "GetQueues returned " + queues.GetType().FullName);
        var list = new List<IPixGpuCaptureQueueInfo>();
        ulong n = c.GetCount();
        for (ulong i = 0; i < n; i++) list.Add(PixApiExtensions.Get<IPixGpuCaptureQueueInfo>(c, i));
        return list;
    }

    private static string QueueType(IPixGpuCaptureQueueInfo q) => q.GetType() switch
    {
        PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_GRAPHICS => "graphics",
        PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_COMPUTE => "compute",
        PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_COPY => "copy",
        PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU => "cpu",
        var other => other.ToString(),
    };

    private static string? Str(object? v) => v?.ToString();
}
