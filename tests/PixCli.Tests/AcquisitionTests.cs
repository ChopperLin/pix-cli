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
        var (text, exit) = Program.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    [Fact]
    public void ProcessListShowsTheRunningFixture()
    {
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) return;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.Environment["FIXTURE_SECONDS"] = "20";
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
            try { app.Kill(); } catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public void LaunchAndCaptureMatchesFixtureOracle()
    {
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) return;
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
        var (text, exit) = Program.Run(new[] { "acquire.gpu-capture", "--workspace", ws, "--exe", exe, "--out", out1 });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
