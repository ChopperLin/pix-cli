using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

internal sealed class GpuShaderIndexOperation : IOperation
{
    public OperationSpec Spec { get; } = new("gpu.shader-index", "Static shader and PSO index within a queue window. Groups by stage and PIX content hash when available. Returns representative Global IDs for gpu.shader-disassembly.",
        "wrapper", "writesLocalArtifacts", GpuApi.Source, new[] { GpuPixtool.Capture, GpuApi.QueueId,
            new ParameterSpec("from-global-id", "int", false, "Inclusive start."),
            new ParameterSpec("to-global-id", "int", false, "Inclusive end."),
            new ParameterSpec("pso-id", "int", false, "Exact pipeline state object ID."),
            Page.CursorParameter, Page.LimitParameter, GpuPixtool.Timeout }, new[] { "G2.2", "G2.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var (from, to) = GpuFrameOutlineOperation.Bounds(context);
        var psoId = GpuShaderReferencesOperation.Optional(context, "pso-id");
        var page = Page.From(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, items, _) = GpuFrameOutlineOperation.Scan(context, run, from, to, true);
        var records = items.Where(i => psoId == null || i["pipelineState"]?["apiObjectId"]?.GetValue<ulong>() == psoId)
            .SelectMany(i => (i["shaders"] as JsonArray ?? new JsonArray()).Select(s => (Event: i, Shader: s!)));
        var groups = records.GroupBy(x =>
        {
            string? hash = x.Shader["hash"]?.GetValue<string>();
            bool hasHash = !string.IsNullOrEmpty(hash) && hash.Any(c => c != '0');
            return (Stage: x.Shader["stage"]!.GetValue<string>(), Hash: hasHash ? hash : null,
                LocalId: hasHash ? null : x.Shader["shaderId"]?.GetValue<ulong>());
        }).OrderBy(g => g.Key.Stage, StringComparer.Ordinal).ThenBy(g => g.Key.Hash, StringComparer.Ordinal).ThenBy(g => g.Key.LocalId).ToList();
        var result = page.Apply(groups, g =>
        {
            var pipelines = g.GroupBy(x => x.Event["pipelineState"]?["apiObjectId"]?.GetValue<ulong>()).OrderBy(p => p.Key).ToList();
            return new JsonObject { ["stage"] = g.Key.Stage, ["hash"] = g.Key.Hash, ["shaderId"] = g.First().Shader["shaderId"]?.DeepClone(),
                ["globalId"] = g.First().Event["globalId"]!.DeepClone(), ["queueId"] = queue["id"]!.DeepClone(),
                ["workItems"] = g.Select(x => x.Event["index"]!.GetValue<int>()).Distinct().Count(), ["pipelineStateCount"] = pipelines.Count,
                ["pipelinesTruncated"] = pipelines.Count > 16,
                ["pipelines"] = new JsonArray(pipelines.Take(16).Select(p => (JsonNode)new JsonObject
                { ["apiObjectId"] = p.Key, ["representativeGlobalId"] = p.First().Event["globalId"]!.DeepClone() }).ToArray()) };
        }, "shaders");
        result["queue"] = queue.DeepClone();
        result["fromGlobalId"] = from;
        result["toGlobalId"] = to;
        result["shaderWorkItemsScanned"] = items.Count;
        result["workItemsWithUnavailableShaderList"] = items.Count(i => i["shaders"] is not JsonArray);
        return result;
    }
}
