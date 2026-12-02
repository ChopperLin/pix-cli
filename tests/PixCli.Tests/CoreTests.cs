using System.Text.Json.Nodes;
using PixCli.Cli;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

public class ArgParserTests
{
    [Fact]
    public void ParsesOperationOptionsFlagsAndPositionals()
    {
        var p = ArgParser.Parse(new[] { "describe", "doctor", "--pix-dir", "C:\\pix", "--timeout-seconds=5", "--pretty" });
        Assert.Equal("describe", p.Operation);
        Assert.Equal(new[] { "doctor" }, p.Positionals);
        Assert.Equal("C:\\pix", p.Get("pix-dir"));
        Assert.Equal("5", p.Get("timeout-seconds"));
        Assert.True(p.HasFlag("pretty"));
    }

    [Theory]
    [InlineData("doctor", "--timeout-seconds")]          // missing value
    [InlineData("doctor", "--pretty=1")]                 // flag with value
    [InlineData("doctor", "--")]                         // empty name
    public void RejectsMalformedArguments(params string[] args)
    {
        var ex = Assert.Throws<PixCliException>(() => ArgParser.Parse(args));
        Assert.Equal(ErrorCodes.UsageInvalidArgument, ex.Code);
    }

    [Fact]
    public void RejectsDuplicateOptions()
    {
        var ex = Assert.Throws<PixCliException>(() => ArgParser.Parse(new[] { "doctor", "--pix-dir", "a", "--pix-dir", "b" }));
        Assert.Equal(ErrorCodes.UsageInvalidArgument, ex.Code);
    }
}

public class EnvelopeTests
{
    [Fact]
    public void SuccessCarriesSchemaAndNullError()
    {
        var json = JsonNode.Parse(Envelope.Success("version", new JsonObject { ["x"] = 1 }, new JsonObject()).Serialize(false))!;
        Assert.Equal(Envelope.Schema, json["schema"]!.GetValue<string>());
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.Null(json["error"]);
    }

    [Fact]
    public void OversizedResultBecomesBoundedFailure()
    {
        var big = new JsonObject { ["blob"] = new string('a', Envelope.MaxStdoutBytes + 10) };
        string text = Envelope.Success("x", big, new JsonObject()).Serialize(false);
        var json = JsonNode.Parse(text)!;
        Assert.False(json["ok"]!.GetValue<bool>());
        Assert.Equal(ErrorCodes.OutputTooLarge, json["error"]!["code"]!.GetValue<string>());
        Assert.True(text.Length < 4096);
    }

    [Fact]
    public void PathsAreNotUnicodeEscaped()
    {
        string text = Envelope.Success("x", new JsonObject { ["p"] = "a`b'c<d>" }, new JsonObject()).Serialize(false);
        Assert.Contains("a`b'c<d>", text);
    }
}

public class AdmissionTests
{
    [Fact]
    public void MatchesOnlyExactBuild()
    {
        Assert.NotNull(AdmittedHosts.Match("1.0.2610.28001", "WinPIX_release_2610.28001"));
        Assert.Null(AdmittedHosts.Match("1.0.2610.28002", "WinPIX_release_2610.28001"));
        Assert.Null(AdmittedHosts.Match("1.0.2610.28001", "WinPIX_preview_2610.28001"));
        Assert.Null(AdmittedHosts.Match("1.0.2610.2800", "WinPIX_release_2610.28001"));
        // Retired build: no longer admitted.
        Assert.Null(AdmittedHosts.Match("1.0.2505.30001", "WinPIX_release_2505.30001"));
    }

    [Fact]
    public void IncompleteInstallIsNotAdmitted()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-test-").FullName;
        try
        {
            var install = PixInstallation.Inspect(dir, "2610.28", "test");
            Assert.Null(install.Admission);
            Assert.All(install.Files, f => Assert.False(f.Present));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExplicitMissingDirFailsClosed()
    {
        var ex = Assert.Throws<PixCliException>(() => PixLocator.ResolveAdmitted("C:\\definitely-not-a-pix-dir-" + Guid.NewGuid().ToString("N")));
        Assert.Equal(ErrorCodes.HostNotInstalled, ex.Code);
    }
}

public class BoundedProcessTests
{
    private static string NewRunDir() => Directory.CreateTempSubdirectory("pix-cli-run-").FullName;

    [Fact]
    public void BackgroundBudgetRejectsInvalidValues()
    {
        Assert.Equal(25, ProcessJob.BackgroundCpuPercent(null));
        Assert.Equal(100, ProcessJob.BackgroundCpuPercent("100"));
        Assert.Throws<PixCliException>(() => ProcessJob.BackgroundCpuPercent("0"));
        Assert.Throws<PixCliException>(() => ProcessJob.BackgroundCpuPercent("101"));
    }

    [Fact]
    public void BackgroundCpuCeilingIsInheritedByTheWorkersChild()
    {
        string dir = NewRunDir();
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string query = Path.Combine(dir, "query.ps1");
        File.WriteAllText(query, """
            Add-Type -Name Job -Namespace Check -MemberDefinition @'
            [System.Runtime.InteropServices.DllImport("kernel32", SetLastError=true)]
            public static extern bool QueryInformationJobObject(System.IntPtr job, int kind, out long data, int length, System.IntPtr returned);
            '@
            [long]$info = 0
            if (![Check.Job]::QueryInformationJobObject([IntPtr]::Zero,15,[ref]$info,8,[IntPtr]::Zero)) { exit 1 }
            "$($info -band 5) $($info -shr 32)"
            """);
        string parent = Path.Combine(dir, "parent.ps1");
        File.WriteAllText(parent, "& (Join-Path $PSHOME powershell.exe) -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot query.ps1)\nexit $LASTEXITCODE");
        var result = BoundedProcess.Run(shell, new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", parent }, dir,
            "budget", TimeSpan.FromSeconds(30), privateDesktop: true);
        Assert.Equal(0, result.ExitCode);
        int budget = ProcessJob.BackgroundCpuPercent(Environment.GetEnvironmentVariable("PIX_CLI_BACKGROUND_CPU_PERCENT"));
        Assert.Equal(budget, result.CpuBudgetPercent);
        Assert.Equal(budget == 100 ? "0 0" : $"5 {100 * budget}", result.StdoutHead.Trim());
    }

    [Fact]
    public void OfflineChildUsesAnInactiveDesktopAndCapturesBothStreams()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        const string script = """
            Add-Type -Name Desktop -Namespace Check -MemberDefinition @'
            [System.Runtime.InteropServices.DllImport("user32")] public static extern System.IntPtr GetThreadDesktop(uint id);
            [System.Runtime.InteropServices.DllImport("kernel32")] public static extern uint GetCurrentThreadId();
            [System.Runtime.InteropServices.DllImport("user32")] public static extern System.IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
            [System.Runtime.InteropServices.DllImport("user32", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern bool GetUserObjectInformation(System.IntPtr obj, int index, System.Text.StringBuilder name, int size, out int needed);
            '@
            function NameOf($h) {
                $buf = New-Object System.Text.StringBuilder 256
                $size = 0
                if (![Check.Desktop]::GetUserObjectInformation($h,2,$buf,512,[ref]$size)) { exit 9 }
                $buf.ToString()
            }
            NameOf ([Check.Desktop]::GetThreadDesktop([Check.Desktop]::GetCurrentThreadId()))
            [Console]::Error.WriteLine((NameOf ([Check.Desktop]::OpenInputDesktop(0,$false,1))))
            """;
        var r = BoundedProcess.Run(shell, new[] { "-NoProfile", "-NonInteractive", "-Command", script }, dir, "desktop",
            TimeSpan.FromSeconds(30), privateDesktop: true);
        Assert.Equal(0, r.ExitCode);
        Assert.StartsWith("pix-cli-", r.StdoutHead.Trim());
        Assert.NotEmpty(r.StderrHead.Trim());
        Assert.NotEqual(r.StderrHead.Trim(), r.StdoutHead.Trim());
    }

    [Fact]
    public void TimeoutKillsTheProcessTree()
    {
        string dir = NewRunDir();
        var r = BoundedProcess.Run("cmd.exe", new[] { "/c", "ping -n 30 127.0.0.1 >nul" }, dir, "sleep", TimeSpan.FromSeconds(1));
        Assert.True(r.TimedOut);
        Assert.Null(r.ExitCode);
        Assert.True(r.ElapsedMs < 20_000);
    }

    [Fact]
    public void CapturesAndCapsOutput()
    {
        string dir = NewRunDir();
        var r = BoundedProcess.Run("cmd.exe", new[] { "/c", "for /l %i in (1,1,200) do @echo line-%i" }, dir, "echo", TimeSpan.FromSeconds(30), maxCaptureBytes: 100);
        Assert.False(r.TimedOut);
        Assert.Equal(0, r.ExitCode);
        Assert.True(r.StdoutTruncated);
        Assert.Equal(100, new FileInfo(r.StdoutPath).Length);
        Assert.True(r.StdoutBytes > 100);
        Assert.StartsWith("line-1", r.StdoutHead);
    }
}

public class ProgramTests
{
    private static (JsonNode Json, int Exit) Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    [Fact]
    public void NoArgumentsReturnsDirectory()
    {
        var (json, exit) = Run();
        Assert.Equal(Program.ExitOk, exit);
        Assert.Equal("capabilities", json["operation"]!.GetValue<string>());
        Assert.True(json["data"]!["total"]!.GetValue<int>() >= 4);
    }

    [Fact]
    public void UnknownOperationIsUsageError()
    {
        var (json, exit) = Run("nope");
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Equal(ErrorCodes.UsageUnknownOperation, json["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void UnknownOptionIsUsageError()
    {
        var (json, exit) = Run("version", "--bogus", "1");
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, json["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void HelpFlagReturnsContract()
    {
        var (json, exit) = Run("doctor", "--help");
        Assert.Equal(Program.ExitOk, exit);
        Assert.NotNull(json["data"]!["parameters"]);
    }

    [Fact]
    public void DescribeNeedsName()
    {
        var (_, exit) = Run("describe");
        Assert.Equal(Program.ExitUsage, exit);
    }
}

public class DoctorTests
{
    [Fact]
    public void MissingCapturePreservesEnvironmentAndHostChecks()
    {
        try { PixLocator.ResolveAdmitted(null); }
        catch (PixCliException ex) { throw new FixtureUnavailableException(ex.Message); }
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "doctor", "--workspace", ws, "--capture", Path.Combine(ws, "missing.wpix") });
        Assert.Equal(Program.ExitOk, exit);
        var data = JsonNode.Parse(text)!["data"]!;
        Assert.False(data["healthy"]!.GetValue<bool>());
        var checks = data["checks"]!.AsArray().ToDictionary(c => c!["name"]!.GetValue<string>(), c => c!);
        Assert.Equal("pass", checks["workspace.writable"]["status"]!.GetValue<string>());
        Assert.Equal("fail", checks["capture.input"]["status"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.CaptureNotFound, checks["capture.input"]["facts"]!["code"]!.GetValue<string>());
        foreach (var host in new[] { "apiHost", "l2Host" })
        {
            Assert.Equal("verified", data[host]!["startup"]!.GetValue<string>());
            Assert.Equal("not_tested", data[host]!["captureVerification"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("save-event-list <filename> [...]        Saves the event list in CSV format", "save-event-list", true)]
    [InlineData("save-event-list-extra <x>", "save-event-list", false)]
    [InlineData("list-counters                           Lists all the available counters", "list-counters", true)]
    public void HelpCommandDetection(string line, string command, bool expected) =>
        Assert.Equal(expected, DoctorOperation.HelpListsCommand("Available commands:\n" + line + "\n", command));

    /// <summary>Real-host check; runs only where the admitted PIX build is installed.</summary>
    [Fact]
    public void DoctorIsHealthyOnAdmittedHost()
    {
        PixInstallation install;
        try { install = PixLocator.Resolve(null); }
        catch (PixCliException ex) { throw new FixtureUnavailableException(ex.Message); } // PIX not installed on this machine
        if (install.Admission == null) throw new FixtureUnavailableException("Selected PIX build is not admitted.");

        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "doctor", "--workspace", ws });
        var json = JsonNode.Parse(text)!;
        Assert.Equal(Program.ExitOk, exit);
        Assert.True(json["data"]!["healthy"]!.GetValue<bool>(), text);
    }
}
