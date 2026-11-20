using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>Shared argument handling for geometry atoms at one draw (resolved and name-checked via the PIX API event list).</summary>
internal static class DrawTarget
{
    public static readonly ParameterSpec GlobalId = new("global-id", "int", true, "Global ID of the draw.");
    public static readonly ParameterSpec ExpectName = new("expect-name", "string", false, "Fail with event.name_mismatch unless the draw has exactly this name.");
    public static readonly ParameterSpec MaxVertices = new("max-vertices", "int", false, "Vertices listed; totals are always exact.", "256");

    /// <summary>Resolves the Global ID to its event on the given/default queue and verifies the name (rule 5).</summary>
    public static JsonObject Resolve(OperationContext context, GpuPixtool.Run run, out uint globalId)
    {
        string s = context.Args.Get("global-id") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--global-id is required.");
        if (!uint.TryParse(s, out globalId)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--global-id must be a non-negative integer, got '{s}'.");
        uint gid = globalId;
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        var ev = events.FirstOrDefault(e => e.GlobalId == gid)
            ?? throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {gid} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events --has-global-id true."));
        if (context.Args.Get("expect-name") is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Global ID {gid} is '{ev.Name}', not '{expected}'.");
        var o = ev.ToJson(includePath: true);
        o["queueId"] = queue["id"]!.DeepClone();
        return o;
    }
}

/// <summary>
/// G4.1: PIX's Mesh viewer for one draw: VS input (topology, vertex/index counts, vertex buffers,
/// position element and decoded positions, indices) and VS output (PIX's output layout and decoded
/// vertices) from one replay. L2, build-pinned.
/// </summary>
internal sealed class GpuMeshOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.mesh",
        "Mesh at one draw: VS input (topology, counts, vertex buffers, decoded positions, indices) and VS output (layout + decoded vertices). L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName,
            new ParameterSpec("position-semantic", "string", false, "Input semantic PIX treats as position (empty = PIX's choice)."),
            new ParameterSpec("position-semantic-index", "int", false, "Index of that semantic.", "0"),
            DrawTarget.MaxVertices, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_MESH_INFO + PIX_OP_VIEW_BUFFER + PIX_OP_GET_SHADER_OUTPUT");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        int max = context.GetInt("max-vertices", 256, 0, 100_000);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var draw = DrawParameters(context, run, ev);
        var data = GpuL2.Request(context, run, "mesh", new JsonObject
        {
            ["op"] = "gpu.mesh", ["globalId"] = gid, ["maxVertices"] = max, ["ignoreIncompatibilities"] = ignore,
            ["positionSemantic"] = context.Args.Get("position-semantic") ?? "",
            ["positionSemanticIndex"] = context.GetInt("position-semantic-index", 0, 0, 64),
            ["draw"] = draw.DeepClone(),
        });
        return new JsonObject
        {
            ["event"] = ev,
            ["draw"] = draw,
            ["input"] = data["input"]!.DeepClone(),
            ["vsOutput"] = data["vsOutput"]!.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "Vertex buffer and index buffer ids are PIX engine resource ids; positions decode 32-bit float formats only (others are an explicit error). "
                + "draw is the call's own parameters (PIX API ApiCallData): indices are read from StartIndexLocation and select vertex BaseVertexLocation + index; "
                + "non-indexed positions start at StartVertexLocation. Indirect draws carry no parameters in the call (draw.state unknown).",
        };
    }

    private static readonly string[] DrawFields = { "IndexCountPerInstance", "VertexCountPerInstance", "InstanceCount", "StartIndexLocation", "BaseVertexLocation", "StartVertexLocation", "StartInstanceLocation" };

    /// <summary>
    /// U7: the draw call's own parameters from PIX's ApiCallData (official PIX API, no replay), so the
    /// host applies StartIndexLocation / BaseVertexLocation / StartVertexLocation instead of reading
    /// buffers from their start (DLSSRR-ON DrawIndexedInstanced 841: 420 indices from StartIndexLocation 1,980).
    /// </summary>
    internal static JsonObject DrawParameters(OperationContext context, GpuPixtool.Run run, JsonObject ev)
    {
        var detail = GpuApi.Request(context, run, "draw-call", new JsonObject
        {
            ["op"] = "gpu.queue-events", ["queueId"] = ev["queueId"]!.GetValue<uint>(), ["includeApiCallData"] = true,
            ["indices"] = new JsonArray(ev["index"]!.GetValue<int>()),
        })["events"]!.AsArray().Single()!;
        if (detail["index"]!.GetValue<int>() != ev["index"]!.GetValue<int>() || detail["name"]?.GetValue<string>() != ev["name"]!.GetValue<string>())
            throw new PixCliException(ErrorCodes.Internal, $"Event {ev["index"]} changed identity between host requests.");
        string? xml = detail["apiCallData"]?.GetValue<string>();
        var call = string.IsNullOrEmpty(xml) ? null : GpuEventOperation.ParseApiCall(xml);
        string? function = call?["function"]?.GetValue<string>();
        var o = new JsonObject { ["function"] = function, ["source"] = "pix-api ApiCallData of the event (official)" };
        if (function is not ("DrawIndexedInstanced" or "DrawInstanced"))
        {
            o["state"] = "unknown";
            o["reason"] = function == null ? "The event has no API call data." : $"{function} carries no direct draw parameters (indirect or not a draw).";
            return o;
        }
        o["state"] = "present";
        o["indexed"] = function == "DrawIndexedInstanced";
        foreach (var p in call!["parameters"]!.AsArray())
        {
            string name = p!["name"]!.GetValue<string>();
            if (!DrawFields.Contains(name)) continue;
            string v = p["value"]?.GetValue<string>() ?? "";
            o[char.ToLowerInvariant(name[0]) + name[1..]] = long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long n) ? n : v;
        }
        return o;
    }
}

/// <summary>G4.2: PIX's Shader Output for one pipeline stage at one draw (layout + decoded vertices). L2, build-pinned.</summary>
internal sealed class GpuShaderOutputOperation : IOperation
{
    private static readonly string[] Stages = { "VS", "HS", "DS", "GS", "AS", "MS", "PS" };

    public OperationSpec Spec { get; } = new(
        "gpu.shader-output",
        "Output of one pipeline stage at one draw (PIX's Shader Output): element layout and decoded vertices. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName,
            new ParameterSpec("stage", "string", false, "Pipeline stage: " + string.Join(", ", Stages) + ".", "VS"),
            DrawTarget.MaxVertices, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G4.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_SHADER_OUTPUT (ShaderOutputRequest)");
        string stage = (context.Args.Get("stage") ?? "VS").ToUpperInvariant();
        if (!Stages.Contains(stage)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--stage must be one of {string.Join(", ", Stages)}.");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        int max = context.GetInt("max-vertices", 256, 0, 100_000);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        JsonObject data;
        try
        {
            data = GpuL2.Request(context, run, "shader-output", new JsonObject
            {
                ["op"] = "gpu.shader-output", ["globalId"] = gid, ["stage"] = stage, ["maxVertices"] = max, ["ignoreIncompatibilities"] = ignore,
            });
        }
        catch (PixCliException ex) when (ex.Code == ErrorCodes.L2RequestFailed && Refusal(stage, ex.Details?["hostError"]?["details"]?["hresult"]?.GetValue<string>()) is { } why)
        {
            throw new PixCliException(ErrorCodes.FeatureUnsupportedByPix, why, null, ex.Details);
        }
        return new JsonObject
        {
            ["event"] = ev,
            ["stage"] = stage,
            ["outputs"] = data["outputs"]!.DeepClone(),
            ["debugInfo"] = data["debugInfo"]?.DeepClone(),
            ["session"] = data["session"]?.DeepClone(),
        };
    }

    /// <summary>
    /// PIX 2610.28's own limits, observed on fixtures/d3d12-modern-fixture: the engine refuses GS/HS/DS
    /// output (E_PIX_NOT_SUPPORT_HS_DS_GS, "not supported yet") and patch-list VS input
    /// (E_PIX_UNSUPPORTED_PRIMITIVE_TYPE); for PS and AS it answers E_UNEXPECTED, and the GUI never
    /// asks: GpuResourceManager synthesises a Shader Output binding only for VS, GS and MS shaders (plus
    /// IA when a vertex buffer is bound), never for PS, AS, HS or DS.
    /// </summary>
    internal static string? Refusal(string stage, string? hresult) => (stage, hresult) switch
    {
        (_, "0x8ABC003A") => $"PIX 2610.28 does not fetch {stage} output: E_PIX_NOT_SUPPORT_HS_DS_GS (\"Fetching shader output for tesselation or geometry shaders is not supported yet\").",
        (_, "0x8ABC002E") => $"PIX 2610.28 does not fetch {stage} output for this draw's primitive type: E_PIX_UNSUPPORTED_PRIMITIVE_TYPE (e.g. patch lists feeding tessellation).",
        ("PS" or "AS", "0x8000FFFF") => $"PIX 2610.28 has no {stage} shader output: its GUI offers Shader Output only for VS, GS and MS (and the IA stage), and the engine answers E_UNEXPECTED for {stage}.",
        _ => null,
    };
}
