using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G6.1: PIX's acceleration structure viewer for one acceleration structure at one work item
/// (a DispatchRays that binds it, or the BuildRaytracingAccelerationStructure that writes it):
/// type, instances (transform, InstanceID, mask, hit group contribution, flags, BLAS index), bottom
/// levels with geometries (triangles: formats, counts, decoded vertices and indices; AABBs),
/// clusters, opacity micromaps, partitions. Geometry data blobs are written to the run directory.
/// The acceleration structure is given by API object id / name, or omitted when PIX lists exactly
/// one acceleration structure bound at the work item. L2 (PIX internal request, build-pinned). Replays.
/// </summary>
internal sealed class GpuAccelerationStructureOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.acceleration-structure",
        "Acceleration structure at one work item (DispatchRays or BuildRaytracingAccelerationStructure): instances with transforms/ids/masks/hit-group offsets/flags, BLAS geometries with decoded vertices and indices, plus the acceleration structures PIX lists as bound there. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses+writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the DispatchRays or acceleration structure build."),
            DrawTarget.ExpectName,
            new ParameterSpec("api-object-id", "int", false, "Acceleration structure buffer (gpu.resources). Default: the single one PIX lists as bound at the work item."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name of that buffer; must identify exactly one resource."),
            new ParameterSpec("before", "bool", false, "true: the acceleration structure before the work item (PIX's Before toggle).", "false"),
            new ParameterSpec("max-instances", "int", false, "Instances listed; totals are always exact.", "256"),
            new ParameterSpec("max-bottom-level", "int", false, "Bottom-level acceleration structures (bottomLevel.items) listed, from --bottom-level-cursor; bottomLevel.total is always exact.", "32"),
            new ParameterSpec("bottom-level-cursor", "int", false, "First bottomLevel item listed (bottomLevel.nextCursor of a previous call).", "0"),
            new ParameterSpec("max-geometries", "int", false, "Geometries listed per BLAS.", "64"),
            new ParameterSpec("max-vertices", "int", false, "Vertices decoded per geometry (indices: 3x).", "64"),
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G6.1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_VIEW_ACCELERATION_STRUCTURE (WinPixAccelerationStructureRequest) + PIX_OP_GET_ACTIVE_RESOURCES_LIST");
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if (idArg != null && nameArg != null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass at most one of --api-object-id or --resource-name.");
        bool before = context.Args.Get("before") is { } b
            ? (bool.TryParse(b, out bool bv) ? bv : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--before must be true or false, got '{b}'."))
            : false;
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        int maxBlas = context.GetInt("max-bottom-level", 32, 0, 1_000_000);
        int blasCursor = context.GetInt("bottom-level-cursor", 0, 0, int.MaxValue);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        ulong? resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : nameArg != null ? GpuResourceOperation.ResolveByName(context, run, nameArg) : null;
        GpuL2.LabelEventSource(context);
        var request = new JsonObject
        {
            ["op"] = "gpu.acceleration-structure",
            ["globalId"] = gid,
            ["before"] = before,
            ["maxInstances"] = context.GetInt("max-instances", 256, 0, 1_000_000),
            ["maxGeometries"] = context.GetInt("max-geometries", 64, 0, 100_000),
            ["maxVertices"] = context.GetInt("max-vertices", 64, 0, 100_000),
            ["artifactDirectory"] = Path.Combine(run.RunDirectory, "acceleration-structure"),
            ["ignoreIncompatibilities"] = ignore,
        };
        if (resourceId != null) request["apiObjectId"] = resourceId;
        var data = GpuL2.Request(context, run, "acceleration-structure", request);
        return new JsonObject
        {
            ["event"] = ev,
            ["before"] = before,
            ["resource"] = data["resource"]?.DeepClone(),
            ["type"] = data["type"]?.DeepClone(),
            ["instances"] = data["instances"]?.DeepClone(),
            ["bottomLevel"] = PageBottomLevel(data["bottomLevel"] as JsonObject, blasCursor, maxBlas),
            ["clusters"] = data["clusters"]?.DeepClone(),
            ["clusteredBottomLevel"] = data["clusteredBottomLevel"]?.DeepClone(),
            ["opacityMicromapArrays"] = data["opacityMicromapArrays"]?.DeepClone(),
            ["partitions"] = data["partitions"]?.DeepClone(),
            ["boundAccelerationStructures"] = data["boundAccelerationStructures"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's acceleration structure view, verbatim: instance transforms are row-major 3x4; blasIndex indexes bottomLevel.items; sizeInVideoMemory is PIX's. "
                + "Vertices and indices are decoded from PIX's geometry data blob (written under the run directory). engineResourceId is PIX's internal id, valid only within one analysis. "
                + "bottomLevel is paged (--bottom-level-cursor / --max-bottom-level); every BLAS's geometry data blob is written regardless.",
        };
    }

    /// <summary>
    /// Pages PIX's bottom-level list like the instance list: total stays exact, items keep their
    /// PIX index (instances' blasIndex refers to it), the next page starts at nextCursor.
    /// </summary>
    internal static JsonObject? PageBottomLevel(JsonObject? bottomLevel, int cursor, int max)
    {
        if (bottomLevel == null) return null;
        var items = bottomLevel["items"] as JsonArray ?? new JsonArray();
        long total = bottomLevel["total"]?.GetValue<long>() ?? items.Count;
        if (total != items.Count)
            throw new PixCliException(ErrorCodes.L2UnexpectedShape, $"PIX's bottom-level list reports total {total} but holds {items.Count} items.");
        var slice = items.Skip(cursor).Take(max).Select(i => i!.DeepClone()).ToArray();
        int next = Math.Min(cursor, items.Count) + slice.Length;
        return new JsonObject
        {
            ["total"] = total,
            ["returned"] = slice.Length,
            ["cursor"] = cursor,
            ["nextCursor"] = next < items.Count ? next : null,
            ["truncated"] = next < items.Count,
            ["items"] = new JsonArray(slice),
        };
    }
}
