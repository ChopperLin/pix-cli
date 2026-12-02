using System.Text;
using PixCli.Contracts;

namespace PixCli.Tools;

/// <summary>
/// Builds pixtool's raw command line. pixtool tokenizes its own command line: an option value
/// that contains '=' or starts with "--" is only accepted in the quoted form --name="value"
/// (e.g. --setenv="A=B"), so .NET ArgumentList escaping cannot be used. Positionals are always
/// quoted. Values containing a double quote are rejected rather than escaped.
/// </summary>
public sealed class PixtoolCommandLine
{
    private readonly List<string> tokens = new();
    private readonly List<string> display = new();

    public bool UsesInteractiveDesktop { get; private set; }

    public IReadOnlyList<string> Display => display;

    public PixtoolCommandLine Command(string name)
    {
        RequirePlain(name);
        if (name is "launch" or "launch-app" or "attach" or "take-capture" or "programmatic-capture" or "take-new-timing-capture") UsesInteractiveDesktop = true;
        tokens.Add(name);
        display.Add(name);
        return this;
    }

    public PixtoolCommandLine Positional(string value)
    {
        RequireQuotable(value);
        tokens.Add("\"" + value + "\"");
        display.Add(value);
        return this;
    }

    public PixtoolCommandLine Flag(string name)
    {
        RequirePlain(name);
        tokens.Add("--" + name);
        display.Add("--" + name);
        return this;
    }

    public PixtoolCommandLine Option(string name, string value)
    {
        RequirePlain(name);
        RequireQuotable(value);
        tokens.Add("--" + name + "=\"" + value + "\"");
        display.Add("--" + name + "=" + value);
        return this;
    }

    public string Build()
    {
        var sb = new StringBuilder();
        foreach (var t in tokens)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static void RequirePlain(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Any(c => char.IsWhiteSpace(c) || c is '"' or '='))
            throw new ArgumentException($"Invalid pixtool token '{s}'.");
    }

    private static void RequireQuotable(string value)
    {
        if (value.Contains('"') || value.Contains('\n') || value.Contains('\r') || value.EndsWith('\\'))
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument,
                $"Value cannot be passed to pixtool (contains a quote, newline or trailing backslash): {value}");
        }
    }
}
