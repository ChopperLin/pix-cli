using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Tools;

/// <summary>
/// Runs the admitted pixtool.exe with bounded runtime and output. pixtool's own log always goes
/// into the run directory; its stdout/stderr are captured to files and never reach our stdout.
/// </summary>
public sealed class PixtoolRunner
{
    private readonly PixInstallation install;
    private readonly string runDirectory;

    public PixtoolRunner(PixInstallation install, string runDirectory)
    {
        this.install = install;
        this.runDirectory = runDirectory;
    }

    public sealed record Invocation(BoundedProcessResult Process, string LogPath, IReadOnlyList<string> Arguments, IReadOnlyList<int> LeftoverPids)
    {
        public JsonObject ToJson() => new()
        {
            ["arguments"] = new JsonArray(Arguments.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["exitCode"] = Process.ExitCode,
            ["timedOut"] = Process.TimedOut,
            ["elapsedMs"] = Process.ElapsedMs,
            ["stdoutPath"] = Process.StdoutPath,
            ["stderrPath"] = Process.StderrPath,
            ["logPath"] = File.Exists(LogPath) ? LogPath : null, // pixtool writes no log for --help
            ["stdoutBytes"] = Process.StdoutBytes,
            ["stderrBytes"] = Process.StderrBytes,
            ["leftoverPids"] = new JsonArray(LeftoverPids.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };
    }

    /// <summary>
    /// Runs pixtool with <paramref name="commandArguments"/> (pixtool commands and their options).
    /// Throws pixtool.timeout on timeout. Exit-code interpretation is the caller's job because
    /// pixtool exits 255 for --help.
    /// </summary>
    public Invocation Run(string label, IReadOnlyList<string> commandArguments, TimeSpan timeout)
    {
        if (!File.Exists(install.PixtoolPath))
        {
            throw new PixCliException(ErrorCodes.PixtoolMissing, $"pixtool.exe not found at {install.PixtoolPath}.",
                PixCliException.RecoveryAction("repair_pix", "Repair or reinstall PIX on Windows."));
        }

        string logPath = Path.Combine(runDirectory, label + ".pixtool.log");
        var args = new List<string> { "--output=trace", "--log=verbose", "--log-file=" + logPath };
        args.AddRange(commandArguments);

        var before = PixtoolPids();
        var result = BoundedProcess.Run(install.PixtoolPath, args, runDirectory, label, timeout);
        var leftovers = PixtoolPids().Except(before).ToList();

        var invocation = new Invocation(result, logPath, args, leftovers);
        if (result.TimedOut)
        {
            throw new PixCliException(ErrorCodes.PixtoolTimeout,
                $"pixtool did not finish within {timeout.TotalSeconds:0}s and was terminated.",
                PixCliException.RecoveryAction("retry_with_timeout", "Retry with a larger --timeout-seconds, or narrow the request."),
                new JsonObject { ["invocation"] = invocation.ToJson() });
        }
        return invocation;
    }

    private static HashSet<int> PixtoolPids() =>
        Process.GetProcessesByName("pixtool").Select(p => p.Id).ToHashSet();
}
