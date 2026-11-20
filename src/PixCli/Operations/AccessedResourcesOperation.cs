using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.10: resources the shaders of one work item actually accessed (PIX's "Gather Accessed
/// Resources"), including SM 6.6 ResourceDescriptorHeap / SamplerDescriptorHeap indexing and
/// dynamically indexed descriptor tables. Official PIX API: GatherAccessedResources (one
/// instrumented replay pass over the whole capture), then GetAccessedResources on the event's
/// resource views. Each accessed view is marked with whether PIX already resolved it statically.
/// </summary>
internal sealed class GpuAccessedResourcesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.accessed-resources",
        "Resources the shaders of one work item actually accessed, incl. bindless (SM 6.6 descriptor-heap indexing) and dynamically indexed tables: view type, resource, binding kind (root parameter / dynamic heap with heap index / program), stage; each marked static or revealed only by the access pass. PIX API (GatherAccessedResources + GetAccessedResources). Replays with instrumentation.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            new ParameterSpec("only-dynamic", "bool", false, "Only views with a dynamic-heap (bindless) binding.", "false"),
            Page.CursorParameter, Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState, GpuReplayCheckOperation.AdapterId, GpuPixtool.Timeout,
        },
        new[] { "G2.10" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        bool onlyDynamic = GpuBindingsOperation.Bool(context, "only-dynamic");
        var page = Page.From(context);
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.accessed-resources");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        var ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out _);
        request["queueId"] = ev["queueId"]!.GetValue<uint>();
        request["index"] = ev["index"]!.GetValue<int>();
        request["expectName"] = ev["name"]!.GetValue<string>();
        var data = GpuApi.Request(context, run, "accessed-resources", request);

        var staticKeys = data["staticViews"]!.AsArray().Select(v => Key(v!)).ToHashSet(StringComparer.Ordinal);
        var accessed = data["accessedViews"]!.AsArray().Select(v =>
        {
            var o = v!.DeepClone().AsObject();
            bool dynamic = o["bindings"]!.AsArray().Any(b => b!["kind"]?.GetValue<string>() == "dynamic-heap");
            o["dynamicHeap"] = dynamic;
            o["origin"] = staticKeys.Contains(Key(v!)) ? "static" : "access_pass";
            return o;
        }).ToList();
        var items = accessed.Where(v => !onlyDynamic || v["dynamicHeap"]!.GetValue<bool>()).ToList();
        var accessedKeys = data["accessedViews"]!.AsArray().Select(v => Key(v!)).ToHashSet(StringComparer.Ordinal);
        var staticOnly = data["staticViews"]!.AsArray().Where(v => !accessedKeys.Contains(Key(v!))).Select(v => (JsonNode)v!.DeepClone()).ToArray();
        return new JsonObject
        {
            ["event"] = ev,
            ["programType"] = data["programType"]?.DeepClone(),
            ["summary"] = new JsonObject
            {
                ["staticViews"] = data["staticViews"]!.AsArray().Count,
                ["accessedViews"] = accessed.Count,
                ["dynamicHeapViews"] = accessed.Count(v => v["dynamicHeap"]!.GetValue<bool>()),
                ["revealedByAccessPass"] = accessed.Count(v => v["origin"]!.GetValue<string>() == "access_pass"),
            },
            ["views"] = page.Apply(items, v => v.DeepClone(), "items"),
            ["staticViewsNotInAccessedSet"] = new JsonArray(staticOnly),
            ["descriptorHeaps"] = data["descriptorHeaps"]?.DeepClone(),
            ["timings"] = data["accessTimings"]?.DeepClone(),
            ["analysis"] = data["analysis"]?.DeepClone(),
            ["note"] = "PIX API, verbatim: accessed views come from IPixGpuCaptureAnalysis::GetAccessedResources after one GatherAccessedResources pass "
                + "(PIX instruments every shader in the capture and replays it). origin 'static' = PIX already lists the view without the pass "
                + "(root-signature bindings); 'access_pass' = only the instrumented pass reveals it (bindless heap indexing, dynamic indexing). "
                + "kind 'dynamic-heap' carries the heap index the shader used (PIX's GetDescriptorHeap on it answers 0x80070490 on 2610.28, so the heap object is "
                + "left out rather than guessed). staticViewsNotInAccessedSet: views PIX lists statically but not in its accessed set (root constants on the fixture). "
                + "Samplers taken from SamplerDescriptorHeap are not in the PIX API's accessed set; gpu.bindings --gather-accessed true lists them. "
                + "The PIX API reports no out-of-bounds heap index here (its header leaves that as a TODO); see gpu.bindings outOfBoundsAccesses.",
        };
    }

    private static string Key(JsonNode v) =>
        v["viewType"]!.GetValue<string>() + "|" + (v["resource"]?["apiObjectId"]?.ToString() ?? "-") + "|"
        + string.Join(";", v["bindings"]!.AsArray().Select(b => b!["kind"]?.GetValue<string>() + ":" + b["stage"]?.ToJsonString() + ":" + b["descriptorHeapIndex"]?.ToJsonString() + ":" + b["register"]?.ToJsonString()));
}
