using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PixCli.Contracts;

namespace PixCli.Host;

/// <summary>
/// One exact admitted PIX build. No wildcards: a new build needs a new row after fixture closure.
/// <paramref name="RequiredFiles"/> must all be present and carry exactly this version.
/// </summary>
public sealed record AdmittedHost(string InstallVersion, string FileVersion, string BuildTag, string Profile,
                                  IReadOnlyList<string> RequiredFiles);

public static class AdmittedHosts
{
    // 2505.30 was admitted on 2026-11-19 and retired the same day: it cannot open the user's
    // format-3 game captures, its installer was replaced by 2610.28, and it can no longer be tested here.
    public static readonly IReadOnlyList<AdmittedHost> All = new[]
    {
        new AdmittedHost(
            InstallVersion: "2610.28",
            FileVersion: "1.0.2610.28001",
            BuildTag: "WinPIX_release_2610.28001",
            Profile: "pix-2610.28",
            RequiredFiles: new[]
            {
                "pixtool.exe",
                "WinPixEngineHost.exe",
                "Microsoft.PIX.UI.dll",
                "Microsoft.PIX.Core.dll",
                "pixstorage.dll",
                "pixapi.dll",
                "PixApiCsExt.dll",
            }),
    };

    /// <summary>Every file any admitted row checks; doctor reports the identity of each.</summary>
    public static IReadOnlyList<string> InspectedFiles { get; } =
        All.SelectMany(h => h.RequiredFiles).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static AdmittedHost? Match(string fileVersion, string? buildTag) =>
        All.FirstOrDefault(h => string.Equals(h.FileVersion, fileVersion, StringComparison.Ordinal)
                             && string.Equals(h.BuildTag, buildTag, StringComparison.Ordinal));
}

public sealed record PixFileIdentity(string Name, bool Present, string? FileVersion, string? BuildTag)
{
    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["present"] = Present,
        ["fileVersion"] = FileVersion,
        ["buildTag"] = BuildTag,
    };
}

/// <summary>A PIX install directory and the identity of its key files.</summary>
public sealed class PixInstallation
{
    public required string InstallDir { get; init; }
    public required string? InstallVersion { get; init; }
    public required string Discovery { get; init; }
    public required IReadOnlyList<PixFileIdentity> Files { get; init; }

    public string PixtoolPath => Path.Combine(InstallDir, "pixtool.exe");

    public PixFileIdentity? File(string name) =>
        Files.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The admitted row whose exact version pixtool.exe carries, before checking the other files.</summary>
    public AdmittedHost? Candidate
    {
        get
        {
            var pixtool = File("pixtool.exe");
            if (pixtool is not { Present: true, FileVersion: not null }) return null;
            return AdmittedHosts.Match(pixtool.FileVersion, pixtool.BuildTag);
        }
    }

    /// <summary>The admitted row if every one of its required files is present and carries that exact version.</summary>
    public AdmittedHost? Admission
    {
        get
        {
            var host = Candidate;
            if (host == null) return null;
            bool allMatch = host.RequiredFiles.All(n =>
            {
                var f = File(n);
                return f is { Present: true } && f.FileVersion == host.FileVersion && f.BuildTag == host.BuildTag;
            });
            return allMatch ? host : null;
        }
    }

    public JsonObject ToJson()
    {
        var admission = Admission;
        return new JsonObject
        {
            ["installDir"] = InstallDir,
            ["installVersion"] = InstallVersion,
            ["discovery"] = Discovery,
            ["admitted"] = admission != null,
            ["profile"] = admission?.Profile,
            ["files"] = new JsonArray(Files.Select(f => (JsonNode)f.ToJson()).ToArray()),
        };
    }

    /// <summary>Provenance fragment attached to every result that used this installation.</summary>
    public JsonObject ToProvenance()
    {
        var admission = Admission;
        var pixtool = File("pixtool.exe");
        return new JsonObject
        {
            ["installDir"] = InstallDir,
            ["fileVersion"] = pixtool?.FileVersion,
            ["buildTag"] = pixtool?.BuildTag,
            ["profile"] = admission?.Profile,
            ["admitted"] = admission != null,
        };
    }

    public static PixInstallation Inspect(string installDir, string? installVersion, string discovery)
    {
        var files = AdmittedHosts.InspectedFiles.Select(name =>
        {
            string path = Path.Combine(installDir, name);
            if (!System.IO.File.Exists(path)) return new PixFileIdentity(name, false, null, null);
            var v = FileVersionInfo.GetVersionInfo(path);
            return new PixFileIdentity(name, true, v.FileVersion, v.Comments);
        }).ToList();
        return new PixInstallation { InstallDir = installDir, InstallVersion = installVersion, Discovery = discovery, Files = files };
    }
}

/// <summary>Finds PIX installs the same way Microsoft.PIX.Automation does, plus an explicit override.</summary>
[SupportedOSPlatform("windows")]
public static class PixLocator
{
    public const string InstalledVersionsKey = @"SOFTWARE\Microsoft\PIX\InstalledVersions";
    public const string PixDirEnvironmentVariable = "PIX_CLI_PIX_DIR";

    public sealed record RegisteredVersion(string Version, bool Installed, string ExpectedDir);

    public static IReadOnlyList<RegisteredVersion> ListRegistered()
    {
        using var key = Registry.LocalMachine.OpenSubKey(InstalledVersionsKey);
        if (key == null) return Array.Empty<RegisteredVersion>();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return key.GetSubKeyNames()
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var sub = key.OpenSubKey(n);
                bool installed = sub?.GetValue("installed") is int i && i == 1;
                return new RegisteredVersion(n, installed, Path.Combine(programFiles, "Microsoft PIX", n));
            })
            .ToList();
    }

    /// <summary>
    /// Resolution order: --pix-dir, then PIX_CLI_PIX_DIR, then the newest admitted registered
    /// version, then the newest registered version (which will fail admission explicitly).
    /// </summary>
    public static PixInstallation Resolve(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
            return InspectExisting(Path.GetFullPath(explicitDir), "argument --pix-dir");

        string? envDir = Environment.GetEnvironmentVariable(PixDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envDir))
            return InspectExisting(Path.GetFullPath(envDir), "environment " + PixDirEnvironmentVariable);

        var registered = ListRegistered().Where(r => r.Installed && Directory.Exists(r.ExpectedDir)).ToList();
        if (registered.Count == 0)
        {
            throw new PixCliException(ErrorCodes.HostNotInstalled,
                "No installed PIX on Windows found under HKLM\\" + InstalledVersionsKey + ".",
                PixCliException.RecoveryAction("install_pix", "Install PIX on Windows " + AdmittedHosts.All[0].InstallVersion + ", or pass --pix-dir."));
        }

        var inspected = registered.Select(r => PixInstallation.Inspect(r.ExpectedDir, r.Version, "registry")).ToList();
        return inspected.LastOrDefault(i => i.Admission != null) ?? inspected[^1];
    }

    private static PixInstallation InspectExisting(string dir, string discovery)
    {
        if (!Directory.Exists(dir))
        {
            throw new PixCliException(ErrorCodes.HostNotInstalled, $"PIX directory does not exist: {dir}",
                PixCliException.RecoveryAction("fix_pix_dir", "Pass an existing PIX install directory, e.g. C:\\Program Files\\Microsoft PIX\\" + AdmittedHosts.All[0].InstallVersion + "."));
        }
        return PixInstallation.Inspect(dir, Path.GetFileName(dir.TrimEnd('\\', '/')), discovery);
    }

    /// <summary>Resolves and fails closed unless the installation is an exact admitted build.</summary>
    public static PixInstallation ResolveAdmitted(string? explicitDir)
    {
        var install = Resolve(explicitDir);
        if (install.Admission != null) return install;

        var required = install.Candidate?.RequiredFiles ?? AdmittedHosts.InspectedFiles;
        var missing = install.Files.Where(f => !f.Present && required.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
                                   .Select(f => f.Name).ToList();
        if (missing.Count > 0)
        {
            throw new PixCliException(ErrorCodes.HostIncomplete,
                $"PIX installation at {install.InstallDir} is missing: {string.Join(", ", missing)}.",
                PixCliException.RecoveryAction("repair_pix", "Repair or reinstall PIX on Windows."),
                new JsonObject { ["installation"] = install.ToJson() });
        }
        throw new PixCliException(ErrorCodes.HostNotAdmitted,
            $"PIX build {install.File("pixtool.exe")?.FileVersion} at {install.InstallDir} is not an admitted exact build.",
            PixCliException.RecoveryAction("use_admitted_pix", "Admitted builds: " + string.Join(", ", AdmittedHosts.All.Select(h => h.InstallVersion + " (" + h.BuildTag + ")")) + "."),
            new JsonObject { ["installation"] = install.ToJson() });
    }
}
