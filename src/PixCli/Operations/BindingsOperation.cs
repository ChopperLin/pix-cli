using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>Resolves --global-id to exactly one event across every GPU queue (PIX API event lists) and checks --expect-name (rule 5).</summary>
internal static class GlobalIdTarget
{
    public static readonly ParameterSpec GlobalId = new("global-id", "int", true, "Global ID of the work item (gpu.events).");
    public static readonly ParameterSpec ExpectName = new("expect-name", "string", false, "Fail with event.name_mismatch unless the Global ID's event has exactly this name.");

    public static JsonObject Resolve(OperationContext context, GpuPixtool.Run run, Dictionary<long, List<JsonObject>> index, string argument, out uint globalId)
    {
        string s = context.Args.Get(argument) ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{argument} is required.");
        if (!uint.TryParse(s, out globalId)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{argument} must be a non-negative integer, got '{s}'.");
        var resolved = Resolve(index, globalId);
        string name = resolved["name"]!.GetValue<string>();
        if (argument == "global-id" && context.Args.Get("expect-name") is { } expected && expected != name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Global ID {globalId} is '{name}', not '{expected}'.");
        return resolved;
    }

    internal static JsonObject Resolve(Dictionary<long, List<JsonObject>> index, uint globalId)
    {
        var hits = index.GetValueOrDefault(globalId) ?? new List<JsonObject>();
        if (hits.Count == 0)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {globalId} on any GPU queue.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events --has-global-id true."));
        if (hits.Count > 1)
            throw new PixCliException(ErrorCodes.EventNotFound, $"Global ID {globalId} names {hits.Count} events; it does not identify one work item.", null,
                new JsonObject { ["candidates"] = new JsonArray(hits.Select(h => (JsonNode)h.DeepClone()).ToArray()) });
        return hits[0].DeepClone().AsObject();
    }

    /// <summary>--replay auto|true|false.</summary>
    public static readonly ParameterSpec Replay = new("replay", "string", false,
        "auto: read PIX's list without a replay and start one only if PIX marks records as needing analysis; true: always replay; false: never.", "auto");

    public static string ReplayMode(OperationContext context) => context.Args.Get("replay") switch
    {
        null or "auto" => "auto",
        "true" => "true",
        "false" => "false",
        var v => throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--replay must be auto, true or false, got '{v}'."),
    };
}

/// <summary>
/// G2.9: PIX's Pipeline view at one work item, binding by binding: stage and slot (PIX's labels),
/// resource, Bound / Referenced / dynamically indexed / invalid descriptor, shader-side and API
/// names, root-signature source (parameter, range, table offset, descriptor heap and index), and
/// out-of-bounds descriptor-heap accesses (PIX_OP_GET_ACTIVE_RESOURCES_LIST). The per-binding
/// state field is kept raw and labelled: PIX does not show it on Windows and leaves it unset; the
/// per-event state is gpu.resource-states (G3.9). L2, build-pinned.
/// </summary>
internal sealed class GpuBindingsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.bindings",
        "Every binding at one work item as PIX's Pipeline view lists it: stage/slot, resource, bound, referenced, dynamically indexed, invalid descriptor, shader and API names, root-signature source (parameter, range, heap, heap index), out-of-bounds heap accesses. L2 (PIX internal request, build-pinned). No replay unless PIX needs one.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            new ParameterSpec("stage", "string", false, "Only bind points of this stage (PIX's stage name: VS, PS, CS, OM, IA, GLOBAL_STATE, API_PARAMETERS, ...)."),
            new ParameterSpec("referenced-only", "bool", false, "Only bind points PIX marks as referenced by the shaders.", "false"),
            GlobalIdTarget.Replay,
            new ParameterSpec("gather-accessed", "bool", false, "First run PIX's Gather Accessed Resources pass (PIX_OP_GATHER_ACCESSED_RESOURCES, instrumented replay of the whole capture), so heap-indexed (bindless) resources and their dynamic-index / invalid / out-of-bounds facts are listed. Implies a replay.", "false"),
            Page.CursorParameter,
            Page.LimitParameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.9" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_ACTIVE_RESOURCES_LIST");
        string? stage = context.Args.Get("stage")?.ToUpperInvariant();
        bool referencedOnly = Bool(context, "referenced-only");
        string replay = GlobalIdTarget.ReplayMode(context);
        bool gather = Bool(context, "gather-accessed");
        if (gather && replay == "false") throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--gather-accessed true needs a replay; it cannot be combined with --replay false.");
        if (gather) replay = "true";
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out uint gid);

        JsonObject Ask(bool analysis) => GpuL2.Request(context, run, analysis ? "bindings-replay" : "bindings", new JsonObject
        {
            ["op"] = "gpu.bindings", ["globalId"] = gid, ["startAnalysis"] = analysis, ["ignoreIncompatibilities"] = ignore,
            ["gatherAccessed"] = gather,
        });
        var data = Ask(replay == "true");
        string why = gather ? "gather-accessed pass requested" : replay == "true" ? "requested" : "not needed";
        if (replay == "auto" && NeedsAnalysis(data))
        {
            data = Ask(true);
            why = "PIX marked records as needing analysis without a replay";
        }

        var all = data["bindPoints"]!.AsArray().Select(b => b!.AsObject()).ToList();
        HeapBacking.AnnotateBindings(context, run, all);
        var items = all
            .Where(b => stage == null || b["stage"]!.GetValue<string>() == stage)
            .Where(b => !referencedOnly || b["referenced"]!.GetValue<bool>())
            .ToList();
        return new JsonObject
        {
            ["event"] = ev,
            ["replay"] = new JsonObject
            {
                ["analysisRunning"] = data["analysisRunning"]!.DeepClone(), ["reason"] = why,
                ["accessedResourcesGathered"] = data["accessedResourcesGathered"]?.DeepClone() ?? false, ["gatherMs"] = data["gatherMs"]?.DeepClone(),
            },
            ["filter"] = new JsonObject { ["stage"] = stage, ["referencedOnly"] = referencedOnly },
            ["summary"] = new JsonObject
            {
                ["bindPoints"] = all.Count,
                ["bound"] = all.Count(b => b["bound"]!.GetValue<bool>()),
                ["referenced"] = all.Count(b => b["referenced"]!.GetValue<bool>()),
                ["invalid"] = all.Count(b => b["invalid"]!.GetValue<bool>()),
                ["dynamicallyIndexed"] = all.Count(b => b["dynamicIndex"]?.GetValue<string>() is "dynamic_resolved" or "dynamic_unresolved"),
                ["outOfBoundsAccesses"] = data["outOfBoundsAccesses"]!.AsArray().Count,
            },
            ["bindPoints"] = page.Apply(items, b => b.DeepClone(), "items"),
            ["outOfBoundsAccesses"] = data["outOfBoundsAccesses"]!.DeepClone(),
            ["raytracingStageCounts"] = data["raytracingStageCounts"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's Pipeline view, verbatim: 'invalid' is PIX's invalid-descriptor mark (the record's HRESULT failed); dynamicIndex is set only for root-signature-sourced records. "
                + "state.status 'not_shown_by_pix_on_windows': PIX's Pipeline view shows no per-binding state for D3D12 on Windows and the engine leaves it unset; per-event states and barriers are gpu.resource-states. "
                + "engineResourceId is PIX's internal id, valid only within one analysis. "
                + "resource.sizeState wrapped_negative: PIX's size wrapped below zero (sizeBytes null, raw kept); when the resource is a heap the binding is heapBacked and resource.placement names the heap offset and the placed resource covering it (gpu.heaps). "
                + "Heap-indexed (SM 6.6 bindless) resources and dynamic-index verdicts on descriptor tables appear only after PIX's Gather Accessed Resources pass "
                + "(--gather-accessed true); heap-indexed records carry no dynamic-index verdict (PIX gives one only to root-signature-sourced records).",
        };
    }

    private static bool NeedsAnalysis(JsonObject data) => data["bindPoints"]!.AsArray().Any(b =>
        b!["needsAnalysis"]!.GetValue<bool>() || b["dynamicIndex"]?.GetValue<string>() == "dynamic_unresolved");

    internal static bool Bool(OperationContext context, string name) => context.Args.Get(name) is { } s
        && (bool.TryParse(s, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false, got '{s}'."));
}
