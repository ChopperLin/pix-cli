using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// X2 for real games: launch an executable under PIX GPU capture (PIX API connection document,
/// LaunchProcess + TakeGpuCapture), wait until PIX reports it capturable and a caller-given delay has
/// passed (loading), take one or more captures at an interval, then end the target. pixtool's
/// launch + take-capture (acquire.gpu-capture) has no delay and captures the first frames.
/// Effectful: runs the target, writes new files only; the target is always terminated.
/// </summary>
internal sealed class AcquireLaunchCaptureOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "acquire.launch-capture",
        "Launch an executable under PIX GPU capture and wait until PIX reports it capturable. Timed mode: after --delay-seconds (for a game: loading) take --captures captures --interval-seconds apart. Key mode (--capture-key F1..F12): the person at the target presses the key at the moment to capture; pix-cli collects what PIX delivers. Trigger-file mode (--trigger-file): whoever drives the target creates the file at the moment to capture. Then the target is terminated. Writes each capture (and PIX's screenshot) to --out or --out-dir. Effectful: runs the target, writes new files only.",
        "atom", "launchesProcesses+writesFiles", GpuApi.Source,
        new[]
        {
            new ParameterSpec("exe", "path", true, "Executable to launch."),
            new ParameterSpec("command-line", "string", false, "Arguments passed to the executable."),
            new ParameterSpec("working-directory", "path", false, "Working directory. Default: the executable's directory."),
            new ParameterSpec("setenv", "list", false, "Environment variables NAME=VALUE, separated by ';'."),
            new ParameterSpec("delay-seconds", "int", false, "Seconds to wait after PIX reports the target capturable before the first capture (0..1800).", "0"),
            new ParameterSpec("interval-seconds", "int", false, "Seconds between captures (0..600).", "0"),
            new ParameterSpec("ready-timeout-seconds", "int", false, "Bound for the target to become capturable (a D3D12 device exists) after launch (5..1800).", "180"),
            new ParameterSpec("capture-key", "string", false, "Key mode: F1..F12. The person at the target presses it (PIX's capture hotkey); --delay-seconds / --interval-seconds do not apply."),
            new ParameterSpec("trigger-file", "path", false, "Trigger-file mode: whoever drives the target (an Agent sending input, a script) creates this file at the moment to capture; each appearance takes one capture and the file is deleted. Must not exist at start. --delay-seconds / --interval-seconds do not apply."),
            new ParameterSpec("key-wait-seconds", "int", false, "Key and trigger-file modes: bound for all --captures to arrive (10..7200).", "900"),
            new ParameterSpec("frames", "int", false, "Frames per capture (1..10).", "1"),
            new ParameterSpec("captures", "int", false, "Number of captures (1..8).", "1"),
            new ParameterSpec("out", "path", false, "New .wpix (one capture). Must not exist."),
            new ParameterSpec("out-dir", "path", false, "Empty or new directory (several captures)."),
            new ParameterSpec("timeout-seconds", "int", false, "Bound for the whole run (launch, waits, captures, teardown). Default: ready timeout + delay + intervals + 300 s per capture."),
        },
        new[] { "X2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string exe = Path.GetFullPath(context.Args.Get("exe") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--exe is required."));
        if (!File.Exists(exe)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--exe not found: {exe}");
        string? wd = context.Args.Get("working-directory") is { } w ? Path.GetFullPath(w) : null;
        if (wd != null && !Directory.Exists(wd)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--working-directory not found: {wd}");
        int delay = context.GetInt("delay-seconds", 0, 0, 1800), interval = context.GetInt("interval-seconds", 0, 0, 600);
        int ready = context.GetInt("ready-timeout-seconds", 180, 5, 1800);
        int frames = context.GetInt("frames", 1, 1, 10), count = context.GetInt("captures", 1, 1, 8);
        string? key = context.Args.Get("capture-key")?.Trim().ToUpperInvariant();
        if (key != null && !(key.Length is 2 or 3 && key[0] == 'F' && int.TryParse(key[1..], out int fk) && fk is >= 1 and <= 12))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--capture-key must be F1..F12, got '{key}'.");
        if (key != null && (context.Args.Get("delay-seconds") != null || context.Args.Get("interval-seconds") != null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture-key (key mode) takes no --delay-seconds / --interval-seconds.");
        int keyWait = context.GetInt("key-wait-seconds", 900, 10, 7200);
        string? trigger = context.Args.Get("trigger-file") is { } tf ? Path.GetFullPath(tf) : null;
        if (trigger != null && key != null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass at most one of --capture-key and --trigger-file.");
        if (trigger != null && (context.Args.Get("delay-seconds") != null || context.Args.Get("interval-seconds") != null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--trigger-file takes no --delay-seconds / --interval-seconds.");
        if (trigger != null && File.Exists(trigger)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--trigger-file already exists (it would trigger at once): {trigger}");
        if (trigger != null && !Directory.Exists(Path.GetDirectoryName(trigger))) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Directory of --trigger-file does not exist: {Path.GetDirectoryName(trigger)}");
        string? outArg = context.Args.Get("out"), outDirArg = context.Args.Get("out-dir");
        if (count == 1 && (outArg == null || outDirArg != null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "One capture writes --out (and not --out-dir).");
        if (count > 1 && (outDirArg == null || outArg != null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Several captures write --out-dir (and not --out).");
        string? outPath = outArg != null ? Path.GetFullPath(outArg) : null;
        string? outDir = outDirArg != null ? Path.GetFullPath(outDirArg) : null;
        if (outPath != null && File.Exists(outPath)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out already exists: {outPath}");
        if (outPath != null && !Directory.Exists(Path.GetDirectoryName(outPath))) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Directory of --out does not exist: {Path.GetDirectoryName(outPath)}");
        if (outDir != null && Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out-dir must be empty or new: {outDir}");
        var env = new JsonArray();
        foreach (var e in (context.Args.Get("setenv") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = e.IndexOf('=');
            if (eq <= 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--setenv entries are NAME=VALUE, got '{e}'.");
            env.Add(new JsonObject { ["name"] = e[..eq], ["value"] = e[(eq + 1)..] });
        }
        int defaultTimeout = key != null || trigger != null ? ready + keyWait + 120 * count + 60 : ready + delay + interval * (count - 1) + 300 * count + 60;
        var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", Math.Min(defaultTimeout, 7200), 30, 7200));

        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        string stage = Path.Combine(runDir, "captures");
        var request = new JsonObject
        {
            ["op"] = "connection.launch-capture",
            ["capture"] = "",
            ["exe"] = exe,
            ["workingDirectory"] = wd,
            ["commandLine"] = context.Args.Get("command-line"),
            ["env"] = env,
            ["frames"] = frames,
            ["captures"] = count,
            ["readyTimeoutMs"] = ready * 1000,
            ["delayMs"] = delay * 1000,
            ["intervalMs"] = interval * 1000,
            ["stageDirectory"] = stage,
            ["captureKey"] = key,
            ["triggerFile"] = trigger,
            ["keyWaitMs"] = keyWait * 1000,
        };
        ApiHostRunner.Result result;
        long gateWaitMs;
        // Taking a capture counts as a PIX analysis on this machine (rule 13), like pixtool's launch chain.
        using (var gate = AnalysisGate.Acquire(timeout))
        {
            gateWaitMs = gate.WaitMs;
            result = new ApiHostRunner(context.AdmittedInstall, runDir).Run("launch-capture", request, timeout);
        }
        context.Provenance["apiHost"] = result.Invocation.DeepClone();
        context.Provenance["analysisLockWaitMs"] = gateWaitMs;
        var data = result.Data;

        var written = new JsonArray();
        var items = data["captures"]!.AsArray();
        if (items.Count != count)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"The host reported {items.Count} capture(s), expected {count}.", null, new JsonObject { ["host"] = data.DeepClone() });
        if (outDir != null) Directory.CreateDirectory(outDir);
        foreach (var it in items)
        {
            string staged = it!["stagedPath"]!.GetValue<string>();
            string dest = outPath ?? Path.Combine(outDir!, Path.GetFileName(staged));
            File.Move(staged, dest);
            var captureKey = CaptureFile.Identify(dest);
            if (captureKey.Kind != CaptureKind.GpuCapture)
                throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{dest} is a {CaptureFile.KindName(captureKey.Kind)}, not a GPU capture.");
            string? shot = it["screenshot"]?.GetValue<string>();
            string? shotDest = null;
            if (shot != null && File.Exists(shot))
            {
                shotDest = Path.ChangeExtension(dest, ".screenshot.png");
                if (File.Exists(shotDest)) shotDest = null; else File.Move(shot, shotDest);
            }
            written.Add(new JsonObject
            {
                ["capture"] = captureKey.ToKey(),
                ["screenshot"] = shotDest,
                ["possiblyTruncated"] = it["possiblyTruncated"]?.DeepClone(),
                ["afterLaunchMs"] = it["afterLaunchMs"]!.DeepClone(),
                ["takeMs"] = it["takeMs"]?.DeepClone(),
                ["pixFile"] = it["pixFile"]!.DeepClone(),
                ["pixFileRemoved"] = it["pixFileRemoved"]?.DeepClone(),
            });
        }
        if (written.Any(x => x!["possiblyTruncated"]?.GetValue<bool>() == true))
            context.Warnings.Add(new JsonObject { ["code"] = "acquire.capture_possibly_truncated", ["message"] = "PIX flagged a capture as possibly truncated (PIX_GPU_CAPTURE_RESULT_FLAG_POSSIBLY_TRUNCATED)." });
        return new JsonObject
        {
            ["mode"] = data["mode"]!.DeepClone(),
            ["captureKey"] = key,
            ["target"] = data["target"]!.DeepClone(),
            ["framesPerCapture"] = frames,
            ["triggerFile"] = trigger,
            ["delaySeconds"] = key == null && trigger == null ? delay : null,
            ["intervalSeconds"] = key == null && trigger == null ? interval : null,
            ["captures"] = written,
            ["targetTeardown"] = data["targetTeardown"]!.DeepClone(),
            ["statuses"] = data["statuses"]!.DeepClone(),
            ["timeline"] = data["timeline"]!.DeepClone(),
            ["fatalErrors"] = data["fatalErrors"]!.DeepClone(),
            ["effects"] = "ran the target under PIX GPU capture and terminated it; wrote only the listed captures and screenshots (PIX's own %TEMP% copy at pixFile is removed after the copy, see pixFileRemoved)",
        };
    }
}
