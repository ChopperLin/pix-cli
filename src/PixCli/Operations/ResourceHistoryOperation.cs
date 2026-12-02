using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G3.5: the GPU work items that use one resource, from the static capture document (no replay).
/// Usages come from an exact scan (API call parameters naming the resource object, and views PIX
/// resolves as bound at draws/dispatches). PIX's own per-resource binding list is the oracle: its
/// event field is unusable on 2610.28 (only the enclosing marker name is set), so it is reconciled
/// by (binding kind, marker) and any PIX binding the scan did not find is reported as unmatched.
/// </summary>
internal sealed class GpuResourceHistoryOperation : IOperation
{
    public GpuResourceHistoryOperation(bool edges = false)
    {
        Edges = edges;
        var parameters = new List<ParameterSpec>
        {
            GpuPixtool.Capture,
            new("api-object-id", "int", false, "Resource id (gpu.resources / gpu.state). One of --api-object-id / --resource-name."),
            new("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new("queue-id", "int", false, "Only this PIX API queue (from gpu.info). Default: every GPU queue."),
        };
        if (!edges)
            parameters.Add(new("include-pix-bindings", "bool", false, "Also return PIX's raw per-view binding list.", "false"));
        parameters.AddRange(new[]
        {
            new ParameterSpec("from-global-id", "int", false, edges
                ? "Only edges with Global ID >= this (inclusive)."
                : "Only usages with Global ID >= this (inclusive). The reconciliation stays over the whole resource."),
            new ParameterSpec("to-global-id", "int", false, edges
                ? "Only edges with Global ID <= this (inclusive)."
                : "Only usages with Global ID <= this (inclusive)."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        });
        Spec = new(
            edges ? "gpu.resource-edges" : "gpu.resource-history",
            edges ? "Static evidence linking one resource to events in the selected range. Each edge includes its view or API parameter, role and evidence class. No replay." : "GPU work items that use one resource: barriers, copies and other calls naming it, and draws/dispatches binding it (view type, stage, register), reconciled against PIX's own binding list. No replay.",
            "atom", "writesLocalArtifacts", GpuApi.Source,
            parameters,
            new[] { "G3.5" });
    }

    private bool Edges { get; }
    public OperationSpec Spec { get; }

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --resource-name.");
        bool includePix = context.Args.Get("include-pix-bindings") is { } s
            && (bool.TryParse(s, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--include-pix-bindings must be true or false."));
        uint? queueId = GpuApi.ParseQueueId(context);
        var page = Page.From(context);
        long? fromGid = OptionalGlobalId(context, "from-global-id"), toGid = OptionalGlobalId(context, "to-global-id");
        if (fromGid != null && toGid != null && fromGid > toGid)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--from-global-id {fromGid} is greater than --to-global-id {toGid}.");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);

        var request = new JsonObject { ["op"] = "gpu.resource-history", ["apiObjectId"] = resourceId };
        if (queueId != null) request["queueId"] = queueId.Value;
        if (Edges)
        {
            request["edgesOnly"] = true;
            request["fromGlobalId"] = fromGid;
            request["toGlobalId"] = toGid;
        }
        var data = GpuApi.Request(context, run, "resource-history", request);

        var allUsages = data["usages"]!.AsArray().Select(u => u!).ToList();
        if (Edges)
        {
            var edges = new List<JsonObject>();
            foreach (var usage in allUsages)
            {
                JsonObject Edge(string evidence, string role, JsonNode fact) => new()
                {
                    ["queueId"] = usage["queueId"]!.DeepClone(), ["index"] = usage["index"]!.DeepClone(),
                    ["globalId"] = usage["globalId"]!.DeepClone(), ["call"] = usage["name"]!.DeepClone(),
                    ["apiObjectId"] = resourceId, ["evidence"] = evidence, ["role"] = role, ["fact"] = fact.DeepClone(),
                };
                foreach (var view in usage["boundViews"]?.AsArray() ?? new JsonArray())
                {
                    string role = view!["viewType"]!.GetValue<string>() switch
                    {
                        "PIX_RESOURCE_RENDER_TARGET_VIEW" or "PIX_RESOURCE_DEPTH_STENCIL_VIEW" => "output_candidate",
                        "PIX_RESOURCE_SHADER_RESOURCE_VIEW" or "PIX_RESOURCE_CONSTANT_BUFFER_VIEW" => "input_candidate",
                        "PIX_RESOURCE_UNORDERED_ACCESS_VIEW" => "read_or_write_candidate",
                        _ => "unknown",
                    };
                    edges.Add(Edge("static_binding", role, view));
                }
                foreach (var parameter in usage["apiParameters"]?.AsArray() ?? new JsonArray())
                {
                    string call = GpuMarkerWorkOperation.CallName(usage["name"]!.GetValue<string>());
                    string path = parameter!["parameter"]?.GetValue<string>() ?? "";
                    bool copy = call.StartsWith("Copy", StringComparison.Ordinal) || call.StartsWith("ResolveSubresource", StringComparison.Ordinal);
                    bool transition = call is "Barrier" or "ResourceBarrier" && (path.Contains("Transition/") || parameter["context"]?["Type"]?.ToString()?.Contains("TRANSITION") == true);
                    edges.Add(Edge(copy ? "copy" : transition ? "state_transition" : "api_parameter",
                        !copy ? "reference" : path.Contains("Dst", StringComparison.OrdinalIgnoreCase) ? "destination"
                        : path.Contains("Src", StringComparison.OrdinalIgnoreCase) ? "source" : "unknown", parameter));
                }
            }
            var edgePage = page.Apply(edges, e => e, "edges");
            edgePage["resource"] = data["resource"]!.DeepClone();
            edgePage["scope"] = data["scope"]!.DeepClone();
            edgePage["fromGlobalId"] = fromGid;
            edgePage["toGlobalId"] = toGid;
            edgePage["dynamicAccess"] = "not_collected";
            return edgePage;
        }
        var usages = InRange(allUsages, fromGid, toGid);
        var result = new JsonObject
        {
            ["resource"] = data["resource"]!.DeepClone(),
            ["scope"] = data["scope"]!.DeepClone(),
            ["globalIdRange"] = fromGid == null && toGid == null ? null : new JsonObject
            {
                ["from"] = fromGid,
                ["to"] = toGid,
                ["inclusive"] = true,
                ["usagesInRange"] = usages.Count,
                ["usagesAll"] = allUsages.Count,
                ["note"] = "usages.total counts the range; the reconciliation below is over all usages of the resource.",
            },
            ["usages"] = page.Apply(usages, u => u.DeepClone(), "items"),
            ["reconciliation"] = data["reconciliation"]!.DeepClone(),
            ["note"] = "Usages are exact matches: API call parameters naming the resource (obj#id) and views bound at the work item. "
                + "PIX's per-resource bindings carry no event identity on 2610.28 (only the enclosing marker name), so they are reconciled by (kind, marker); "
                + "RTV/DSV clears name a descriptor, not the resource, and appear as unmatched with candidates. No read/write interpretation is made.",
        };
        if (includePix) result["pixBindings"] = data["pixBindings"]!.DeepClone();
        result["hostTimings"] = data["timings"]?.DeepClone();
        return result;
    }

    private static long? OptionalGlobalId(OperationContext context, string name) =>
        context.Args.Get(name) is { } s
            ? (long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long v) ? v
                : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a non-negative integer, got '{s}'."))
            : null;

    /// <summary>Usages whose Global ID lies in [from, to] (either bound optional). Order is kept.</summary>
    internal static List<JsonNode> InRange(IReadOnlyList<JsonNode> usages, long? from, long? to) =>
        usages.Where(u => u["globalId"] is JsonValue g && g.GetValue<long>() is long gid && (from == null || gid >= from) && (to == null || gid <= to)).ToList();
}
