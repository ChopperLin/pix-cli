using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared plumbing for GPU-capture atoms backed by the official PIX API (out-of-process host).</summary>
internal static class GpuApi
{
    public const string Source = "pix-api";
    public const string SourceSupport = "official (documented PIX API SDK, pixapi.dll / PixApiCsExt.dll)";

    public static readonly ParameterSpec QueueId = new("queue-id", "int", false, "PIX API queue id (from gpu.info). Default: the first non-CPU queue.");

    public static void Label(OperationContext context)
    {
        context.Provenance["source"] = Source;
        context.Provenance["sourceSupport"] = SourceSupport;
    }

    /// <summary>One host request against the run-local copy. The caller's capture is never handed to PIX.</summary>
    public static JsonObject Request(OperationContext context, GpuPixtool.Run run, string label, JsonObject request)
    {
        request["capture"] = Path.GetFullPath(run.CopyPath);
        var result = new ApiHostRunner(run.Install, run.RunDirectory).Run(label, request, run.Timeout);
        context.Provenance["apiHost"] = result.Invocation.DeepClone();
        return result.Data;
    }

    public static uint? ParseQueueId(OperationContext context)
    {
        if (context.Args.Get("queue-id") is not { } s) return null;
        return uint.TryParse(s, out uint q) ? q : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--queue-id must be a non-negative integer, got '{s}'.");
    }

    /// <summary>All events of one queue (no API call data), cached per capture hash, build and queue.</summary>
    public static (JsonObject Queue, IReadOnlyList<GpuEvent> Events) LoadEvents(OperationContext context, GpuPixtool.Run run, uint? queueId)
    {
        string cachePath = Path.Combine(context.Workspace.Root, "cache", "gpu-api-events", run.Capture.Sha256,
            run.Install.Admission!.Profile, "queue-" + (queueId?.ToString() ?? "default") + ".json");
        JsonObject data;
        if (File.Exists(cachePath))
        {
            data = JsonNode.Parse(File.ReadAllText(cachePath))!.AsObject();
            context.Provenance["cache"] = "hit";
        }
        else
        {
            var request = new JsonObject { ["op"] = "gpu.queue-events" };
            if (queueId != null) request["queueId"] = queueId.Value;
            data = Request(context, run, "queue-events", request);
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllText(cachePath, data.ToJsonString());
            context.Provenance["cache"] = "miss";
        }
        var raw = data["events"]!.AsArray().Select(e => new GpuEvent.Raw(
            e!["index"]!.GetValue<int>(),
            e["parent"]!.GetValue<int>(),
            e["name"]?.GetValue<string>() ?? "",
            e["globalId"]?.GetValue<long>(),
            new List<KeyValuePair<string, string>>(),
            e["commandListId"]?.GetValue<long>())).ToList();
        return (data["queue"]!.AsObject(), GpuEvent.BuildTree(raw));
    }
}

/// <summary>G0.8: capture metadata from the PIX API document. No replay.</summary>
internal sealed class GpuInfoOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.info",
        "GPU capture metadata without replay: file format, writing PIX version, capture device and driver, OS, application, queues with event counts.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[] { GpuPixtool.Capture, GpuPixtool.Timeout },
        new[] { "G0.8" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = GpuApi.Request(context, run, "document", new JsonObject { ["op"] = "gpu.document" });
        var pairs = data["fileInfo"]!.AsArray();
        string? Pair(string name) => pairs.FirstOrDefault(p => p!["name"]?.GetValue<string>() == name)?["value"]?.GetValue<string>();
        return new JsonObject
        {
            ["fileFormat"] = data["fileFormat"]?.DeepClone(),
            ["writtenByPix"] = Pair("PIX Version"),
            ["captureDevice"] = data["captureDevice"]?.DeepClone(),
            ["driverVersion"] = Pair("Driver Version"),
            ["application"] = Pair("App executable"),
            ["captureTimeUtc"] = data["captureTimeUtc"]?.DeepClone(),
            ["fileSize"] = data["fileSize"]?.DeepClone(),
            ["queues"] = data["queues"]!.DeepClone(),
            ["fileInfo"] = pairs.DeepClone(),
            ["note"] = "fileInfo is PIX's own name/value list, verbatim and in PIX's order (it includes the capture machine name).",
        };
    }
}

/// <summary>G1.2: one event with its API call parameters (PIX's ApiCallData, parsed from XML). No replay.</summary>
internal sealed class GpuEventOperation : IOperation
{
    private const int MaxRawChars = 64 * 1024;

    public OperationSpec Spec { get; } = new(
        "gpu.event",
        "One event of a GPU queue by index or Global ID: identity, marker path, and typed API call parameters. No replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Event index in the queue (from gpu.events). One of --index / --global-id."),
            new ParameterSpec("global-id", "int", false, "Global ID of a GPU work item."),
            new ParameterSpec("expect-name", "string", false, "Fail with event.name_mismatch unless the resolved event has exactly this name."),
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "G1.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? indexArg = context.Args.Get("index"), gidArg = context.Args.Get("global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --index or --global-id.");
        uint? queueId = GpuApi.ParseQueueId(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, queueId);
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events to list indices and Global IDs."));
        if (context.Args.Get("expect-name") is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");

        // Re-establish the event in a fresh host request and verify identity before trusting its data (rule 5).
        var request = new JsonObject
        {
            ["op"] = "gpu.queue-events",
            ["queueId"] = queue["id"]!.GetValue<uint>(),
            ["includeApiCallData"] = true,
            ["indices"] = new JsonArray(ev.Index),
        };
        var detail = GpuApi.Request(context, run, "event-detail", request)["events"]!.AsArray().Single()!;
        if (detail["index"]!.GetValue<int>() != ev.Index || detail["name"]?.GetValue<string>() != ev.Name || detail["globalId"]?.GetValue<long>() != ev.GlobalId)
            throw new PixCliException(ErrorCodes.Internal, $"Event {ev.Index} changed identity between host requests.");

        string? raw = detail["apiCallData"]?.GetValue<string>();
        var o = new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["kind"] = string.IsNullOrEmpty(raw) ? "marker-or-no-call" : "api-call",
            ["apiCall"] = string.IsNullOrEmpty(raw) ? null : ParseApiCall(raw),
            ["apiCallDataRaw"] = raw == null ? null : raw.Length <= MaxRawChars ? raw : raw[..MaxRawChars],
            ["apiCallDataTruncated"] = raw != null && raw.Length > MaxRawChars,
        };
        return o;
    }

    /// <summary>
    /// PIX writes ApiCallData as XML: root element = API name, children = parameters in call order
    /// (`this`, arguments, `returnValue`). Leaf → string value; element with children → nested list.
    /// </summary>
    internal static JsonObject ParseApiCall(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml, LoadOptions.PreserveWhitespace); }
        catch (XmlException ex)
        {
            return new JsonObject { ["parseError"] = ex.Message };
        }
        return new JsonObject { ["function"] = root.Name.LocalName, ["parameters"] = Params(root) };
    }

    private static JsonArray Params(XElement parent) => new(parent.Elements().Select(e => (JsonNode)new JsonObject
    {
        ["name"] = e.Name.LocalName,
        [e.HasElements ? "fields" : "value"] = e.HasElements ? Params(e) : JsonValue.Create(e.Value),
    }).ToArray());
}
