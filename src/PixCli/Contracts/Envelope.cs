using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixCli.Contracts;

/// <summary>Stable error codes. Agents branch on these, never on message text.</summary>
public static class ErrorCodes
{
    public const string UsageUnknownOperation = "usage.unknown_operation";
    public const string UsageInvalidArgument = "usage.invalid_argument";
    public const string HostNotInstalled = "host.not_installed";
    public const string HostNotAdmitted = "host.not_admitted";
    public const string HostIncomplete = "host.incomplete";
    public const string HostDesktopUnavailable = "host.desktop_unavailable";
    public const string HostCpuBudgetUnavailable = "host.cpu_budget_unavailable";
    public const string TargetUnavailable = "target.unavailable";
    public const string PixtoolMissing = "pixtool.missing";
    public const string PixtoolTimeout = "pixtool.timeout";
    public const string PixtoolFailed = "pixtool.failed";
    public const string PixtoolUnparseableOutput = "pixtool.unparseable_output";
    public const string CounterPermissionMissing = "pix.counter_permission_missing";
    public const string CaptureNotFound = "capture.not_found";
    public const string CaptureWrongKind = "capture.wrong_kind";
    public const string CaptureNewerThanHost = "capture.newer_than_host";
    public const string CaptureNeedsMigration = "capture.needs_migration";
    public const string ReplayDeviceRemoved = "replay.device_removed";
    public const string ReplayGpuReset = "replay.gpu_reset";
    public const string ReplayPowerStateFailed = "replay.power_state_failed";
    public const string CounterNotCollected = "counter.not_collected";
    public const string ReplayIncompatibleDevice = "replay.incompatible_device";
    public const string ReplayFailed = "replay.failed";
    public const string ReplayBusy = "replay.busy";
    public const string CpuTimingNotWritten = "replay.cpu_timing_not_written";
    public const string CaptureInvalid = "capture.invalid";
    public const string QueueNotFound = "queue.not_found";
    public const string QueueUnsupported = "queue.unsupported_by_adapter";
    public const string ApiHostMissing = "api_host.missing";
    public const string ApiHostTimeout = "api_host.timeout";
    public const string ApiHostCrashed = "api_host.crashed";
    public const string ApiHostFailed = "api_host.failed";
    public const string L2Timeout = "l2.timeout";
    public const string L2StartupFailed = "l2.startup_failed";
    public const string L2UnexpectedShape = "l2.unexpected_shape";
    public const string L2RequestFailed = "l2.request_failed";
    public const string L2RequestCancelled = "l2.request_cancelled";
    public const string FeatureUnsupportedByAdapter = "feature.unsupported_by_adapter";
    public const string FeatureUnsupportedByPix = "feature.unsupported_by_pix";
    public const string ResourceNotTexture = "resource.not_texture";
    public const string EventNotFound = "event.not_found";
    public const string EventNameMismatch = "event.name_mismatch";
    public const string StateUnavailable = "state.unavailable";
    public const string ResourceNotFound = "resource.not_found";
    public const string ResourceFormatUnsupported = "resource.format_unsupported";
    public const string EventNotGpuWork = "event.not_gpu_work";
    public const string ArtifactInvalid = "artifact.invalid";
    public const string TimingQueryFailed = "timing.query_failed";
    public const string OutputTooLarge = "output.too_large";
    public const string DebugNoInvocation = "debug.no_invocation";
    public const string DebugTraceFailed = "debug.trace_failed";
    public const string StateNotRaytracing = "state.not_raytracing";
    public const string StateNotWorkGraph = "state.not_work_graph";
    public const string EventNotDispatchRays = "event.not_dispatch_rays";
    public const string ResourceAmbiguous = "resource.ambiguous";
    public const string Internal = "internal.error";
    public const string TimingThreadNotFound = "timing.thread_not_found";
    public const string TimingCaptureFailed = "timing.capture_failed";
    public const string TimingBlobUnsupported = "timing.blob_unsupported";
    public const string PerfCollectionFailed = "perf.collection_failed";
    public const string PerfDataAbsent = "perf.data_absent";
    public const string CounterNotFound = "counter.not_found";
    public const string ExperimentNotFound = "experiment.not_found";
    public const string TextureMismatch = "texture.mismatch";
    public const string DxDmpMissing = "dxdmp.missing";
    public const string DxDmpTimeout = "dxdmp.timeout";
    public const string DxDmpFailed = "dxdmp.failed";
    public const string DxDmpUnparseableOutput = "dxdmp.unparseable_output";
    public const string DumpWaveNotFound = "dump.wave_not_found";
    public const string BatchNotRun = "batch.not_run";
    public const string AcquireTargetExited = "acquire.target_exited";
    public const string AcquireTargetNotCapturable = "acquire.target_not_capturable";
    public const string AcquireCaptureFailed = "acquire.capture_failed";
    public const string AcquireKeyNotPressed = "acquire.key_not_pressed";
    public const string AcquireNotTriggered = "acquire.not_triggered";
}

/// <summary>A failure with a stable code and a bounded, structured recovery hint.</summary>
public sealed class PixCliException : Exception
{
    public string Code { get; }
    public JsonObject? Recovery { get; }
    public JsonObject? Details { get; }

    public PixCliException(string code, string message, JsonObject? recovery = null, JsonObject? details = null, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        Recovery = recovery;
        Details = details;
    }

    public static JsonObject RecoveryAction(string action, string detail) =>
        new() { ["action"] = action, ["detail"] = detail };
}

/// <summary>
/// The single versioned JSON document written to stdout for every invocation.
/// </summary>
public sealed class Envelope
{
    public const string Schema = "pix-cli/0.1";
    public const int MaxStdoutBytes = 1024 * 1024;

    public required string Operation { get; init; }
    public bool Ok { get; init; }
    public JsonNode? Data { get; init; }
    public JsonObject? Error { get; init; }
    public JsonArray Warnings { get; init; } = new();
    public JsonObject Provenance { get; init; } = new();
    public long ElapsedMs { get; set; }

    public static Envelope Success(string operation, JsonNode? data, JsonObject provenance, JsonArray? warnings = null) =>
        new() { Operation = operation, Ok = true, Data = data, Provenance = provenance, Warnings = warnings ?? new JsonArray() };

    public static Envelope Failure(string operation, PixCliException ex, JsonObject provenance, JsonArray? warnings = null) =>
        new()
        {
            Operation = operation,
            Ok = false,
            Provenance = provenance,
            Warnings = warnings ?? new JsonArray(),
            Error = new JsonObject
            {
                ["code"] = ex.Code,
                ["message"] = ex.Message,
                ["recovery"] = ex.Recovery?.DeepClone(),
                ["details"] = ex.Details?.DeepClone(),
            },
        };

    public JsonObject ToJson() => new()
    {
        ["schema"] = Schema,
        ["operation"] = Operation,
        ["ok"] = Ok,
        ["data"] = Data?.DeepClone(),
        ["error"] = Error?.DeepClone(),
        ["warnings"] = Warnings.DeepClone(),
        ["provenance"] = Provenance.DeepClone(),
        ["elapsedMs"] = ElapsedMs,
    };

    /// <summary>
    /// Serializes the envelope. If the result exceeds the stdout cap, a bounded
    /// output.too_large failure is returned instead of a truncated document.
    /// </summary>
    public string Serialize(bool pretty)
    {
        // Relaxed escaping keeps paths, quotes and backticks readable; stdout is never embedded in HTML.
        var options = new JsonSerializerOptions { WriteIndented = pretty, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string text = ToJson().ToJsonString(options);
        if (Encoding.UTF8.GetByteCount(text) <= MaxStdoutBytes) return text;

        var tooLarge = new PixCliException(
            ErrorCodes.OutputTooLarge,
            $"Result exceeds the {MaxStdoutBytes} byte stdout cap.",
            PixCliException.RecoveryAction("narrow_request", "Request a smaller page with --limit or a narrower scope."));
        var replacement = Failure(Operation, tooLarge, Provenance);
        replacement.ElapsedMs = ElapsedMs;
        return replacement.ToJson().ToJsonString(options);
    }
}
