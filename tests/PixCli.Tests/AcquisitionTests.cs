using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>X1 / X2 / X4 with the fixture app (.local/build/d3d12-fixture); skipped when it is not built.</summary>
public class AcquisitionFixtureTests
{
    private static string? FixtureExe()
    {
        if (Environment.GetEnvironmentVariable("PIX_CLI_FIXTURE_EXE") is { Length: > 0 } env) return File.Exists(env) ? env : null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(dir.FullName, ".local", "build", "d3d12-fixture", "Release", "d3d12-fixture.exe");
                return File.Exists(p) ? p : null;
            }
        return null;
    }

    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void ProcessListShowsTheRunningFixture()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.Environment["FIXTURE_SECONDS"] = "20";
        // The fixture renders for up to 20 s: hold the machine-wide analysis lock so it never runs
        // under another run's replay. Unlocked, its GPU work landed in a concurrent counter
        // collection (NVIDIA "CTAs Completed" read 1 at a Signal; see survey, batch O).
        using var gate = AnalysisGate.Acquire(TimeSpan.FromMinutes(15));
        using var app = Process.Start(psi)!;
        try
        {
            Thread.Sleep(2000);
            string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
            var d = Data("acquire.processes", "--workspace", ws, "--pid", app.Id.ToString());
            var p = Assert.Single(d["processes"]!["items"]!.AsArray())!;
            Assert.Equal("d3d12-fixture.exe", p["exe"]!.GetValue<string>());
            Assert.Equal("PIX_APPLICATION_UNSUPPORTED_REASON_NONE", p["unsupportedReason"]!.GetValue<string>());
        }
        finally
        {
            try { app.Kill(); app.WaitForExit(10_000); } catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public void LaunchAndCaptureMatchesFixtureOracle()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outDir = Directory.CreateTempSubdirectory("pix-cli-acq-").FullName;
        string out1 = Path.Combine(outDir, "one.wpix");
        var d = Data("acquire.gpu-capture", "--workspace", ws, "--exe", exe, "--setenv", "FIXTURE_SECONDS=30", "--out", out1);
        Assert.Equal(out1, Assert.Single(d["captures"]!.AsArray())!["path"]!.GetValue<string>());
        var events = Data("gpu.events", "--capture", out1, "--workspace", ws, "--limit", "1");
        Assert.Equal(34, events["eventCountAll"]!.GetValue<int>());

        // X4: several captures through PIX's save-all-captures.
        var many = Data("acquire.gpu-capture", "--workspace", ws, "--exe", exe, "--setenv", "FIXTURE_SECONDS=30", "--captures", "2", "--out-dir", Path.Combine(outDir, "many"));
        Assert.Equal(2, many["captures"]!.AsArray().Count);

        // Never overwrites.
        var (text, exit) = PixRun.Run(new[] { "acquire.gpu-capture", "--workspace", ws, "--exe", exe, "--out", out1 });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}

/// <summary>O1 on this machine: metrics and catalog are facts of the local device; sampling is reported, never faked.</summary>
public class SystemMonitorTests
{
    [Fact]
    public void MetricsAndCatalogAreReported()
    {
        if (ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        try { PixCli.Host.PixLocator.ResolveAdmitted(null); } catch (PixCliException ex) { throw new FixtureUnavailableException(ex.Message); }
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "system.monitor", "--workspace", ws, "--sample-ms", "200", "--limit", "500" });
        Assert.True(exit == Program.ExitOk, text);
        var d = JsonNode.Parse(text)!["data"]!;
        var info = d["metrics"]!["info"]!.AsArray().ToDictionary(x => x!["name"]!.GetValue<string>(), x => x!["value"]!.GetValue<string>());
        Assert.StartsWith("1.0.261028001", info["PIX Version"]);
        Assert.True(d["metrics"]!["gpus"]!.AsArray().Count >= 1);
        Assert.True(d["catalog"]!["counterTotal"]!.GetValue<int>() > 0);
        Assert.Contains(d["catalog"]!["counters"]!["items"]!.AsArray(), c => c!["displayName"]!.GetValue<string>() == "Frames per second");
        var sampling = d["sampling"]!;
        Assert.NotNull(sampling["start"]);
        if (sampling["start"]!.GetValue<string>() == "ok" && sampling["getCounterData"]!.GetValue<string>().Contains("0x80004001"))
            Assert.StartsWith("unavailable:", sampling["state"]!.GetValue<string>());
    }
}
