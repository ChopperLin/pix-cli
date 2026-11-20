using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared helpers for the G0.4-G0.7 pixtool atoms.</summary>
internal static class PixtoolAtoms
{
    public const string SourceSupport = "official (documented pixtool command, PIX 2610.28)";

    public static void Label(OperationContext context, string effects)
    {
        context.Provenance["sourceSupport"] = SourceSupport;
        context.Provenance["effects"] = effects;
    }

    /// <summary>A path for --out that may be written: absent, or present and explicitly allowed to be replaced.</summary>
    public static string ResolveOutFile(OperationContext context, string operation, bool overwrite)
    {
        string outArg = context.Args.Get("out") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out is required.",
            PixCliException.RecoveryAction("describe_operation", $"Run `pix-cli describe {operation}`."));
        string outPath = Path.GetFullPath(outArg);
        if (context.Args.Get("capture") is { } input && string.Equals(Path.GetFullPath(input), outPath, StringComparison.OrdinalIgnoreCase))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out must differ from --capture; the input is never overwritten.");
        if (Directory.Exists(outPath))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out is a directory: {outPath}");
        if (File.Exists(outPath) && !overwrite)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out already exists: {outPath}",
                PixCliException.RecoveryAction("choose_new_out", "Pass a path that does not exist yet, or --overwrite true to replace it."));
        if (!Directory.Exists(Path.GetDirectoryName(outPath)))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Directory of --out does not exist: {Path.GetDirectoryName(outPath)}");
        return outPath;
    }

    public static bool GetBool(OperationContext context, string name, bool defaultValue)
    {
        string? raw = context.Args.Get(name);
        if (raw == null) return defaultValue;
        return bool.TryParse(raw, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false, got '{raw}'.");
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// G0.4: one playback with the D3D12 debug layer (pixtool run-debug-layer). pixtool documents that
/// the command "doesn't generate any output, although it does validate that playback succeeds":
/// the verdict is its exit code; no debug-layer message list exists on this path (G1.5 is L2).
/// Notable replay log entries (device removal, errors) are returned verbatim and paged.
/// </summary>
internal sealed class GpuDebugLayerOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.debug-layer",
        "Replay once with the D3D12 debug layer (pixtool run-debug-layer): pass/fail verdict plus notable replay log entries (paged). pixtool returns no debug-layer messages.",
        "atom", "launchesProcesses", "pixtool",
        new[] { GpuPixtool.Capture, Page.CursorParameter, Page.LimitParameter, GpuPixtool.Timeout },
        new[] { "G0.4" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        PixtoolAtoms.Label(context, "replays the capture (run-local copy); writes only run-directory files");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var inv = run.Runner.Run("run-debug-layer", run.OpenCapture().Command("run-debug-layer"), run.Timeout);
        var log = PixtoolLog.Read(inv.LogPath);

        // A failure before the debug-layer playback started (cannot open, needs migration, ...) is an
        // error, not a verdict: the debug-layer request is PIX_OP_GET_TITLE_WARNINGS in the log.
        bool reached = log.Any(e => e.Text.Contains("PIX_OP_GET_TITLE_WARNINGS", StringComparison.Ordinal));
        if (inv.Process.LeftoverProcessCount > 0 || (inv.Process.ExitCode != 0 && !reached))
            PixtoolRunner.EnsureSucceeded(inv);

        bool passed = inv.Process.ExitCode == 0;
        var notable = log.Where(PixtoolLog.IsNotable).ToList();
        var result = page.Apply(notable, e => e.ToJson(), "logEntries");
        result["verdict"] = passed ? "passed" : "failed";
        result["verdictBasis"] = "pixtool run-debug-layer exit code (documented: validates that playback succeeds)";
        result["pixtoolExitCode"] = inv.Process.ExitCode;
        result["debugLayerPlaybackReached"] = reached;
        result["deviceRemovedLogged"] = notable.Any(e => e.Text.Contains("device has been removed", StringComparison.OrdinalIgnoreCase));
        result["messages"] = new JsonObject
        {
            ["state"] = "unavailable",
            ["reason"] = "pixtool run-debug-layer prints and logs no debug-layer messages; only pass/fail. Message lists with event association are matrix row G1.5 (not on this path).",
        };
        result["logEntriesNote"] = "Notable pixtool log entries (replay errors, device removal, failures), verbatim; hresult normalises pixtool's signed hex. Facts, not a diagnosis.";
        result["invocation"] = inv.ToJson();
        return result;
    }
}

/// <summary>
/// G0.5: a new GPU capture of a Global ID range (pixtool recapture-region --start --end, inclusive).
/// Effectful: writes --out. pixtool writes to a partial file next to --out; only a validated GPU
/// capture is moved into place, so --out never holds a partial file and is replaced only with --overwrite true.
/// </summary>
internal sealed class GpuRecaptureOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.recapture",
        "Recapture a Global ID range (inclusive) of a GPU capture into a new capture file (pixtool recapture-region). Effectful: creates --out.",
        "atom", "writesLocalArtifacts", "pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("start", "int", true, "First Global ID to include (inclusive, from gpu.events)."),
            new ParameterSpec("end", "int", true, "Last Global ID to include (inclusive)."),
            new ParameterSpec("out", "path", true, "New .wpix to write. Its directory must exist; an existing file is refused unless --overwrite true."),
            new ParameterSpec("overwrite", "bool", false, "Replace an existing --out (never the input capture).", "false"),
            GpuPixtool.Timeout,
        },
        new[] { "G0.5" });

    public JsonNode Execute(OperationContext context)
    {
        int start = context.GetInt("start", -1, 0, int.MaxValue);
        int end = context.GetInt("end", -1, 0, int.MaxValue);
        if (start < 0 || end < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--start and --end are required.");
        if (end < start) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--end ({end}) must be >= --start ({start}).");
        bool overwrite = PixtoolAtoms.GetBool(context, "overwrite", false);
        string outPath = PixtoolAtoms.ResolveOutFile(context, Spec.Name, overwrite);
        PixtoolAtoms.Label(context, "writes a new capture to --out; replays the capture (run-local copy)");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string partial = Path.Combine(Path.GetDirectoryName(outPath)!, "." + Path.GetFileNameWithoutExtension(outPath) + ".pix-cli-partial-" + Guid.NewGuid().ToString("N")[..8] + ".wpix");
        string csvPath = run.Artifact("events.csv");
        var cmd = run.OpenCapture()
            .Command("save-event-list").Positional(csvPath)
            .Command("recapture-region").Positional(partial)
            .Option("start", start.ToString(CultureInfo.InvariantCulture))
            .Option("end", end.ToString(CultureInfo.InvariantCulture));
        try
        {
            var inv = run.Runner.Run("recapture-region", cmd, run.Timeout);

            // Resolve the range against the source event list (written before recapture-region runs),
            // so an unknown Global ID is reported as such whether or not pixtool itself failed.
            if (File.Exists(csvPath))
            {
                var listed = EventListCsv.Parse(File.ReadAllText(csvPath));
                long? missing = listed.Any(e => e.GlobalId == start) ? (listed.Any(e => e.GlobalId == end) ? null : end) : start;
                if (missing != null)
                {
                    throw new PixCliException(ErrorCodes.EventNotFound,
                        $"No GPU work item with Global ID {missing} in this capture; nothing was written to --out.",
                        PixCliException.RecoveryAction("list_events", "Run gpu.events --has-global-id true to list GPU work items."),
                        new JsonObject { ["maxGlobalId"] = listed.Max(e => e.GlobalId), ["pixtoolExitCode"] = inv.Process.ExitCode });
                }
            }
            PixtoolRunner.EnsureSucceeded(inv);
            var events = File.Exists(csvPath) ? EventListCsv.Parse(File.ReadAllText(csvPath))
                : throw new PixCliException(ErrorCodes.ArtifactInvalid, "pixtool wrote no event list for range resolution.", null, new JsonObject { ["invocation"] = inv.ToJson() });
            var first = events.First(e => e.GlobalId == start);
            var last = events.First(e => e.GlobalId == end);
            if (!File.Exists(partial))
                throw new PixCliException(ErrorCodes.ArtifactInvalid, "pixtool reported success but wrote no recapture.", null, new JsonObject { ["invocation"] = inv.ToJson() });
            var written = CaptureFile.Identify(partial);
            if (written.Kind != CaptureKind.GpuCapture)
                throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Recaptured file is a {CaptureFile.KindName(written.Kind)}, not a GPU capture.");

            bool replaced = File.Exists(outPath);
            File.Move(partial, outPath, overwrite);
            var output = CaptureFile.Identify(outPath);
            return new JsonObject
            {
                ["input"] = run.Capture.ToKey(),
                ["range"] = new JsonObject
                {
                    ["start"] = first.ToJson(includePath: true),
                    ["end"] = last.ToJson(includePath: true),
                    ["workItemsInRange"] = events.Count(e => e.GlobalId >= start && e.GlobalId <= end),
                },
                ["output"] = output.ToKey(),
                ["replacedExisting"] = replaced,
                ["logEntries"] = PixtoolLog.NotableSummary(PixtoolLog.Read(inv.LogPath)),
                ["note"] = "The new capture has its own event list and Global IDs (renumbered from 1, plus setup/teardown work PIX adds). PIX forces device removal around recapture; those log entries are expected.",
                ["next"] = "Use the output path with gpu.* operations, e.g. gpu.events.",
            };
        }
        finally
        {
            PixtoolAtoms.TryDelete(partial);
        }
    }
}

/// <summary>
/// G0.6: the captured frame as a standalone C++ project (pixtool export-to-cpp). Effectful: writes the
/// --out directory. pixtool writes into a staging directory next to --out, which is moved into place
/// only on success. pix-cli never passes the license-accepting options (--use-winpixeventruntime,
/// --use-agilitySdk).
/// </summary>
internal sealed class GpuExportCppOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.export-cpp",
        "Export the captured frame as a standalone C++ project (pixtool export-to-cpp) into a new --out directory. Effectful. Returns the file list (paged) and totals.",
        "atom", "writesLocalArtifacts", "pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("out", "path", true, "Project directory to create. Must not exist, or be an empty directory; its parent must exist."),
            new ParameterSpec("replay-time-executeindirect-buffers", "bool", false, "pixtool --use-replay-time-executeindirect-buffers (default: capture-time argument buffers).", "false"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G0.6" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string outArg = context.Args.Get("out") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out is required.",
            PixCliException.RecoveryAction("describe_operation", "Run `pix-cli describe gpu.export-cpp`."));
        string outDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outArg));
        if (File.Exists(outDir)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out is a file: {outDir}");
        bool existedEmpty = Directory.Exists(outDir);
        if (existedEmpty && Directory.EnumerateFileSystemEntries(outDir).Any())
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out is not empty: {outDir}",
                PixCliException.RecoveryAction("choose_new_out", "Pass a directory that does not exist yet (or is empty); pix-cli never overwrites exported files."));
        string parent = Path.GetDirectoryName(outDir) ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out must not be a drive root.");
        if (!Directory.Exists(parent)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Parent of --out does not exist: {parent}");
        bool replayTimeEi = PixtoolAtoms.GetBool(context, "replay-time-executeindirect-buffers", false);
        PixtoolAtoms.Label(context, "writes a C++ project into --out; opens the capture (run-local copy)");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string staging = Path.Combine(parent, "." + Path.GetFileName(outDir) + ".pix-cli-partial-" + Guid.NewGuid().ToString("N")[..8]);
        var cmd = run.OpenCapture().Command("export-to-cpp").Positional(staging);
        if (replayTimeEi) cmd.Flag("use-replay-time-executeindirect-buffers");
        try
        {
            var inv = run.Runner.RunChecked("export-to-cpp", cmd, run.Timeout);
            if (!Directory.Exists(staging) || !Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any())
                throw new PixCliException(ErrorCodes.ArtifactInvalid, "pixtool reported success but exported no files.", null, new JsonObject { ["invocation"] = inv.ToJson() });
            if (existedEmpty) Directory.Delete(outDir); // empty by the check above; Move needs an absent target
            Directory.Move(staging, outDir);

            var files = Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f))
                .Select(f => (Relative: Path.GetRelativePath(outDir, f.FullName).Replace('\\', '/'), f.Length))
                .OrderBy(f => f.Relative, StringComparer.Ordinal)
                .ToList();
            var result = page.Apply(files, f => new JsonObject { ["path"] = f.Relative, ["bytes"] = f.Length }, "files");
            result["input"] = run.Capture.ToKey();
            result["outputDirectory"] = outDir;
            result["totalBytes"] = files.Sum(f => f.Length);
            result["hasCMakeLists"] = files.Any(f => f.Relative == "CMakeLists.txt");
            result["options"] = new JsonObject
            {
                ["replayTimeExecuteIndirectBuffers"] = replayTimeEi,
                ["licenseOptions"] = "not passed: --use-winpixeventruntime / --use-agilitySdk accept third-party licenses",
            };
            result["logEntries"] = PixtoolLog.NotableSummary(PixtoolLog.Read(inv.LogPath));
            return result;
        }
        finally
        {
            PixtoolAtoms.TryDeleteDirectory(staging);
        }
    }
}

/// <summary>
/// G0.7: CPU time PIX spends recording each D3D12 API during playback (pixtool perform-single-playback
/// --time-cpu). PIX's playback engine (WinPixEngineHost GpuPlayback) writes
/// "&lt;capture&gt;_&lt;yyyy-MM-dd_HH-mm-ss&gt;_MethodTimes.csv" into its working directory, which is the
/// PIX install directory (observed 2610.28); pix-cli moves the file into the run directory. A standard
/// user cannot write under Program Files: there pixtool still exits 0 and no CSV exists, reported as
/// replay.cpu_timing_not_written, never as an empty list.
/// </summary>
internal sealed class GpuReplayCpuTimingOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.replay-cpu-timing",
        "Per-API CPU record time during playback (pixtool perform-single-playback --time-cpu): one record per D3D12 method id with per-playback times and PIX's min/max/mean/median. Paged, in PIX's order. Needs a user-writable PIX engine directory.",
        "atom", "launchesProcesses", "pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("playbacks", "int", false, "Number of playbacks, 1..100 (pixtool --loop --loop-count when > 1).", "1"),
            new ParameterSpec("measure-cycles", "bool", false, "pixtool --measure-cycles: CPU cycles instead of milliseconds.", "false"),
            new ParameterSpec("method-contains", "string", false, "Case-insensitive substring filter on the method id."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G0.7" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        int playbacks = context.GetInt("playbacks", 1, 1, 100);
        bool cycles = PixtoolAtoms.GetBool(context, "measure-cycles", false);
        PixtoolAtoms.Label(context, "replays the capture (run-local copy); PIX writes a CSV into its engine working directory (the PIX install directory), which pix-cli moves into the run directory");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string engineDir = run.Install.InstallDir;
        string stem = Path.GetFileNameWithoutExtension(run.CopyPath);
        var cmd = run.OpenCapture().Command("perform-single-playback").Flag("time-cpu");
        if (playbacks > 1) cmd.Flag("loop").Option("loop-count", playbacks.ToString(CultureInfo.InvariantCulture));
        if (cycles) cmd.Flag("measure-cycles");

        var started = DateTime.UtcNow.AddSeconds(-2);
        var inv = run.Runner.RunChecked("perform-single-playback", cmd, run.Timeout);
        // The analysis gate is held for the whole run, so no other pix-cli playback writes here meanwhile.
        var written = SafeList(engineDir, stem + "_*_MethodTimes.csv")
            .Where(f => f.LastWriteTimeUtc >= started && MethodTimesCsv.IsPixName(f.Name, stem))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();
        if (written == null)
        {
            throw new PixCliException(ErrorCodes.CpuTimingNotWritten,
                "pixtool exited 0 but no CPU timing CSV was written. PIX's playback engine writes it into its working directory, the PIX install directory, which is read-only for standard users.",
                PixCliException.RecoveryAction("use_writable_engine_directory",
                    "Run pix-cli elevated, or pass --pix-dir with a user-writable copy of the exact admitted PIX build (the engine then starts in that directory)."),
                new JsonObject
                {
                    ["engineWorkingDirectory"] = engineDir,
                    ["expectedName"] = stem + "_<yyyy-MM-dd_HH-mm-ss>_MethodTimes.csv",
                    ["invocation"] = inv.ToJson(),
                });
        }

        string local = run.Artifact(written.Name);
        bool moved = true;
        try { File.Move(written.FullName, local); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { File.Copy(written.FullName, local); moved = false; }

        var table = MethodTimesCsv.Parse(File.ReadAllText(local));
        if (table.Playbacks != playbacks)
            throw new PixCliException(ErrorCodes.PixtoolUnparseableOutput, $"CPU timing CSV has {table.Playbacks} playback columns, expected {playbacks}.");
        IEnumerable<MethodTimesCsv.Row> rows = table.Rows;
        if (context.Args.Get("method-contains") is { } mc) rows = rows.Where(r => r.Method.Contains(mc, StringComparison.OrdinalIgnoreCase));
        var list = rows.ToList();

        var result = page.Apply(list, r => r.ToJson(), "methods");
        result["unit"] = cycles ? "cpu-cycles" : "ms";
        result["playbacks"] = table.Playbacks;
        result["methodCountAll"] = table.Rows.Count;
        result["order"] = "PIX's CSV row order";
        result["artifact"] = new JsonObject
        {
            ["path"] = local,
            ["writtenBy"] = "WinPixEngineHost (GpuPlayback)",
            ["originalPath"] = written.FullName,
            ["movedFromEngineDirectory"] = moved,
        };
        result["note"] = "Per method id: CPU time PIX's replay spent in that API while recording command lists, per playback (times[i]); min/max/mean/median are PIX's own columns. Replay-time cost on this machine, not the application's capture-time cost.";
        return result;
    }

    private static IEnumerable<FileInfo> SafeList(string dir, string pattern)
    {
        try { return new DirectoryInfo(dir).GetFiles(pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<FileInfo>(); }
    }
}
