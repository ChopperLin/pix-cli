using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Tools;

/// <summary>
/// Runs the admitted install's DxDmp.exe (PIX's official, documented DX dump CLI, shipped with
/// 2610.28 next to pixtool.exe) with bounded runtime and output. Every DxDmp command is a static
/// read of one dump; none starts a replay, so no analysis lock is taken. Stdout/stderr go to files
/// in the run directory; stdout must be exactly one JSON document (--output json --quiet).
/// </summary>
public sealed partial class DxDmpRunner
{
    /// <summary>DxDmp.exe is a .NET apphost; these four carry its code and must all be the admitted build.</summary>
    public static readonly IReadOnlyList<string> Files = new[] { "DxDmp.exe", "DxDmp.dll", "DxDmp.Core.dll", "DxDmp.Core.Pix.dll" };

    public const string SourceSupport = "official (documented DxDmp.exe CLI shipped with PIX 2610.28; agent-kit in Tools\\DxDmp)";

    private readonly string exePath;
    private readonly string runDirectory;
    private readonly TimeSpan timeout;
    private int sequence;

    public JsonObject Identity { get; }

    private DxDmpRunner(string exePath, string runDirectory, TimeSpan timeout, JsonObject identity)
    {
        this.exePath = exePath;
        this.runDirectory = runDirectory;
        this.timeout = timeout;
        Identity = identity;
    }

    /// <summary>Fails closed unless every DxDmp file is present and carries the admitted host's exact build.</summary>
    public static DxDmpRunner Create(PixInstallation install, string runDirectory, TimeSpan timeout)
    {
        var host = install.Admission ?? throw new PixCliException(ErrorCodes.HostNotAdmitted, "DxDmp needs an admitted PIX build.");
        var files = new JsonArray();
        var missing = new List<string>();
        var mismatched = new List<string>();
        foreach (var name in Files)
        {
            string path = Path.Combine(install.InstallDir, name);
            if (!File.Exists(path))
            {
                missing.Add(name);
                files.Add(new JsonObject { ["name"] = name, ["present"] = false });
                continue;
            }
            var v = FileVersionInfo.GetVersionInfo(path);
            files.Add(new JsonObject { ["name"] = name, ["present"] = true, ["fileVersion"] = v.FileVersion, ["buildTag"] = v.Comments });
            if (v.FileVersion != host.FileVersion || v.Comments != host.BuildTag) mismatched.Add($"{name} {v.FileVersion} ({v.Comments})");
        }
        var exe = files[0]!.AsObject();
        var identity = new JsonObject
        {
            ["path"] = Path.Combine(install.InstallDir, Files[0]),
            ["fileVersion"] = exe["fileVersion"]?.DeepClone(),
            ["buildTag"] = exe["buildTag"]?.DeepClone(),
            ["sourceSupport"] = SourceSupport,
            ["files"] = files,
        };
        if (missing.Count > 0)
            throw new PixCliException(ErrorCodes.DxDmpMissing, $"PIX installation at {install.InstallDir} lacks {string.Join(", ", missing)}.",
                PixCliException.RecoveryAction("repair_pix", "Repair or reinstall PIX on Windows " + host.InstallVersion + " (it ships DxDmp.exe)."),
                new JsonObject { ["dxdmp"] = identity });
        if (mismatched.Count > 0)
            throw new PixCliException(ErrorCodes.HostNotAdmitted,
                $"DxDmp files are not the admitted build {host.FileVersion} ({host.BuildTag}): {string.Join("; ", mismatched)}.",
                PixCliException.RecoveryAction("use_admitted_pix", "Use the DxDmp.exe of the admitted PIX install."), new JsonObject { ["dxdmp"] = identity });
        return new DxDmpRunner(Path.Combine(install.InstallDir, Files[0]), runDirectory, timeout, identity);
    }

    public sealed record Invocation(string Command, IReadOnlyList<string> Arguments, BoundedProcessResult Process)
    {
        public JsonObject ToJson() => new()
        {
            ["command"] = Command,
            ["arguments"] = new JsonArray(Arguments.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["exitCode"] = Process.ExitCode,
            ["elapsedMs"] = Process.ElapsedMs,
            ["cpuBudgetPercent"] = Process.CpuBudgetPercent,
            ["stdoutPath"] = Process.StdoutPath,
            ["stderrPath"] = Process.StderrPath,
            ["stdoutBytes"] = Process.StdoutBytes,
            ["leftoverProcesses"] = new JsonArray(Process.LeftoverProcesses.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };
    }

    public JsonArray Invocations { get; } = new();

    /// <summary>Runs one DxDmp command on <paramref name="dumpPath"/> and returns its parsed JSON stdout.</summary>
    public JsonNode Run(string command, string dumpPath, params string[] options)
    {
        var args = new List<string> { command, dumpPath, "--output", "json", "--quiet" };
        args.AddRange(options);
        string label = $"dxdmp-{++sequence:00}-{command}";
        var result = BoundedProcess.Run(exePath, args, runDirectory, label, timeout, privateDesktop: true);
        var inv = new Invocation(command, args, result);
        Invocations.Add(inv.ToJson());
        var details = new JsonObject { ["invocation"] = inv.ToJson() };

        if (result.TimedOut)
            throw new PixCliException(ErrorCodes.DxDmpTimeout, $"DxDmp {command} did not finish within {timeout.TotalSeconds:0}s and was terminated.",
                PixCliException.RecoveryAction("retry_with_timeout", "Retry with a larger --timeout-seconds."), details);
        if (result.LeftoverProcessCount > 0)
            throw new PixCliException(ErrorCodes.DxDmpFailed, $"DxDmp {command} exited but left child processes behind (terminated with its job).",
                PixCliException.RecoveryAction("inspect_run_directory", runDirectory), details);
        string stdout = SafeRead(result.StdoutPath);
        if (result.ExitCode != 0)
        {
            string stderr = SafeRead(result.StderrPath);
            var errorLines = stderr.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("error:", StringComparison.OrdinalIgnoreCase)).Take(10).ToList();
            details["dxdmpErrors"] = new JsonArray(errorLines.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray());
            var hr = Hresult().Match(string.Join("\n", errorLines));
            if (hr.Success)
            {
                string h = "0x" + hr.Groups[1].Value.ToUpperInvariant();
                details["hresult"] = h;
                details["pixError"] = PixErrorNames.TryGetValue(h, out var n) ? n : null;
            }
            if (errorLines.Any(l => l.Contains("Failed to open PIX postmortem dump", StringComparison.OrdinalIgnoreCase)))
                throw new PixCliException(ErrorCodes.CaptureInvalid, $"DxDmp could not open the dump: {errorLines[0]}",
                    PixCliException.RecoveryAction("check_dump", "Pass a .dxdmp written by the D3D12 runtime (WER D3DDeviceErrorDxDmp or ID3D12DeviceRemovedExtendedData dump)."), details);
            throw new PixCliException(ErrorCodes.DxDmpFailed, $"DxDmp {command} exited with code {result.ExitCode}{(errorLines.Count > 0 ? ": " + errorLines[0] : "")}.",
                PixCliException.RecoveryAction("inspect_run_directory", result.StderrPath), details);
        }
        try
        {
            return JsonNode.Parse(stdout) ?? throw new JsonException("empty");
        }
        catch (JsonException)
        {
            details["stdoutHead"] = stdout.Length > 2000 ? stdout[..2000] : stdout;
            throw new PixCliException(ErrorCodes.DxDmpUnparseableOutput, $"DxDmp {command} did not print one JSON document.",
                PixCliException.RecoveryAction("inspect_run_directory", result.StdoutPath), details);
        }
    }

    /// <summary>Like <see cref="Run"/>, but plain-text stdout (DxDmp prints a sentence for "no data") is returned, not an error.</summary>
    public (JsonNode? Json, string Text) RunAllowText(string command, string dumpPath, params string[] options)
    {
        try { return (Run(command, dumpPath, options), ""); }
        catch (PixCliException ex) when (ex.Code == ErrorCodes.DxDmpUnparseableOutput)
        {
            return (null, ex.Details?["stdoutHead"]?.GetValue<string>()?.Trim() ?? "");
        }
    }

    /// <summary>PIX 2610.28 PixErrorCode names (Microsoft.PIX.Engine.Typedefs) observed from DxDmp / the dump document.</summary>
    private static readonly Dictionary<string, string> PixErrorNames = new(StringComparer.Ordinal)
    {
        ["0x8ABC0006"] = "E_PIX_GPU_PLUGIN_NOT_FOUND",
        ["0x8ABC0062"] = "E_PIX_DUMP_TRUNCATED",
        ["0x8ABC0063"] = "E_PIX_DUMP_CORRUPT",
    };

    [GeneratedRegex(@"0x([0-9A-Fa-f]{8})")]
    private static partial Regex Hresult();

    private static string SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (IOException) { return ""; }
    }
}
