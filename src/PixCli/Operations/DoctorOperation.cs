using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// Checks local dependencies. Reports problems as failed checks instead of failing the call, so
/// an Agent always gets the whole picture in one result. Host startup checks validate the pinned runtime.
/// The optional capture check reads a protected copy without replay.
/// </summary>
internal sealed class DoctorOperation : IOperation
{
    /// <summary>pixtool commands the planned P1 atoms depend on.</summary>
    internal static readonly IReadOnlyList<string> RequiredPixtoolCommands = new[]
    {
        "launch", "attach", "take-capture", "programmatic-capture", "save-capture", "save-all-captures",
        "open-capture", "list-counters", "save-event-list", "save-high-frequency-counters",
        "save-screenshot", "save-resource", "run-debug-layer", "perform-single-playback",
        "recapture-region", "take-new-timing-capture", "export-to-cpp",
    };

    public OperationSpec Spec { get; } = new(
        "doctor", "Check the PIX install, exact build admission, pixtool command surface, runtimes and workspace.",
        "meta", "launchesProcesses", "cli",
        new[] { new ParameterSpec("capture", "path", false, "Also verify both hosts can read this GPU capture using a protected copy."),
            new ParameterSpec("timeout-seconds", "int", false, "Time limit per check. Defaults to 30 seconds for startup and 300 seconds for capture verification.") },
        Array.Empty<string>());

    public JsonNode Execute(OperationContext context)
    {
        var checks = new JsonArray();
        int timeoutSeconds = context.GetInt("timeout-seconds", 30, 1, 600);

        // 1. Registered installs.
        var registered = PixLocator.ListRegistered();
        checks.Add(Check("pix.registered", registered.Any(r => r.Installed) ? "pass" : "fail",
            registered.Count == 0 ? "No HKLM\\" + PixLocator.InstalledVersionsKey + " entries." : null,
            new JsonObject
            {
                ["versions"] = new JsonArray(registered.Select(r => (JsonNode)new JsonObject
                {
                    ["version"] = r.Version,
                    ["installed"] = r.Installed,
                    ["dir"] = r.ExpectedDir,
                    ["dirExists"] = Directory.Exists(r.ExpectedDir),
                }).ToArray()),
            }));

        // 2. Selected install and exact admission.
        PixInstallation? install = null;
        try
        {
            install = PixLocator.Resolve(context.Args.Get("pix-dir"));
            var admission = install.Admission;
            checks.Add(Check("pix.admitted", admission != null ? "pass" : "fail",
                admission != null ? null : "Selected PIX is not an exact admitted build; product operations will fail closed.",
                install.ToJson()));
            context.Provenance["pix"] = install.ToProvenance();
        }
        catch (PixCliException ex)
        {
            checks.Add(Check("pix.admitted", "fail", ex.Message, new JsonObject { ["code"] = ex.Code }));
        }

        // 3. pixtool command surface (bounded --help run).
        if (install != null && File.Exists(install.PixtoolPath))
        {
            try
            {
                string runDir = context.Workspace.CreateRunDirectory("doctor");
                var runner = new PixtoolRunner(install, runDir);
                var inv = runner.Run("pixtool-help", new[] { "--help" }, TimeSpan.FromSeconds(timeoutSeconds));
                string help = File.ReadAllText(inv.Process.StdoutPath) + "\n" + File.ReadAllText(inv.Process.StderrPath);
                var missing = RequiredPixtoolCommands.Where(c => !HelpListsCommand(help, c)).ToList();
                bool usageSeen = help.Contains("Usage: pixtool", StringComparison.Ordinal);
                string status = usageSeen && missing.Count == 0 && inv.Process.LeftoverProcessCount == 0 ? "pass" : "fail";
                checks.Add(Check("pixtool.commands", status,
                    !usageSeen ? "pixtool --help did not print its usage text."
                    : missing.Count > 0 ? "pixtool lacks commands: " + string.Join(", ", missing)
                    : inv.Process.LeftoverProcessCount > 0 ? "pixtool left child processes behind." : null,
                    new JsonObject
                    {
                        ["exitCode"] = inv.Process.ExitCode,
                        ["requiredCommands"] = RequiredPixtoolCommands.Count,
                        ["missingCommands"] = new JsonArray(missing.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                        ["invocation"] = context.Detail ? inv.ToJson() : null,
                        ["runDirectory"] = runDir,
                    }));
            }
            catch (PixCliException ex)
            {
                checks.Add(Check("pixtool.commands", "fail", ex.Message, new JsonObject { ["code"] = ex.Code }));
            }
        }
        else
        {
            checks.Add(Check("pixtool.commands", "fail", "pixtool.exe not found in the selected install.", null));
        }

        // 4. Runtime for an in-process PIX host: whatever WindowsDesktop major PIX's own WinPix.exe targets.
        checks.Add(DesktopRuntimeCheck(install?.InstallDir));

        // 5. Workspace writable.
        try
        {
            string probe = Path.Combine(context.Workspace.Root, ".write-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(context.Workspace.Root);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            checks.Add(Check("workspace.writable", "pass", null, new JsonObject { ["root"] = context.Workspace.Root }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            checks.Add(Check("workspace.writable", "fail", ex.Message, new JsonObject { ["root"] = context.Workspace.Root }));
        }

        TimeSpan? captureTimeout = context.Args.Get("timeout-seconds") == null ? null : TimeSpan.FromSeconds(timeoutSeconds);
        using var run = context.Args.Get("capture") is string path && install?.Admission != null
            ? PrepareCapture(context, path, captureTimeout, checks) : null;
        var hosts = new JsonObject();
        foreach (var kind in new[] { HostKind.PixApi, HostKind.L2 })
        {
            string? host = ApiHostRunner.Locate(kind);
            var facts = new JsonObject
            {
                ["path"] = host, ["located"] = host != null, ["startup"] = "not_tested", ["captureVerification"] = "not_tested",
                ["version"] = host == null ? null : System.Diagnostics.FileVersionInfo.GetVersionInfo(host).FileVersion,
            };
            string? problem = host == null ? $"{kind.Executable} missing." : null;
            if (host != null && install?.Admission != null)
            {
                try
                {
                    string dir = run?.RunDirectory ?? context.Workspace.CreateRunDirectory("doctor");
                    var runner = new ApiHostRunner(install, dir, host, kind);
                    var probe = runner.Run(kind.Directory + "-startup", new JsonObject { ["op"] = "host.check" }, TimeSpan.FromSeconds(timeoutSeconds));
                    facts["startup"] = "verified";
                    facts["pixFiles"] = probe.Invocation[kind.IdentityKey]?.DeepClone();
                    if (run != null)
                    {
                        var request = new JsonObject { ["op"] = kind == HostKind.PixApi ? "gpu.document" : "gpu.api-object-inventory",
                            ["capture"] = run.CopyPath, ["stepTimeoutMs"] = (int)run.Timeout.TotalMilliseconds };
                        var verified = runner.Run(kind.Directory + "-capture", request, run.Timeout);
                        facts["captureVerification"] = "verified";
                        facts["captureOperation"] = request["op"]!.DeepClone();
                        facts["capture"] = run.Capture.ToKey();
                        facts["invocation"] = verified.Invocation.DeepClone();
                    }
                }
                catch (PixCliException ex)
                {
                    facts[facts["startup"]!.GetValue<string>() == "verified" ? "captureVerification" : "startup"] = "failed";
                    facts["errorCode"] = ex.Code;
                    problem = ex.Message;
                }
            }
            hosts[kind.Directory] = facts;
            checks.Add(Check(kind.Directory, problem == null && install?.Admission != null ? "pass" : "fail", problem, facts.DeepClone().AsObject()));
        }
        bool healthy = checks.All(c => c!["status"]!.GetValue<string>() != "fail");
        return new JsonObject
        {
            ["healthy"] = healthy,
            ["checks"] = checks,
            ["l2Host"] = hosts[HostKind.L2.Directory]!.DeepClone(),
            ["apiHost"] = hosts[HostKind.PixApi.Directory]!.DeepClone(),
        };
    }

    private static GpuPixtool.Run? PrepareCapture(OperationContext context, string path, TimeSpan? timeout, JsonArray checks)
    {
        try
        {
            var run = GpuPixtool.Prepare(context, "doctor", path, timeout: timeout);
            checks.Add(Check("capture.input", "pass", null, run.Capture.ToKey()));
            return run;
        }
        catch (PixCliException ex)
        {
            checks.Add(Check("capture.input", "fail", ex.Message, new JsonObject { ["path"] = path, ["code"] = ex.Code }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            checks.Add(Check("capture.input", "fail", ex.Message, new JsonObject { ["path"] = path, ["exception"] = ex.GetType().Name }));
        }
        return null;
    }

    internal static bool HelpListsCommand(string help, string command) =>
        help.Split('\n').Any(line => line.TrimStart().StartsWith(command + " ", StringComparison.Ordinal)
                                  || line.Trim() == command);

    private static JsonObject Check(string name, string status, string? problem, JsonObject? facts) => new()
    {
        ["name"] = name,
        ["status"] = status,
        ["problem"] = problem,
        ["facts"] = facts,
    };

    private static JsonObject DesktopRuntimeCheck(string? installDir)
    {
        string? required = null;
        string? configPath = installDir == null ? null : Path.Combine(installDir, "WinPix.runtimeconfig.json");
        try
        {
            if (configPath != null && File.Exists(configPath))
            {
                var frameworks = JsonNode.Parse(File.ReadAllText(configPath))?["runtimeOptions"]?["frameworks"]?.AsArray();
                required = frameworks?.FirstOrDefault(f => f?["name"]?.GetValue<string>() == "Microsoft.WindowsDesktop.App")?["version"]?.GetValue<string>();
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            required = null;
        }

        string desktopRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.WindowsDesktop.App");
        var installed = Directory.Exists(desktopRoot)
            ? Directory.GetDirectories(desktopRoot).Select(Path.GetFileName).OrderBy(v => v, StringComparer.Ordinal).ToList()
            : new List<string?>();
        string? major = required?.Split('.')[0];
        var matching = major == null ? new List<string?>() : installed.Where(v => v != null && v.StartsWith(major + ".", StringComparison.Ordinal)).ToList();
        var facts = new JsonObject
        {
            ["source"] = configPath,
            ["requiredByPix"] = required,
            ["installed"] = new JsonArray(installed.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
        };
        if (required == null)
            return Check("runtime.pixDesktop", "warn", "Could not read the WindowsDesktop runtime PIX targets from WinPix.runtimeconfig.json.", facts);
        return matching.Count > 0
            ? Check("runtime.pixDesktop", "pass", null, facts)
            : Check("runtime.pixDesktop", "warn", $"Microsoft.WindowsDesktop.App {major}.x (required by this PIX build) not found; an in-process PIX host will not start.", facts);
    }
}
