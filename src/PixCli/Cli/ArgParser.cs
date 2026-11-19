using PixCli.Contracts;

namespace PixCli.Cli;

/// <summary>Parsed command line: one operation, then --key value options and bare --flags.</summary>
public sealed class ParsedArgs
{
    public string? Operation { get; init; }
    public IReadOnlyList<string> Positionals { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
    public IReadOnlySet<string> Flags { get; init; } = new HashSet<string>();

    public bool HasFlag(string name) => Flags.Contains(name);

    public string? Get(string name) => Options.TryGetValue(name, out var v) ? v : null;
}

public static class ArgParser
{
    /// <summary>Options that never take a value.</summary>
    public static readonly IReadOnlySet<string> KnownFlags = new HashSet<string>(StringComparer.Ordinal)
    {
        "pretty", "detail", "help",
    };

    public static ParsedArgs Parse(IReadOnlyList<string> args)
    {
        string? operation = null;
        var positionals = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                string name = a[2..];
                string? inlineValue = null;
                int eq = name.IndexOf('=');
                if (eq >= 0)
                {
                    inlineValue = name[(eq + 1)..];
                    name = name[..eq];
                }
                if (name.Length == 0)
                    throw Invalid($"Empty option name at position {i}.");

                if (KnownFlags.Contains(name))
                {
                    if (inlineValue != null) throw Invalid($"--{name} does not take a value.");
                    flags.Add(name);
                    continue;
                }

                string value;
                if (inlineValue != null) value = inlineValue;
                else if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) value = args[++i];
                else throw Invalid($"Option --{name} requires a value.");

                if (!options.TryAdd(name, value))
                    throw Invalid($"Option --{name} was given more than once.");
            }
            else if (operation == null)
            {
                operation = a;
            }
            else
            {
                positionals.Add(a);
            }
        }

        return new ParsedArgs { Operation = operation, Positionals = positionals, Options = options, Flags = flags };
    }

    private static PixCliException Invalid(string message) =>
        new(ErrorCodes.UsageInvalidArgument, message,
            PixCliException.RecoveryAction("describe_operation", "Run `pix-cli describe <operation>` for the parameter contract."));
}
