using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G0.9: the Screenshot pane's planes. PIX 2610.28's GoldImageRequest fills only the primary plane
/// from IPixGpuCaptureDocument::GetCapturedScreenshot and leaves PresentGpuId invalid, so the
/// GUI's secondary / HDR / SDR planes and "Go to Present Event" are never populated; the atom
/// reports the primary plane (raw pixels, format, pitch, optional PNG) and those states as such.
/// </summary>
internal sealed class GpuScreenshotPlanesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.screenshot-planes",
        "Screenshot planes of a GPU capture as PIX's Screenshot pane has them: the primary plane's raw pixels, DXGI format, size and row pitch (PIX API), optional PNG; secondary / HDR / SDR planes and the Present event with PIX 2610.28's state. No replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[] { GpuPixtool.Capture, new ParameterSpec("png", "bool", false, "Also write the primary plane as PNG.", "false"), GpuPixtool.Timeout },
        new[] { "G0.9" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        bool png = PixtoolAtoms.GetBool(context, "png", false);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string bin = run.Artifact("screenshot.primary.bin");
        var data = GpuApi.Request(context, run, "screenshot", new JsonObject { ["op"] = "gpu.screenshot", ["outPath"] = Path.GetFullPath(bin) });
        JsonObject primary;
        if (data["state"]?.GetValue<string>() != "present")
            primary = new JsonObject { ["plane"] = "primary", ["state"] = "absent", ["hresult"] = data["hresult"]?.DeepClone(), ["message"] = data["message"]?.DeepClone() };
        else
        {
            primary = new JsonObject
            {
                ["plane"] = "primary",
                ["state"] = "present",
                ["width"] = data["width"]!.DeepClone(),
                ["height"] = data["height"]!.DeepClone(),
                ["format"] = data["format"]!.DeepClone(),
                ["rowPitchBytes"] = data["rowPitchBytes"]!.DeepClone(),
                ["artifact"] = data["artifact"]!.DeepClone(),
            };
            if (png)
            {
                byte[] bytes = File.ReadAllBytes(bin);
                string pngPath = run.Artifact("screenshot.primary.png");
                primary["png"] = TexelDecoder.TryWritePng(bytes, data["format"]!.GetValue<string>(), data["width"]!.GetValue<int>(), data["height"]!.GetValue<int>(), data["rowPitchBytes"]!.GetValue<int>(), pngPath, out string? enc)
                    ? PngInfoWith(pngPath, enc)
                    : new JsonObject { ["error"] = "png.unsupported_format", ["format"] = data["format"]!.DeepClone() };
            }
        }
        const string basis = "PIX 2610.28's Screenshot pane (GoldImageRequest) fills only the primary plane from IPixGpuCaptureDocument::GetCapturedScreenshot; GoldImageType Secondary / HDR / SDR exist in the GUI but are never populated";
        return new JsonObject
        {
            ["planes"] = new JsonArray(
                primary,
                new JsonObject { ["plane"] = "secondary", ["state"] = "unavailable", ["basis"] = basis },
                new JsonObject { ["plane"] = "hdr", ["state"] = "unavailable", ["basis"] = basis },
                new JsonObject { ["plane"] = "sdr", ["state"] = "unavailable", ["basis"] = basis }),
            ["presentEvent"] = new JsonObject
            {
                ["state"] = "unavailable",
                ["basis"] = "GoldImageRequest sets PresentGpuId to GpuId.Invalid in 2610.28, so the GUI's Go to Present Event is always disabled; the Present call is in gpu.events (name Present).",
            },
            ["oracle"] = "gpu.screenshot (pixtool save-screenshot) writes the same capture-time image as PNG",
        };
    }

    private static JsonObject PngInfoWith(string path, string? encoding)
    {
        var info = PngInfo.Validate(path);
        info["encoding"] = encoding;
        return info;
    }
}

/// <summary>
/// G1.9: PIX's "Copy as HLSL define" and "Copy as HLSL state object" for a root signature
/// (PIX_OP_GET_ROOTSIGNATURE_HLSL), named by API object id or by the work item it is bound at
/// (resolved through the official PIX API program state). L2, build-pinned. No replay.
/// </summary>
internal sealed class GpuRootSignatureHlslOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.root-signature-hlsl",
        "HLSL text of a root signature as PIX's API object viewer copies it: #define RootSig form and state-object (GlobalRootSignature) form. By --api-object-id or the root signature bound at --global-id. L2 (PIX internal request, build-pinned). No replay.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("api-object-id", "int", false, "Root signature API object id. One of --api-object-id / --global-id."),
            new ParameterSpec("global-id", "int", false, "Work item whose bound root signature (PIX API program state) to render."),
            DrawTarget.ExpectName,
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "G1.9" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_ROOTSIGNATURE_HLSL (RootSignatureToHlslRequest)");
        string? idArg = context.Args.Get("api-object-id");
        if ((idArg == null) == (context.Args.Get("global-id") == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --global-id.");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong id;
        JsonObject? resolvedFrom = null;
        if (idArg != null)
            id = ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'.");
        else
        {
            var ev = DrawTarget.Resolve(context, run, out uint gid);
            // PSO programs: the program state's root signature; state objects: the global root signature.
            string evName = ev["name"]!.GetValue<string>();
            string op = evName.StartsWith("DispatchRays", StringComparison.Ordinal) ? "gpu.raytracing-state"
                      : evName.StartsWith("DispatchGraph", StringComparison.Ordinal) ? "gpu.work-graph-state" : "gpu.program-state";
            string key = op == "gpu.program-state" ? "rootSignature" : "globalRootSignature";
            var state = GpuApi.Request(context, run, op.Replace("gpu.", ""), new JsonObject
            {
                ["op"] = op, ["queueId"] = ev["queueId"]!.GetValue<uint>(), ["index"] = ev["index"]!.GetValue<int>(), ["expectName"] = evName,
            });
            if (state[key]?["apiObjectId"] is not JsonValue rs)
                throw new PixCliException(ErrorCodes.StateUnavailable, $"The PIX API reports no {key} at Global ID {gid} ('{evName}').");
            id = rs.GetValue<ulong>();
            resolvedFrom = new JsonObject { ["event"] = ev, ["via"] = $"{op} {key}", ["rootSignatureName"] = state[key]?["name"]?.DeepClone() };
            context.Provenance["supportingSources"] = new JsonArray(JsonValue.Create("pix-api: event resolution and bound root signature (official)"));
        }
        var data = GpuL2.Request(context, run, "root-signature-hlsl", new JsonObject { ["op"] = "gpu.root-signature-hlsl", ["apiObjectId"] = id });
        return new JsonObject
        {
            ["apiObjectId"] = id,
            ["resolvedFrom"] = resolvedFrom,
            ["define"] = data["formats"]?["define"]?.DeepClone(),
            ["stateObject"] = data["formats"]?["stateObject"]?.DeepClone(),
            ["note"] = "Text is PIX's own rendering (the GUI's clipboard text), verbatim. The GUI offers both forms for root-signature objects only.",
            ["session"] = data["session"]?.DeepClone(),
        };
    }
}

/// <summary>
/// G6.5: a DispatchGraph's inputs as PIX's buffer viewer shows them: the node CPU input records
/// (PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT) and, for MLIR programs, the program's CPU binding
/// data (_MLIR_CPU_BINDING_DATA), per bind point PIX lists at the work item. Raw bytes are run-local
/// artifacts; the result carries size, SHA-256 and the leading u32 words. L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuWorkGraphInputsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.work-graph-inputs",
        "Inputs of one DispatchGraph as PIX's buffer viewer reads them: node CPU input records and MLIR program CPU binding data per bind point (raw bytes as artifacts, size, SHA-256, leading u32 words). L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the DispatchGraph."),
            DrawTarget.ExpectName,
            new ParameterSpec("max-words", "int", false, "Leading u32 words shown per input; sizes and hashes are always exact.", "64"),
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G6.5" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_ACTIVE_RESOURCES_LIST + PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT / _MLIR_CPU_BINDING_DATA");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        string outDir = run.Artifact("work-graph-inputs");
        Directory.CreateDirectory(outDir);
        var data = GpuL2.Request(context, run, "work-graph-inputs", new JsonObject
        {
            ["op"] = "gpu.work-graph-inputs",
            ["globalId"] = gid,
            ["outDir"] = Path.GetFullPath(outDir),
            ["maxWords"] = context.GetInt("max-words", 64, 0, 1_000_000),
            ["ignoreIncompatibilities"] = ignore,
        });
        var inputs = data["inputs"]!.AsArray();
        return new JsonObject
        {
            ["event"] = ev,
            ["nodeCount"] = data["nodeCount"]?.DeepClone(),
            ["nodeCpuInputs"] = new JsonArray(inputs.Where(i => i!["kind"]?.GetValue<string>() == "node_cpu_input").Select(i => i!.DeepClone()).ToArray()),
            ["mlirProgramCpuBindings"] = data["mlirBindingPresent"]?.GetValue<bool>() == true
                ? new JsonArray(inputs.Where(i => i!["kind"]?.GetValue<string>() == "mlir_program_cpu_binding").Select(i => i!.DeepClone()).ToArray())
                : new JsonObject { ["state"] = "absent", ["basis"] = "PIX lists no PIX_BINDING_DISPATCHGRAPH_MLIR_PROGRAM_CPU_BINDING bind point at this work item (the program is not an MLIR program)" },
            ["note"] = "Bytes are the DispatchGraph's CPU-side input as PIX replays it; their layout is the entry node's input record type in the application's HLSL.",
            ["session"] = data["session"]?.DeepClone(),
        };
    }
}

/// <summary>
/// G7.3 (whole-resource DDS): every subresource of a texture after (or before) one work item, read
/// in one PIX API replay (G3.3's GetTextureBytesFromResource per subresource) and written by
/// pix-cli as one DDS file (DX10 header, rows packed to their row size). Effectful: writes only the
/// caller's --out file. PIX's own exports were probed and are not exposed: PIX_OP_EXPORT_BVH answers
/// E_NOINTERFACE on the RTX 5080 analysis adapter, PIX_OP_SAVE_ALL_SHADERS is cancelled by PIX and
/// has no GUI caller in 2610.28, and the GUI's "Generate Full PDB" recompiles through a shader edit
/// (ApplyMod, G7.1). See survey.
/// </summary>
internal sealed class GpuExportDdsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.export-dds",
        "Write a texture as it is after (or before) one GPU work item to a DDS file (all mips and array slices, DX10 header) at --out: bytes from one PIX API replay, file written by pix-cli. Effectful (writes --out only). Replays.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the GPU work item."),
            DrawTarget.ExpectName,
            new ParameterSpec("api-object-id", "int", true, "Texture API object id (gpu.resources)."),
            new ParameterSpec("before", "bool", false, "true: contents immediately before the event.", "false"),
            new ParameterSpec("out", "path", true, "New .dds file. Must not exist (or --overwrite true); its directory must exist."),
            new ParameterSpec("overwrite", "bool", false, "Replace an existing --out.", "false"),
            GpuApi.QueueId,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G7.3" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string outPath = PixtoolAtoms.ResolveOutFile(context, Spec.Name, PixtoolAtoms.GetBool(context, "overwrite", false));
        context.Provenance["effects"] = "writes the DDS file at --out; the capture is never handed to PIX (run-local copy)";
        ulong resourceId = ulong.TryParse(context.Args.Get("api-object-id"), out ulong rid) ? rid : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--api-object-id must be an integer.");
        bool before = PixtoolAtoms.GetBool(context, "before", false);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);

        var inventory = GpuApiInventory.Load(context, run, "gpu.resources");
        var res = inventory["resources"]!.AsArray().FirstOrDefault(r => r!["apiObjectId"]!.GetValue<ulong>() == resourceId)
            ?? throw new PixCliException(ErrorCodes.ResourceNotFound, $"No resource with apiObjectId {resourceId}.", PixCliException.RecoveryAction("list_resources", "Run gpu.resources."));
        var desc = res["desc"]!;
        string dim = desc["Dimension"]?.GetValue<string>() ?? "";
        if (!dim.Contains("TEXTURE", StringComparison.Ordinal))
            throw new PixCliException(ErrorCodes.ResourceNotTexture, $"Resource {resourceId} is {dim}; DDS export is for textures (use gpu.resource for buffer bytes).");
        int mips = Math.Max(1, desc["MipLevels"]!.GetValue<int>());
        int depthOrArray = Math.Max(1, desc["DepthOrArraySize"]!.GetValue<int>());
        int slices = dim.EndsWith("3D", StringComparison.Ordinal) ? 1 : depthOrArray;
        var subs = Enumerable.Range(0, mips * slices).ToList();

        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.resource-bytes");
        request["queueId"] = ev["queueId"]!.GetValue<uint>();
        request["index"] = ev["index"]!.GetValue<int>();
        request["expectName"] = ev["name"]!.GetValue<string>();
        request["apiObjectId"] = resourceId;
        request["beforeEvent"] = before;
        request["outPath"] = Path.GetFullPath(run.Artifact($"res{resourceId}"));
        request["subresources"] = new JsonArray(subs.Select(s => (JsonNode)s).ToArray());
        var data = GpuApi.Request(context, run, "resource-subresources", request);
        var hostDesc = data["desc"]!.AsObject();
        var items = data["subresources"]!.AsArray().Select(i => i!.AsObject()).ToList();
        if (items.Count != subs.Count) throw new PixCliException(ErrorCodes.ArtifactInvalid, $"The host returned {items.Count} of {subs.Count} subresources.");

        string tmp = outPath + ".tmp";
        long payload = Dds.Write(tmp, hostDesc, mips, slices, items);
        File.Move(tmp, outPath, overwrite: true);
        byte[] all = File.ReadAllBytes(outPath);
        return new JsonObject
        {
            ["event"] = ev,
            ["resource"] = data["resource"]?.DeepClone(),
            ["beforeEvent"] = before,
            ["desc"] = hostDesc.DeepClone(),
            ["subresourceCount"] = subs.Count,
            ["subresources"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject
            {
                ["subresource"] = i["subresource"]!.DeepClone(),
                ["footprint"] = i["footprint"]!.DeepClone(),
                ["sha256"] = i["artifact"]!["sha256"]!.DeepClone(),
            }).ToArray()),
            ["out"] = new JsonObject { ["path"] = outPath, ["bytes"] = all.LongLength, ["payloadBytes"] = payload, ["sha256"] = Convert.ToHexString(SHA256.HashData(all)).ToLowerInvariant() },
            ["layout"] = "DDS magic + DDS_HEADER + DDS_HEADER_DXT10 (format as PIX reports it); array slices in order, each with its mips in order; each row is rowSizeInBytes of PIX's footprint (row pitch padding removed)",
            ["analysis"] = data["analysis"]?.DeepClone(),
        };
    }
}

/// <summary>DDS writer (DX10 header) over per-subresource footprints.</summary>
internal static class Dds
{
    /// <summary>Any JSON integer (host-parsed or built in memory).</summary>
    private static long N(JsonNode n) => long.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    public static long Write(string path, JsonObject desc, int mips, int slices, List<JsonObject> subresources)
    {
        string dim = desc["dimension"]!.GetValue<string>();
        int resourceDimension = dim.EndsWith("1D", StringComparison.Ordinal) ? 2 : dim.EndsWith("3D", StringComparison.Ordinal) ? 4 : 3;
        uint width = (uint)N(desc["width"]!), height = (uint)N(desc["height"]!);
        uint depth = resourceDimension == 4 ? (uint)N(desc["depthOrArraySize"]!) : 1;
        var header = new byte[4 + 124 + 20];
        "DDS "u8.CopyTo(header);
        var h = header.AsSpan(4);
        const uint caps = 0x1, height_ = 0x2, width_ = 0x4, pixelFormat = 0x1000, mipCount = 0x20000, depth_ = 0x800000;
        uint flags = caps | height_ | width_ | pixelFormat | (mips > 1 ? mipCount : 0) | (resourceDimension == 4 ? depth_ : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h[0..], 124);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], height);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], (uint)N(subresources[0]["footprint"]!["rowSizeInBytes"]!));
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], depth);
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)mips);
        // DDS_PIXELFORMAT at offset 72: size 32, DDPF_FOURCC, 'DX10'.
        BinaryPrimitives.WriteUInt32LittleEndian(h[72..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h[76..], 0x4);
        "DX10"u8.CopyTo(h[80..]);
        uint caps1 = 0x1000 | (mips > 1 ? 0x400008u : 0) | (slices > 1 || resourceDimension == 4 ? 0x8u : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h[104..], caps1);
        BinaryPrimitives.WriteUInt32LittleEndian(h[108..], resourceDimension == 4 ? 0x200000u : 0);
        // DDS_HEADER_DXT10.
        var x = header.AsSpan(128);
        BinaryPrimitives.WriteUInt32LittleEndian(x[0..], (uint)N(desc["formatValue"]!));
        BinaryPrimitives.WriteUInt32LittleEndian(x[4..], (uint)resourceDimension);
        BinaryPrimitives.WriteUInt32LittleEndian(x[8..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(x[12..], (uint)slices);
        BinaryPrimitives.WriteUInt32LittleEndian(x[16..], 0);

        using var f = new FileStream(path, FileMode.Create, FileAccess.Write);
        f.Write(header);
        long payload = 0;
        var bySub = subresources.ToDictionary(s => (int)N(s["subresource"]!));
        for (int slice = 0; slice < slices; slice++)
            for (int mip = 0; mip < mips; mip++)
            {
                var s = bySub[mip + slice * mips];
                var fp = s["footprint"]!;
                int rowPitch = (int)N(fp["rowPitch"]!), rowSize = (int)N(fp["rowSizeInBytes"]!), rows = (int)N(fp["numRows"]!), d = Math.Max(1, (int)N(fp["depth"]!));
                byte[] bytes = File.ReadAllBytes(s["artifact"]!["path"]!.GetValue<string>());
                for (int z = 0; z < d; z++)
                    for (int r = 0; r < rows; r++)
                    {
                        int offset = (z * rows + r) * rowPitch;
                        if (offset + rowSize > bytes.Length) throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Subresource {mip + slice * mips} is {bytes.Length} bytes; row {r} of slice {z} ends at {offset + rowSize}.");
                        f.Write(bytes, offset, rowSize);
                        payload += rowSize;
                    }
            }
        return payload;
    }
}

/// <summary>
/// S1: PIX's Shader Analysis for the pipeline state bound at one draw / dispatch, through the
/// official shader-profiling API: PIX's offline compiler adapters, and for one chosen adapter the
/// static result (ISA by basic block, registers and allocation per register type, PIX's instruction
/// category and type catalog). Compiles the captured PSO's IL bytecode (no source shaders, so no
/// frontend compile). Effectful: runs the adapter's offline compiler; no .pixse is saved. No replay.
/// </summary>
internal sealed class GpuShaderAnalysisOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.shader-analysis",
        "Shader Analysis for the PSO bound at one draw/dispatch: PIX's offline-compiler adapters, and with --adapter the compiled ISA by basic block, register allocation per register type and PIX's instruction category/type catalog. Effectful (runs an offline compiler); no .pixse saved. No replay.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the draw or dispatch whose PSO to compile."),
            DrawTarget.ExpectName,
            new ParameterSpec("adapter", "string", false, "Case-insensitive substring of a PIX shader-analysis adapter name or family (e.g. 'gfx1201', 'INTEL_BMG'). Omit to list adapters only (no compile)."),
            new ParameterSpec("max-compilations", "int", false, "Matching adapters compiled.", "1"),
            new ParameterSpec("max-instructions", "int", false, "ISA instructions listed per shader; counts are always exact.", "256"),
            new ParameterSpec("limit", "int", false, "Adapters listed; the total is always exact.", "500"),
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "S1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? adapter = context.Args.Get("adapter");
        if (adapter != null) context.Provenance["effects"] = "runs PIX's offline shader compiler for the chosen adapter (in the PIX API host); saves no .pixse";
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out _);
        var request = new JsonObject
        {
            ["op"] = "gpu.shader-analysis",
            ["queueId"] = ev["queueId"]!.GetValue<uint>(),
            ["index"] = ev["index"]!.GetValue<int>(),
            ["expectName"] = ev["name"]!.GetValue<string>(),
            ["maxCompilations"] = context.GetInt("max-compilations", 1, 1, 1000),
            ["maxInstructions"] = context.GetInt("max-instructions", 256, 0, 1_000_000),
        };
        if (adapter != null) request["adapter"] = adapter;
        var data = GpuApi.Request(context, run, "shader-analysis", request);
        var adapters = data["adapters"]!.AsArray();
        int limit = context.GetInt("limit", 500, 0, 100_000);
        var families = adapters.GroupBy(a => a!["family"]?.GetValue<string>() ?? "").Select(g => (JsonNode)new JsonObject
        {
            ["family"] = g.Key, ["vendor"] = g.First()!["vendor"]?.DeepClone(), ["compiler"] = g.First()!["compiler"]?.DeepClone(), ["adapters"] = g.Count(),
        }).ToArray();
        var result = new JsonObject
        {
            ["event"] = ev,
            ["pipeline"] = data["pipeline"]?.DeepClone(),
            ["adapters"] = new JsonObject
            {
                ["total"] = adapters.Count,
                ["returned"] = Math.Min(limit, adapters.Count),
                ["truncated"] = adapters.Count > limit,
                ["families"] = new JsonArray(families),
                ["items"] = new JsonArray(adapters.Take(limit).Select(a => a!.DeepClone()).ToArray()),
            },
        };
        if (adapter == null)
            result["compilations"] = new JsonObject { ["state"] = "not_requested", ["note"] = "Pass --adapter (name or family substring) to compile; compiling runs an offline compiler." };
        else
        {
            var comps = data["compilations"]!.AsArray();
            if (comps.Count == 0)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No PIX shader-analysis adapter name or family contains '{adapter}'.",
                    PixCliException.RecoveryAction("list_adapters", "Run gpu.shader-analysis without --adapter to list adapters and families."));
            result["compilations"] = comps.DeepClone();
            result["compilationsTruncated"] = data["compilationsTruncated"]?.DeepClone() ?? false;
        }
        result["note"] = "PIX's shader-analysis adapters are its offline compilers (this install: AMD and Intel families); the analysis machine's GPU need not be among them.";
        return result;
    }
}
