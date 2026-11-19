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
    public OperationSpec Spec { get; } = new(
        "gpu.resource-history",
        "GPU work items that use one resource: barriers, copies and other calls naming it, and draws/dispatches binding it (view type, stage, register), reconciled against PIX's own binding list. No replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("api-object-id", "int", false, "Resource id (gpu.resources / gpu.state). One of --api-object-id / --resource-name."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new ParameterSpec("queue-id", "int", false, "Only this PIX API queue (from gpu.info). Default: every GPU queue."),
            new ParameterSpec("include-pix-bindings", "bool", false, "Also return PIX's raw per-view binding list.", "false"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G3.5" });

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

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);

        var request = new JsonObject { ["op"] = "gpu.resource-history", ["apiObjectId"] = resourceId };
        if (queueId != null) request["queueId"] = queueId.Value;
        var data = GpuApi.Request(context, run, "resource-history", request);

        var usages = data["usages"]!.AsArray().Select(u => u!).ToList();
        var result = new JsonObject
        {
            ["resource"] = data["resource"]!.DeepClone(),
            ["scope"] = data["scope"]!.DeepClone(),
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
}
