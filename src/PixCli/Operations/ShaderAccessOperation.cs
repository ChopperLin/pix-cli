using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

internal sealed class GpuShaderAccessOperation : IOperation
{
    public OperationSpec Spec { get; } = new("gpu.shader-access",
        "Correlate DXIL resource instructions with root DWORDs at one event. Returns static candidate heap slots, IL lines and shader hashes. An optional matching pixtool C++ export resolves slots to resource IDs at submission.",
        "wrapper", "writesLocalArtifacts", GpuL2.Source, new[] { GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            GpuApi.QueueId, new ParameterSpec("stage", "string", false, "Shader stage, e.g. cs."),
            new ParameterSpec("cpp-receipt", "path", false, "Successful gpu.export-cpp JSON envelope for the same capture and build."),
            new ParameterSpec("api-object-id", "int", false, "Only instructions with a resolved reference to this resource."),
            new ParameterSpec("role", "string", false, "read_candidate, write_candidate or read_modify_write_candidate."),
            GpuL2.Flags, GpuReplayCheckOperation.AdapterId, Page.CursorParameter, Page.LimitParameter, GpuPixtool.Timeout }, new[] { "G2.12", "G2.13", "G0.7" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_SHADER_REFS + PIX_OP_GET_SHADER_DATA + PIX_OP_GET_SHADER_IL_DISASSEMBLY + PIX_OP_VIEW_ROOT_CONSTANTS (one L2 session)");
        var page = Page.From(context);
        var id = GpuShaderReferencesOperation.Optional(context, "api-object-id");
        string? role = context.Args.Get("role");
        if (role is not (null or "read_candidate" or "write_candidate" or "read_modify_write_candidate"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Unknown instruction role.");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        uint? requestedQueue = GpuApi.ParseQueueId(context);
        GpuL2.AdapterId(context, new JsonObject());
        string? stageArg = context.Args.Get("stage");
        string? stage = stageArg == null ? null : GpuShaderDisassemblyOperation.StageAliases.GetValueOrDefault(stageArg, stageArg.ToUpperInvariant());
        string? receipt = context.Args.Get("cpp-receipt");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        if (receipt != null)
            ExportedDescriptorMap.ValidateReceipt(receipt, run.Capture, run.Install.Admission!.BuildTag);

        GpuL2.LabelEventSource(context);
        JsonObject ev;
        uint gid;
        if (requestedQueue != null)
        {
            ev = DrawTarget.Resolve(context, run, out gid);
        }
        else
        {
            var index = GpuL2.GlobalIdIndex(context, run);
            ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out gid);
        }

        var (batchItems, batch) = GpuL2.RequestBatch(context, run, "shader-access", new[]
        {
            new JsonObject { ["op"] = "gpu.shader-disassembly", ["globalId"] = gid, ["ignoreIncompatibilities"] = ignore },
            new JsonObject { ["op"] = "gpu.root-constants", ["globalId"] = gid, ["startAnalysis"] = true, ["ignoreIncompatibilities"] = ignore },
        }, ignore);
        foreach (var item in batchItems)
        {
            if (item.Ok) continue;
            var err = item.Error!;
            throw new PixCliException(err["code"]!.GetValue<string>(), err["message"]!.GetValue<string>(),
                err["recovery"]?.DeepClone() as JsonObject, err["details"]?.DeepClone() as JsonObject);
        }

        var disasmData = batchItems[0].Data!;
        var rootsData = batchItems[1].Data!;
        var atGid = disasmData["shadersAtGlobalId"]!.AsArray().Select(s => s!.AsObject()).ToList();
        var rawShaders = disasmData["shaders"]!.AsArray().Select(s => s!.AsObject())
            .Where(s => stage == null || string.Equals(s["stage"]!.GetValue<string>(), stage, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rawShaders.Count == 0)
            throw new PixCliException(ErrorCodes.ResourceNotFound,
                $"PIX's shader references list no {(stage != null ? stage + " shader" : "shader")} at Global ID {gid}.", null,
                new JsonObject { ["shadersAtGlobalId"] = new JsonArray(atGid.Select(s => (JsonNode)s.DeepClone()).ToArray()) });

        string disasmDir = Path.Combine(run.RunDirectory, "shader-disassembly");
        Directory.CreateDirectory(disasmDir);
        var rootConstants = new JsonArray(rootsData["rootConstants"]!.AsArray().Select(c => (JsonNode)GpuRootConstantsOperation.Row(c!.AsObject())).ToArray());

        var shaders = new JsonArray();
        var rows = new List<JsonObject>();
        foreach (var rawShader in rawShaders)
        {
            var shader = GpuShaderDisassemblyOperation.Summarize(rawShader, disasmDir);
            var summary = new JsonObject { ["shaderId"] = shader["shaderId"]!.DeepClone(), ["stage"] = shader["stage"]!.DeepClone(),
                ["sha256"] = shader["shaderBlob"]?["sha256"]?.DeepClone() };
            shaders.Add(summary);
            if (shader["ilType"]?.ToString() != "DXIL" || shader["il"]?["text"]?["path"] is not JsonValue path)
            {
                summary["status"] = "unsupported_or_unavailable_il";
                continue;
            }
            string file = path.GetValue<string>();
            var (instructions, threads) = DxilHeapAccess.Read(file, rootConstants, shader["stage"]!.GetValue<string>());
            summary["status"] = "scanned";
            summary["threadsPerGroup"] = threads;
            summary["instructions"] = instructions.Count;
            summary["il"] = shader["il"]!["text"]!.DeepClone();
            foreach (var row in instructions)
            {
                row["shaderId"] = shader["shaderId"]!.DeepClone();
                row["stage"] = shader["stage"]!.DeepClone();
                rows.Add(row);
            }
        }

        ExportedDescriptorMap.Result? mapped = null;
        if (receipt != null)
        {
            var (queue, events) = GpuApi.LoadEvents(context, run, ev["queueId"]!.GetValue<uint>());
            var command = events[ev["index"]!.GetValue<int>()];
            for (int parent = command.Parent; parent >= 0; parent = events[parent].Parent)
                if (GpuMarkerWorkOperation.CallName(events[parent].Name) == "ExecuteIndirect" && events[parent].GlobalId != null)
                { command = events[parent]; break; }
            var slots = rows.Where(r => r["descriptorIndex"] != null).Select(r => r["descriptorIndex"]!.GetValue<uint>()).ToHashSet();
            mapped = ExportedDescriptorMap.Read(receipt, run.Capture, run.Install.Admission!.BuildTag, checked((uint)command.GlobalId!.Value),
                GpuMarkerWorkOperation.CallName(command.Name), slots);
            context.Provenance["descriptorSource"] = new JsonObject { ["source"] = "pixtool export-to-cpp",
                ["sourceSupport"] = "official export; unsupported generated-source parser pinned to WinPIX_release_2610.28001",
                ["receipt"] = Path.GetFullPath(receipt), ["commandGlobalId"] = command.GlobalId, ["queueId"] = queue["id"]!.DeepClone() };
        }
        foreach (var row in rows)
        {
            var descriptor = row["descriptorIndex"] is JsonValue slot ? mapped?.Slots.GetValueOrDefault(slot.GetValue<uint>()) : null;
            row["heapId"] = mapped?.HeapId;
            row["resource"] = descriptor?.DeepClone();
            row["resolution"] = row["descriptorIndex"] == null ? "unknown_index_or_binding" : descriptor?["apiObjectId"] == null ? "unknown_resource" : "resolved";
        }
        var selected = rows.Where(r => (role == null || r["role"]?.ToString() == role) && (id == null || r["resource"]?["apiObjectId"]?.GetValue<ulong>() == id)).ToList();
        var result = page.Apply(selected, r => r, "instructions");
        result["event"] = ev.DeepClone();
        result["shaders"] = shaders;
        result["eligibleInstructions"] = rows.Count;
        result["unresolvedInstructions"] = rows.Count(r => r["resolution"]!.ToString() != "resolved");
        result["descriptorReason"] = mapped?.Reason;
        result["evidence"] = "static_shader_instruction";
        result["dynamicAccess"] = "not_collected";
        result["timings"] = GpuL2.BatchTimings(batch, batchItems);
        result["note"] = "Covers recognized DXIL resource instruction forms. Dispatch dimensions, branch visits and executed reads/writes require separate evidence.";
        return result;
    }
}
