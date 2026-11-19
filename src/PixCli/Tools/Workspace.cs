using System.Globalization;

namespace PixCli.Tools;

/// <summary>
/// Root for run directories (child process logs, exported artifacts, run-local capture copies).
/// Resolution: --workspace, then PIX_CLI_WORKSPACE, then %LOCALAPPDATA%\pix-cli.
/// </summary>
public sealed class Workspace
{
    public const string EnvironmentVariable = "PIX_CLI_WORKSPACE";

    public string Root { get; }

    private Workspace(string root) => Root = root;

    public static Workspace Resolve(string? explicitRoot)
    {
        string root = !string.IsNullOrWhiteSpace(explicitRoot) ? explicitRoot!
            : Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } env ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pix-cli");
        return new Workspace(Path.GetFullPath(root));
    }

    /// <summary>Creates a fresh, uniquely named run directory for one invocation.</summary>
    public string CreateRunDirectory(string operation)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string safeOp = new string(operation.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray());
        string dir = Path.Combine(Root, "runs", $"{stamp}-{safeOp}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
