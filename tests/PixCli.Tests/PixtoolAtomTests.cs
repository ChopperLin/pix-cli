using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>G0.4-G0.7 pixtool atoms: log parsing, usage contracts, and fixture oracles.</summary>
public class PixtoolAtomTests
{
    [Fact]
    public void UnderlyingPlaybackFailurePrecedesAnUnavailableTarget()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        string log = Path.Combine(dir, "pixtool.log"), stdout = Path.Combine(dir, "stdout.txt"), stderr = Path.Combine(dir, "stderr.txt");
        File.WriteAllText(log, "Replay failed. Exception message: E_PIX_API_PLAYBACK_FAILED - RecreateD3D12Resources returned 0x8ABC006D");
        File.WriteAllText(stdout, "PIXTOOL12 - Requested resource with specified Global ID does not exist");
        File.WriteAllText(stderr, "");
        var proc = new BoundedProcessResult(12, false, 1, stdout, stderr, 0, 0, false, false, "", "", Array.Empty<string>());
        var invocation = new PixtoolRunner.Invocation(proc, log, Array.Empty<string>());
        var ex = Assert.Throws<PixCliException>(() => PixtoolRunner.EnsureSucceeded(invocation));
        Assert.Equal(ErrorCodes.ReplayFailed, ex.Code);
        Assert.Contains("RecreateD3D12Resources", ex.Details!["playbackError"]!.GetValue<string>());
        Assert.Equal("resource_recreation", ex.Details["playbackStage"]!.GetValue<string>());
        File.WriteAllText(log, "Exception message: E_PIX_API_PLAYBACK_FAILED - playback stopped");
        ex = Assert.Throws<PixCliException>(() => PixtoolRunner.EnsureSucceeded(invocation));
        Assert.Equal("unknown", ex.Details!["playbackStage"]!.GetValue<string>());
        File.WriteAllText(log, "");
        ex = Assert.Throws<PixCliException>(() => PixtoolRunner.EnsureSucceeded(invocation));
        Assert.Equal(ErrorCodes.TargetUnavailable, ex.Code);
    }

    // Verbatim tail of a 2610.28 run-debug-layer log on the d3d12 fixture (RTX 5080, driver 32.0.16.1742).
    private const string DebugLayerLog =
        "  0.9: Getting title warnings\r\n" +
        "  0.9: [LocalAnalysisEngine] Handling PIX_OP_GET_TITLE_WARNINGS\r\n" +
        "  1.0: Replay: device has been removed. (0x-7785fff9: The GPU will not respond to more commands, most likely because some other application submitted invalid commands.\r\n" +
        "\r\n" +
        "The calling application should re-create the device and continue.\r\n" +
        "  1.3: [LocalAnalysisEngine] Finished handling PIX_OP_GET_TITLE_WARNINGS in 407ms\r\n";

    [Fact]
    public void LogFoldsContinuationLinesAndNormalisesHResult()
    {
        var entries = PixtoolLog.Parse(DebugLayerLog);
        Assert.Equal(4, entries.Count);
        var removed = entries[2];
        Assert.Equal(1.0, removed.Seconds);
        Assert.EndsWith("re-create the device and continue.", removed.Text);
        Assert.Equal("0x887A0007", removed.HResult);
        Assert.Equal(new[] { 2 }, entries.Where(PixtoolLog.IsNotable).Select(e => e.Index));
    }

    [Fact]
    public void NotableSummaryIsBounded()
    {
        string log = string.Concat(Enumerable.Range(0, 30).Select(i => $"  {i}.0: Replay: error {i}\n"));
        var summary = PixtoolLog.NotableSummary(PixtoolLog.Parse(log), max: 5);
        Assert.Equal(30, summary["total"]!.GetValue<int>());
        Assert.Equal(5, summary["returned"]!.GetValue<int>());
        Assert.True(summary["truncated"]!.GetValue<bool>());
    }

    // Verbatim head of a 2610.28 --time-cpu --loop --loop-count=3 CSV on the d3d12 fixture.
    private const string MethodTimes =
        "MethodID,Time 0,Time 1,Time 2,Min,Max,Mean,Median\r\n" +
        "ID3D12GraphicsCommandList_Close,0.0075,0.0054,0.0059,0.0054,0.0075,0.0062,0.0059\r\n" +
        "ID3D12GraphicsCommandList_Reset,0.146,0.1296,0.1394,0.1296,0.146,0.1383,0.1394\r\n" +
        "RecreateD3D12Resources,1.0345,1.0,1.1,1.0,1.1,1.0448,1.0345\r\n";

    [Fact]
    public void MethodTimesCsvParsesPlaybackColumns()
    {
        var table = MethodTimesCsv.Parse(MethodTimes);
        Assert.Equal(3, table.Playbacks);
        Assert.Equal(3, table.Rows.Count);
        var reset = table.Rows[1].ToJson();
        Assert.Equal("ID3D12GraphicsCommandList", reset["interface"]!.GetValue<string>());
        Assert.Equal("Reset", reset["api"]!.GetValue<string>());
        Assert.Equal(0.1296, reset["times"]![1]!.GetValue<double>());
        Assert.Equal(0.1383, reset["mean"]!.GetValue<double>());
        Assert.Null(table.Rows[2].ToJson()["interface"]);
        Assert.True(MethodTimesCsv.IsPixName("capture_2026-11-19_16-15-04_MethodTimes.csv", "capture"));
        Assert.False(MethodTimesCsv.IsPixName("other_2026-11-19_16-15-04_MethodTimes.csv", "capture"));
    }

    [Theory]
    [InlineData("Method,Time 0,Min,Max,Mean,Median\nA,1,1,1,1,1\n")]   // header drift
    [InlineData("MethodID,Time 1,Min,Max,Mean,Median\nA,1,1,1,1,1\n")] // playback columns not from 0
    [InlineData("MethodID,Time 0,Min,Max,Mean,Median\nA,1,1,1,1\n")]   // missing field
    [InlineData("MethodID,Time 0,Min,Max,Mean,Median\nA,x,1,1,1,1\n")] // not a number
    [InlineData("")]
    public void MethodTimesCsvFailsClosed(string csv)
    {
        var ex = Assert.Throws<PixCliException>(() => MethodTimesCsv.Parse(csv));
        Assert.Equal(ErrorCodes.PixtoolUnparseableOutput, ex.Code);
    }

    private static (JsonNode Json, int Exit) Invoke(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    private static JsonNode Data(params string[] args)
    {
        var (json, exit) = Invoke(args);
        Assert.True(exit == Program.ExitOk, json.ToJsonString());
        return json["data"]!;
    }

    private static string? Fixture() => FixtureOracleTests.FixturePath("fixture-gpu.wpix");

    [Fact]
    public void RecaptureRefusesExistingOutWithoutOverwrite()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-out-").FullName;
        string existing = Path.Combine(dir, "taken.wpix");
        File.WriteAllText(existing, "keep");
        var (json, exit) = Invoke("gpu.recapture", "--capture", Path.Combine(dir, "missing.wpix"), "--start", "2", "--end", "8", "--out", existing);
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, json["error"]!["code"]!.GetValue<string>());
        Assert.Equal("keep", File.ReadAllText(existing));

        (json, exit) = Invoke("gpu.recapture", "--capture", existing, "--start", "8", "--end", "2", "--out", Path.Combine(dir, "new.wpix"));
        Assert.Equal(Program.ExitUsage, exit);
    }

    [Fact]
    public void ExportCppRefusesNonEmptyOut()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-out-").FullName;
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "keep");
        var (json, exit) = Invoke("gpu.export-cpp", "--capture", Path.Combine(dir, "missing.wpix"), "--out", dir);
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, json["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void DebugLayerReportsVerdictWithoutMessages()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Data("gpu.debug-layer", "--capture", capture, "--workspace", ws);
        Assert.Contains(data["verdict"]!.GetValue<string>(), new[] { "passed", "failed" });
        Assert.True(data["debugLayerPlaybackReached"]!.GetValue<bool>());
        Assert.Equal("unavailable", data["messages"]!["state"]!.GetValue<string>());
        Assert.NotNull(data["total"]);
    }

    [Fact]
    public void RecaptureRegionYieldsCaptureWithRangeWorkItems()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string sha = CaptureFile.Identify(capture).Sha256;
        string outPath = Path.Combine(ws, "region.wpix");

        var data = Data("gpu.recapture", "--capture", capture, "--workspace", ws, "--start", "2", "--end", "8", "--out", outPath);
        Assert.Equal("Dispatch", data["range"]!["start"]!["name"]!.GetValue<string>());
        Assert.Equal("CopyResource", data["range"]!["end"]!["name"]!.GetValue<string>());
        Assert.Equal(7, data["range"]!["workItemsInRange"]!.GetValue<int>());
        Assert.Equal("gpu-capture", data["output"]!["kind"]!.GetValue<string>());
        Assert.Equal(new FileInfo(outPath).Length, data["output"]!["bytes"]!.GetValue<long>());
        Assert.Equal(sha, CaptureFile.Identify(capture).Sha256);
        Assert.Empty(Directory.GetFiles(ws, "*.pix-cli-partial-*"));

        // Oracle: the recaptured work items, minus the Signals PIX adds, are the range in order.
        var events = Data("gpu.events", "--capture", outPath, "--workspace", ws, "--has-global-id", "true", "--limit", "100");
        var names = events["events"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).Where(n => n != "Signal");
        Assert.Equal(new[] { "Dispatch", "ResourceBarrier", "ClearRenderTargetView", "ClearDepthStencilView",
                             "DrawInstanced", "ResourceBarrier", "CopyResource" }, names);

        // An existing --out is refused; an unknown Global ID writes nothing.
        var (json, exit) = Invoke("gpu.recapture", "--capture", capture, "--workspace", ws, "--start", "2", "--end", "8", "--out", outPath);
        Assert.Equal(Program.ExitUsage, exit);
        string missing = Path.Combine(ws, "missing.wpix");
        (json, exit) = Invoke("gpu.recapture", "--capture", capture, "--workspace", ws, "--start", "2", "--end", "99", "--out", missing);
        Assert.Equal(ErrorCodes.EventNotFound, json["error"]!["code"]!.GetValue<string>());
        Assert.False(File.Exists(missing));
    }

    /// <summary>A user-writable copy of the admitted PIX build under .local/pix-writable (never committed).</summary>
    private static string? WritablePix()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(dir.FullName, ".local", "pix-writable", "2610.28");
                return File.Exists(Path.Combine(p, "pixtool.exe")) ? p : null;
            }
        }
        return null;
    }

    [Fact]
    public void ReplayCpuTimingIsExplicitWhenEngineDirectoryIsReadOnly()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (json, exit) = Invoke("gpu.replay-cpu-timing", "--capture", capture, "--workspace", ws);
        if (exit == Program.ExitOk) return; // elevated: the install directory was writable
        Assert.Equal(ErrorCodes.CpuTimingNotWritten, json["error"]!["code"]!.GetValue<string>());
        Assert.NotNull(json["error"]!["details"]!["engineWorkingDirectory"]);
    }

    [Fact]
    public void ReplayCpuTimingReadsMethodTimesWithWritableEngineDirectory()
    {
        string? capture = Fixture();
        string? pix = WritablePix();
        if (capture == null || pix == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Data("gpu.replay-cpu-timing", "--capture", capture, "--workspace", ws, "--pix-dir", pix, "--playbacks", "2", "--limit", "100");
        Assert.Equal(2, data["playbacks"]!.GetValue<int>());
        Assert.Equal("ms", data["unit"]!.GetValue<string>());
        var methods = data["methods"]!.AsArray();
        Assert.Equal(data["methodCountAll"]!.GetValue<int>(), methods.Count);
        var names = methods.Select(m => m!["method"]!.GetValue<string>()).ToHashSet();
        foreach (var expected in new[] { "ID3D12GraphicsCommandList_Dispatch", "ID3D12GraphicsCommandList_DrawInstanced",
                                         "ID3D12GraphicsCommandList_ClearRenderTargetView", "ID3D12GraphicsCommandList_CopyResource",
                                         "ID3D12SharingContract_Present", "RecreateD3D12Resources" })
            Assert.Contains(expected, names);
        Assert.All(methods, m => Assert.Equal(2, m!["times"]!.AsArray().Count));
        Assert.True(data["artifact"]!["movedFromEngineDirectory"]!.GetValue<bool>());
        Assert.Empty(Directory.GetFiles(pix, "capture_*_MethodTimes.csv"));
    }

    [Fact]
    public void ExportCppWritesProjectAndPagesFiles()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outDir = Path.Combine(ws, "cpp");
        var data = Data("gpu.export-cpp", "--capture", capture, "--workspace", ws, "--out", outDir, "--limit", "5");
        Assert.True(data["hasCMakeLists"]!.GetValue<bool>());
        int total = data["total"]!.GetValue<int>();
        Assert.Equal(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Length, total);
        Assert.Equal(5, data["returned"]!.GetValue<int>());
        Assert.True(data["truncated"]!.GetValue<bool>());
        var paths = data["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ToList();
        Assert.Equal(paths.OrderBy(p => p, StringComparer.Ordinal), paths);
        Assert.Equal(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length), data["totalBytes"]!.GetValue<long>());
        Assert.Empty(Directory.GetDirectories(ws, "*.pix-cli-partial-*"));
    }
}
