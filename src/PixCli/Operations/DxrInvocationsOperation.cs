using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G6.3: PIX's DXR Invocations view for one DispatchRays: invocation totals (in the event and in
/// PIX's log), counts per shader kind, and the logged invocations (shader kind, DispatchRaysIndex,
/// ray origin/direction, TMin, TCurrent, ray flags) filtered by kind and/or ray index, paged in
/// DispatchRaysIndex order (z, y, x; PIX's log order within a ray, kept as logPosition). The complete log is written to the run directory (.bin as PIX returned it, .csv).
/// L2 (PIX internal request, build-pinned). Replays.
/// </summary>
internal sealed class GpuDxrInvocationsOperation : IOperation
{
    private static readonly string[] Kinds = { "Intersection", "AnyHit", "ClosestHit", "Miss", "Callable", "RayGeneration" };

    public OperationSpec Spec { get; } = new(
        "gpu.dxr-invocations",
        "DXR shader invocations of one DispatchRays: totals, counts per shader kind, and each logged invocation (kind, DispatchRaysIndex, ray origin/direction, TMin, TCurrent, flags), filtered by --shader-kind / --ray-index and paged; full log written to the run directory. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses+writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the DispatchRays."),
            DrawTarget.ExpectName,
            new ParameterSpec("shader-kind", "string", false, "Only this kind: " + string.Join(", ", Kinds) + "."),
            new ParameterSpec("ray-index", "list", false, "Only this DispatchRaysIndex: x,y[,z]."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G6.3" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_DXR_INVOCATIONS (WinPixDxrInvocationsRequest)");
        string? kind = context.Args.Get("shader-kind");
        if (kind != null && !Kinds.Contains(kind)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--shader-kind must be one of {string.Join(", ", Kinds)}.");
        int[]? ray = null;
        if (context.Args.Get("ray-index") is { } ri)
        {
            var parts = ri.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > 3 || parts.Any(p => !int.TryParse(p, out int v) || v < 0))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--ray-index must be x,y or x,y,z (non-negative integers), got '{ri}'.");
            ray = parts.Select(int.Parse).ToArray();
        }
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var request = new JsonObject
        {
            ["op"] = "gpu.dxr-invocations", ["globalId"] = gid, ["cursor"] = page.Offset, ["limit"] = page.Limit,
            ["artifactDirectory"] = Path.Combine(run.RunDirectory, "dxr-invocations"), ["ignoreIncompatibilities"] = ignore,
        };
        if (kind != null) request["shaderKind"] = kind;
        if (ray != null) { request["x"] = ray[0]; request["y"] = ray[1]; if (ray.Length == 3) request["z"] = ray[2]; }
        var data = GpuL2.Request(context, run, "dxr-invocations", request);
        var entries = data["entries"]!.AsObject();
        return new JsonObject
        {
            ["event"] = ev,
            ["invocationsInEvent"] = data["invocationsInEvent"]?.DeepClone(),
            ["invocationsInLog"] = data["invocationsInLog"]?.DeepClone(),
            ["logTruncated"] = data["logTruncated"]?.DeepClone(),
            ["countsByShaderKind"] = data["countsByShaderKind"]?.DeepClone(),
            ["filter"] = data["filter"]?.DeepClone(),
            ["total"] = entries["total"]?.DeepClone(),
            ["returned"] = entries["returned"]?.DeepClone(),
            ["cursor"] = entries["cursor"]?.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["nextCursor"] = entries["nextCursor"] is JsonValue nc ? nc.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["truncated"] = entries["truncated"]?.DeepClone(),
            ["invocations"] = entries["items"]?.DeepClone(),
            ["artifacts"] = data["artifacts"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's invocation log, verbatim, ordered by DispatchRaysIndex (z, y, x) because PIX's own log order is the GPU's and changes between replays (logPosition keeps it). "
                + "logTruncated means PIX logged fewer invocations than the event ran.",
        };
    }
}
