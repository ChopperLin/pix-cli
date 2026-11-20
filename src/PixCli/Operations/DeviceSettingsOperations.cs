using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// X5: the local machine's D3D settings as PIX's connection dialog shows them, through the official
/// IPixConnectionDocument::GetD3DSettings → IPixD3DSettings getters (debug layer, GBV, device,
/// DRED). Read only: no setter is called. Message break / mute settings have no getter in the
/// 2610.28 SDK and are reported as such. No capture, no analysis.
/// </summary>
internal sealed class AcquireD3DSettingsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "acquire.d3d-settings",
        "The local machine's D3D settings as PIX sees them (debug layer, GPU-based validation, device, DRED), with PIX's value type and API constraint per setting. Read only. No capture.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[] { GpuPixtool.Timeout },
        new[] { "X5" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 120, 1, 3600));
        var result = new ApiHostRunner(context.AdmittedInstall, runDir).Run("d3d-settings", new JsonObject { ["op"] = "connection.d3d-settings", ["capture"] = "" }, timeout);
        context.Provenance["apiHost"] = result.Invocation.DeepClone();
        var data = result.Data;
        data.Remove("fileFormat");
        data.Remove("timings");
        data["messageBreakAndMute"] = new JsonObject
        {
            ["state"] = "not_implemented",
            ["basis"] = "The 2610.28 SDK's IPixD3DSettings has getters for debug-layer, device and DRED settings only. PIX's dialog reads message break / mute with PIX_OP_GET_D3D_MESSAGE_BREAK_SETTINGS / _MUTE_SETTINGS through the connection's engine interface; attaching an external response callback to the PIX API connection document answered E_NOINTERFACE (probe, 2026-11-19), so pix-cli does not read them.",
        };
        data["scope"] = "local machine (PIX's local connection); these are the system D3D settings PIX would apply to launched applications, not per-capture facts";
        return data;
    }
}

/// <summary>
/// G5.6: the power states PIX offers for playback. With --capture, from a running analysis
/// (IPixGpuCaptureAnalysis::GetPowerStates; StartAnalysis always starts at
/// PIX_POWER_STATE_ID_DEFAULT = 0) and optionally SetPowerState for that session only (effectful:
/// the GPU's power state while the session runs; PIX's HRESULT is reported). Without --capture,
/// per adapter of the local machine (IPixConnectionDocument::GetPowerStates), no analysis.
/// </summary>
internal sealed class GpuPowerStatesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.power-states",
        "Power states PIX offers for playback (id, name, description) and the one an analysis starts at; --capture reads them from a running analysis (replays), without it per local adapter (no capture). --set-power-state applies one id for that analysis session only (effectful).",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            new ParameterSpec("capture", "path", false, "GPU capture (.wpix): read from a running analysis. Omit for the local adapters' lists."),
            new ParameterSpec("set-power-state", "int", false, "Apply this power-state id with SetPowerState in the analysis session (effectful, session only)."),
            GpuReplayCheckOperation.Flags,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G5.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        if (context.Args.Get("capture") == null)
        {
            if (context.Args.Get("set-power-state") != null)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--set-power-state needs --capture (it applies to an analysis session).");
            string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
            context.Provenance["runDirectory"] = runDir;
            var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 120, 1, 3600));
            var r = new ApiHostRunner(context.AdmittedInstall, runDir).Run("power-states", new JsonObject { ["op"] = "connection.power-states", ["capture"] = "" }, timeout);
            context.Provenance["apiHost"] = r.Invocation.DeepClone();
            return new JsonObject { ["scope"] = "local adapters (IPixConnectionDocument::GetPowerStates)", ["adapters"] = r.Data["adapters"]?.DeepClone() };
        }
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.power-states");
        if (context.Args.Get("set-power-state") is { } s)
        {
            request["setPowerState"] = uint.TryParse(s, out uint id) ? id : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--set-power-state must be a non-negative integer, got '{s}'.");
            context.Provenance["effects"] = "SetPowerState in the analysis session (GPU power state for that session only)";
        }
        var data = GpuApi.Request(context, run, "power-states", request);
        var states = data["powerStates"] as JsonArray;
        var started = states?.FirstOrDefault(p => p!["id"]?.GetValue<uint>() == 0);
        return new JsonObject
        {
            ["scope"] = "running analysis on the analysis adapter",
            ["state"] = data["state"]?.DeepClone(),
            ["powerStates"] = states?.DeepClone(),
            ["startedAt"] = new JsonObject
            {
                ["id"] = 0,
                ["name"] = started?["name"]?.DeepClone(),
                ["basis"] = "SDK: StartAnalysis always starts at the adapter's default power state, PIX_POWER_STATE_ID_DEFAULT = 0; timing atoms (gpu.timing) run at it",
            },
            ["setPowerState"] = data["setPowerState"]?.DeepClone(),
            ["hresult"] = data["hresult"]?.DeepClone(),
            ["analysis"] = data["analysis"]?.DeepClone(),
        };
    }
}
