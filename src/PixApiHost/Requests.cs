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
        string capture = request["capture"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.capture is required.");
        if (!Path.IsPathFullyQualified(capture))
            throw new HostException("host.usage", "request.capture must be an absolute path (pixapi treats relative paths as missing).");

        var timings = new JsonObject();
        var sw = Stopwatch.StartNew();
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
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

        var all = Queues(doc);
        var queue = queueId == null
            ? all.FirstOrDefault(q => q.GetType() != PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            : all.FirstOrDefault(q => q.GetId() == queueId);
        if (queue == null)
            throw new HostException("queue.not_found", queueId == null ? "The capture has no GPU queue." : $"No queue with id {queueId}.",
                new JsonObject { ["queues"] = new JsonArray(all.Select(q => (JsonNode)new JsonObject { ["id"] = q.GetId(), ["name"] = Str(q.GetName()), ["type"] = QueueType(q) }).ToArray()) });
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Reading events of the CPU timeline queue is not supported: PIX 2610.28 GetEvent crashed on it.");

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
