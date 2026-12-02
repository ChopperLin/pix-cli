using System.Text;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

public class EventListCsvTests
{
    // Verbatim pixtool 2505.30 output for the d3d12 fixture (first rows); 2610.28 parses identically (fixture suite).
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
    [InlineData(new byte[] { 0x6D, 0x44, 0x70, 0x47, 1, 0, 0, 0 }, CaptureKind.DxDump)]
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

public class GpuContainerTests
{
    private static byte[] Header(params (int offset, string tag)[] tags)
    {
        var b = new byte[GpuContainer.HeaderBytes];
        foreach (var (o, t) in tags) Encoding.ASCII.GetBytes(t).CopyTo(b, o);
        return b;
    }

    [Fact]
    public void Recognises2610Layout()
    {
        var c = GpuContainer.Read(Header((0, "GFXA"), (8, "GFXB"), (20, "GFXC")));
        Assert.Equal("GFXA/GFXB/GFXC", c.Layout);
        Assert.Equal("opens", c.ObservedOnPix2610_28);
        Assert.Null(c.LegacyFormatField);
    }

    [Fact]
    public void LegacyLayoutNeedsMigration()
    {
        var b = Header((0, "GFXA"), (8, "GFXB"));
        BitConverter.GetBytes(3u).CopyTo(b, 68);
        var c = GpuContainer.Read(b);
        Assert.Equal("GFXA/GFXB", c.Layout);
        Assert.Equal(3u, c.LegacyFormatField);
        Assert.Equal("needs_migration", c.ObservedOnPix2610_28);
    }

    [Fact]
    public void LogFactReadsDeviceLines()
    {
        string log = "  1.8: Capture device: NVIDIA GeForce RTX 5070 Ti. Driver: 32.00.0016.1742\n  1.8: Analysis device: X\n";
        Assert.Equal("NVIDIA GeForce RTX 5070 Ti. Driver: 32.00.0016.1742", PixtoolRunner.LogFact(log, "Capture device: "));
        Assert.Null(PixtoolRunner.LogFact(log, "Nope: "));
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
    internal static string? FixturePath(string name) => Fixture(name);

    /// <summary>
    /// PIX_CLI_FIXTURES (a directory) wins, so agent worktrees read the main checkout's fixtures by
    /// absolute path; never link .local into a worktree (removing the worktree deletes the target).
    /// </summary>
    private static string? Fixture(string name)
    {
        if (Environment.GetEnvironmentVariable("PIX_CLI_FIXTURES") is { Length: > 0 } root)
        {
            string e = Path.Combine(root, name);
            return File.Exists(e) ? e : throw new FixtureUnavailableException($"Missing fixture: {e}");
        }
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(dir.FullName, ".local", "fixtures", name);
                return File.Exists(p) ? p : throw new FixtureUnavailableException($"Missing fixture: {p}");
            }
        }
        return null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        var json = JsonNode.Parse(text)!;
        Assert.True(exit == Program.ExitOk, text);
        return json["data"]!;
    }

    [Fact]
    public void GpuEventsMatchFixtureOracle()
    {
        string? capture = Fixture("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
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
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.export-target", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal("DrawInstanced", data["event"]!["name"]!.GetValue<string>());
        Assert.Equal("Frame / OffscreenPass", data["event"]!["path"]!.GetValue<string>());
        Assert.Equal(256, data["artifact"]!["width"]!.GetValue<int>());
        Assert.Equal(256, data["artifact"]!["height"]!.GetValue<int>());
    }

    [Fact]
    public void LegacyCaptureNeedsMigrationThenMatchesOracle()
    {
        // The same fixture captured with PIX 2505.30 (GFXB layout). 2610.28 refuses it until migrated.
        string? legacy = Fixture(Path.Combine("pix-2505.30", "fixture-gpu.wpix"));
        if (legacy == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string sha = CaptureFile.Identify(legacy).Sha256;

        var (text, _) = PixRun.Run(new[] { "gpu.events", "--capture", legacy, "--workspace", ws });
        Assert.Equal(ErrorCodes.CaptureNeedsMigration, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());

        string upgraded = Path.Combine(ws, "upgraded.wpix");
        var up = Run("capture.upgrade", "--capture", legacy, "--workspace", ws, "--out", upgraded);
        Assert.Equal("GFXA/GFXB/GFXC", up["output"]!["gpuContainer"]!["layout"]!.GetValue<string>());
        Assert.Equal(sha, CaptureFile.Identify(legacy).Sha256);

        var work = Run("gpu.events", "--capture", upgraded, "--workspace", ws, "--has-global-id", "true", "--limit", "100");
        Assert.Equal(34, work["eventCountAll"]!.GetValue<int>());
        Assert.Equal(11, work["total"]!.GetValue<int>());
    }

    [Fact]
    public void TimingEventsMatchFixtureMarkers()
    {
        string? capture = Fixture("fixture-timing.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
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
