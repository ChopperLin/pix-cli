using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Timing;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// X3: take a timing capture of a launched application (pixtool launch --timing ...
/// take-new-timing-capture). Effectful: starts the given executable and writes --out. pixtool
/// writes a partial file next to --out; only a validated timing capture is moved into place.
/// Runs under the machine-wide PIX analysis lock (AGENTS.md rule 13).
/// </summary>
internal sealed class TimingCaptureOperation : IOperation
{
    private static readonly (string Param, string PixtoolFlag, bool Default, string Description)[] Switches =
    {
        ("cpu-samples", "no-cpu-samples", true, "CPU timer samples (pixtool default on)."),
        ("callstacks", "no-callstacks", true, "Callstacks on context switches (pixtool default on)."),
        ("gpu-timings", "no-gpu-timings", true, "GPU timings and GPU memory usage (pixtool default on)."),
        ("file-io", "file-io", false, "File I/O events."),
        ("virtual-alloc-events", "virtual-alloc-events", false, "VirtualAlloc/VirtualFree events."),
        ("heap-alloc-events", "heap-alloc-events", false, "Heap allocation events."),
        ("page-faults", "page-faults", false, "Page fault events."),
        ("pix-alloc-events", "pix-alloc-events", false, "PIX memory allocation events (PIXRecordMemoryAllocationEvent / PIXRecordMemoryFreeEvent: custom allocators)."),
        ("stacks-for-all-processes", "stacks-for-all-processes", false, "Callstacks for every process, not just the target."),
    };

    public OperationSpec Spec { get; } = new(
        "timing.capture",
        "Launch an application and take a timing capture of it (pixtool launch --timing ... take-new-timing-capture). Effectful: starts --exe and creates --out.",
        "atom", "launchesProcesses", "pixtool",
        new[]
        {
            new ParameterSpec("exe", "path", true, "Executable to launch (pixtool launch)."),
            new ParameterSpec("args", "string", false, "Command line passed to the executable."),
            new ParameterSpec("working-directory", "path", false, "Working directory (pixtool default: the exe's directory)."),
            new ParameterSpec("env", "string", false, "Environment variables NAME=VALUE, ';'-separated."),
            new ParameterSpec("out", "path", true, "New timing capture (.wpix). Its directory must exist; an existing file needs --overwrite true."),
            new ParameterSpec("overwrite", "bool", false, "Replace an existing --out.", "false"),
            new ParameterSpec("duration-ms", "int", false, "Capture duration in ms.", "3000"),
            new ParameterSpec("sample-rate", "int", false, "CPU samples per second (1..8000; pixtool default 1000)."),
        }.Concat(Switches.Select(s => new ParameterSpec(s.Param, "bool", false, s.Description, s.Default ? "true" : "false")))
         .Append(new ParameterSpec("timeout-seconds", "int", false, "Bound for the whole pixtool run (launch + capture + processing).", "180"))
         .ToArray(),
        new[] { "X3" });

    public JsonNode Execute(OperationContext context)
    {
        string exe = Path.GetFullPath(context.Args.Get("exe") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--exe is required."));
        if (!File.Exists(exe)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--exe not found: {exe}");
        bool overwrite = PixtoolAtoms.GetBool(context, "overwrite", false);
        string outPath = PixtoolAtoms.ResolveOutFile(context, Spec.Name, overwrite);
        int duration = context.GetInt("duration-ms", 3000, 100, 3_600_000);
        var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 180, 10, 7200));
        var install = context.AdmittedInstall;
        context.Provenance["sourceSupport"] = PixtoolAtoms.SourceSupport;
        context.Provenance["effects"] = "launches --exe under pixtool; writes a new timing capture to --out";

        var cmd = new PixtoolCommandLine().Command("launch").Positional(exe);
        if (context.Args.Get("args") is { } a) cmd.Option("command-line", a);
        if (context.Args.Get("working-directory") is { } wd) cmd.Option("working-directory", Path.GetFullPath(wd));
        foreach (var e in (context.Args.Get("env") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (e.IndexOf('=') <= 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--env entry '{e}' is not NAME=VALUE.");
            cmd.Option("setenv", e);
        }
        cmd.Flag("timing");

        string partial = Path.Combine(Path.GetDirectoryName(outPath)!, "." + Path.GetFileNameWithoutExtension(outPath) + ".pix-cli-partial-" + Guid.NewGuid().ToString("N")[..8] + ".wpix");
        cmd.Command("take-new-timing-capture").Positional(partial).Option("duration", duration.ToString(CultureInfo.InvariantCulture));
        if (context.Args.Get("sample-rate") != null) cmd.Option("sample-rate", context.GetInt("sample-rate", 1000, 1, 8000).ToString(CultureInfo.InvariantCulture));
        var enabled = new JsonObject();
        foreach (var s in Switches)
        {
            bool on = PixtoolAtoms.GetBool(context, s.Param, s.Default);
            enabled[s.Param] = on;
            if (on != s.Default) cmd.Flag(s.PixtoolFlag);
        }

        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        try
        {
            PixtoolRunner.Invocation inv;
            long gateWaitMs;
            using (var gate = AnalysisGate.Acquire(timeout))
            {
                gateWaitMs = gate.WaitMs;
                inv = new PixtoolRunner(install, runDir).Run("take-new-timing-capture", cmd, timeout);
            }
            PixtoolRunner.EnsureSucceeded(inv);
            if (!File.Exists(partial))
                throw new PixCliException(ErrorCodes.TimingCaptureFailed, "pixtool reported success but wrote no timing capture.", null, new JsonObject { ["invocation"] = inv.ToJson() });
            var written = CaptureFile.Identify(partial);
            JsonObject facts;
            using (var db = TimingDatabase.Open(written, install))
            {
                var f = db.Facts();
                facts = new JsonObject
                {
                    ["targetProcessId"] = f.TryGetValue(4, out long pid) ? pid : null,
                    ["captureStartNs"] = f.TryGetValue(1, out long b) ? b : null,
                    ["captureStopNs"] = f.TryGetValue(24, out long e) ? e : null,
                    ["captureOptions"] = new JsonObject(TimingTrack.CaptureOptions(db).Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
                };
            }
            bool replaced = File.Exists(outPath);
            File.Move(partial, outPath, overwrite);
            return new JsonObject
            {
                ["output"] = CaptureFile.Identify(outPath).ToKey(),
                ["replacedExisting"] = replaced,
                ["exe"] = exe,
                ["durationMs"] = duration,
                ["options"] = enabled,
                ["capture"] = facts,
                ["gateWaitMs"] = gateWaitMs,
                ["invocation"] = inv.ToJson(),
                ["next"] = "Read it with timing.info / timing.events / timing.context-switches / timing.samples / timing.file-io / timing.memory.",
            };
        }
        finally
        {
            PixtoolAtoms.TryDelete(partial);
        }
    }
}
