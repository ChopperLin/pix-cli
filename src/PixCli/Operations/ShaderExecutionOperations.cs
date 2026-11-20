using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// Invocation coordinates for the capture shader debugger (PIX's "Debug Pixel / Vertex / Thread").
/// cs, ms, as: thread id "x[,y,z]"; ps: render-target pixel "x,y[,primitive]"; vs: "vertex[,instance]";
/// gs: "primitive[,gsInstance]"; hs: "primitive[,controlPoint]"; ds: "primitive" (the GUI's parameters per stage).
/// Lists use ';' and the first coordinate may be a range "a-b" (gpu.shader-exceptions only).
/// </summary>
internal static class ShaderInvocations
{
    public static readonly string[] Stages = { "vs", "ps", "cs", "gs", "hs", "ds", "ms", "as", "raygen", "node" };

    public static readonly ParameterSpec Stage = new("stage", "string", true,
        "Shader stage to debug: vs (vertex), ps (pixel), cs (compute thread), gs (geometry), hs (hull), ds (domain), ms (mesh thread), as (amplification thread), raygen (DispatchRays launch index) or node (work-graph thread; PIX traces the entry node).");

    public static string ParseStage(OperationContext context)
    {
        string s = (context.Args.Get("stage") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--stage is required (" + string.Join(", ", Stages) + ").")).ToLowerInvariant();
        return Stages.Contains(s) ? s : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--stage must be one of {string.Join(", ", Stages)}, got '{s}'.");
    }

    public static string Syntax(string stage) => stage switch
    {
        "cs" => "dispatch thread id x[,y,z]",
        "ms" or "as" => "thread id x[,y,z]",
        "raygen" => "DispatchRays launch index x[,y,z]",
        "node" => "work-graph thread id x[,y,z] (the request carries no node index: PIX traces the entry node)",
        "ps" => "render-target pixel x,y[,primitiveId]",
        "gs" => "primitive id[,GS instance id]",
        "hs" => "primitive id[,control point id]",
        "ds" => "primitive id",
        _ => "vertex id [,instance id]",
    };

    private static int MaxParts(string stage) => stage switch
    {
        "vs" or "gs" or "hs" => 2,
        "ds" => 1,
        _ => 3,
    };

    /// <summary>Host form {a, b, c} of one item; a range in the first coordinate expands in order.</summary>
    public static List<JsonObject> Parse(string stage, string? text, bool allowMany, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"An invocation is required for --stage {stage}: {Syntax(stage)}.");
        var list = new List<JsonObject>();
        foreach (var item in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(',', StringSplitOptions.TrimEntries);
            int minParts = stage == "ps" ? 2 : 1;
            if (parts.Length < minParts || parts.Length > MaxParts(stage))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Invocation '{item}' does not match {Syntax(stage)}.");
            uint[] rest = parts.Skip(1).Select(p => U(p, item)).ToArray();
            var (first, last) = Range(parts[0], item, allowMany);
            for (ulong a = first; a <= last; a++)
            {
                if (list.Count >= max) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {max} invocations per call.");
                list.Add(new JsonObject
                {
                    ["a"] = (uint)a,
                    ["b"] = rest.Length > 0 ? rest[0] : 0u,
                    ["c"] = rest.Length > 1 ? rest[1] : 0u,
                });
            }
        }
        if (list.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "No invocation given.");
        if (!allowMany && list.Count != 1) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Exactly one invocation per call.");
        return list;
    }

    private static (ulong, ulong) Range(string s, string item, bool allowMany)
    {
        int dash = s.IndexOf('-');
        if (dash <= 0) { uint v = U(s, item); return (v, v); }
        if (!allowMany) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Ranges are not accepted here ('{item}').");
        uint lo = U(s[..dash], item), hi = U(s[(dash + 1)..], item);
        return hi < lo ? throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Empty range in '{item}'.") : (lo, hi);
    }

    private static uint U(string s, string item) =>
        uint.TryParse(s, out uint v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"'{s}' in invocation '{item}' is not a non-negative integer.");
}

/// <summary>
/// G4.3: PIX's capture shader debugger for one invocation (one pixel, vertex or compute thread of one
/// draw/dispatch): the trace PIX generates, stepped at IL level to completion (bounded by --max-steps), with
/// the instruction offset, source line and changed registers of every step; then the final IL registers,
/// HLSL variables and call stack. The raw trace, DXBC container and PDB PIX returns are written to the run
/// directory. L2 (PIX internal requests, build-pinned). Replays.
/// </summary>
internal sealed class GpuShaderDebugOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.shader-debug",
        "Shader debugger for one invocation (pixel, vertex or compute thread) of one draw/dispatch: steps to completion (bounded) with per-step instruction offset, source line and changed registers (paged), final IL registers, HLSL variables and call stack; trace/DXBC/PDB written to the run directory. L2 (PIX internal requests, build-pinned). Replays.",
        "atom", "writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName, ShaderInvocations.Stage,
            new ParameterSpec("invocation", "string", true, "cs: dispatch thread id x[,y,z]; ms/as/node: thread id x[,y,z]; raygen: launch index x[,y,z]; ps: pixel x,y[,primitiveId]; vs: vertex id[,instance id]; gs: primitive id[,GS instance]; hs: primitive id[,control point]; ds: primitive id."),
            new ParameterSpec("max-steps", "int", false, "Bound on stepped instructions; steps.completed says whether the end was reached.", "4096"),
            new ParameterSpec("steps-artifact", "path", false, "Page the steps of an earlier gpu.shader-debug / gpu.shader-debug-batch result (its stepsArtifact.path) without a replay; "
                + "--capture, --global-id, --stage and --invocation must name the same trace (verified). --max-steps and --analysis-flags do not apply."),
            Page.CursorParameter, Page.LimitParameter, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.3", "G4.6" });

    public JsonNode Execute(OperationContext context)
    {
        string stage = ShaderInvocations.ParseStage(context);
        var inv = ShaderInvocations.Parse(stage, context.Args.Get("invocation"), allowMany: false, max: 1)[0];
        var page = Page.From(context);
        if (context.Args.Get("steps-artifact") is { } stepsPath) return ShaderSteps.PageFromArtifact(context, Spec.Name, stepsPath, stage, inv, page);

        GpuL2.Label(context, "PIX_OP_GET_DXBC_SHADER_TRACE + PIX_OP_GET_SHADER_DEBUG_* (step, variables, call stack)");
        int maxSteps = context.GetInt("max-steps", 4096, 1, 1_000_000);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "shader-debug", HostRequest(gid, stage, inv, maxSteps, run.RunDirectory, ignore));
        var steps = ShaderSteps.Write(Path.Combine(run.RunDirectory, "shader-debug.steps.json"), run, ev, gid, stage, inv, maxSteps, data);
        return Shape(data, ev, stage, page, maxSteps, steps);
    }

    internal static JsonObject HostRequest(uint gid, string stage, JsonObject inv, int maxSteps, string artifactDir, bool ignore) => new()
    {
        ["op"] = "gpu.shader-debug", ["globalId"] = gid, ["stage"] = stage, ["invocation"] = inv.DeepClone(),
        ["maxSteps"] = maxSteps, ["artifactDir"] = Path.GetFullPath(artifactDir), ["ignoreIncompatibilities"] = ignore,
    };

    /// <summary>The host's debug data as the atom reports it, with one page of steps and the steps artifact that holds them all.</summary>
    internal static JsonObject Shape(JsonObject data, JsonObject ev, string stage, Page page, int maxSteps, JsonObject stepsArtifact)
    {
        var steps = data["steps"]!.AsObject();
        var items = steps["items"]!.AsArray().Select(s => s!).ToList();
        var paged = page.Apply(items, s => s.DeepClone());
        paged["completed"] = steps["completed"]!.DeepClone();
        paged["maxSteps"] = maxSteps;
        return new JsonObject
        {
            ["event"] = ev.DeepClone(),
            ["stage"] = stage,
            ["invocation"] = data["invocation"]!.DeepClone(),
            ["trace"] = ShaderTraceFacts.WithContainer(data["trace"]!.AsObject()),
            ["sourceLevel"] = data["sourceLevel"]?.DeepClone(),
            ["sourceFile"] = data["sourceFile"]?.DeepClone(),
            ["start"] = data["start"]!.DeepClone(),
            ["steps"] = paged,
            ["stepsArtifact"] = stepsArtifact,
            ["end"] = data["end"]!.DeepClone(),
            ["final"] = data["final"]!.DeepClone(),
            ["timings"] = data["timings"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["ilType"] = data["trace"]?["ilType"]?.DeepClone(),
            ["note"] = Note,
        };
    }

    internal const string Note = "Values come from PIX's capture shader trace: PIX_OP_GET_DXBC_SHADER_TRACE, the GUI's only capture path (not GPU-based: "
                + "PIX_OP_GET_GPU_SHADER_TRACE answers E_PIX_SHADER_DEBUG_NO_GPU_DEBUG on this adapter; on the fixtures and on a game draw values equal the GPU's output). "
                + "Despite the opcode's name it traces DXIL shaders too: ilType says which IL the traced container holds (dxil: a DXIL part; dxbc: SHEX/SHDR). "
                + "raygen: the trace does not follow TraceRay into hit/miss shaders (the payload keeps its pre-call value). "
                + "node: GenerateShaderDxbcTraceRequest carries no node index, so PIX traces the work graph's entry node. "
                + "Each step is one executed IL instruction (DXBC: byte offset as printed in PIX's disassembly; DXIL: PIX's instruction number, !pix-dxil-inst-num in gpu.shader-disassembly; 1-based source line); 'changed' lists IL register "
                + "components whose value differs from the previous step, including constants/inputs PIX starts showing when first referenced. "
                + "Values are PIX's text (DXBC: hex; DXIL: value with hex, registers are SSA values %N) with bit reinterpretations of the hex; pixNanOrInf is PIX's per-value flag, which also marks integer bit patterns "
                + "(e.g. 0xffffffff masks) that read as NaN. steps.completed=false means --max-steps stopped the walk; 'end' is the last "
                + "instruction (normally ret), which PIX does not step past. sourceLevel=missing_pdb: PIX returned no debug information, "
                + "so source lines, HLSL variables and the call stack are unavailable (IL registers still are). "
                + "stepsArtifact holds every step of this trace; page it with gpu.shader-debug --steps-artifact <path> (no replay).";
}

/// <summary>
/// U12: the full step list of one shader-debug trace as a run artifact (schema pix-cli-shader-steps/1),
/// written once per trace, with its identity (capture key, PIX build, event, stage, invocation) and
/// SHA-256 in a sidecar, so later pages come from the file instead of re-running the trace.
/// </summary>
internal static class ShaderSteps
{
    public const string Schema = "pix-cli-shader-steps/1";

    public static JsonObject Write(string path, GpuPixtool.Run run, JsonObject ev, uint gid, string stage, JsonObject inv, int maxSteps, JsonObject data)
    {
        var steps = data["steps"]!.AsObject();
        var doc = new JsonObject
        {
            ["schema"] = Schema,
            ["capture"] = run.Capture.ToKey(),
            ["pix"] = run.Install.ToProvenance(),
            ["event"] = ev.DeepClone(),
            ["globalId"] = gid,
            ["stage"] = stage,
            ["invocationRequest"] = inv.DeepClone(),
            ["invocation"] = data["invocation"]?.DeepClone(),
            ["maxSteps"] = maxSteps,
            ["completed"] = steps["completed"]?.DeepClone(),
            ["trace"] = data["trace"]?.DeepClone(),
            ["start"] = data["start"]?.DeepClone(),
            ["end"] = data["end"]?.DeepClone(),
            ["steps"] = steps["items"]!.DeepClone(),
        };
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
        File.WriteAllBytes(path, bytes);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        File.WriteAllText(path + ".sha256", sha);
        return new JsonObject { ["path"] = path, ["bytes"] = bytes.LongLength, ["sha256"] = sha, ["stepCount"] = steps["items"]!.AsArray().Count, ["schema"] = Schema };
    }

    /// <summary>One page of a steps artifact; the capture, Global ID, stage and invocation must be the artifact's (rule 5, rule 10).</summary>
    public static JsonObject PageFromArtifact(OperationContext context, string operation, string path, string stage, JsonObject inv, Page page)
    {
        context.Provenance["source"] = "artifact";
        context.Provenance["sourceSupport"] = $"saved {Schema} artifact of an earlier pix-l2 shader trace (identity and SHA-256 verified); no replay";
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new PixCliException(ErrorCodes.CaptureNotFound, $"No steps artifact at {full}.");
        if (!File.Exists(full + ".sha256"))
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{full} has no .sha256 sidecar; it was not written by gpu.shader-debug.");
        byte[] bytes = File.ReadAllBytes(full);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        if (sha != File.ReadAllText(full + ".sha256").Trim())
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{full} changed since it was written (SHA-256 differs from its sidecar).");
        var doc = JsonNode.Parse(bytes)!.AsObject();
        if (doc["schema"]?.GetValue<string>() != Schema) throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{full} is not a {Schema} artifact.");

        using var run = GpuPixtool.Prepare(context, operation);
        var key = run.Capture.ToKey();
        string? gidArg = context.Args.Get("global-id");
        var mismatches = new List<string>();
        if (doc["capture"]?["sha256"]?.GetValue<string>() != key["sha256"]?.GetValue<string>()) mismatches.Add("capture");
        if (doc["pix"]?["buildTag"]?.GetValue<string>() != run.Install.ToProvenance()["buildTag"]?.GetValue<string>()) mismatches.Add("PIX build");
        if (gidArg == null || doc["globalId"]?.GetValue<uint>().ToString(System.Globalization.CultureInfo.InvariantCulture) != gidArg) mismatches.Add("global-id");
        if (doc["stage"]?.GetValue<string>() != stage) mismatches.Add("stage");
        if (doc["invocationRequest"]?.ToJsonString() != inv.ToJsonString()) mismatches.Add("invocation");
        if (context.Args.Get("expect-name") is { } expected && doc["event"]?["name"]?.GetValue<string>() != expected) mismatches.Add("expect-name");
        if (mismatches.Count > 0)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"The steps artifact belongs to another trace ({string.Join(", ", mismatches)} differ).", null,
                new JsonObject { ["artifact"] = new JsonObject { ["capture"] = doc["capture"]?.DeepClone(), ["globalId"] = doc["globalId"]?.DeepClone(), ["stage"] = doc["stage"]?.DeepClone(), ["invocation"] = doc["invocationRequest"]?.DeepClone() } });

        var items = doc["steps"]!.AsArray().Select(s => s!).ToList();
        var paged = page.Apply(items, s => s.DeepClone());
        paged["completed"] = doc["completed"]?.DeepClone();
        paged["maxSteps"] = doc["maxSteps"]?.DeepClone();
        return new JsonObject
        {
            ["event"] = doc["event"]?.DeepClone(),
            ["stage"] = stage,
            ["invocation"] = doc["invocation"]?.DeepClone(),
            ["start"] = doc["start"]?.DeepClone(),
            ["steps"] = paged,
            ["stepsArtifact"] = new JsonObject { ["path"] = full, ["bytes"] = bytes.LongLength, ["sha256"] = sha, ["stepCount"] = items.Count, ["schema"] = Schema },
            ["end"] = doc["end"]?.DeepClone(),
            ["note"] = "Steps paged from the saved artifact of an earlier trace (no replay); final registers, HLSL variables and the call stack are in that call's result. " + GpuShaderDebugOperation.Note,
        };
    }
}

/// <summary>
/// U3: gpu.shader-debug for several invocations of one draw/dispatch in ONE L2 host process and ONE
/// analysis session (one StartAnalysis instead of one per invocation). Each invocation gets its own
/// trace (generated fresh, rule 5), its own trace/DXBC/PDB files and steps artifact in its own
/// sub-directory, the single atom's result shape with one page of steps, or its own error
/// (debug.no_invocation for an uncovered pixel, ...). L2, build-pinned. Replays once.
/// </summary>
internal sealed class GpuShaderDebugBatchOperation : IOperation
{
    private const int MaxInvocations = 8;

    public OperationSpec Spec { get; } = new(
        "gpu.shader-debug-batch",
        "Shader debugger for SEVERAL invocations (pixels, vertices or threads) of one draw/dispatch in one replay session: per invocation the result of gpu.shader-debug (first page of steps, full steps artifact, final IL registers, HLSL variables, call stack) or its own error. L2 (PIX internal requests, build-pinned). Replays once.",
        "atom", "writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName, ShaderInvocations.Stage,
            new ParameterSpec("invocations", "string", true, $"Invocations separated by ';' in gpu.shader-debug's --invocation form (cs: x[,y,z]; ps: x,y[,primitiveId]; vs: vertex[,instance]; ...); a range a-b in the first coordinate expands. Max {MaxInvocations}."),
            new ParameterSpec("max-steps", "int", false, "Bound on stepped instructions per invocation.", "4096"),
            new ParameterSpec("limit", "int", false, $"Steps listed per invocation (1..{Page.MaxLimit}); every step is in the item's stepsArtifact.", Page.DefaultLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.3", "G4.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_DXBC_SHADER_TRACE + PIX_OP_GET_SHADER_DEBUG_* (several invocations, one analysis session)");
        string stage = ShaderInvocations.ParseStage(context);
        var invs = ShaderInvocations.Parse(stage, context.Args.Get("invocations"), allowMany: true, max: MaxInvocations);
        if (invs.Select(i => i.ToJsonString()).Distinct().Count() != invs.Count)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--invocations lists the same invocation twice.");
        int maxSteps = context.GetInt("max-steps", 4096, 1, 1_000_000);
        var page = new Page(0, context.GetInt("limit", Page.DefaultLimit, 1, Page.MaxLimit));
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var dirs = invs.Select((_, i) => Directory.CreateDirectory(Path.Combine(run.RunDirectory, $"item-{i}")).FullName).ToList();
        var requests = invs.Select((inv, i) => GpuShaderDebugOperation.HostRequest(gid, stage, inv, maxSteps, dirs[i], ignore)).ToList();
        var (items, batch) = GpuL2.RequestBatch(context, run, "shader-debug-batch", requests, ignore);

        var outItems = new JsonArray();
        foreach (var it in items)
        {
            var o = new JsonObject { ["index"] = it.Index, ["invocationRequest"] = invs[it.Index].DeepClone(), ["ok"] = it.Ok };
            if (it.Ok)
            {
                var steps = ShaderSteps.Write(Path.Combine(dirs[it.Index], "shader-debug.steps.json"), run, ev, gid, stage, invs[it.Index], maxSteps, it.Data!);
                var shaped = GpuShaderDebugOperation.Shape(it.Data!, ev, stage, page, maxSteps, steps);
                shaped.Remove("event");
                shaped.Remove("note");
                shaped.Remove("session");
                foreach (var (k, v) in shaped) o[k] = v?.DeepClone();
            }
            else o["error"] = it.Error;
            outItems.Add(o);
        }
        return new JsonObject
        {
            ["event"] = ev,
            ["stage"] = stage,
            ["itemCount"] = items.Count,
            ["okCount"] = items.Count(i => i.Ok),
            ["items"] = outItems,
            ["timings"] = GpuL2.BatchTimings(batch, items),
            ["note"] = "One analysis session serves every invocation; each item generates its own trace (rule 5) and keeps its own files under item-<index>/. "
                + "An item PIX refuses keeps its own error; a timeout or device removal stops the batch and the remaining items are batch.not_run. " + GpuShaderDebugOperation.Note,
        };
    }
}

/// <summary>The traced shader container PIX returns with a trace: its parts and IL type (read from the run-directory artifact).</summary>
internal static class ShaderTraceFacts
{
    public static JsonObject WithContainer(JsonObject trace)
    {
        var t = (JsonObject)trace.DeepClone();
        if (t["shader"] is JsonObject s && s["path"]?.GetValue<string>() is { } path && File.Exists(path))
        {
            var c = GpuShaderDisassemblyOperation.Container(File.ReadAllBytes(path));
            s["container"] = c;
            t["ilType"] = c["ilType"]?.DeepClone();
        }
        else t["ilType"] = null;
        return t;
    }
}

/// <summary>
/// G4.7: PIX's debugger panes for one invocation, all in one trace: the invocation table (wave / lane rows
/// as PIX lists them), breakpoints from 1-based source lines or instruction offsets, Run from stop to stop
/// (HLSL variables, changed IL registers and Immediates expressions at each stop), then reverse stepping
/// and Run back from the last stop. Nothing is kept between calls (rule 5). L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuShaderDebuggerOperation : IOperation
{
    private const int MaxBreakpoints = 64, MaxExpressions = 32;

    public OperationSpec Spec { get; } = new(
        "gpu.shader-debugger",
        "Shader debugger panes for one invocation of one draw/dispatch, in one trace: invocation table (waves/lanes), run to breakpoints set from source lines or instruction offsets (HLSL variables, changed IL registers and evaluated expressions at each stop), reverse stepping and run back. L2 (PIX internal requests, build-pinned). Replays.",
        "atom", "writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName, ShaderInvocations.Stage,
            new ParameterSpec("invocation", "string", true, "cs: dispatch thread id x[,y,z]; ps: pixel x,y[,primitiveId]; vs: vertex id[,instance id]."),
            new ParameterSpec("break-lines", "list", false, $"1-based source lines to break at (comma-separated; line@file picks a source file by the path PIX reports, default the trace's current file). Max {MaxBreakpoints}."),
            new ParameterSpec("break-offsets", "list", false, "Instruction offsets to break at (gpu.shader-debug steps[].instructionOffset)."),
            new ParameterSpec("evaluate", "string", false, $"';'-separated expressions for PIX's Immediates pane (e.g. a register, HLSL variable or constant), evaluated at the start or at every stop. Max {MaxExpressions}."),
            new ParameterSpec("max-stops", "int", false, "Bound on Run stops.", "16"),
            new ParameterSpec("reverse-steps", "int", false, "Instructions to step back from the last stop (or the start).", "0"),
            new ParameterSpec("run-back", "bool", false, "After reverse steps, Run backwards to the previous breakpoint or the start.", "false"),
            new ParameterSpec("max-variables", "int", false, "HLSL variables listed per stop; totals are exact.", "64"),
            GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.7" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_DXBC_SHADER_TRACE + PIX_OP_GET_SHADER_DEBUG_INVOCATION_COLUMN_NAMES/DATA, _OFFSETS_FROM_SOURCE_LOCATION, _TOGGLE_BREAKPOINT, _GO, _STEP, _IMMEDIATES, _VARIABLES");
        string stage = ShaderInvocations.ParseStage(context);
        var inv = ShaderInvocations.Parse(stage, context.Args.Get("invocation"), allowMany: false, max: 1)[0];
        var bps = new JsonArray();
        foreach (var item in GpuPixtool.SplitList(context.Args.Get("break-lines")))
        {
            int at = item.IndexOf('@');
            string lineText = at < 0 ? item : item[..at];
            if (!int.TryParse(lineText, out int line) || line < 1)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--break-lines entries are 1-based lines (line or line@file), got '{item}'.");
            var b = new JsonObject { ["line"] = line };
            if (at >= 0) b["file"] = item[(at + 1)..];
            bps.Add(b);
        }
        foreach (var item in GpuPixtool.SplitList(context.Args.Get("break-offsets")))
            bps.Add(new JsonObject { ["instructionOffset"] = ulong.TryParse(item, out ulong off) ? off : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--break-offsets entries are non-negative integers, got '{item}'.") });
        if (bps.Count > MaxBreakpoints) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxBreakpoints} breakpoints per call.");
        var exprs = (context.Args.Get("evaluate") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (exprs.Count > MaxExpressions) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxExpressions} expressions per call.");
        int maxStops = context.GetInt("max-stops", 16, 1, 1024);
        int reverse = context.GetInt("reverse-steps", 0, 0, 100_000);
        bool runBack = PixtoolAtoms.GetBool(context, "run-back", false);
        int maxVariables = context.GetInt("max-variables", 64, 0, 10_000);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "shader-debugger", new JsonObject
        {
            ["op"] = "gpu.shader-debugger", ["globalId"] = gid, ["stage"] = stage, ["invocation"] = inv,
            ["breakpoints"] = bps, ["evaluate"] = new JsonArray(exprs.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
            ["maxStops"] = maxStops, ["reverseSteps"] = reverse, ["runBack"] = runBack, ["maxVariables"] = maxVariables,
            ["artifactDir"] = Path.GetFullPath(run.RunDirectory), ["ignoreIncompatibilities"] = ignore,
        });
        var table = data["invocationTable"]!.AsObject();
        if (table["rows"] is JsonArray rows)
        {
            var t = (JsonObject)table.DeepClone();
            t["rowTotal"] = rows.Count;
            t["rows"] = new JsonArray(rows.Take(256).Select(r => r!.DeepClone()).ToArray());
            t["truncated"] = rows.Count > 256;
            table = t;
        }
        else table = (JsonObject)table.DeepClone();
        return new JsonObject
        {
            ["event"] = ev,
            ["stage"] = stage,
            ["invocation"] = data["invocation"]!.DeepClone(),
            ["trace"] = ShaderTraceFacts.WithContainer(data["trace"]!.AsObject()),
            ["sourceLevel"] = data["sourceLevel"]?.DeepClone(),
            ["sourceFile"] = data["sourceFile"]?.DeepClone(),
            ["invocationTable"] = table,
            ["start"] = data["start"]!.DeepClone(),
            ["evaluateAtStart"] = data["evaluateAtStart"]?.DeepClone(),
            ["breakpoints"] = data["breakpoints"]!.DeepClone(),
            ["run"] = data["run"]!.DeepClone(),
            ["reverse"] = data["reverse"]!.DeepClone(),
            ["timings"] = data["timings"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "One trace per call (rule 5). Positions are the next instruction to execute; variables are the state after the previous one. "
                + "Breakpoints: PIX maps each source line to its instruction offsets (OFFSETS_FROM_SOURCE_LOCATION) and every offset is set; state missing_pdb = no source mapping without debug info, "
                + "no_instructions = the line has no code. run.stops are successive Run (GO forward) stops; atEnd = the last instruction. "
                + "evaluate[].text is PIX's Immediates text verbatim. reverse.steps step back one instruction each from the last stop; 'undone' lists what that instruction had written (before = the value it overwrote, null = not yet written); "
                + "runBack is a backward Run to the previous breakpoint or the start. invocationTable is PIX's Invocations pane (one row per lane PIX traced).",
        };
    }
}

/// <summary>
/// G4.4: shader exceptions per invocation: PIX's "Run to NaN/Inf" over each invocation's debug trace
/// (one replay session for all of them). For a stop, the producing instruction and the NaN/Inf values it
/// wrote are reported (one step back from the stop). L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuShaderExceptionsOperation : IOperation
{
    private const int MaxInvocations = 1024;
    private static readonly string[] States = { "nan_or_inf", "none", "no_invocation", "trace_failed" };

    public OperationSpec Spec { get; } = new(
        "gpu.shader-exceptions",
        "Shader exceptions (NaN/Inf results) for invocations of one draw/dispatch: PIX's Run to NaN/Inf over each invocation's debug trace, with the producing instruction, source line and values. One replay for all invocations. L2 (PIX internal requests, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName, ShaderInvocations.Stage,
            new ParameterSpec("invocations", "list", true, $"';'-separated invocations (see gpu.shader-debug --invocation); the first coordinate may be a range a-b. Max {MaxInvocations}."),
            new ParameterSpec("state", "string", false, "Only items in this state: " + string.Join(", ", States) + "."),
            Page.CursorParameter, Page.LimitParameter, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.4" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_DXBC_SHADER_TRACE + PIX_OP_GET_SHADER_DEBUG_GO (to NaN/Inf) + STEP back + VARIABLES");
        string stage = ShaderInvocations.ParseStage(context);
        var invocations = ShaderInvocations.Parse(stage, context.Args.Get("invocations"), allowMany: true, max: MaxInvocations);
        string? state = context.Args.Get("state");
        if (state != null && !States.Contains(state))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--state must be one of {string.Join(", ", States)}.");
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "shader-exceptions", new JsonObject
        {
            ["op"] = "gpu.shader-exceptions", ["globalId"] = gid, ["stage"] = stage, ["ignoreIncompatibilities"] = ignore,
            ["invocations"] = new JsonArray(invocations.Select(i => (JsonNode)i.DeepClone()).ToArray()),
        });
        var items = data["items"]!.AsArray().Select(i => i!)
            .Where(i => state == null || i["state"]!.GetValue<string>() == state).ToList();
        return new JsonObject
        {
            ["event"] = ev,
            ["stage"] = stage,
            ["counts"] = data["counts"]!.DeepClone(),
            ["filter"] = state,
            ["items"] = page.Apply(items, i => i.DeepClone()),
            ["timings"] = data["timings"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "States: nan_or_inf = PIX's Run to NaN/Inf stopped inside the trace ('instruction' produced the 'changed' values); "
                + "hitKind all_ones_mask = every value PIX flagged is 0xFFFFFFFF, the result of a comparison on typeless DXBC registers (counts.nanOrInfAllOnesMask), most likely not a float NaN, and PIX stops there, so later instructions are not examined; float_nan_or_inf otherwise; "
                + "none = it ran to the end without a NaN/Inf result; no_invocation = PIX has no invocation at these coordinates "
                + "(E_PIX_SHADER_DEBUG_NO_INVOCATION_RECORDS: pixel not covered, thread or vertex out of range); trace_failed = PIX refused the trace (error kept). "
                + "This covers NaN/Inf only: no access-violation/out-of-bounds path was found for capture traces in PIX 2610.28 "
                + "(PIX_OP_GET_SHADER_EXCEPTION_LOG answers E_NOT_SUPPORTED; the experimental PIX API wave exception mask stays NONE for NaN/Inf invocations).",
        };
    }
}

/// <summary>
/// G4.5: shader statistics of one draw/dispatch from one PIX API analysis: invocation counts from the
/// "D3D: Pipeline Statistics" counters collected for exactly this event, and live shader profiling
/// (per-instruction samples) where PIX's GPU plugin supports it, otherwise PIX's own unsupported reason.
/// </summary>
internal sealed class GpuShaderStatsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.shader-stats",
        "Shader statistics at one draw/dispatch: invocation counts (D3D pipeline statistics: IA vertices/primitives, VS/HS/DS/GS/PS/CS invocations, clipper) and live shader profiling per-instruction samples where the GPU plugin supports it. PIX API. Replays.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Event index in the queue (from gpu.events). One of --index / --global-id."),
            new ParameterSpec("global-id", "int", false, "Global ID of the draw or dispatch."),
            DrawTarget.ExpectName,
            new ParameterSpec("profile", "bool", false, "Run live shader profiling when the adapter supports it.", "true"),
            new ParameterSpec("max-instructions", "int", false, "Profiled instructions listed per shader; counts are exact.", "256"),
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState, GpuReplayCheckOperation.AdapterId, GpuApi.QueueId, GpuPixtool.Timeout,
        },
        new[] { "G4.5" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? indexArg = context.Args.Get("index"), gidArg = context.Args.Get("global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --index or --global-id.");
        string? profileArg = context.Args.Get("profile");
        bool profile = profileArg == null || (bool.TryParse(profileArg, out bool pb) ? pb
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--profile must be true or false, got '{profileArg}'."));
        int maxInstructions = context.GetInt("max-instructions", 256, 0, 100_000);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events to list indices and Global IDs."));
        if (context.Args.Get("expect-name") is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");

        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.shader-stats");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["index"] = ev.Index;
        request["expectName"] = ev.Name;
        request["profile"] = profile;
        request["maxInstructions"] = maxInstructions;
        var data = GpuApi.Request(context, run, "shader-stats", request);
        return new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["invocationCounts"] = data["invocationCounts"]!.DeepClone(),
            ["profiling"] = data["profiling"]!.DeepClone(),
            ["timings"] = data["statsTimings"]?.DeepClone(),
            ["analysis"] = data["analysis"]?.DeepClone(),
            ["note"] = "Invocation counts are D3D12 pipeline statistics PIX collects for this one event (counter ids are per session; resolved by name). "
                + "profiling.state: available | not_requested | unsupported_by_adapter (pixReason is PIX's text).",
        };
    }
}
