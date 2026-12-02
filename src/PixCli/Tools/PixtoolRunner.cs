using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Tools;

/// <summary>
/// Runs the admitted pixtool.exe with bounded runtime and output. pixtool's own log always goes
/// into the run directory; its stdout/stderr are captured to files and never reach our stdout.
/// </summary>
public sealed partial class PixtoolRunner
{
    private readonly PixInstallation install;
    private readonly string runDirectory;

    public PixtoolRunner(PixInstallation install, string runDirectory)
    {
        this.install = install;
        this.runDirectory = runDirectory;
    }

    public string RunDirectory => runDirectory;

    public sealed record Invocation(BoundedProcessResult Process, string LogPath, IReadOnlyList<string> Arguments)
    {
        public bool PrivateDesktop { get; init; }
        public long? AnalysisLockWaitMs { get; init; }

        public JsonObject ToJson() => new()
        {
            ["arguments"] = new JsonArray(Arguments.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["exitCode"] = Process.ExitCode,
            ["timedOut"] = Process.TimedOut,
            ["elapsedMs"] = Process.ElapsedMs,
            ["analysisLockWaitMs"] = AnalysisLockWaitMs,
            ["cpuBudgetPercent"] = Process.CpuBudgetPercent,
            ["desktop"] = PrivateDesktop ? "private" : "interactive",
            ["stdoutPath"] = Process.StdoutPath,
            ["stderrPath"] = Process.StderrPath,
            ["logPath"] = File.Exists(LogPath) ? LogPath : null, // pixtool writes no log for --help
            ["stdoutBytes"] = Process.StdoutBytes,
            ["stderrBytes"] = Process.StderrBytes,
            ["leftoverProcesses"] = new JsonArray(Process.LeftoverProcesses.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };
    }

    /// <summary>Runs pixtool with raw tokens (used for --help). Exit-code interpretation is the caller's job.</summary>
    public Invocation Run(string label, IReadOnlyList<string> commandArguments, TimeSpan timeout)
    {
        var cmd = new PixtoolCommandLine();
        foreach (var a in commandArguments)
        {
            if (a.StartsWith("--", StringComparison.Ordinal)) cmd.Flag(a[2..]);
            else cmd.Command(a);
        }
        return Run(label, cmd, timeout);
    }

    public Invocation Run(string label, PixtoolCommandLine command, TimeSpan timeout)
    {
        if (!File.Exists(install.PixtoolPath))
        {
            throw new PixCliException(ErrorCodes.PixtoolMissing, $"pixtool.exe not found at {install.PixtoolPath}.",
                PixCliException.RecoveryAction("repair_pix", "Repair or reinstall PIX on Windows."));
        }

        string logPath = Path.Combine(runDirectory, label + ".pixtool.log");
        var full = new PixtoolCommandLine()
            .Option("output", "trace")
            .Option("log", "verbose")
            .Option("log-file", logPath);
        string raw = full.Build() + " " + command.Build();
        var display = full.Display.Concat(command.Display).ToList();

        // Any pixtool chain that opens a capture (analysis) or launches/attaches to take one (the
        // capture layer and timing capture use PIX's GPU plugin too) is serialized with the hosts.
        // Observed: a parallel timing capture turned a concurrent counter catalog into the
        // 22-counter D3D-only variant.
        using var gate = NeedsAnalysisGate(command) ? AnalysisGate.Acquire(timeout) : null;
        var result = BoundedProcess.RunRaw(install.PixtoolPath, raw, runDirectory, label, timeout, privateDesktop: !command.UsesInteractiveDesktop);
        var invocation = new Invocation(result, logPath, display) { AnalysisLockWaitMs = gate?.WaitMs, PrivateDesktop = !command.UsesInteractiveDesktop };
        if (result.TimedOut)
        {
            throw new PixCliException(ErrorCodes.PixtoolTimeout,
                $"pixtool did not finish within {timeout.TotalSeconds:0}s and was terminated.",
                PixCliException.RecoveryAction("retry_with_timeout", "Retry with a larger --timeout-seconds, or narrow the request."),
                new JsonObject { ["invocation"] = invocation.ToJson() });
        }
        return invocation;
    }

    /// <summary>
    /// Runs a pixtool command chain that must succeed (exit code 0). On failure, maps PIX's
    /// error text to a stable code: missing counter permissions, or generic pixtool.failed.
    /// </summary>
    public Invocation RunChecked(string label, PixtoolCommandLine command, TimeSpan timeout)
    {
        var inv = Run(label, command, timeout);
        EnsureSucceeded(inv);
        return inv;
    }

    /// <summary>Throws the mapped failure (see <see cref="RunChecked"/>) unless pixtool exited 0 with no leftover processes.</summary>
    public static void EnsureSucceeded(Invocation inv)
    {
        if (inv.Process.ExitCode == 0 && inv.Process.LeftoverProcessCount == 0) return;

        string output = SafeRead(inv.Process.StdoutPath) + "\n" + SafeRead(inv.Process.StderrPath);
        var details = new JsonObject
        {
            ["invocation"] = inv.ToJson(),
            ["pixtoolErrors"] = new JsonArray(ErrorLines(output).Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
        };

        if (inv.Process.LeftoverProcessCount > 0)
        {
            throw new PixCliException(ErrorCodes.PixtoolFailed, "pixtool exited but left child processes behind (terminated with its job).",
                PixCliException.RecoveryAction("inspect_run_directory", inv.Process.StdoutPath), details);
        }
        if (output.Contains("E_PIX_NEWER_FILE_VERSION", StringComparison.Ordinal))
        {
            throw new PixCliException(ErrorCodes.CaptureNewerThanHost,
                "The capture was written by a newer PIX than the admitted host and cannot be opened.",
                PixCliException.RecoveryAction("use_matching_pix",
                    "Install the PIX version that wrote the capture side by side, then pass its directory with --pix-dir once that exact build is admitted. capture.info reports the (empirical) container layout."),
                details);
        }
        if (output.Contains("E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE", StringComparison.Ordinal))
        {
            throw new PixCliException(ErrorCodes.CaptureNeedsMigration,
                "The capture uses an older GPU capture format that this PIX opens only after migration.",
                PixCliException.RecoveryAction("upgrade_capture",
                    "Run `pix-cli capture.upgrade --capture <path> --out <new.wpix>` (writes a new file, never modifies the input), then use the new file."),
                details);
        }
        string log = SafeRead(inv.LogPath);
        if (log.Contains("device has been removed", StringComparison.OrdinalIgnoreCase) || output.Contains("0x887a0005", StringComparison.OrdinalIgnoreCase))
        {
            details["captureDevice"] = LogFact(log, "Capture device: ");
            details["analysisDevice"] = LogFact(log, "Analysis device: ");
            details["removalReason"] = GpuDriverEvents.RemovalReason(log);
            var driverEvents = GpuDriverEvents.Query(inv.Process.StartedUtc, inv.Process.EndedUtc);
            details["gpuDriverEvents"] = driverEvents;
            if (GpuDriverEvents.Any(driverEvents))
                throw new PixCliException(ErrorCodes.ReplayGpuReset,
                    $"The GPU driver logged {driverEvents["total"]} error event(s) (first: {driverEvents["events"]![0]!["provider"]} {driverEvents["events"]![0]!["id"]}) while pixtool replayed, and the replay device was removed ({details["removalReason"]?["name"] ?? "reason not logged"}).",
                    PixCliException.RecoveryAction("inspect_gpu_driver_events",
                        "details.gpuDriverEvents lists the driver's events in the replay window; details.removalReason is PIX's log line. The capture/analysis devices are in details."),
                    details);
            throw new PixCliException(ErrorCodes.ReplayDeviceRemoved,
                "Replay removed the GPU device (DXGI_ERROR_DEVICE_REMOVED); PIX could not replay this capture on this machine.",
                PixCliException.RecoveryAction("replay_on_matching_gpu",
                    "Compare captureDevice and analysisDevice. Replay on the capture GPU/driver, or update the analysis driver to at least the capture driver. Facts that need no replay (event list) still work."),
                details);
        }
        if (log.Contains("E_PIX_API_PLAYBACK_FAILED", StringComparison.Ordinal))
        {
            string playbackError = LogFact(log, "Exception message: E_PIX_API_PLAYBACK_FAILED") is { } reason
                ? "E_PIX_API_PLAYBACK_FAILED" + reason : "E_PIX_API_PLAYBACK_FAILED";
            bool recreating = playbackError.Contains("RecreateD3D12Resources returned", StringComparison.Ordinal);
            details["playbackError"] = playbackError;
            details["playbackStage"] = recreating ? "resource_recreation" : "unknown";
            details["captureDevice"] = LogFact(log, "Capture device: ");
            details["analysisDevice"] = LogFact(log, "Analysis device: ");
            throw new PixCliException(ErrorCodes.ReplayFailed, recreating
                ? "PIX failed to recreate the capture's D3D12 resources (E_PIX_API_PLAYBACK_FAILED)."
                : "PIX reported E_PIX_API_PLAYBACK_FAILED.",
                PixCliException.RecoveryAction("inspect_static_facts", "Use gpu.frame-overview, gpu.frame-outline or the stored gpu.screenshot. See playbackError and the capture and analysis devices."), details);
        }
        if (output.Contains("Requested Render Target with specified index does not exist", StringComparison.OrdinalIgnoreCase)
            || output.Contains("PIXTOOL12 - Requested resource with specified Global ID does not exist", StringComparison.OrdinalIgnoreCase))
            throw new PixCliException(ErrorCodes.TargetUnavailable, "PIX found no bound target for the requested slot at this event.",
                PixCliException.RecoveryAction("inspect_bindings", "Use gpu.state --sections views at the resolved queue and Global ID."), details);
        if (output.Contains("E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS", StringComparison.Ordinal))
        {
            throw new PixCliException(ErrorCodes.CounterPermissionMissing,
                "PIX cannot collect GPU counters: the user lacks performance-logging permissions.",
                PixCliException.RecoveryAction("grant_counter_permission",
                    "Add the user to the local 'Performance Log Users' group and reboot, or run as Administrator. Requests without counters still work."),
                details);
        }
        throw new PixCliException(ErrorCodes.PixtoolFailed,
            $"pixtool exited with code {inv.Process.ExitCode}.",
            PixCliException.RecoveryAction("inspect_run_directory", inv.Process.StdoutPath), details);
    }

    /// <summary>The rest of the first log line containing <paramref name="prefix"/>, e.g. "Capture device: ...".</summary>
    internal static string? LogFact(string log, string prefix)
    {
        foreach (var line in log.Split('\n'))
        {
            int i = line.IndexOf(prefix, StringComparison.Ordinal);
            if (i >= 0) return line[(i + prefix.Length)..].Trim();
        }
        return null;
    }

    internal static IEnumerable<string> ErrorLines(string output) =>
        output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => ErrorLine().IsMatch(l))
            .Take(20);

    [GeneratedRegex(@"(pixtool error|failed:|Invalid command line|\(E_[A-Z_]+\))", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();

    private static string SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (IOException) { return ""; }
    }


    private static readonly string[] GatedCommands = { "open-capture", "launch", "launch-app", "attach", "take-capture", "take-new-timing-capture", "programmatic-capture" };

    /// <summary>True for chains whose commands start a PIX analysis or a capture session.</summary>
    public static bool NeedsAnalysisGate(PixtoolCommandLine command) => command.Display.Any(t => GatedCommands.Contains(t));
}
