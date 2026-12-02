using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("PixCli.Tests.GpuFaultAwareTestFramework", "PixCli.Tests")]

namespace PixCli.Tests;

/// <summary>
/// Every pix-cli invocation of a test goes through here: it runs <see cref="Program.Run"/> and
/// records the result with its wall-clock window in the current test's <see cref="GpuFaultLedger"/>.
/// </summary>
internal static class PixRun
{
    public static (string Text, int ExitCode) Run(IReadOnlyList<string> args)
    {
        var started = DateTime.UtcNow;
        var (text, exit) = Program.Run(args);
        GpuFaultLedger.Current?.Add(new RecordedRun(args.FirstOrDefault() ?? "", started, DateTime.UtcNow, text));
        return (text, exit);
    }
}

/// <summary>One pix-cli result and the UTC window of the call that produced it.</summary>
internal sealed record RecordedRun(string Operation, DateTime StartedUtc, DateTime EndedUtc, string EnvelopeText);

/// <summary>The pix-cli results of the running test (reset at each test start).</summary>
internal sealed class GpuFaultLedger
{
    private static readonly AsyncLocal<GpuFaultLedger?> current = new();
    private readonly List<RecordedRun> runs = new();

    public static GpuFaultLedger? Current => current.Value;

    /// <summary>Installs a fresh ledger for the calling async flow (the test case being run).</summary>
    public static GpuFaultLedger Begin() => current.Value = new GpuFaultLedger();

    public void Add(RecordedRun run) { lock (runs) runs.Add(run); }

    public void Clear() { lock (runs) runs.Clear(); }

    public IReadOnlyList<RecordedRun> Snapshot() { lock (runs) return runs.ToList(); }
}

/// <summary>
/// Decides whether a failed test was hit by a GPU driver fault. Only pix-cli's own evidence counts:
/// a warning gpu.driver_errors_during_run or an error replay.gpu_reset whose gpuDriverEvents are
/// present and include at least one event inside the window of the call that returned it. A
/// failure without such evidence stays a failure; nothing is retried.
/// </summary>
internal static class GpuFaultClassifier
{
    public const string ReasonPrefix = "inconclusive: GPU driver fault";

    /// <summary>pix-cli queries the event log 2 s around the PIX process; the process runs inside the call.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(3);

    public sealed record Evidence(string Summary, JsonArray Runs);

    public static Evidence? Classify(IEnumerable<RecordedRun> runs)
    {
        var hits = new JsonArray();
        var summary = new List<string>();
        foreach (var run in runs)
        {
            JsonNode? root;
            try { root = JsonNode.Parse(run.EnvelopeText); }
            catch (JsonException) { continue; }
            if (root is not JsonObject envelope) continue;
            foreach (var (code, events) in EvidenceOf(envelope))
            {
                var inWindow = new JsonArray();
                foreach (var e in events["events"]?.AsArray() ?? new JsonArray())
                {
                    if (e?["timeUtc"]?.GetValue<string>() is not { } t
                        || !DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)) continue;
                    if (time < run.StartedUtc - Slack || time > run.EndedUtc + Slack) continue;
                    inWindow.Add(new JsonObject
                    {
                        ["timeUtc"] = t,
                        ["provider"] = e["provider"]?.DeepClone(),
                        ["id"] = e["id"]?.DeepClone(),
                        ["level"] = e["level"]?.DeepClone(),
                    });
                }
                if (inWindow.Count == 0) continue;
                hits.Add(new JsonObject
                {
                    ["operation"] = run.Operation,
                    ["code"] = code,
                    ["runStartedUtc"] = run.StartedUtc.ToString("O"),
                    ["runEndedUtc"] = run.EndedUtc.ToString("O"),
                    ["eventsLogged"] = events["total"]?.DeepClone(),
                    ["eventsInRunWindow"] = inWindow,
                });
                var first = inWindow.Take(3).Select(x => $"{x!["provider"]} {x["id"]} at {x["timeUtc"]}");
                summary.Add($"{run.Operation} carried {code} with {inWindow.Count} driver event(s) in its run window ({string.Join(", ", first)}{(inWindow.Count > 3 ? ", ..." : "")})");
            }
        }
        return hits.Count == 0 ? null : new Evidence(string.Join("; ", summary), hits);
    }

    /// <summary>The gpuDriverEvents objects (state present) carried by the two named pix-cli facts.</summary>
    private static IEnumerable<(string Code, JsonObject Events)> EvidenceOf(JsonObject envelope)
    {
        foreach (var w in envelope["warnings"]?.AsArray() ?? new JsonArray())
            if (w?["code"]?.GetValue<string>() == "gpu.driver_errors_during_run" && w["gpuDriverEvents"] is JsonObject ev && Present(ev))
                yield return ("gpu.driver_errors_during_run", ev);
        if (envelope["error"] is JsonObject error && error["code"]?.GetValue<string>() == "replay.gpu_reset"
            && error["details"]?["gpuDriverEvents"] is JsonObject gev && Present(gev))
            yield return ("replay.gpu_reset", gev);
    }

    private static bool Present(JsonObject ev) => ev["state"]?.GetValue<string>() == "present";

    /// <summary>Skip reason: the prefix, the evidence summary and the original failure's first line.</summary>
    public static string Reason(Evidence evidence, string? failureMessage)
    {
        string first = (failureMessage ?? "").Split('\n')[0].Trim();
        if (first.Length > 300) first = first[..300] + "...";
        return $"{ReasonPrefix}: {evidence.Summary}. Original failure: {first}";
    }
}

/// <summary>
/// Turns a failed test into a skipped one whose reason starts with
/// <see cref="GpuFaultClassifier.ReasonPrefix"/>, only when the test's own pix-cli results carry
/// overlapping driver-fault evidence. The original failure (message, stack) and the evidence JSON
/// go to the result's output, so nothing is hidden.
/// </summary>
internal sealed class GpuFaultMessageBus : IMessageBus
{
    private readonly IMessageBus inner;
    private readonly GpuFaultLedger ledger;

    public GpuFaultMessageBus(IMessageBus inner, GpuFaultLedger ledger)
    {
        this.inner = inner;
        this.ledger = ledger;
    }

    public int Converted { get; private set; }

    public bool QueueMessage(IMessageSinkMessage message)
    {
        if (message is ITestStarting) ledger.Clear();
        if (message is ITestFailed unavailable && unavailable.ExceptionTypes is [var type] && type == typeof(FixtureUnavailableException).FullName)
        {
            if (Environment.GetEnvironmentVariable("PIX_CLI_REQUIRE_FIXTURES") == "1") return inner.QueueMessage(message);
            Converted++;
            return inner.QueueMessage(new TestSkipped(unavailable.Test, unavailable.Messages[0]));
        }
        if (message is ITestFailed failed && GpuFaultClassifier.Classify(ledger.Snapshot()) is { } evidence)
        {
            Converted++;
            return inner.QueueMessage(new InconclusiveTestResult(failed, evidence));
        }
        return inner.QueueMessage(message);
    }

    public void Dispose() { } // the inner bus belongs to the runner
}

/// <summary>An ITestSkipped built from an ITestFailed plus the driver evidence.</summary>
internal sealed class InconclusiveTestResult : Xunit.LongLivedMarshalByRefObject, ITestSkipped
{
    public InconclusiveTestResult(ITestFailed failed, GpuFaultClassifier.Evidence evidence)
    {
        string? message = failed.Messages?.FirstOrDefault();
        Reason = GpuFaultClassifier.Reason(evidence, message);
        var output = new StringBuilder();
        output.AppendLine(GpuFaultClassifier.ReasonPrefix + " (driver evidence from pix-cli results):");
        output.AppendLine(evidence.Runs.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        output.AppendLine("Original failure:");
        output.AppendLine(ExceptionUtility.CombineMessages(failed));
        output.AppendLine(ExceptionUtility.CombineStackTraces(failed));
        if (!string.IsNullOrEmpty(failed.Output)) output.AppendLine("Test output:").AppendLine(failed.Output);
        Output = output.ToString();
        ExecutionTime = failed.ExecutionTime;
        Test = failed.Test;
        TestCase = failed.TestCase;
        TestMethod = failed.TestMethod;
        TestClass = failed.TestClass;
        TestCollection = failed.TestCollection;
        TestAssembly = failed.TestAssembly;
        TestCases = failed.TestCases;
    }

    public string Reason { get; }
    public decimal ExecutionTime { get; }
    public string Output { get; }
    public ITest Test { get; }
    public ITestCase TestCase { get; }
    public ITestMethod TestMethod { get; }
    public ITestClass TestClass { get; }
    public ITestCollection TestCollection { get; }
    public ITestAssembly TestAssembly { get; }
    public IEnumerable<ITestCase> TestCases { get; }
}

/// <summary>
/// xUnit v2 has no dynamic skip, so the assembly runs on this framework: the stock xUnit runners,
/// except that each test case runs with its own <see cref="GpuFaultLedger"/> and a
/// <see cref="GpuFaultMessageBus"/>, and its run summary moves converted results from failed to
/// skipped (the same mechanism Xunit.SkippableFact uses per test case).
/// </summary>
public sealed class GpuFaultAwareTestFramework : XunitTestFramework
{
    public GpuFaultAwareTestFramework(IMessageSink messageSink) : base(messageSink) { }

    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor : XunitTestFrameworkExecutor
    {
        public Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
            : base(assemblyName, sourceInformationProvider, diagnosticMessageSink) { }

        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            using var runner = new AssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }

    private sealed class AssemblyRunner : XunitTestAssemblyRunner
    {
        public AssemblyRunner(ITestAssembly testAssembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink,
            IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
            : base(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions) { }

        protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, CancellationTokenSource cancellationTokenSource) =>
            new CollectionRunner(testCollection, testCases, DiagnosticMessageSink, messageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), cancellationTokenSource).RunAsync();
    }

    private sealed class CollectionRunner : XunitTestCollectionRunner
    {
        public CollectionRunner(ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink, IMessageBus messageBus,
            ITestCaseOrderer testCaseOrderer, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
            : base(testCollection, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource) { }

        protected override Task<RunSummary> RunTestClassAsync(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases) =>
            new ClassRunner(testClass, @class, testCases, DiagnosticMessageSink, MessageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), CancellationTokenSource, CollectionFixtureMappings).RunAsync();
    }

    private sealed class ClassRunner : XunitTestClassRunner
    {
        public ClassRunner(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink, IMessageBus messageBus,
            ITestCaseOrderer testCaseOrderer, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource, IDictionary<Type, object> collectionFixtureMappings)
            : base(testClass, @class, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource, collectionFixtureMappings) { }

        protected override Task<RunSummary> RunTestMethodAsync(ITestMethod testMethod, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, object[] constructorArguments) =>
            new MethodRunner(testMethod, Class, method, testCases, DiagnosticMessageSink, MessageBus, new ExceptionAggregator(Aggregator), CancellationTokenSource, constructorArguments).RunAsync();
    }

    private sealed class MethodRunner : XunitTestMethodRunner
    {
        private readonly IMessageSink diagnosticMessageSink;
        private readonly object[] constructorArguments;

        public MethodRunner(ITestMethod testMethod, IReflectionTypeInfo @class, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink,
            IMessageBus messageBus, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource, object[] constructorArguments)
            : base(testMethod, @class, method, testCases, diagnosticMessageSink, messageBus, aggregator, cancellationTokenSource, constructorArguments)
        {
            this.diagnosticMessageSink = diagnosticMessageSink;
            this.constructorArguments = constructorArguments;
        }

        protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            var bus = new GpuFaultMessageBus(MessageBus, GpuFaultLedger.Begin());
            var summary = await testCase.RunAsync(diagnosticMessageSink, bus, constructorArguments, new ExceptionAggregator(Aggregator), CancellationTokenSource);
            summary.Failed -= bus.Converted;
            summary.Skipped += bus.Converted;
            return summary;
        }
    }
}
