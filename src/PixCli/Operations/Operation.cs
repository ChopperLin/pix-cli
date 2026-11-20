using System.Text.Json.Nodes;
using PixCli.Cli;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Tools;

namespace PixCli.Operations;

public sealed record ParameterSpec(string Name, string Type, bool Required, string Description, string? Default = null)
{
    public JsonObject ToJson() => new()
    {
        ["name"] = "--" + Name,
        ["type"] = Type,
        ["required"] = Required,
        ["default"] = Default,
        ["description"] = Description,
    };
}

/// <summary>Public contract of one operation, as returned by `describe`.</summary>
public sealed record OperationSpec(
    string Name,
    string Summary,
    string Kind,          // "meta" | "atom" | "wrapper"
    string Effects,       // "none" | "writesLocalArtifacts" | "launchesProcesses"
    string SourceTier,    // "cli" | "pixtool" | "timing-sqlite" | "pix-api" | "pix-api | pixtool" | "l2" | "dxdmp"
    IReadOnlyList<ParameterSpec> Parameters,
    IReadOnlyList<string> MatrixRows)
{
    public JsonObject ToJson(bool detail)
    {
        var o = new JsonObject
        {
            ["name"] = Name,
            ["summary"] = Summary,
            ["kind"] = Kind,
            ["effects"] = Effects,
            ["source"] = SourceTier,
        };
        if (detail)
        {
            o["parameters"] = new JsonArray(Parameters.Concat(GlobalParameters.All).Select(p => (JsonNode)p.ToJson()).ToArray());
            o["matrixRows"] = new JsonArray(MatrixRows.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        }
        return o;
    }
}

public static class GlobalParameters
{
    public static readonly IReadOnlyList<ParameterSpec> All = new[]
    {
        new ParameterSpec("pretty", "flag", false, "Indent the JSON result."),
        new ParameterSpec("detail", "flag", false, "Include descriptive fields (parameter contracts, full file identities)."),
        new ParameterSpec("help", "flag", false, "Return this operation's contract instead of running it."),
        new ParameterSpec("workspace", "path", false, "Root for run directories. Default: PIX_CLI_WORKSPACE or %LOCALAPPDATA%\\pix-cli."),
        new ParameterSpec("pix-dir", "path", false, "PIX install directory. Default: PIX_CLI_PIX_DIR or the newest admitted registered install."),
    };

    public static readonly IReadOnlySet<string> OptionNames = new HashSet<string>(StringComparer.Ordinal) { "workspace", "pix-dir" };
}

/// <summary>Per-invocation context shared by operations.</summary>
public sealed class OperationContext
{
    private Workspace? workspace;
    private PixInstallation? admittedInstall;

    public required ParsedArgs Args { get; init; }
    public JsonObject Provenance { get; } = new();
    public JsonArray Warnings { get; } = new();
    public bool Detail => Args.HasFlag("detail");

    public Workspace Workspace => workspace ??= Workspace.Resolve(Args.Get("workspace"));

    /// <summary>Resolves the PIX install and fails closed unless it is an exact admitted build.</summary>
    public PixInstallation AdmittedInstall
    {
        get
        {
            if (admittedInstall != null) return admittedInstall;
            admittedInstall = PixLocator.ResolveAdmitted(Args.Get("pix-dir"));
            Provenance["pix"] = admittedInstall.ToProvenance();
            return admittedInstall;
        }
    }

    public int GetInt(string name, int defaultValue, int min, int max)
    {
        string? raw = Args.Get(name);
        if (raw == null) return defaultValue;
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) || v < min || v > max)
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be an integer in [{min}, {max}], got '{raw}'.");
        }
        return v;
    }
}

public interface IOperation
{
    OperationSpec Spec { get; }
    JsonNode? Execute(OperationContext context);
}
