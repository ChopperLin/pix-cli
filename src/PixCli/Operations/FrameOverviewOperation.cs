using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

internal sealed class GpuFrameOverviewOperation : IOperation
{
    public OperationSpec Spec { get; } = new("gpu.frame-overview",
        "First look at all GPU queues from the static event index. Call counts, indirect children and representative event keys. No program-state scan or replay.",
        "wrapper", "writesLocalArtifacts", GpuApi.Source, new[] { GpuPixtool.Capture, Page.CursorParameter, Page.LimitParameter, GpuPixtool.Timeout }, new[] { "G0.8", "G1.1" });

    internal static bool ShaderCall(string call) => call is "DrawInstanced" or "DrawIndexedInstanced" or "Dispatch" or "DispatchMesh" or "DispatchRays" or "DispatchGraph";

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var page = Page.From(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var queues = GpuApiInventory.Load(context, run, "gpu.document")["queues"]!.AsArray()
            .Where(q => q!["type"]!.GetValue<string>() != "cpu").OrderBy(q => q!["id"]!.GetValue<uint>()).ToList();
        var fetched = GpuApi.PrimeQueues(context, run, queues.Skip(page.Offset).Take(page.Limit).Select(q => q!["id"]!.GetValue<uint>()));
        var result = page.Apply(queues, q =>
        {
            uint id = q!["id"]!.GetValue<uint>();
            var (queue, events) = GpuApi.LoadEvents(context, run, id);
            var items = events.Where(e => e.GlobalId.HasValue).ToList();
            var calls = new JsonObject();
            var candidates = new JsonArray();
            var indirectParents = new GpuEvent?[events.Count];
            foreach (var e in events)
            {
                if (e.Parent < 0) continue;
                var parent = events[e.Parent];
                indirectParents[e.Index] = GpuMarkerWorkOperation.CallName(parent.Name) == "ExecuteIndirect" ? parent : indirectParents[parent.Index];
            }
            foreach (var group in items.GroupBy(e => GpuMarkerWorkOperation.CallName(e.Name)).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                calls[group.Key] = group.Count();
                if (!ShaderCall(group.Key) && group.Key != "ExecuteIndirect") continue;
                foreach (var e in new[] { group.First(), group.Last() }.DistinctBy(e => e.Index))
                {
                    var candidate = e.ToJson(false);
                    candidate["queueId"] = id;
                    candidate["indirectParentGlobalId"] = indirectParents[e.Index]?.GlobalId;
                    candidates.Add(candidate);
                }
            }
            var summary = queue.DeepClone().AsObject();
            summary["workItems"] = items.Count;
            summary["calls"] = calls;
            summary["indirectShaderChildren"] = items.Count(e => indirectParents[e.Index] != null && ShaderCall(GpuMarkerWorkOperation.CallName(e.Name)));
            summary["candidates"] = candidates;
            summary["eventIndexCache"] = fetched.Contains(id) ? "miss" : context.Provenance["cache"]?.DeepClone();
            return summary;
        }, "queues");
        result["replayCount"] = 0;
        result["dispatchGroupCounts"] = "not collected; gpu.event exposes direct arguments and gpu.indirect-args decodes indirect buffers";
        return result;
    }
}
