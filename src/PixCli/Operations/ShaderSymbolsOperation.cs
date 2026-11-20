using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.14: PIX's Shader Symbols view: per shader, whether PIX loaded its PDB (HRESULT and PIX's
/// error name), original and loaded-from PDB paths, load attempts with errors, compiler version,
/// source files (path, length, line count, hash) and compile options (IL type, target, entry
/// point, flags, defines, compilers). PIX_OP_GET_SHADER_REFS + PIX_OP_GET_SHADER_PDB_INFO +
/// PIX_OP_GET_SHADER_SOURCE_NAME_AND_TEXT. Without --pdb-search-path the answer is what PIX
/// resolves on its own (embedded debug info or the recorded path); the PIX API only reports the
/// PDB hash size (gpu.shader). L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuShaderSymbolsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.shader-symbols",
        "Per shader (all, one --shader-id, or those at --global-id): PDB loaded or not (HRESULT, PIX's error), original / loaded-from PDB paths, load errors, compiler version, source files, compile options (IL type, target, entry, flags, defines). L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("shader-id", "int", false, "Only this shader (gpu.state shaders[].shaderId, gpu.shader-references)."),
            new ParameterSpec("global-id", "int", false, "Only shaders used by this work item."),
            new ParameterSpec("pdb-search-path", "string", false, "Directories (';'-separated) PIX searches for PDBs first, as the GUI's Shader Symbols search path. Changes the answer; nothing is written."),
            Page.CursorParameter,
            Page.LimitParameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.14" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_SHADER_REFS + PIX_OP_GET_SHADER_PDB_INFO + PIX_OP_GET_SHADER_SOURCE_NAME_AND_TEXT (ShaderBaseMultiRequest)");
        ulong? shaderId = GpuShaderReferencesOperation.Optional(context, "shader-id");
        ulong? globalId = GpuShaderReferencesOperation.Optional(context, "global-id");
        if (shaderId != null && globalId != null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass at most one of --shader-id or --global-id.");
        string? searchPath = context.Args.Get("pdb-search-path");
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        JsonObject? ev = null;
        var request = new JsonObject { ["op"] = "gpu.shader-symbols", ["ignoreIncompatibilities"] = ignore };
        if (searchPath != null) request["pdbSearchPath"] = searchPath;
        if (shaderId != null) request["shaderIds"] = new JsonArray(shaderId.Value);
        if (globalId != null)
        {
            var index = GpuL2.GlobalIdIndex(context, run);
            GpuL2.LabelEventSource(context);
            ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out uint gid);
            // The host picks the work item's shaders from PIX's own shader references (G2.8).
            request["globalId"] = gid;
        }
        var data = GpuL2.Request(context, run, "shader-symbols", request);
        var shaders = data["shaders"]!.AsArray().Select(s => s!.AsObject()).OrderBy(s => s["shaderId"]!.GetValue<ulong>()).ToList();
        if (shaderId != null && shaders.Count == 0)
            throw new PixCliException(ErrorCodes.ResourceNotFound, $"PIX returned no PDB information for shader {shaderId}.");
        return new JsonObject
        {
            ["event"] = ev,
            ["filter"] = new JsonObject { ["shaderId"] = shaderId, ["globalId"] = globalId },
            ["pdbSearch"] = data["pdbSearch"]?.DeepClone(),
            ["summary"] = new JsonObject
            {
                ["shaders"] = shaders.Count,
                ["pdbLoaded"] = shaders.Count(s => s["pdb"]!["status"]!.GetValue<string>() == "loaded"),
                ["pdbNotLoaded"] = shaders.Count(s => s["pdb"]!["status"]!.GetValue<string>() != "loaded"),
                ["byIlType"] = Counts(shaders.Select(s => s["compileOptions"]!["ilType"]!.GetValue<string>())),
                ["byError"] = Counts(shaders.Select(s => s["pdb"]!["error"]?.GetValue<string>()).Where(e => e != null).Select(e => e!)),
            },
            ["shaders"] = page.Apply(shaders, s => s.DeepClone(), "items"),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's Shader Symbols facts, verbatim. pdb.status 'loaded' means PIX's PDB HRESULT succeeded (embedded debug info counts); without --pdb-search-path no search path was applied, so 'not_loaded' can change with one. "
                + "The full-PDB flag of the GUI is set only by its Generate Full PDB command and is not in the engine's answer. Source text is not returned: path, length, line count and SHA-256 (LF line endings).",
        };
    }

    private static JsonObject Counts(IEnumerable<string> keys)
    {
        var o = new JsonObject();
        foreach (var g in keys.GroupBy(k => k).OrderBy(g => g.Key, StringComparer.Ordinal)) o[g.Key] = g.Count();
        return o;
    }
}
