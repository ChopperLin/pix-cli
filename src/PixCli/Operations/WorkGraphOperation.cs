using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G6.4: work graph at one DispatchGraph. Program facts from the official PIX API (static
/// document: program type, global root signature, shaders as PIX lists them, state object
/// description when PIX exposes it); nodes from PIX's own views (L2): node list of the Pipeline
/// view (node name, index, array index, shader, entrypoint index) and per node the Work Graph Node
/// Info elements, verbatim. --nodes false skips the L2 part (no replay).
/// </summary>
internal sealed class GpuWorkGraphOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.work-graph",
        "Work graph at one DispatchGraph: program type and global root signature (PIX API, no replay) and the nodes with PIX's node info (name, index, entrypoint, shader, PIX's info elements; L2, build-pinned, replays).",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the DispatchGraph."),
            DrawTarget.ExpectName,
            new ParameterSpec("nodes", "bool", false, "false: program facts only (PIX API, no replay).", "true"),
            new ParameterSpec("node-info", "bool", false, "false: node list without PIX's per-node info elements.", "true"),
            new ParameterSpec("max-nodes", "int", false, "Nodes listed; totals are always exact.", "64"),
            new ParameterSpec("max-elements", "int", false, "Info elements listed per node.", "512"),
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G6.4" });

    public JsonNode Execute(OperationContext context)
    {
        bool nodes = Bool(context, "nodes", true), nodeInfo = Bool(context, "node-info", true);
        if (nodes) GpuL2.Label(context, "PIX_OP_GET_ACTIVE_RESOURCES_LIST + PIX_OP_VIEW_WORKGRAPHS_NODE_INFO (ViewWorkGraphsNodeInfoRequest)");
        else GpuApi.Label(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        var program = GpuApi.Request(context, run, "work-graph-state", new JsonObject
        {
            ["op"] = "gpu.work-graph-state",
            ["queueId"] = ev["queueId"]!.GetValue<uint>(),
            ["index"] = ev["index"]!.GetValue<int>(),
            ["expectName"] = ev["name"]!.GetValue<string>(),
        });
        var result = new JsonObject
        {
            ["event"] = ev,
            ["program"] = new JsonObject
            {
                ["source"] = GpuApi.Source,
                ["programType"] = program["programType"]?.DeepClone(),
                ["globalRootSignature"] = program["globalRootSignature"]?.DeepClone(),
                ["shaders"] = program["shaders"]?.DeepClone(),
                ["stateObject"] = program["stateObject"]?.DeepClone(),
            },
        };
        if (!nodes)
        {
            result["nodes"] = new JsonObject { ["state"] = "not_requested" };
            return result;
        }
        context.Provenance["supportingSources"] = new JsonArray(
            JsonValue.Create("pix-api: event resolution and program state (program type, global root signature; official)"));
        var data = GpuL2.Request(context, run, "work-graph-nodes", new JsonObject
        {
            ["op"] = "gpu.work-graph-nodes",
            ["globalId"] = gid,
            ["nodeInfo"] = nodeInfo,
            ["maxNodes"] = context.GetInt("max-nodes", 64, 0, 100_000),
            ["maxElementsPerNode"] = context.GetInt("max-elements", 512, 0, 100_000),
            ["ignoreIncompatibilities"] = ignore,
        });
        result["nodes"] = data["nodes"]?.DeepClone();
        result["nodeBindPoints"] = data["nodeBindPoints"]?.DeepClone();
        result["session"] = data["session"]?.DeepClone();
        result["note"] = "Node list and info elements are PIX's own (Pipeline view and Work Graph Node Info), verbatim and in PIX's order; entrypointIndex is null for nodes that are not entrypoints.";
        return result;
    }

    private static bool Bool(OperationContext context, string name, bool fallback) =>
        context.Args.Get(name) is not { } s ? fallback
        : bool.TryParse(s, out bool v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false, got '{s}'.");
}
