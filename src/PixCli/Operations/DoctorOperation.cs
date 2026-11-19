using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// Checks local dependencies. Reports problems as failed checks instead of failing the call, so
/// an Agent always gets the whole picture in one result. Starts no capture replay or PIX engine;
/// the only child process is a bounded `pixtool --help`.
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
        new[] { new ParameterSpec("timeout-seconds", "int", false, "Bound for the pixtool --help check.", "30") },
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

        // 4. Runtime for the L2 in-process PIX host (PIX itself targets net8.0 + WindowsDesktop).
        string desktopRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.WindowsDesktop.App");
        var desktop8 = Directory.Exists(desktopRoot)
            ? Directory.GetDirectories(desktopRoot, "8.*").Select(Path.GetFileName).OrderBy(v => v, StringComparer.Ordinal).ToList()
            : new List<string?>();
        checks.Add(Check("runtime.windowsDesktop8", desktop8.Count > 0 ? "pass" : "warn",
            desktop8.Count > 0 ? null : "Microsoft.WindowsDesktop.App 8.x not found; the L2 PIX host will not start.",
            new JsonObject { ["versions"] = new JsonArray(desktop8.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()) }));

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

        bool healthy = checks.All(c => c!["status"]!.GetValue<string>() != "fail");
        return new JsonObject
        {
            ["healthy"] = healthy,
            ["checks"] = checks,
            ["l2Host"] = "probe-only: tools/probes/pix-host-probe (not yet a product path)",
        };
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
}
