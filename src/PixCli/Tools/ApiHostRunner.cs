using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Tools;

/// <summary>An out-of-process host flavour: where it lives, its response schema, its env override.</summary>
public sealed record HostKind(string Name, string Directory, string Executable, string Schema, string EnvironmentVariable, string IdentityKey)
{
    /// <summary>src/PixApiHost: the official PIX API SDK.</summary>
    public static readonly HostKind PixApi = new("PIX API host", "api-host", "pix-api-host.exe", "pix-api-host/0.1", "PIX_CLI_API_HOST", "pixApi");

    /// <summary>src/PixL2Host: PIX's internal engine requests, hosted headless (unsupported, build-pinned).</summary>
    public static readonly HostKind L2 = new("PIX L2 host", "l2-host", "pix-l2-host.exe", "pix-l2-host/0.1", "PIX_CLI_L2_HOST", "pixL2");
}

/// <summary>
/// Runs one request in an out-of-process host (src/PixApiHost or src/PixL2Host, net10.0) with a
/// timeout and job-object containment. Request and response travel as files in the run directory;
/// the host's stdout/stderr never reach ours. A crash, hang or leftover child becomes an explicit error.
/// </summary>
public sealed class ApiHostRunner
{
    public const string HostSchema = "pix-api-host/0.1";
    public const string HostPathEnvironmentVariable = "PIX_CLI_API_HOST";

    private readonly PixInstallation install;
    private readonly string runDirectory;
    private readonly string? hostPath;
    private readonly HostKind kind;

    /// <param name="hostPath">Explicit host executable (tests); default <see cref="Locate(HostKind)"/>.</param>
    public ApiHostRunner(PixInstallation install, string runDirectory, string? hostPath = null, HostKind? kind = null)
    {
        this.install = install;
        this.runDirectory = runDirectory;
        this.hostPath = hostPath;
        this.kind = kind ?? HostKind.PixApi;
    }

    /// <summary>PIX_CLI_API_HOST, else api-host/pix-api-host.exe next to the CLI.</summary>
    public static string? Locate() => Locate(HostKind.PixApi);

    /// <summary>The kind's environment override, else its directory/executable next to the CLI.</summary>
    public static string? Locate(HostKind kind)
    {
        string? env = Environment.GetEnvironmentVariable(kind.EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env)) return File.Exists(env) ? Path.GetFullPath(env) : null;
        string local = Path.Combine(AppContext.BaseDirectory, kind.Directory, kind.Executable);
        return File.Exists(local) ? local : null;
    }

    public sealed record Result(JsonObject Data, JsonObject Invocation);

    /// <summary>How long the CLI waits for the host's engine process to exit on its own before ending it (U15).</summary>
    public static readonly TimeSpan EngineWaitBound = TimeSpan.FromSeconds(15);

    public Result Run(string label, JsonObject request, TimeSpan timeout)
    {
        string host = hostPath ?? Locate(kind) ?? throw new PixCliException(ErrorCodes.ApiHostMissing,
            $"{kind.Executable} was not found next to pix-cli ({kind.Directory}/) or via {kind.EnvironmentVariable}.",
            PixCliException.RecoveryAction("build_api_host", $"Rebuild the solution (it copies the host into {kind.Directory}/), or set {kind.EnvironmentVariable}."));
        string build = install.Admission?.BuildTag ?? throw new PixCliException(ErrorCodes.HostNotAdmitted, $"The {kind.Name} needs an admitted PIX build.");

        string requestPath = Path.Combine(runDirectory, label + ".request.json");
        string responsePath = Path.Combine(runDirectory, label + ".response.json");
        File.WriteAllText(requestPath, request.ToJsonString());

        // Five arguments (never exactly one: see AGENTS.md rule 13).
        var args = new[] { "--pix-dir", install.InstallDir, "--expect-build", build, "--request", requestPath, "--response", responsePath };
        bool background = request["op"]?.GetValue<string>() is not ("connection.launch-capture" or "connection.processes");
        var result = BoundedProcess.Run(host, args, runDirectory, label, timeout, privateDesktop: background);
        // Rule 8 / U15: the host's own WinPixEngineHost.exe must be gone before the CLI returns (bounded wait, then ended).
        var engineTeardown = EngineTeardown.WaitForEngines(result.ProcessId, result.StartedUtc, EngineWaitBound);
        var invocation = new JsonObject
        {
            ["hostProcessId"] = result.ProcessId,
            ["cpuBudgetPercent"] = result.CpuBudgetPercent,
            ["desktop"] = background ? "private" : "interactive",
            ["engineTeardown"] = engineTeardown,
            ["host"] = host,
            ["requestPath"] = requestPath,
            ["responsePath"] = File.Exists(responsePath) ? responsePath : null,
            ["exitCode"] = result.ExitCode,
            ["timedOut"] = result.TimedOut,
            ["elapsedMs"] = result.ElapsedMs,
            ["stderrPath"] = result.StderrPath,
            ["leftoverProcesses"] = new JsonArray(result.LeftoverProcesses.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };
        var details = new JsonObject { ["invocation"] = invocation };

        if (result.TimedOut)
            throw new PixCliException(ErrorCodes.ApiHostTimeout, $"The {kind.Name} did not finish within {timeout.TotalSeconds:0}s and was terminated.",
                PixCliException.RecoveryAction("retry_with_timeout", "Retry with a larger --timeout-seconds."), details);
        if (result.LeftoverProcessCount > 0)
            throw new PixCliException(ErrorCodes.ApiHostFailed, $"The {kind.Name} exited but left child processes behind (terminated with its job).",
                PixCliException.RecoveryAction("inspect_run_directory", runDirectory), details);
        if (!File.Exists(responsePath) || result.ExitCode is not (0 or 1))
        {
            details["stderrHead"] = result.StderrHead.Length > 2000 ? result.StderrHead[..2000] : result.StderrHead;
            throw new PixCliException(ErrorCodes.ApiHostCrashed,
                $"The {kind.Name} ended without a response (exit code {FormatExit(result.ExitCode)}); PIX crashed inside the host process.",
                PixCliException.RecoveryAction("inspect_run_directory", result.StderrPath), details);
        }

        var response = JsonNode.Parse(File.ReadAllText(responsePath))!.AsObject();
        if (response["schema"]?.GetValue<string>() != kind.Schema)
            throw new PixCliException(ErrorCodes.ApiHostFailed, $"Unexpected host response schema '{response["schema"]}'.", null, details);
        invocation["hostKind"] = kind.Name;
        invocation[kind.IdentityKey] = response[kind.IdentityKey]?.DeepClone();
        if (response["analysisPowerState"] is JsonObject power) invocation["analysisPowerState"] = power.DeepClone();
        // GPU driver error events during the host run (evidence only; see GpuDriverEvents).
        var driverEvents = GpuDriverEvents.Query(result.StartedUtc, result.EndedUtc);
        if (GpuDriverEvents.Any(driverEvents)) invocation["gpuDriverEvents"] = driverEvents;
        if (response["ok"]?.GetValue<bool>() == true)
            return new Result(response["data"]!.DeepClone().AsObject(), invocation);

        var error = response["error"]!.AsObject();
        details["hostError"] = error.DeepClone();
        string code = error["code"]?.GetValue<string>() ?? "";
        string message = error["message"]?.GetValue<string>() ?? $"{kind.Name} request failed.";
        if (GpuReset(kind, code, message, details, driverEvents) is { } reset) throw reset;
        throw MapHostError(kind, code, message, details);
    }

    /// <summary>A host error code as the CLI's error (code, recovery). Shared by whole requests and the items of an L2 batch.</summary>
    internal static PixCliException MapHostError(HostKind kind, string code, string message, JsonObject details)
    {
        return code switch
        {
            "capture.needs_migration" => new PixCliException(ErrorCodes.CaptureNeedsMigration, message,
                PixCliException.RecoveryAction("upgrade_capture", "Run `pix-cli capture.upgrade --capture <path> --out <new.wpix>`, then use the new file."), details),
            "capture.invalid" => new PixCliException(ErrorCodes.CaptureInvalid, message, null, details),
            "capture.not_found" => new PixCliException(ErrorCodes.Internal, "The run-local capture copy was not visible to the PIX API: " + message, null, details),
            "queue.not_found" => new PixCliException(ErrorCodes.QueueNotFound, message,
                PixCliException.RecoveryAction("list_queues", "Run gpu.info to list queue ids."), details),
            "queue.unsupported" => new PixCliException(ErrorCodes.QueueUnsupported, message, null, details),
            "replay.incompatible_device" => new PixCliException(ErrorCodes.ReplayIncompatibleDevice, message,
                PixCliException.RecoveryAction("check_replay", "Run gpu.replay-check for PIX's verdict, or pass --analysis-flags ignore-incompatibilities."), details),
            "replay.device_removed" => new PixCliException(ErrorCodes.ReplayDeviceRemoved, message,
                PixCliException.RecoveryAction("replay_on_matching_gpu", "Run gpu.replay-check; replay on the capture's GPU/driver."), details),
            "replay.failed" => new PixCliException(ErrorCodes.ReplayFailed, message, null, details),
            "replay.power_state_failed" => new PixCliException(ErrorCodes.ReplayPowerStateFailed, message,
                PixCliException.RecoveryAction("list_power_states", "Run gpu.power-states --capture <path> for the ids PIX offers on this adapter."), details),
            "adapter.not_found" => new PixCliException(ErrorCodes.UsageInvalidArgument, message,
                PixCliException.RecoveryAction("list_adapters", "Run gpu.replay-check to list adapter ids."), details),
            "replay.busy" => new PixCliException(ErrorCodes.ReplayBusy, message,
                PixCliException.RecoveryAction("retry_later", "Another pix-cli replay is running on this machine; retry when it finishes."), details),
            "resource.not_found" => new PixCliException(ErrorCodes.ResourceNotFound, message,
                PixCliException.RecoveryAction("list_resources", "Run gpu.resources to list apiObjectIds."), details),
            "resource.format_unsupported" => new PixCliException(ErrorCodes.ResourceFormatUnsupported, message, null, details),
            "event.not_gpu_work" => new PixCliException(ErrorCodes.EventNotGpuWork, message,
                PixCliException.RecoveryAction("pick_work_item", "Use an event with a Global ID (gpu.events --has-global-id true)."), details),
            "event.name_mismatch" => new PixCliException(ErrorCodes.EventNameMismatch, message, null, details),
            "event.not_found" => new PixCliException(ErrorCodes.EventNotFound, message, null, details),
            "state.unavailable" => new PixCliException(ErrorCodes.StateUnavailable, message,
                PixCliException.RecoveryAction("pick_work_item", "Program state exists for draws and dispatches; pick an event with a Global ID."), details),
            "host.build_mismatch" => new PixCliException(ErrorCodes.HostNotAdmitted, message, null, details),
            "capture.wrong_kind" => new PixCliException(ErrorCodes.CaptureWrongKind, message, null, details),
            "resource.not_texture" => new PixCliException(ErrorCodes.ResourceNotTexture, message, null, details),
            "replay.failed_or_incompatible" => new PixCliException(ErrorCodes.ReplayFailed, message,
                PixCliException.RecoveryAction("check_replay", "Run gpu.replay-check for PIX's verdict; retry with --analysis-flags ignore-incompatibilities if PIX judged the device incompatible."), details),
            "l2.timeout" => new PixCliException(ErrorCodes.L2Timeout, message,
                PixCliException.RecoveryAction("retry_with_timeout", "Retry with a larger --timeout-seconds."), details),
            "l2.startup_failed" => new PixCliException(ErrorCodes.L2StartupFailed, message,
                PixCliException.RecoveryAction("close_pix_gui", "Close any running PIX GUI and retry."), details),
            "l2.unexpected_shape" => new PixCliException(ErrorCodes.L2UnexpectedShape, message, null, details),
            "l2.request_failed" => new PixCliException(ErrorCodes.L2RequestFailed, message, null, details),
            "l2.request_cancelled" => new PixCliException(ErrorCodes.L2RequestCancelled, message, null, details),
            "feature.unsupported_by_adapter" => new PixCliException(ErrorCodes.FeatureUnsupportedByAdapter, message, null, details),
            "debug.no_invocation" => new PixCliException(ErrorCodes.DebugNoInvocation, message,
                PixCliException.RecoveryAction("pick_invocation", "Pick a covered pixel (gpu.pixel-history), a vertex below the draw's vertex count or a thread inside the dispatch."), details),
            "debug.trace_failed" => new PixCliException(ErrorCodes.DebugTraceFailed, message, null, details),
            "perf.permission_missing" => PerfPermission.Exception(message, details),
            "perf.collection_failed" => new PixCliException(ErrorCodes.PerfCollectionFailed, message,
                PixCliException.RecoveryAction("check_replay", "PIX's collection call failed; see details.hresult / details.pixError. Run gpu.replay-check for the replay verdict."), details),
            "perf.data_absent" => new PixCliException(ErrorCodes.PerfDataAbsent, message,
                PixCliException.RecoveryAction("use_standalone", "The timing pass did not collect this data source; retry with --source standalone."), details),
            "counter.not_found" => new PixCliException(ErrorCodes.CounterNotFound, message,
                PixCliException.RecoveryAction("list_counters", "Run the operation with --collect false (or gpu.counters) and pass exact names from its catalog."), details),
            "experiment.not_found" => new PixCliException(ErrorCodes.ExperimentNotFound, message,
                PixCliException.RecoveryAction("list_experiments", "Run gpu.drpix without --experiments and pass an exact name or GUID."), details),
            "state.not_raytracing" => new PixCliException(ErrorCodes.StateNotRaytracing, message,
                PixCliException.RecoveryAction("pick_dispatch_rays", "Pick a DispatchRays event (gpu.events --name-contains DispatchRays)."), details),
            "state.not_work_graph" => new PixCliException(ErrorCodes.StateNotWorkGraph, message,
                PixCliException.RecoveryAction("pick_dispatch_graph", "Pick a DispatchGraph event (gpu.events --name-contains DispatchGraph)."), details),
            "event.not_dispatch_rays" => new PixCliException(ErrorCodes.EventNotDispatchRays, message,
                PixCliException.RecoveryAction("pick_dispatch_rays", "Pick a DispatchRays event (gpu.events --name-contains DispatchRays)."), details),
            "resource.ambiguous" => new PixCliException(ErrorCodes.ResourceAmbiguous, message,
                PixCliException.RecoveryAction("pass_api_object_id", "Pass --api-object-id of one of the listed acceleration structures."), details),
            "acquire.target_exited" => new PixCliException(ErrorCodes.AcquireTargetExited, message,
                PixCliException.RecoveryAction("check_target", "The target exited on its own: check its working directory, command line and log; see details.hostError.details.exitCode."), details),
            "acquire.target_not_capturable" => new PixCliException(ErrorCodes.AcquireTargetNotCapturable, message,
                PixCliException.RecoveryAction("retry_with_timeout", "The target created no D3D12 device in time (or uses another API). Retry with a larger --ready-timeout-seconds, or check that the build renders with D3D12."), details),
            "acquire.capture_failed" => new PixCliException(ErrorCodes.AcquireCaptureFailed, message, null, details),
            "acquire.not_triggered" => new PixCliException(ErrorCodes.AcquireNotTriggered, message,
                PixCliException.RecoveryAction("create_trigger_file", "Create --trigger-file once the target shows the frame to capture; retry with a larger --key-wait-seconds."), details),
            "acquire.key_not_pressed" => new PixCliException(ErrorCodes.AcquireKeyNotPressed, message,
                PixCliException.RecoveryAction("press_capture_key", "Key mode needs the person at the target to press --capture-key while the game window has focus; retry with a larger --key-wait-seconds, or use timed mode (--delay-seconds)."), details),
            _ => new PixCliException(ErrorCodes.ApiHostFailed, $"{kind.Name} request failed ({code}): {message}", null, details),
        };
    }

    /// <summary>
    /// Host failure codes that a GPU driver fault produced in observed runs: replay / collection
    /// failures, and (Batch S) the NVIDIA GPU plugin lost mid-fault, which made a valid counter name
    /// counter.not_found and occupancy feature.unsupported_by_adapter. With driver error events in
    /// the run window they become replay.gpu_reset (PIX's own error stays in details.hostError);
    /// without such events the host's code stands.
    /// </summary>
    private static readonly HashSet<string> FaultSensitiveCodes = new(StringComparer.Ordinal)
    {
        "replay.device_removed", "replay.failed", "replay.failed_or_incompatible", "perf.collection_failed", "l2.request_failed",
        "counter.not_found", "feature.unsupported_by_adapter",
    };

    internal static PixCliException? GpuReset(HostKind kind, string code, string message, JsonObject details, JsonObject driverEvents)
    {
        // api.call_failed counts only with a DXGI device-removal HRESULT (observed: 0x887A0006 from a PIX call).
        bool removal = code == "api.call_failed" && details["hostError"]?["details"]?["hresult"]?.GetValue<string>() is "0x887A0005" or "0x887A0006" or "0x887A0007";
        if (!GpuDriverEvents.Any(driverEvents) || !(FaultSensitiveCodes.Contains(code) || removal)) return null;
        // A copy: the same node already sits in details.invocation (a second parent threw
        // InvalidOperationException, which turned every evidenced host failure into internal.error).
        details["gpuDriverEvents"] = driverEvents.DeepClone();
        return new PixCliException(ErrorCodes.ReplayGpuReset,
            $"The GPU driver logged {driverEvents["total"]} error event(s) during the {kind.Name} run, which failed with {code}: {message}",
            PixCliException.RecoveryAction("inspect_gpu_driver_events", "details.gpuDriverEvents lists the driver's events in the run window; details.hostError is PIX's own failure."), details);
    }

    private static string FormatExit(int? code) => code is int c ? (c < 0 ? $"0x{(uint)c:X8}" : c.ToString()) : "none";
}
