using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace PixCli.Tests;

/// <summary>Capture-free facts of the "inconclusive: GPU driver fault" classification.</summary>
public class GpuFaultInconclusiveTests
{
    private static readonly DateTime Start = new(2026, 11, 20, 7, 8, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddSeconds(20);

    private static JsonObject DriverEvents(params DateTime[] times) => new()
    {
        ["state"] = times.Length == 0 ? "none_logged" : "present",
        ["window"] = new JsonObject { ["fromUtc"] = "x", ["toUtc"] = "y" },
        ["total"] = times.Length,
        ["events"] = new JsonArray(times.Select(t => (JsonNode)new JsonObject
        {
            ["timeUtc"] = t.ToString("O"),
            ["provider"] = "nvlddmkm",
            ["id"] = 153,
            ["level"] = 2,
            ["data"] = new JsonArray(),
        }).ToArray()),
        ["truncated"] = false,
    };

    private static RecordedRun Ok(JsonObject? driverEvents) => new("gpu.counter-values", Start, End, new JsonObject
    {
        ["schema"] = "pix-cli/0.1",
        ["ok"] = true,
        ["data"] = new JsonObject(),
        ["warnings"] = driverEvents == null ? new JsonArray() : new JsonArray(new JsonObject { ["code"] = "gpu.driver_errors_during_run", ["gpuDriverEvents"] = driverEvents }),
    }.ToJsonString());

    private static RecordedRun Failed(string code, JsonObject? driverEvents) => new("gpu.events", Start, End, new JsonObject
    {
        ["schema"] = "pix-cli/0.1",
        ["ok"] = false,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = "m", ["details"] = new JsonObject { ["gpuDriverEvents"] = driverEvents } },
        ["warnings"] = new JsonArray(),
    }.ToJsonString());

    [Fact]
    public void WarningWithEventInsideTheRunIsInconclusive()
    {
        var e = GpuFaultClassifier.Classify(new[] { Ok(DriverEvents(Start.AddSeconds(5))) });
        Assert.NotNull(e);
        var hit = Assert.Single(e!.Runs)!;
        Assert.Equal("gpu.driver_errors_during_run", hit["code"]!.GetValue<string>());
        Assert.Equal("nvlddmkm", hit["eventsInRunWindow"]![0]!["provider"]!.GetValue<string>());
        Assert.Equal(153, hit["eventsInRunWindow"]![0]!["id"]!.GetValue<int>());
        string reason = GpuFaultClassifier.Reason(e, "Assert.True() Failure\nExpected: True");
        Assert.StartsWith("inconclusive: GPU driver fault: gpu.counter-values carried gpu.driver_errors_during_run with 1 driver event(s)", reason);
        Assert.EndsWith("Original failure: Assert.True() Failure", reason);
    }

    [Fact]
    public void GpuResetErrorIsInconclusive()
    {
        var e = GpuFaultClassifier.Classify(new[] { Failed("replay.gpu_reset", DriverEvents(End.AddSeconds(1))) });
        Assert.Equal("replay.gpu_reset", Assert.Single(e!.Runs)!["code"]!.GetValue<string>());
    }

    [Fact]
    public void MismatchWithoutEvidenceStaysFailed()
    {
        Assert.Null(GpuFaultClassifier.Classify(Array.Empty<RecordedRun>()));
        Assert.Null(GpuFaultClassifier.Classify(new[] { Ok(null), Ok(DriverEvents()) }));
        // Driver events attached to some other error code are not this mechanism's evidence.
        Assert.Null(GpuFaultClassifier.Classify(new[] { Failed("replay.device_removed", DriverEvents(Start.AddSeconds(1))) }));
    }

    [Fact]
    public void EvidenceOutsideTheRunWindowStaysFailed()
    {
        Assert.Null(GpuFaultClassifier.Classify(new[] { Ok(DriverEvents(Start - TimeSpan.FromSeconds(10), End.AddMinutes(1))) }));
        Assert.Null(GpuFaultClassifier.Classify(new[] { Failed("replay.gpu_reset", DriverEvents(Start.AddHours(-1))) }));
        // Inside the 3 s slack (pix-cli queries 2 s around the PIX process) still counts.
        Assert.NotNull(GpuFaultClassifier.Classify(new[] { Ok(DriverEvents(Start.AddSeconds(-2.5))) }));
    }

    [Fact]
    public void HostFailureWithDriverEventsBecomesGpuResetNotInternalError()
    {
        // As at runtime: the same events node already sits in details.invocation.
        var events = DriverEvents(Start.AddSeconds(1));
        var details = new JsonObject { ["invocation"] = new JsonObject { ["gpuDriverEvents"] = events } };
        var ex = PixCli.Tools.ApiHostRunner.GpuReset(PixCli.Tools.HostKind.PixApi, "counter.not_found", "No GPU counter named 'CTAs Completed'", details, events);
        Assert.Equal(PixCli.Contracts.ErrorCodes.ReplayGpuReset, ex!.Code);
        Assert.Equal(1, ex.Details!["gpuDriverEvents"]!["total"]!.GetValue<int>());
        Assert.Null(PixCli.Tools.ApiHostRunner.GpuReset(PixCli.Tools.HostKind.PixApi, "counter.not_found", "m", new JsonObject(), DriverEvents()));
        Assert.Null(PixCli.Tools.ApiHostRunner.GpuReset(PixCli.Tools.HostKind.PixApi, "resource.not_found", "m", new JsonObject(), DriverEvents(Start)));
        JsonObject Call(string hr) => new() { ["hostError"] = new JsonObject { ["code"] = "api.call_failed", ["details"] = new JsonObject { ["hresult"] = hr } } };
        Assert.NotNull(PixCli.Tools.ApiHostRunner.GpuReset(PixCli.Tools.HostKind.PixApi, "api.call_failed", "m", Call("0x887A0006"), DriverEvents(Start)));
        Assert.Null(PixCli.Tools.ApiHostRunner.GpuReset(PixCli.Tools.HostKind.PixApi, "api.call_failed", "m", Call("0x80004005"), DriverEvents(Start)));
    }

    [Fact]
    public void BusTurnsOnlyEvidencedFailuresIntoSkips()
    {
        var sink = new RecordingBus();
        var ledger = new GpuFaultLedger();
        var bus = new GpuFaultMessageBus(sink, ledger);

        ledger.Add(Ok(null));
        bus.QueueMessage(new FakeFailed("Assert.Equal() Failure: 64 vs 0"));
        Assert.IsAssignableFrom<ITestFailed>(sink.Messages[^1]);

        ledger.Add(Ok(DriverEvents(Start.AddSeconds(3))));
        bus.QueueMessage(new FakeFailed("Assert.Equal() Failure: 64 vs 0"));
        var skipped = Assert.IsAssignableFrom<ITestSkipped>(sink.Messages[^1]);
        Assert.StartsWith(GpuFaultClassifier.ReasonPrefix, skipped.Reason);
        Assert.Contains("nvlddmkm", skipped.Output);
        Assert.Contains("Assert.Equal() Failure: 64 vs 0", skipped.Output);
        Assert.Equal(1, bus.Converted);

        // A new test starts with an empty ledger: the earlier evidence does not leak into it.
        bus.QueueMessage(new FakeStarting());
        bus.QueueMessage(new FakeFailed("other"));
        Assert.IsAssignableFrom<ITestFailed>(sink.Messages[^1]);
        Assert.Equal(1, bus.Converted);
    }

    private sealed class RecordingBus : Xunit.Sdk.IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = new();
        public bool QueueMessage(IMessageSinkMessage message) { Messages.Add(message); return true; }
        public void Dispose() { }
    }

    private sealed class FakeStarting : Xunit.LongLivedMarshalByRefObject, ITestStarting
    {
        public ITest Test => null!;
        public ITestCase TestCase => null!;
        public ITestMethod TestMethod => null!;
        public ITestClass TestClass => null!;
        public ITestCollection TestCollection => null!;
        public ITestAssembly TestAssembly => null!;
        public IEnumerable<ITestCase> TestCases => Array.Empty<ITestCase>();
    }

    private sealed class FakeFailed(string message) : Xunit.LongLivedMarshalByRefObject, ITestFailed
    {
        public string[] ExceptionTypes => new[] { "Xunit.Sdk.EqualException" };
        public string[] Messages => new[] { message };
        public string[] StackTraces => new[] { "   at Test()" };
        public int[] ExceptionParentIndices => new[] { -1 };
        public decimal ExecutionTime => 1.5m;
        public string Output => "";
        public ITest Test => null!;
        public ITestCase TestCase => null!;
        public ITestMethod TestMethod => null!;
        public ITestClass TestClass => null!;
        public ITestCollection TestCollection => null!;
        public ITestAssembly TestAssembly => null!;
        public IEnumerable<ITestCase> TestCases => Array.Empty<ITestCase>();
    }
}
