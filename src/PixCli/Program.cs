using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using PixCli.Cli;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli;

public static class Program
{
    public const int ExitOk = 0;
    public const int ExitOperationFailed = 1;
    public const int ExitUsage = 2;

    public static int Main(string[] args)
    {
        var (text, exitCode) = Run(args);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        stdout.Write(text);
        stdout.Flush();
        return exitCode;
    }

    /// <summary>Runs one invocation and returns the serialized envelope plus the process exit code.</summary>
    public static (string Text, int ExitCode) Run(IReadOnlyList<string> args)
    {
        var sw = Stopwatch.StartNew();
        string operationName = "capabilities";
        bool pretty = false;
        var provenance = new JsonObject();
        var warnings = new JsonArray();
        Envelope envelope;
        int exitCode;

        try
        {
            var parsed = ArgParser.Parse(args);
            pretty = parsed.HasFlag("pretty");
            operationName = parsed.Operation ?? "capabilities";

            var operation = OperationCatalog.Find(operationName) ?? throw OperationCatalog.Unknown(operationName);
            var context = new OperationContext { Args = parsed };
            provenance = context.Provenance;
            warnings = context.Warnings;
            provenance["cli"] = typeof(Program).Assembly.GetName().Version?.ToString();
            provenance["source"] = operation.Spec.SourceTier;

            RejectUnknownOptions(parsed, operation.Spec);

            JsonNode? data = parsed.HasFlag("help")
                ? operation.Spec.ToJson(detail: true)
                : operation.Execute(context);
            envelope = Envelope.Success(operationName, data, provenance, context.Warnings);
            exitCode = ExitOk;
        }
        catch (PixCliException ex)
        {
            // Warnings gathered before the failure (e.g. gpu.driver_errors_during_run) stay in the result.
            envelope = Envelope.Failure(operationName, ex, provenance, warnings);
            exitCode = ex.Code.StartsWith("usage.", StringComparison.Ordinal) ? ExitUsage : ExitOperationFailed;
        }
        catch (Exception ex)
        {
            var wrapped = new PixCliException(ErrorCodes.Internal, ex.GetType().Name + ": " + ex.Message,
                PixCliException.RecoveryAction("report_bug", "Unexpected failure; rerun with --detail and keep the run directory."));
            envelope = Envelope.Failure(operationName, wrapped, provenance);
            exitCode = ExitOperationFailed;
        }

        envelope.ElapsedMs = sw.ElapsedMilliseconds;
        return (envelope.Serialize(pretty), exitCode);
    }

    private static void RejectUnknownOptions(ParsedArgs parsed, OperationSpec spec)
    {
        var allowed = new HashSet<string>(spec.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        allowed.UnionWith(GlobalParameters.OptionNames);
        var unknown = parsed.Options.Keys.Where(k => !allowed.Contains(k)).ToList();
        if (unknown.Count > 0)
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument,
                $"Unknown option(s) for {spec.Name}: {string.Join(", ", unknown.Select(u => "--" + u))}.",
                PixCliException.RecoveryAction("describe_operation", $"Run `pix-cli describe {spec.Name}`."));
        }
    }
}
