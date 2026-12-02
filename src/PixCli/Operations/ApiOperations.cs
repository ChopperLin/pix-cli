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
    public static JsonObject Request(OperationContext context, GpuPixtool.Run run, string label, JsonObject request, TimeSpan? timeout = null)
    {
        context.Provenance.Remove("apiHost");
        request["capture"] = Path.GetFullPath(run.CopyPath);
        ApiHostRunner.Result result;
        try { result = new ApiHostRunner(run.Install, run.RunDirectory).Run(label, request, timeout ?? run.Timeout); }
        catch (PixCliException ex) when (ex.Details?["invocation"] is JsonObject invocation)
        {
            context.Provenance["apiHost"] = invocation.DeepClone();
            GpuDriverWarning(context, invocation);
            throw;
        }
        context.Provenance["apiHost"] = result.Invocation.DeepClone();
        GpuDriverWarning(context, result.Invocation);
        return result.Data;
    }

    /// <summary>A GPU driver error during a PIX run makes replayed values suspect: kept as an explicit warning, never dropped.</summary>
    public static void GpuDriverWarning(OperationContext context, JsonObject invocation)
    {
        if (invocation["gpuDriverEvents"] is not JsonObject ev) return;
        context.Warnings.Add(new JsonObject
        {
            ["code"] = "gpu.driver_errors_during_run",
            ["message"] = $"The GPU driver logged {ev["total"]} error event(s) while PIX ran this request; replayed values from this run may be wrong (one PIX API counter read during such a burst returned ok with CS Invocations 0 at a 64-thread Dispatch).",
            ["gpuDriverEvents"] = ev.DeepClone(),
        });
    }

    public static uint? ParseQueueId(OperationContext context)
    {
        if (context.Args.Get("queue-id") is not { } s) return null;
        return uint.TryParse(s, out uint q) ? q : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--queue-id must be a non-negative integer, got '{s}'.");
    }

    private static string EventPath(OperationContext context, GpuPixtool.Run run, uint queueId) =>
        Path.Combine(context.Workspace.Root, "cache", "gpu-api-events", run.Capture.Sha256, CacheFingerprint.Current,
            run.Install.Admission!.Profile, "queue-" + queueId + ".json");

    private static string DefaultQueuePath(OperationContext context, GpuPixtool.Run run) =>
        Path.Combine(context.Workspace.Root, "cache", "gpu-api-events", run.Capture.Sha256, CacheFingerprint.Current,
            run.Install.Admission!.Profile, "default-queue.json");

    private static uint? TryCachedDefaultQueueId(OperationContext context, GpuPixtool.Run run)
    {
        if (StaticCaptureCache.TryLoad(DefaultQueuePath(context, run), d => d["queueId"] is JsonValue, out var pointer))
            return pointer!["queueId"]!.GetValue<uint>();
        if (GpuApiInventory.TryLoadCached(context, run, "gpu.document", out var doc))
        {
            var first = doc!["queues"]?.AsArray().FirstOrDefault(q => q?["type"]?.GetValue<string>() != "cpu");
            if (first?["id"] is JsonValue id) return id.GetValue<uint>();
        }
        return null;
    }

    private static bool CompleteEvents(JsonObject data, uint? id) =>
        data["queue"] is JsonObject q && (id == null || q["id"]?.GetValue<uint>() == id)
        && data["events"] is JsonArray events && q["eventCount"]?.GetValue<int>() == events.Count;

    /// <summary>Open once when several GPU queues need their first index. Single-queue reads share these entries.</summary>
    internal static HashSet<uint> PrimeQueues(OperationContext context, GpuPixtool.Run run, IEnumerable<uint> ids)
    {
        var missing = ids.Distinct().Where(id => !File.Exists(EventPath(context, run, id))).ToHashSet();
        if (missing.Count < 2) return new HashSet<uint>();
        var data = Request(context, run, "queue-event-lists", new JsonObject { ["op"] = "gpu.queue-event-lists",
            ["queueIds"] = new JsonArray(missing.Order().Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()) });
        var lists = data["lists"]!.AsArray();
        foreach (uint id in missing)
        {
            var list = lists.SingleOrDefault(d => d?["queue"]?["id"]?.GetValue<uint>() == id) as JsonObject;
            if (list == null || !CompleteEvents(list, id)) throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Incomplete event index for queue {id}.");
            StaticCaptureCache.Publish(EventPath(context, run, id), list, d => CompleteEvents(d, id));
        }
        return missing;
    }

    /// <summary>All events of one queue (no API call data), cached per capture hash, build and concrete queue id.</summary>
    public static (JsonObject Queue, IReadOnlyList<GpuEvent> Events) LoadEvents(OperationContext context, GpuPixtool.Run run, uint? queueId)
    {
        uint? effectiveId = queueId ?? TryCachedDefaultQueueId(context, run);
        JsonObject data;
        bool hit;
        if (effectiveId is uint concreteId)
        {
            data = StaticCaptureCache.Load(EventPath(context, run, concreteId),
                d => CompleteEvents(d, concreteId), () =>
            {
                var request = new JsonObject { ["op"] = "gpu.queue-events", ["queueId"] = concreteId };
                return Request(context, run, "queue-events-" + concreteId, request);
            }, out hit);
        }
        else
        {
            data = Request(context, run, "queue-events-default", new JsonObject { ["op"] = "gpu.queue-events" });
            if (!CompleteEvents(data, null))
                throw new PixCliException(ErrorCodes.Internal, "Incomplete static document from the PIX API host.");
            uint resolvedId = data["queue"]!["id"]!.GetValue<uint>();
            StaticCaptureCache.Publish(EventPath(context, run, resolvedId), data, d => CompleteEvents(d, resolvedId));
            StaticCaptureCache.Publish(DefaultQueuePath(context, run), new JsonObject { ["queueId"] = resolvedId }, d => d["queueId"] is JsonValue);
            hit = false;
        }
        context.Provenance["cache"] = hit ? "hit" : "miss";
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

/// <summary>Cached whole-capture PIX API inventories (resources, API objects). Static: no replay.</summary>
internal static class GpuApiInventory
{
    private static string CachePath(OperationContext context, GpuPixtool.Run run, string op) =>
        Path.Combine(context.Workspace.Root, "cache", "gpu-api", run.Capture.Sha256, CacheFingerprint.Current,
            run.Install.Admission!.Profile, op.Replace('.', '-') + ".json");

    private static bool Valid(string op, JsonObject d) => op switch
    {
        "gpu.document" => d["queues"] is JsonArray,
        "gpu.resources" => d["resources"] is JsonArray resources && resources.Count == d["count"]?.GetValue<int>(),
        "gpu.api-objects" => d["objects"] is JsonArray objects && objects.Count == d["count"]?.GetValue<int>(),
        _ => d.Count > 0,
    };

    public static bool TryLoadCached(OperationContext context, GpuPixtool.Run run, string op, out JsonObject? data) =>
        StaticCaptureCache.TryLoad(CachePath(context, run, op), d => Valid(op, d), out data);

    public static JsonObject Load(OperationContext context, GpuPixtool.Run run, string op)
    {
        var data = StaticCaptureCache.Load(CachePath(context, run, op), d => Valid(op, d),
            () => GpuApi.Request(context, run, op.Replace("gpu.", ""), new JsonObject { ["op"] = op }), out bool hit);
        context.Provenance["cache"] = hit ? "hit" : "miss";
        return data;
    }

    public static string? Str(JsonNode? n, string key) => n?[key]?.GetValue<string>();
}

/// <summary>G3.1: resource inventory with creation-time descriptions.</summary>
internal sealed class GpuResourcesOperation : IOperation
{
    internal static bool HasResourceFlag(string? flags, string expected) =>
        flags != null && flags.Split(['|', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(expected, StringComparer.OrdinalIgnoreCase);

    public OperationSpec Spec { get; } = new(
        "gpu.resources",
        "D3D12 resources of a GPU capture: API object id, debug name, committed/placed/reserved, D3D12_RESOURCE_DESC2, initial state, clear value, heap placement. No replay. Paged.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on the debug name."),
            new ParameterSpec("dimension", "string", false, "buffer, texture1d, texture2d or texture3d."),
            new ParameterSpec("width", "int", false, "Exact resource width (bytes for buffers)."),
            new ParameterSpec("height", "int", false, "Exact height."),
            new ParameterSpec("mip-levels", "int", false, "Exact mip level count."),
            new ParameterSpec("format", "string", false, "Exact DXGI format, with or without DXGI_FORMAT_."),
            new ParameterSpec("flag", "string", false, "One exact D3D12 resource flag, e.g. ALLOW_RENDER_TARGET."),
            new ParameterSpec("api-object-id", "int", false, "Exactly this resource."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G3.1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        string? dim = context.Args.Get("dimension")?.ToLowerInvariant();
        if (dim is not (null or "buffer" or "texture1d" or "texture2d" or "texture3d"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--dimension must be buffer, texture1d, texture2d or texture3d, got '{dim}'.");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = GpuApiInventory.Load(context, run, "gpu.resources");
        IEnumerable<JsonNode> items = data["resources"]!.AsArray().Select(r => r!);
        if (context.Args.Get("name-contains") is { } nc)
            items = items.Where(r => (GpuApiInventory.Str(r, "name") ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
        if (dim != null)
            items = items.Where(r => string.Equals(GpuApiInventory.Str(r["desc"], "Dimension"), "D3D12_RESOURCE_DIMENSION_" + dim.ToUpperInvariant(), StringComparison.Ordinal));
        foreach (var (arg, field) in new[] { ("width", "Width"), ("height", "Height"), ("mip-levels", "MipLevels") })
            if (GpuShaderReferencesOperation.Optional(context, arg) is ulong number)
                items = items.Where(r => r["desc"]?[field]?.GetValue<ulong>() == number);
        if (context.Args.Get("format") is string format)
        {
            string expected = format.StartsWith("DXGI_FORMAT_", StringComparison.OrdinalIgnoreCase) ? format : "DXGI_FORMAT_" + format;
            items = items.Where(r => string.Equals(GpuApiInventory.Str(r["desc"], "Format"), expected, StringComparison.OrdinalIgnoreCase));
        }
        if (context.Args.Get("flag") is string flag)
        {
            string expected = flag.StartsWith("D3D12_RESOURCE_FLAG_", StringComparison.OrdinalIgnoreCase) ? flag : "D3D12_RESOURCE_FLAG_" + flag;
            items = items.Where(r => HasResourceFlag(GpuApiInventory.Str(r["desc"], "Flags"), expected));
        }
        if (context.Args.Get("api-object-id") is { } ids)
        {
            ulong id = ulong.TryParse(ids, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{ids}'.");
            items = items.Where(r => r["apiObjectId"]!.GetValue<ulong>() == id);
        }
        var list = items.OrderBy(r => r["apiObjectId"]!.GetValue<ulong>()).ToList();
        var result = page.Apply(list, r => r.DeepClone(), "resources");
        result["resourceCountAll"] = data["count"]!.DeepClone();
        result["keyNote"] = "ResourceKey = capture + apiObjectId. Names are debug names and may repeat or be empty.";
        return result;
    }
}

/// <summary>G1.3: API object inventory.</summary>
internal sealed class GpuObjectsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.objects",
        "D3D12 API objects the PIX API exposes for a GPU capture: id, debug name, type, with per-type counts. No replay. Paged.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("type", "string", false, "PIX API object type suffix, e.g. resource, heap, pipeline_state, root_signature."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on the debug name."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.3" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = GpuApiInventory.Load(context, run, "gpu.api-objects");
        var all = data["objects"]!.AsArray().Select(o => o!).ToList();
        IEnumerable<JsonNode> items = all;
        if (context.Args.Get("type") is { } type)
            items = items.Where(o => string.Equals(GpuApiInventory.Str(o, "type"), "PIX_API_OBJECT_TYPE_" + type.ToUpperInvariant(), StringComparison.Ordinal));
        if (context.Args.Get("name-contains") is { } nc)
            items = items.Where(o => (GpuApiInventory.Str(o, "name") ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase));
        var list = items.OrderBy(o => o["apiObjectId"]!.GetValue<ulong>()).ToList();
        var result = page.Apply(list, o => o.DeepClone(), "objects");
        var byType = new JsonObject();
        foreach (var g in all.GroupBy(o => GpuApiInventory.Str(o, "type") ?? "").OrderBy(g => g.Key, StringComparer.Ordinal))
            byType[g.Key] = g.Count();
        result["countsByType"] = byType;
        result["objectCountAll"] = data["count"]!.DeepClone();
        return result;
    }
}

/// <summary>
/// G2.1 / G2.2 / G2.3 / G2.5 / G2.6: program state at one event, from the capture document
/// (no replay): PSO and its description, global root signature, shaders, and resource views
/// bound at the event with their binding locations.
/// </summary>
internal sealed class GpuStateOperation : IOperation
{
    private static readonly string[] AllSections = { "pipeline", "root-signature", "shaders", "views" };

    public OperationSpec Spec { get; } = new(
        "gpu.state",
        "Pipeline state at one draw/dispatch (by index or Global ID): PSO description, root signature, shaders, bound views with registers and resources. No replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Event index in the queue (from gpu.events). One of --index / --global-id."),
            new ParameterSpec("global-id", "int", false, "Global ID of the draw or dispatch."),
            new ParameterSpec("expect-name", "string", false, "Fail with event.name_mismatch unless the event has exactly this name."),
            new ParameterSpec("sections", "list", false, "Comma-separated subset of pipeline, root-signature, shaders, views.", "all"),
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "G2.1", "G2.2", "G2.3", "G2.5", "G2.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? indexArg = context.Args.Get("index"), gidArg = context.Args.Get("global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --index or --global-id.");
        var sections = GpuPixtool.SplitList(context.Args.Get("sections")).ToList();
        if (sections.Count == 0 || sections.SequenceEqual(new[] { "all" })) sections = AllSections.ToList();
        if (sections.FirstOrDefault(s => !AllSections.Contains(s)) is { } bad)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Unknown section '{bad}'; use {string.Join(", ", AllSections)}.");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events to list indices and Global IDs."));
        string expected = context.Args.Get("expect-name") ?? ev.Name;
        if (expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");

        // The host re-resolves the event in its own document and verifies the name (rule 5).
        JsonObject state;
        try
        {
            state = GpuApi.Request(context, run, "program-state", new JsonObject
            {
                ["op"] = "gpu.program-state",
                ["queueId"] = queue["id"]!.GetValue<uint>(),
                ["index"] = ev.Index,
                ["expectName"] = ev.Name,
            });
        }
        catch (PixCliException ex) when (ex.Code == ErrorCodes.StateUnavailable && StateRecovery(ev, queue) is { } recovery)
        {
            throw new PixCliException(ex.Code, ex.Message, recovery, ex.Details, ex);
        }

        var result = new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["programType"] = state["programType"]?.DeepClone(),
            ["pipelineType"] = state["pipelineType"]?.DeepClone(),
        };
        if (sections.Contains("pipeline")) result["pipelineState"] = state["pipelineState"]?.DeepClone();
        if (sections.Contains("root-signature")) result["rootSignature"] = state["rootSignature"]?.DeepClone();
        if (sections.Contains("shaders")) result["shaders"] = state["shaders"]?.DeepClone();
        if (sections.Contains("views"))
        {
            var views = state["resourceViews"]?.DeepClone();
            HeapBacking.AnnotateViews(context, run, views as JsonArray);
            result["resourceViews"] = views;
        }
        result["note"] = "Static capture-document state (no replay). For root DWORDs use gpu.root-constants at this Global ID (build-pinned L2, no replay). Shader names/hashes may be unavailable; see per-field errors. "
            + "Heap sampler MinLOD / MaxLOD come from the PIX API's GetSamplerDesc; PIX's descriptor-heap view can show other values for the same sampler (gpu.descriptor-heaps crossCheck lists both). "
            + "A view whose resource.kind is heap is heap-backed (its GPU address lies in an ID3D12Heap): bufferLocationOffset is the offset into the heap and resource.placement the placed resource covering it (gpu.heaps).";
        return result;
    }

    /// <summary>
    /// Where the facts gpu.state cannot give live for programs the generic pipeline view does not
    /// cover (U19): DispatchRays → shader tables and bindings; DispatchGraph → the work-graph atom.
    /// </summary>
    internal static JsonObject? StateRecovery(GpuEvent ev, JsonObject queue)
    {
        string call = GpuMarkerWorkOperation.CallName(ev.Name);
        string? gid = ev.GlobalId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (gid == null) return null;
        return call switch
        {
            "DispatchRays" => new JsonObject
            {
                ["action"] = "use_raytracing_atoms",
                ["detail"] = $"PIX's generic pipeline view has no state for a DispatchRays. Run `gpu.shader-tables --global-id {gid}` (ray generation / miss / hit group records, local root arguments; no replay) "
                    + $"and `gpu.bindings --global-id {gid}` (global root signature bindings); `gpu.acceleration-structure --global-id {gid}` for the TLAS.",
                ["operations"] = new JsonArray("gpu.shader-tables", "gpu.bindings", "gpu.acceleration-structure"),
                ["queueId"] = queue["id"]?.DeepClone(),
                ["globalId"] = ev.GlobalId,
            },
            "DispatchGraph" => new JsonObject
            {
                ["action"] = "use_work_graph_atom",
                ["detail"] = $"Run `gpu.work-graph --global-id {gid}` for the work graph program, its global root signature and nodes.",
                ["operations"] = new JsonArray("gpu.work-graph"),
                ["globalId"] = ev.GlobalId,
            },
            _ => null,
        };
    }
}

/// <summary>
/// Replay preflight (G0.8 environment): starts and stops one PIX analysis on this machine and
/// reports PIX's own compatibility verdict, adapters, timings and status. Effectful only in
/// that it runs a replay; it writes nothing but run-directory files.
/// </summary>
internal sealed class GpuReplayCheckOperation : IOperation
{
    public static readonly ParameterSpec Flags = new("analysis-flags", "list", false,
        "PIX analysis flags: ignore-incompatibilities, disable-gpu-plugins, recreate-at-gpuva, replay-argument-buffers, single-command-queue, disable-app-driver-state, debug-layer.");
    public static readonly ParameterSpec AdapterId = new("adapter-id", "int", false, "PIX adapter id (from gpu.replay-check adapters). Default: PIX's default adapter.");

    public OperationSpec Spec { get; } = new(
        "gpu.replay-check",
        "Check whether a PIX analysis starts with the selected options. Reports PIX's startup verdict, capture vs analysis device and driver, adapters and timings. Resource readback is a separate operation.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[] { GpuPixtool.Capture, Flags, PowerState, AdapterId, GpuPixtool.Timeout },
        new[] { "G0.8 (replay environment)" });

    public static JsonObject AnalysisRequest(OperationContext context, string op)
    {
        var request = new JsonObject { ["op"] = op };
        var flags = GpuPixtool.SplitList(context.Args.Get("analysis-flags")).ToList();
        if (flags.Count > 0) request["flags"] = new JsonArray(flags.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
        if (context.Args.Get("adapter-id") is { } a)
            request["adapterId"] = ulong.TryParse(a, out ulong id) ? id : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--adapter-id must be an integer, got '{a}'.");
        if (context.Args.Get("power-state") is { } p)
        {
            request["powerState"] = uint.TryParse(p, out uint ps) ? ps : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--power-state must be a non-negative integer, got '{p}'.");
            context.Provenance["powerState"] = new JsonObject
            {
                ["requested"] = ps,
                ["call"] = "IPixGpuCaptureAnalysis::SetPowerState right after StartAnalysis (official PIX API); StartAnalysis's own initial playback runs at the default id 0",
                ["effects"] = "GPU power state of this analysis session only",
                ["confirmation"] = "provenance.apiHost.analysisPowerState (PIX's HRESULT)",
            };
        }
        return request;
    }

    public static readonly ParameterSpec PowerState = new("power-state", "int", false,
        "Apply this playback power-state id (gpu.power-states) with SetPowerState right after StartAnalysis, before the operation's own replay work; effectful, this analysis session only. Default: PIX's start state, id 0 (Stable Power State).");

    /// <summary>Capture-time device and driver (static), for side-by-side reporting with the analysis machine.</summary>
    public static JsonObject CaptureEnvironment(OperationContext context, GpuPixtool.Run run)
    {
        var doc = GpuApi.Request(context, run, "document", new JsonObject { ["op"] = "gpu.document" });
        string? Pair(string n) => doc["fileInfo"]!.AsArray().FirstOrDefault(p => p!["name"]?.GetValue<string>() == n)?["value"]?.GetValue<string>();
        return new JsonObject
        {
            ["device"] = doc["captureDevice"]?.DeepClone(),
            ["driverVersion"] = Pair("Driver Version"),
            ["writtenByPix"] = Pair("PIX Version"),
        };
    }

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var request = AnalysisRequest(context, "gpu.replay-check");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var capture = CaptureEnvironment(context, run);
        context.Provenance["captureEnvironment"] = capture.DeepClone();
        JsonObject data;
        try
        {
            data = GpuApi.Request(context, run, "replay-check", request);
        }
        catch (PixCliException ex) when (ex.Code is ErrorCodes.ReplayIncompatibleDevice or ErrorCodes.ReplayDeviceRemoved or ErrorCodes.ReplayFailed)
        {
            // A failed preflight is still a complete answer: report it as data with the verdict.
            var hostError = ex.Details?["hostError"]?["details"]?.DeepClone() as JsonObject ?? new JsonObject();
            return new JsonObject
            {
                ["replayable"] = false,
                ["verificationScope"] = "analysis_startup",
                ["verdict"] = ex.Code,
                ["message"] = ex.Message,
                ["captureEnvironment"] = capture,
                ["analysis"] = hostError,
                ["recovery"] = ex.Code == ErrorCodes.ReplayIncompatibleDevice
                    ? "PIX judged the analysis device incompatible (see analysis.notifications.incompatibleDevice). Replay on the capture's GPU/driver, or retry with --analysis-flags ignore-incompatibilities at your own risk."
                    : "Replay failed on this machine; compare captureEnvironment with the analysis adapters.",
            };
        }
        return new JsonObject
        {
            ["replayable"] = true,
            ["verificationScope"] = "analysis_startup",
            ["verdict"] = "ok",
            ["captureEnvironment"] = capture,
            ["analysis"] = data,
        };
    }
}

/// <summary>G5.1: per-event GPU timing from a PIX API replay, joined with event identity.</summary>
internal sealed class GpuTimingOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.timing",
        "Per-event GPU timing of one queue from a replay (top-of-pipe and end-of-pipe start/duration), joined with index, name and Global ID. Paged.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            GpuApi.QueueId,
            new ParameterSpec("has-global-id", "bool", false, "true: only GPU work items."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on event name."),
            new ParameterSpec("additional-data-sources", "bool", false, "Also collect PIX's pre-determined timing-pass data sources (occupancy, high-frequency counters); reported as hasOccupancyData / hasHighFrequencyCounterData (read them with gpu.occupancy / gpu.high-frequency-counters --source timing-pass).", "false"),
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G5.1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        uint? queueId = GpuApi.ParseQueueId(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, queueId);

        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.timing");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["collectAdditionalDataSources"] = PerfArgs.Bool(context, "additional-data-sources", false);
        var data = GpuApi.Request(context, run, "timing", request);
        if (data["queue"]!["eventCount"]!.GetValue<int>() != events.Count)
            throw new PixCliException(ErrorCodes.Internal, "Timing queue event count differs from the event list.");

        IEnumerable<(GpuEvent Ev, JsonNode T)> rows = data["events"]!.AsArray().Select(t => (events[t!["index"]!.GetValue<int>()], t!));
        if (context.Args.Get("has-global-id") is { } hg)
        {
            bool want = bool.TryParse(hg, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--has-global-id must be true or false.");
            rows = rows.Where(r => r.Ev.GlobalId.HasValue == want);
        }
        if (context.Args.Get("name-contains") is { } nc)
            rows = rows.Where(r => r.Ev.Name.Contains(nc, StringComparison.OrdinalIgnoreCase));
        var list = rows.ToList();
        var result = page.Apply(list, r =>
        {
            var o = r.Ev.ToJson(includePath: context.Detail);
            foreach (var k in new[] { "topStart", "topDuration", "eopStart", "eopDuration" }) o[k] = r.T[k]?.DeepClone();
            return o;
        }, "events");
        result["queue"] = queue.DeepClone();
        result["eventsWithTiming"] = data["events"]!.AsArray().Count;
        // PIX_EVENT_TIMING documents no unit. Observed on 2610.28 (fixture-gpu, RTX 5080): every field equals
        // pixtool's nanosecond column of the same name within replay-to-replay variation (survey, batch X).
        result["units"] = new JsonObject
        {
            ["unit"] = "ns",
            ["basis"] = "observed: equals pixtool save-event-list timing columns (PIX API PIX_EVENT_TIMING documents no unit)",
            ["pixtoolColumns"] = new JsonObject
            {
                ["topStart"] = "Execution Start Time (ns)",
                ["topDuration"] = "TOP to EOP Duration (ns)",
                ["eopStart"] = "EOP Start Time (ns)",
                ["eopDuration"] = "EOP to EOP Duration (ns)",
            },
        };
        result["additionalDataSources"] = new JsonObject
        {
            ["requested"] = data["collectAdditionalDataSources"]?.DeepClone(),
            ["hasOccupancyData"] = data["hasOccupancyData"]?.DeepClone(),
            ["hasHighFrequencyCounterData"] = data["hasHighFrequencyCounterData"]?.DeepClone(),
        };
        result["timings"] = PerfArgs.Timings(data, "collectTimingMs");
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }
}
