using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.11: PIX's State view at one work item (PIX_OP_GET_D3D_STATE): the full D3D state tree
/// (root signature and root arguments, descriptor heaps, PSO, viewports, scissors, rasterizer,
/// shading rate and shading-rate image, blend and blend factor, topology, render targets,
/// depth-stencil and stencil refs, vertex/index buffers), each element with PIX's Modified /
/// Redundant Write verdict against the work item PIX compares it with (the queue's previous Global
/// ID, or --previous-global-id), and a plain path-wise comparison. L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuD3DStateOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.d3d-state",
        "PIX's State view at one work item: every D3D state element (viewports, scissors, blend factor, stencil refs, topology, shading rate, IA/OM bindings, root arguments, ...) as a path with value, PIX's modified / redundant-write verdict and a path-wise comparison with the previous Global ID. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            new ParameterSpec("previous-global-id", "int", false, "Compare with this work item instead of PIX's choice (the queue's previous Global ID)."),
            new ParameterSpec("path-prefix", "string", false, "Only elements whose path starts with this (e.g. 'Viewports', 'Shading Rate', 'Blend/BlendFactor')."),
            new ParameterSpec("changed-only", "bool", false, "Only elements whose value differs from (or is absent at) the same path of the compared work item.", "false"),
            Page.CursorParameter,
            new ParameterSpec("limit", "int", false, $"Page size, 1..{Page.MaxLimit}.", "200"),
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.11" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_D3D_STATE (GpuD3DStateRequest)");
        string? prefix = context.Args.Get("path-prefix");
        bool changedOnly = GpuBindingsOperation.Bool(context, "changed-only");
        int limit = context.GetInt("limit", 200, 1, Page.MaxLimit);
        var page = Page.From(context) with { Limit = limit };
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out uint gid);
        var request = new JsonObject { ["op"] = "gpu.d3d-state", ["globalId"] = gid, ["ignoreIncompatibilities"] = ignore };
        if (context.Args.Get("previous-global-id") != null)
        {
            GlobalIdTarget.Resolve(context, run, index, "previous-global-id", out uint prevArg);
            request["previousGlobalId"] = prevArg;
        }
        var data = GpuL2.Request(context, run, "d3d-state", request);
        long prev = data["previousGlobalId"]!.GetValue<long>();
        var compared = new JsonObject { ["globalId"] = prev, ["source"] = data["previousSource"]!.DeepClone() };
        GlobalIdEvents.Attach(compared, prev, index);

        var all = data["elements"]!.AsArray().Select(e => e!.AsObject()).ToList();
        var items = all
            .Where(e => prefix == null || e["path"]!.GetValue<string>().StartsWith(prefix, StringComparison.Ordinal))
            .Where(e => !changedOnly || e["previousAtPath"]?.GetValue<string>() is "different" or "absent")
            .ToList();
        return new JsonObject
        {
            ["event"] = ev,
            ["comparedWith"] = compared,
            ["sections"] = new JsonArray(all.Where(e => e["level"]!.GetValue<int>() == 0)
                .Select(e => (JsonNode)new JsonObject { ["path"] = e["path"]!.DeepClone(), ["value"] = e["value"]?.DeepClone() }).ToArray()),
            ["summary"] = new JsonObject
            {
                ["elements"] = all.Count,
                ["comparedElements"] = data["previousElementCount"]!.DeepClone(),
                ["pixModified"] = all.Count(e => e["pixState"]?.GetValue<string>() == "modified"),
                ["pixRedundantWrite"] = all.Count(e => e["pixState"]?.GetValue<string>() == "redundant_write"),
                ["setAtEvent"] = all.Count(e => e["setAtEvent"]!.GetValue<bool>()),
                ["differentAtPath"] = all.Count(e => e["previousAtPath"]?.GetValue<string>() == "different"),
                ["absentAtPath"] = all.Count(e => e["previousAtPath"]?.GetValue<string>() == "absent"),
            },
            ["filter"] = new JsonObject { ["pathPrefix"] = prefix, ["changedOnly"] = changedOnly },
            ["elements"] = page.Apply(items, e => e.DeepClone(), "items"),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's State view, verbatim. pixState is PIX's own verdict (StateView): elements are paired by position, 'modified' when the paired element is missing or its value differs "
                + "(PIX also marks every group row without a value), else 'redundant_write' when PIX's setState flag is set; when the two trees differ in shape (e.g. a clear vs a draw) every element reads as modified. "
                + "previousAtPath is the plain comparison by path (same / different / absent). Values are PIX's display values (numbers or text such as '<Not set>').",
        };
    }
}
