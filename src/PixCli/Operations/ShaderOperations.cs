using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.6: code of the shaders bound at one draw/dispatch (PIX API IPixShader::GetNodes):
/// HLSL source nodes, DXIL/DXBC IL and ISA where PIX provides them, per stage.
/// On 2610.28 the static capture document yields no shader code (0x8ABC0024), so by default
/// the host starts an analysis (a replay) first; --replay false keeps the static path.
/// </summary>
internal sealed class GpuShaderOperation : IOperation
{
    private static readonly string[] AllCode = { "source", "il", "isa" };

    public OperationSpec Spec { get; } = new(
        "gpu.shader",
        "Shader code at one draw/dispatch (by index or Global ID): per stage entry point, target, and source / IL / ISA text where PIX provides it. Replays by default.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Event index in the queue (from gpu.events). One of --index / --global-id."),
            new ParameterSpec("global-id", "int", false, "Global ID of the draw or dispatch."),
            new ParameterSpec("expect-name", "string", false, "Fail with event.name_mismatch unless the event has exactly this name."),
            new ParameterSpec("stage", "string", false, "Only this stage: vertex, pixel, compute, geometry, hull, domain, mesh, amplification, ..."),
            new ParameterSpec("code", "list", false, "Comma-separated subset of source, il, isa.", "source,il,isa"),
            new ParameterSpec("replay", "bool", false, "Start an analysis (replay) first; without it PIX 2610.28 returns no shader code.", "true"),
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "G2.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? indexArg = context.Args.Get("index"), gidArg = context.Args.Get("global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --index or --global-id.");
        var code = GpuPixtool.SplitList(context.Args.Get("code")).ToList();
        if (code.Count == 0) code = AllCode.ToList();
        if (code.FirstOrDefault(c => !AllCode.Contains(c)) is { } bad)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Unknown code type '{bad}'; use {string.Join(", ", AllCode)}.");
        bool replay = Bool(context, "replay", true);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events to list indices and Global IDs."));
        string expected = context.Args.Get("expect-name") ?? ev.Name;
        if (expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");

        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.shader-code");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["index"] = ev.Index;
        request["expectName"] = ev.Name;
        request["codeTypes"] = new JsonArray(code.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        request["replay"] = replay;
        if (context.Args.Get("stage") is { } stage) request["stage"] = stage;

        var data = GpuApi.Request(context, run, "shader-code", request);

        return new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["path"] = data["path"]?.DeepClone(),
            ["programType"] = data["programType"]?.DeepClone(),
            ["shaderCount"] = data["shaderCount"]?.DeepClone(),
            ["shaders"] = data["shaders"]!.DeepClone(),
            ["maxCharsPerNode"] = data["maxCharsPerNode"]?.DeepClone(),
            ["note"] = "Per code type: state available (nodes with text) | no_nodes | error (hresult). IL/ISA may be E_NOTIMPL for some shader formats.",
        };
    }

    private static bool Bool(OperationContext context, string name, bool fallback)
    {
        if (context.Args.Get(name) is not { } v) return fallback;
        return bool.TryParse(v, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false, got '{v}'.");
    }
}
