using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>Global ID → event resolution shared by L2 atoms (events come from the official PIX API event lists).</summary>
/// <summary>
/// U18: PIX warning cells linking to a CPU Timeline row (view EVENT_LIST_BY_QUEUE_ID, engine
/// context of type cpu; PIX's "queueId" there is the row index in that context) resolved to the
/// row of gpu.cpu-timeline's static answer: index, name, Global ID and parsed API call data.
/// </summary>
internal static class CpuTimelineLinks
{
    public static List<JsonObject> Targets(IEnumerable<JsonObject> warnings) =>
        warnings.SelectMany(w => w["instances"]?.AsArray() ?? new JsonArray())
            .SelectMany(i => i!["cells"]?.AsArray() ?? new JsonArray())
            .Select(c => c!["target"] as JsonObject)
            .Where(t => t != null && t["view"]?.GetValue<string>() == "EVENT_LIST_BY_QUEUE_ID" && t["engineContextId"] != null && t["queueId"] != null)
            .Select(t => t!).ToList();

    public static JsonObject Resolve(IEnumerable<JsonObject> warnings, JsonObject timeline)
    {
        var cpuContexts = timeline["eventContexts"]!.AsArray().Select(c => c!.AsObject())
            .Where(c => c["type"]!.GetValue<string>() == "cpu")
            .ToDictionary(c => c["engineContextId"]!.GetValue<long>(), c => c);
        var rowsByContext = new Dictionary<long, List<JsonObject>>();
        int resolved = 0, notCpu = 0, outOfRange = 0;
        var targets = Targets(warnings);
        foreach (var t in targets)
        {
            long ctx = t["engineContextId"]!.GetValue<long>(), row = t["queueId"]!.GetValue<long>();
            if (!cpuContexts.TryGetValue(ctx, out var c)) { notCpu++; t["cpuTimelineEventResolution"] = "not a CPU context"; continue; }
            if (!rowsByContext.TryGetValue(ctx, out var rows)) rowsByContext[ctx] = rows = GpuCpuTimelineOperation.Rows(c).ToList();
            if (row < 0 || row >= rows.Count) { outOfRange++; t["cpuTimelineEventResolution"] = "not_found"; continue; }
            var r = rows[(int)row];
            var e = new JsonObject
            {
                ["context"] = r["context"]?.DeepClone(),
                ["index"] = r["index"]?.DeepClone(),
                ["name"] = r["name"]?.DeepClone(),
                ["parent"] = r["parent"]?.DeepClone(),
                ["globalId"] = r["globalId"]?.DeepClone(),
                ["moment"] = r["pixColumns"]?["Moment"]?.DeepClone(),
            };
            if (r["pixColumns"]?["Api Call Data"] is JsonValue v && v.TryGetValue(out string? xml) && !string.IsNullOrEmpty(xml))
                e["apiCall"] = GpuEventOperation.ParseApiCall(xml);
            t["cpuTimelineEvent"] = e;
            t["cpuTimelineEventResolution"] = "unique";
            resolved++;
        }
        return new JsonObject
        {
            ["state"] = "resolved",
            ["source"] = "gpu.cpu-timeline (pix-l2, static, cached per capture)",
            ["links"] = targets.Count,
            ["resolved"] = resolved,
            ["notCpuContext"] = notCpu,
            ["notFound"] = outOfRange,
        };
    }
}

internal static class GlobalIdEvents
{
    public static void Attach(JsonObject target, long globalId, Dictionary<long, List<JsonObject>> index)
    {
        var hits = index.GetValueOrDefault(globalId) ?? new List<JsonObject>();
        target["event"] = hits.Count == 1 ? hits[0].DeepClone() : null;
        target["eventResolution"] = hits.Count switch { 0 => "not_found", 1 => "unique", _ => "ambiguous" };
        if (hits.Count > 1) target["eventCandidates"] = new JsonArray(hits.Select(h => (JsonNode)h.DeepClone()).ToArray());
    }

    /// <summary>A bounded list of Global IDs with their events, plus total and truncation.</summary>
    public static JsonObject Usages(IReadOnlyList<long> globalIds, int max, Dictionary<long, List<JsonObject>> index) => new()
    {
        ["total"] = globalIds.Count,
        ["returned"] = Math.Min(max, globalIds.Count),
        ["truncated"] = globalIds.Count > max,
        ["items"] = new JsonArray(globalIds.Take(max).Select(g =>
        {
            var o = new JsonObject { ["globalId"] = g };
            Attach(o, g, index);
            return (JsonNode)o;
        }).ToArray()),
    };

    public static readonly ParameterSpec MaxUsages = new("max-usages", "int", false, "Global IDs listed (with events) per item; totals are always exact.", "50");
}

/// <summary>
/// G2.8: which GPU work items use each shader (PIX's shader references, PIX_OP_GET_SHADER_REFS).
/// Shader ids are the PIX API's (gpu.state shaders[].shaderId). L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuShaderReferencesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.shader-references",
        "Every shader in the capture with its stage and the work items (Global IDs and events) that use it; filter by --shader-id or --global-id. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("shader-id", "int", false, "Only this shader (gpu.state shaders[].shaderId)."),
            new ParameterSpec("global-id", "int", false, "Only shaders used by this work item."),
            GlobalIdEvents.MaxUsages,
            Page.CursorParameter,
            Page.LimitParameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.8" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_SHADER_REFS");
        ulong? shaderId = Optional(context, "shader-id");
        ulong? globalId = Optional(context, "global-id");
        int max = context.GetInt("max-usages", 50, 0, 10_000);
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "shader-references", new JsonObject { ["op"] = "gpu.shader-references", ["ignoreIncompatibilities"] = ignore });

        var shaders = data["shaders"]!.AsArray().Select(s => s!.AsObject())
            .Where(s => shaderId == null || s["shaderId"]!.GetValue<ulong>() == shaderId)
            .Where(s => globalId == null || s["globalIds"]!.AsArray().Any(g => g!.GetValue<ulong>() == globalId))
            .OrderBy(s => s["shaderId"]!.GetValue<ulong>()).ThenBy(s => s["stage"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToList();
        if (shaderId != null && shaders.Count == 0)
            throw new PixCliException(ErrorCodes.ResourceNotFound, $"PIX's shader references list no shader {shaderId}.");
        return new JsonObject
        {
            ["shaderTotal"] = data["shaderCount"]!.DeepClone(),
            ["filter"] = new JsonObject { ["shaderId"] = shaderId, ["globalId"] = globalId },
            ["shaders"] = page.Apply(shaders, s => new JsonObject
            {
                ["shaderId"] = s["shaderId"]!.DeepClone(),
                ["stage"] = s["stage"]!.DeepClone(),
                ["stageIndex"] = s["stageIndex"]!.DeepClone(),
                ["usages"] = GlobalIdEvents.Usages(s["globalIds"]!.AsArray().Select(g => g!.GetValue<long>()).ToList(), max, index),
            }, "items"),
            ["session"] = data["session"]?.DeepClone(),
        };
    }

    internal static ulong? Optional(OperationContext context, string name) =>
        context.Args.Get(name) is not { } s ? null
        : ulong.TryParse(s, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a non-negative integer, got '{s}'.");
}

/// <summary>
/// G2.7: PIX's Pipeline State History: the work items that use a pipeline state object
/// (PIX_OP_GET_PSO_USAGE_HISTORY). --global-id resolves the PSO bound at that work item through
/// the PIX API (verified); --pso-api-object-id passes ids as given (PIX answers an empty list for
/// ids that are not PSOs, so those results are labelled unverified). L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuPsoUsageOperation : IOperation
{
    private const int MaxIds = 64;

    public OperationSpec Spec { get; } = new(
        "gpu.pso-usage",
        "Pipeline state history: the work items (Global IDs and events) that use a PSO, given a draw/dispatch (--global-id, PSO resolved via the PIX API) or PSO ids. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", false, "Work item whose bound PSO to look up. One of --global-id / --pso-api-object-id."),
            new ParameterSpec("pso-api-object-id", "list", false, $"PSO API object ids, comma-separated (max {MaxIds})."),
            GpuApi.QueueId,
            GlobalIdEvents.MaxUsages,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.7" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_PSO_USAGE_HISTORY");
        ulong? gid = GpuShaderReferencesOperation.Optional(context, "global-id");
        var listed = GpuPixtool.SplitList(context.Args.Get("pso-api-object-id"))
            .Select(s => ulong.TryParse(s, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--pso-api-object-id entries must be integers, got '{s}'."))
            .Distinct().ToList();
        if ((gid == null) == (listed.Count == 0))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --global-id or --pso-api-object-id.");
        if (listed.Count > MaxIds) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxIds} PSO ids per call.");
        int max = context.GetInt("max-usages", 50, 0, 100_000);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        JsonObject? resolvedFrom = null;
        if (gid != null)
        {
            var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
            var ev = events.FirstOrDefault(e => e.GlobalId == (long)gid.Value)
                ?? throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {gid} on queue {queue["id"]}.");
            var state = GpuApi.Request(context, run, "program-state", new JsonObject
            {
                ["op"] = "gpu.program-state", ["queueId"] = queue["id"]!.GetValue<uint>(), ["index"] = ev.Index, ["expectName"] = ev.Name,
            });
            var pso = state["pipelineState"] as JsonObject;
            if (pso?["apiObjectId"] is not JsonValue psoId)
                throw new PixCliException(ErrorCodes.StateUnavailable, $"The PIX API reports no pipeline state object at Global ID {gid} ('{ev.Name}').", null,
                    new JsonObject { ["pipelineState"] = pso?.DeepClone() });
            listed.Add(psoId.GetValue<ulong>());
            resolvedFrom = new JsonObject { ["event"] = ev.ToJson(includePath: true), ["queueId"] = queue["id"]!.DeepClone(), ["psoApiObjectId"] = psoId.DeepClone(), ["psoName"] = pso["name"]?.DeepClone() };
        }

        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "pso-usage", new JsonObject
        {
            ["op"] = "gpu.pso-usage",
            ["psoApiObjectIds"] = new JsonArray(listed.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            ["ignoreIncompatibilities"] = ignore,
        });
        return new JsonObject
        {
            ["resolvedFrom"] = resolvedFrom,
            ["psos"] = new JsonArray(data["psos"]!.AsArray().Select(p => (JsonNode)new JsonObject
            {
                ["psoApiObjectId"] = p!["psoApiObjectId"]!.DeepClone(),
                ["identity"] = resolvedFrom != null ? "verified (bound at the given work item, PIX API)" : "unverified (id as given; PIX returns an empty list for ids that are not PSOs)",
                ["usages"] = GlobalIdEvents.Usages(p["globalIds"]!.AsArray().Select(g => g!.GetValue<long>()).ToList(), max, index),
            }).ToArray()),
            ["session"] = data["session"]?.DeepClone(),
        };
    }
}

/// <summary>
/// G1.4 / G1.5: PIX's Warnings view for one warning group (static-analysis, dynamic-analysis,
/// sdk-layers = D3D debug layer messages, gpu-validation, warnings-analysis, driver-reported),
/// with each warning's instance table; link cells carry typed targets and Global IDs resolve to
/// events. L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuWarningsOperation : IOperation
{
    private static readonly string[] Groups = { "static-analysis", "dynamic-analysis", "sdk-layers", "gpu-validation", "warnings-analysis", "driver-reported" };

    public OperationSpec Spec { get; } = new(
        "gpu.warnings",
        "PIX's warnings for one group (static-analysis, dynamic-analysis, sdk-layers = D3D debug layer messages, gpu-validation, warnings-analysis, driver-reported) with instance tables and resolved events. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("group", "string", true, "One of " + string.Join(", ", Groups) + "."),
            new ParameterSpec("max-instances", "int", false, "Instances listed per warning; counts are always exact.", "100"),
            new ParameterSpec("resolve-cpu-links", "string", false, "Links to CPU Timeline rows (e.g. '#93240 (CPU Timeline)'): cached = resolve from this workspace's gpu.cpu-timeline cache only; true = run gpu.cpu-timeline's static L2 request when not cached; false = leave as text.", "cached"),
            Page.CursorParameter,
            Page.LimitParameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G1.4", "G1.5" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_TITLE_WARNINGS (TitleWarningsGetRequest)");
        string group = context.Args.Get("group") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--group is required: " + string.Join(", ", Groups) + ".");
        if (!Groups.Contains(group)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Unknown --group '{group}'; use one of {string.Join(", ", Groups)}.");
        int maxInstances = context.GetInt("max-instances", 100, 0, 100_000);
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        string resolveCpu = context.Args.Get("resolve-cpu-links") ?? "cached";
        if (resolveCpu is not ("cached" or "true" or "false"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--resolve-cpu-links must be cached, true or false, got '{resolveCpu}'.");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "warnings", new JsonObject
        {
            ["op"] = "gpu.warnings", ["group"] = group, ["maxInstancesPerWarning"] = maxInstances, ["ignoreIncompatibilities"] = ignore,
        });

        var warnings = data["warnings"]!.AsArray().Select(w => w!.AsObject()).ToList();
        foreach (var w in warnings)
            foreach (var inst in w["instances"]?.AsArray() ?? new JsonArray())
                foreach (var cell in inst!["cells"]!.AsArray())
                    if (cell!["target"]?["globalId"] is JsonValue g)
                        GlobalIdEvents.Attach(cell["target"]!.AsObject(), g.GetValue<long>(), index);
        JsonObject cpuLinks;
        if (resolveCpu == "false" || CpuTimelineLinks.Targets(warnings).Count == 0)
            cpuLinks = new JsonObject { ["state"] = resolveCpu == "false" ? "not requested" : "no CPU Timeline links", ["links"] = CpuTimelineLinks.Targets(warnings).Count };
        else
        {
            var timeline = resolveCpu == "true" ? GpuCpuTimelineOperation.Load(context, run) : GpuCpuTimelineOperation.TryLoadCached(context, run);
            cpuLinks = timeline == null
                ? new JsonObject
                {
                    ["state"] = "not resolved (no gpu.cpu-timeline cache for this capture in the workspace)",
                    ["links"] = CpuTimelineLinks.Targets(warnings).Count,
                    ["recovery"] = "Pass --resolve-cpu-links true (one static L2 run, then cached) or run gpu.cpu-timeline once.",
                }
                : CpuTimelineLinks.Resolve(warnings, timeline);
        }
        return new JsonObject
        {
            ["group"] = group,
            ["warningTotal"] = data["warningCount"]!.DeepClone(),
            ["cpuTimelineLinks"] = cpuLinks,
            ["warnings"] = page.Apply(warnings, w => w.DeepClone(), "items"),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's own warning text and instance tables, verbatim; cells keep PIX's display text, link cells add the typed target. An empty group means PIX reported no warnings of that group, not that the group was skipped.",
        };
    }
}
