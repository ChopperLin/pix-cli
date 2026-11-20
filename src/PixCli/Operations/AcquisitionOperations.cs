using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// X1: processes on the local machine as PIX sees them (PIX API connection document,
/// GetRunningProcesses): pid, executable, architecture and PIX's own reason when it cannot attach.
/// No capture, no analysis.
/// </summary>
internal sealed class AcquireProcessesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "acquire.processes",
        "Running processes as PIX sees them on this machine: pid, executable, friendly name, architecture, packaged-app flag and PIX's unsupported reason. No capture.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring of the executable or friendly name."),
            new ParameterSpec("pid", "int", false, "Only this process id."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "X1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? contains = context.Args.Get("name-contains");
        uint? pid = context.Args.Get("pid") is { } p ? (uint.TryParse(p, out uint v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--pid must be an integer, got '{p}'.")) : null;
        var page = Page.From(context);
        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        var result = new ApiHostRunner(context.AdmittedInstall, runDir).Run("processes", new JsonObject { ["op"] = "connection.processes", ["capture"] = "" },
            TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 60, 5, 3600)));
        context.Provenance["apiHost"] = result.Invocation.DeepClone();
        var all = result.Data["processes"]!.AsArray().Select(x => x!.AsObject())
            .Where(x => pid == null || x["pid"]!.GetValue<uint>() == pid)
            .Where(x => contains == null
                || x["exe"]!.GetValue<string>().Contains(contains, StringComparison.OrdinalIgnoreCase)
                || x["friendlyName"]!.GetValue<string>().Contains(contains, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x["pid"]!.GetValue<uint>())
            .ToList();
        return new JsonObject
        {
            ["processTotal"] = result.Data["count"]!.DeepClone(),
            ["processes"] = page.Apply(all, x => x.DeepClone(), "items"),
            ["note"] = "unsupportedReason is PIX's own verdict (e.g. not a D3D12 process); attaching for GPU capture also needs the process to have been launched for GPU capture.",
        };
    }
}

/// <summary>
/// X2 / X4: launch an executable (or attach to a pid) under PIX and take one or more GPU captures
/// (pixtool launch|attach … take-capture --frames=N … save-capture | save-all-captures).
/// Effectful: starts the target process and writes new captures to --out / --out-dir only.
/// </summary>
internal sealed class AcquireGpuCaptureOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "acquire.gpu-capture",
        "Launch an executable (or attach to a pid launched for GPU capture) and take GPU captures: one capture to --out, or several (--captures N, PIX's save-all-captures) to --out-dir. Effectful: runs the target, writes new files only.",
        "atom", "launchesProcesses+writesFiles", "pixtool",
        new[]
        {
            new ParameterSpec("exe", "path", false, "Executable to launch for GPU capture. One of --exe / --attach-pid."),
            new ParameterSpec("attach-pid", "int", false, "Process id to attach to."),
            new ParameterSpec("command-line", "string", false, "Arguments passed to the executable."),
            new ParameterSpec("working-directory", "path", false, "Working directory of the executable."),
            new ParameterSpec("setenv", "list", false, "Environment variables NAME=VALUE, separated by ';'."),
            new ParameterSpec("frames", "int", false, "Frames per capture (1..10).", "1"),
            new ParameterSpec("captures", "int", false, "Number of captures (1..8).", "1"),
            new ParameterSpec("out", "path", false, "New .wpix (one capture). Must not exist."),
            new ParameterSpec("out-dir", "path", false, "Empty or new directory (several captures)."),
            GpuPixtool.Timeout,
        },
        new[] { "X2", "X4" });

    public JsonNode Execute(OperationContext context)
    {
        context.Provenance["source"] = "pixtool";
        context.Provenance["sourceSupport"] = "official (documented pixtool.exe)";
        string? exe = context.Args.Get("exe"), attach = context.Args.Get("attach-pid");
        if ((exe == null) == (attach == null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --exe or --attach-pid.");
        int frames = context.GetInt("frames", 1, 1, 10), count = context.GetInt("captures", 1, 1, 8);
        string? outArg = context.Args.Get("out"), outDirArg = context.Args.Get("out-dir");
        if (count == 1 && (outArg == null || outDirArg != null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "One capture writes --out (and not --out-dir).");
        if (count > 1 && (outDirArg == null || outArg != null)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Several captures write --out-dir (and not --out).");
        string? outPath = outArg != null ? Path.GetFullPath(outArg) : null;
        string? outDir = outDirArg != null ? Path.GetFullPath(outDirArg) : null;
        if (outPath != null && File.Exists(outPath)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out already exists: {outPath}");
        if (outPath != null && !Directory.Exists(Path.GetDirectoryName(outPath))) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Directory of --out does not exist: {Path.GetDirectoryName(outPath)}");
        if (outDir != null && Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out-dir must be empty or new: {outDir}");

        var cmd = new PixtoolCommandLine();
        if (exe != null)
        {
            string exePath = Path.GetFullPath(exe);
            if (!File.Exists(exePath)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--exe not found: {exePath}");
            cmd.Command("launch").Positional(exePath);
            if (context.Args.Get("command-line") is { } cl) cmd.Option("command-line", cl);
            if (context.Args.Get("working-directory") is { } wd) cmd.Option("working-directory", Path.GetFullPath(wd));
            foreach (var e in (context.Args.Get("setenv") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!e.Contains('=')) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--setenv entries are NAME=VALUE, got '{e}'.");
                cmd.Option("setenv", e);
            }
        }
        else
        {
            if (!uint.TryParse(attach, out _)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--attach-pid must be an integer, got '{attach}'.");
            cmd.Command("attach").Positional(attach!);
        }
        for (int i = 0; i < count; i++) cmd.Command("take-capture").Option("frames", frames.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var install = context.AdmittedInstall;
        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        // Write into the run directory first, then move: a half-written capture never appears at the destination.
        string stage = Path.Combine(runDir, "captures");
        Directory.CreateDirectory(stage);
        if (count == 1) cmd.Command("save-capture").Positional(Path.Combine(stage, "capture.wpix"));
        else cmd.Command("save-all-captures").Positional(stage);
        var runner = new PixtoolRunner(install, runDir);
        var inv = runner.RunChecked("acquire", cmd, TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 300, 5, 3600)));
        context.Provenance["pixtool"] = inv.ToJson();

        var staged = Directory.EnumerateFiles(stage, "*.wpix").OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (staged.Count != count)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"pixtool reported success but wrote {staged.Count} capture(s), expected {count}.", null,
                new JsonObject { ["invocation"] = inv.ToJson() });
        var written = new JsonArray();
        if (outPath != null)
        {
            File.Move(staged[0], outPath);
            written.Add(Describe(outPath));
        }
        else
        {
            Directory.CreateDirectory(outDir!);
            foreach (var f in staged)
            {
                string dest = Path.Combine(outDir!, Path.GetFileName(f));
                File.Move(f, dest);
                written.Add(Describe(dest));
            }
        }
        return new JsonObject
        {
            ["target"] = exe != null ? new JsonObject { ["launched"] = Path.GetFullPath(exe) } : new JsonObject { ["attachedPid"] = attach },
            ["framesPerCapture"] = frames,
            ["captures"] = written,
            ["effects"] = "ran the target process under PIX; wrote only the listed captures",
        };
    }

    private static JsonObject Describe(string path)
    {
        var c = CaptureFile.Identify(path);
        if (c.Kind != CaptureKind.GpuCapture)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{path} is a {CaptureFile.KindName(c.Kind)}, not a GPU capture.");
        return c.ToKey();
    }
}
