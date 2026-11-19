using System.Text;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

public class EventListCsvTests
{
    // Verbatim pixtool 2505.30 output for the d3d12 fixture (first rows).
    private const string FixtureCsv =
        "Queue ID, Parent, Name, Global ID\n" +
        "0, -1, Signal, 1\n" +
        "1, -1, Reset, \n" +
        "2, -1, Frame, \n" +
        "3, 2, SetDescriptorHeaps, \n" +
        "4, 2, ComputePass, \n" +
        "5, 4, Dispatch, 2\n";

    [Fact]
    public void ParsesTreeAndOptionalGlobalIds()
    {
        var events = EventListCsv.Parse(FixtureCsv);
        Assert.Equal(6, events.Count);
        Assert.Equal(1, events[0].GlobalId);
        Assert.Null(events[1].GlobalId);
        var dispatch = events[5];
        Assert.Equal("Dispatch", dispatch.Name);
        Assert.Equal(4, dispatch.Parent);
        Assert.Equal(2, dispatch.Depth);
        Assert.Equal(new[] { "Frame", "ComputePass" }, dispatch.Path);
        Assert.Equal(2, events[2].ChildCount);
    }

    [Fact]
    public void KeepsCounterColumnsAndEmptyMeansNull()
    {
        var events = EventListCsv.Parse("Queue ID, Parent, Name, Global ID, TOP to EOP Duration (ns)\n0, -1, Draw, 1, 1234\n1, -1, Marker, , \n");
        var draw = events[0].ToJson();
        Assert.Equal(1234d, draw["counters"]!["TOP to EOP Duration (ns)"]!.GetValue<double>());
        Assert.Null(events[1].ToJson()["counters"]!["TOP to EOP Duration (ns)"]);
    }

    [Fact]
    public void QuotedNamesMayContainCommas() =>
        Assert.Equal("A, B", EventListCsv.Parse("Queue ID, Parent, Name, Global ID\n0, -1, \"A, B\", \n")[0].Name);

    [Theory]
    [InlineData("Index, Parent, Name, Global ID\n0, -1, A, \n")]          // header drift
    [InlineData("Queue ID, Parent, Name, Global ID\n1, -1, A, \n")]       // non-sequential index
    [InlineData("Queue ID, Parent, Name, Global ID\n0, 0, A, \n")]        // parent not earlier
    [InlineData("Queue ID, Parent, Name, Global ID\n0, -1, A\n")]         // missing field
    [InlineData("Queue ID, Parent, Name, Global ID\n0, -1, A, x\n")]      // bad global id
    public void FailsClosedOnUnexpectedShape(string csv)
    {
        var ex = Assert.Throws<PixCliException>(() => EventListCsv.Parse(csv));
        Assert.Equal(ErrorCodes.PixtoolUnparseableOutput, ex.Code);
    }
}

public class PixtoolCommandLineTests
{
    [Fact]
    public void QuotesOptionValuesAndPositionals()
    {
        string raw = new PixtoolCommandLine()
            .Command("launch").Positional(@"C:\a b\app.exe")
            .Option("setenv", "A=B")
            .Option("command-line", "--frames 3")
            .Flag("depth")
            .Build();
        Assert.Equal("launch \"C:\\a b\\app.exe\" --setenv=\"A=B\" --command-line=\"--frames 3\" --depth", raw);
    }

    [Theory]
    [InlineData("has\"quote")]
    [InlineData("trailing\\")]
    public void RejectsValuesThatCannotBeQuoted(string value) =>
        Assert.Throws<PixCliException>(() => new PixtoolCommandLine().Positional(value));
}

public class CaptureFileTests
{
    [Theory]
    [InlineData(new byte[] { 0x47, 0x46, 0x58, 0x41, 0, 0, 0, 0 }, CaptureKind.GpuCapture)]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, CaptureKind.Zip)]
    [InlineData(new byte[] { 0x09, 0x92, 0x12, 0x14 }, CaptureKind.LegacyTimingCapture)]
    [InlineData(new byte[] { 1, 2, 3, 4 }, CaptureKind.Unknown)]
    public void ClassifiesByTag(byte[] head, CaptureKind expected) =>
        Assert.Equal(expected, CaptureFile.Classify(head));

    [Fact]
    public void ClassifiesSqlite() =>
        Assert.Equal(CaptureKind.SqliteCapture, CaptureFile.Classify(Encoding.ASCII.GetBytes("SQLite format 3\0")));

    [Fact]
    public void MissingCaptureIsExplicit()
    {
        var ex = Assert.Throws<PixCliException>(() => CaptureFile.Identify(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wpix")));
        Assert.Equal(ErrorCodes.CaptureNotFound, ex.Code);
    }
}

public class PagingTests
{
    [Fact]
    public void ReportsTotalsAndNextCursor()
    {
        var page = new Page(2, 2).Apply(Enumerable.Range(0, 5).ToList(), i => JsonValue.Create(i)!);
        Assert.Equal(5, page["total"]!.GetValue<int>());
        Assert.Equal(2, page["returned"]!.GetValue<int>());
        Assert.Equal("4", page["nextCursor"]!.GetValue<string>());
        Assert.True(page["truncated"]!.GetValue<bool>());
        var last = new Page(4, 2).Apply(Enumerable.Range(0, 5).ToList(), i => JsonValue.Create(i)!);
        Assert.Null(last["nextCursor"]);
    }
}

/// <summary>
/// Oracle tests against the deterministic d3d12 fixture (fixtures/d3d12-fixture/README.md).
/// They run only when the captures exist under .local/fixtures (they are never committed).
/// </summary>
public class FixtureOracleTests
{
    private static string? Fixture(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(dir.FullName, ".local", "fixtures", name);
                return File.Exists(p) ? p : null;
            }
        }
        return null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = Program.Run(args);
        var json = JsonNode.Parse(text)!;
        Assert.True(exit == Program.ExitOk, text);
        return json["data"]!;
    }

    [Fact]
    public void GpuEventsMatchFixtureOracle()
    {
        string? capture = Fixture("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

        var work = Run("gpu.events", "--capture", capture, "--workspace", ws, "--has-global-id", "true", "--limit", "100");
        Assert.Equal(34, work["eventCountAll"]!.GetValue<int>());
        var names = work["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "Signal", "Dispatch", "ResourceBarrier", "ClearRenderTargetView", "ClearDepthStencilView",
                             "DrawInstanced", "ResourceBarrier", "CopyResource", "ResourceBarrier", "Signal", "Present" }, names);

        var passes = Run("gpu.events", "--capture", capture, "--workspace", ws, "--parent", "2", "--limit", "100");
        var passNames = passes["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).Where(n => n.EndsWith("Pass") || n == "PresentCopy");
        Assert.Equal(new[] { "ComputePass", "OffscreenPass", "PresentCopy" }, passNames);
    }

    [Fact]
    public void ExportTargetResolvesDrawAndWritesPng()
    {
        string? capture = Fixture("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.export-target", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal("DrawInstanced", data["event"]!["name"]!.GetValue<string>());
        Assert.Equal("Frame / OffscreenPass", data["event"]!["path"]!.GetValue<string>());
        Assert.Equal(256, data["artifact"]!["width"]!.GetValue<int>());
        Assert.Equal(256, data["artifact"]!["height"]!.GetValue<int>());
    }

    [Fact]
    public void TimingEventsMatchFixtureMarkers()
    {
        string? capture = Fixture("fixture-timing.wpix");
        if (capture == null) return;
        var data = Run("timing.events", "--capture", capture, "--limit", "100");
        var byName = data["events"]!.AsArray().ToDictionary(e => e!["name"]!.GetValue<string>(), e => e!);
        foreach (var cpu in new[] { "CpuFrame", "RecordComputePass", "RecordOffscreenPass", "RecordPresentCopy", "Present" })
        {
            Assert.NotNull(byName[cpu]["cpu"]);
            Assert.Null(byName[cpu]["gpu"]);
        }
        foreach (var gpu in new[] { "Frame", "ComputePass", "OffscreenPass", "PresentCopy" })
        {
            Assert.Null(byName[gpu]["cpu"]);
            Assert.Equal("FixtureDirectQueue", byName[gpu]["gpu"]![0]!["queue"]!.GetValue<string>());
        }
        Assert.Equal(0, byName["CpuFrame"]["cpuLevel"]!.GetValue<long>());
        Assert.Equal(0, byName["Frame"]["gpuLevel"]!.GetValue<long>());
        Assert.Equal(1, byName["OffscreenPass"]["gpuLevel"]!.GetValue<long>());
    }
}
