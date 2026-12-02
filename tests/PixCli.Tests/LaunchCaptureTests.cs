using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>acquire.launch-capture (X2 through the PIX API) with the fixture app; skipped when it is not built.</summary>
public class LaunchCaptureFixtureTests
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

    /// <summary>
    /// The fixture oracle (pixtool, first frame) has 34 events. A capture taken later (after a delay or a key
    /// press) has the same 34 plus the queue's Wait on the previous frame's fence at index 1 (Global ID 2).
    /// </summary>
    private static void AssertLaterFrame(JsonNode events)
    {
        Assert.Equal(35, events["eventCountAll"]!.GetValue<int>());
        var e = events["events"]!.AsArray();
        Assert.Equal("Signal", e[0]!["name"]!.GetValue<string>());
        Assert.Equal("Wait", e[1]!["name"]!.GetValue<string>());
        Assert.Equal(2, e[1]!["globalId"]!.GetValue<int>());
    }

    [Fact]
    public void TimedCapturesWaitForTheDelayAndMatchTheOracle()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outDir = Path.Combine(Directory.CreateTempSubdirectory("pix-cli-acq-").FullName, "caps");
        var d = Data("acquire.launch-capture", "--workspace", ws, "--exe", exe, "--setenv", "FIXTURE_SECONDS=30",
            "--delay-seconds", "2", "--interval-seconds", "1", "--captures", "2", "--out-dir", outDir);
        Assert.Equal("timed", d["mode"]!.GetValue<string>());
        var caps = d["captures"]!.AsArray();
        Assert.Equal(2, caps.Count);
        var timeline = d["timeline"]!.AsArray();
        long capturable = timeline.First(t => t!["step"]!.GetValue<string>() == "capturable")!["ms"]!.GetValue<long>();
        long first = caps[0]!["afterLaunchMs"]!.GetValue<long>(), second = caps[1]!["afterLaunchMs"]!.GetValue<long>();
        Assert.True(first >= capturable + 2000, $"first capture at {first} ms, capturable at {capturable} ms");
        Assert.True(second >= first + 1000, $"second capture at {second} ms, first at {first} ms");
        foreach (var c in caps)
        {
            string path = c!["capture"]!["path"]!.GetValue<string>();
            Assert.StartsWith(outDir, path);
            Assert.True(File.Exists(c["screenshot"]!.GetValue<string>()));
            Assert.True(c["pixFileRemoved"]!.GetValue<bool>());
            Assert.False(File.Exists(c["pixFile"]!.GetValue<string>()));
            AssertLaterFrame(Data("gpu.events", "--capture", path, "--workspace", ws, "--limit", "3"));
        }
        Assert.Contains(d["targetTeardown"]!["state"]!.GetValue<string>(), new[] { "exited", "killed" });
        int pid = d["target"]!["pid"]!.GetValue<int>();
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);

    private static bool Focus(IntPtr h)
    {
        uint ft = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero), me = GetCurrentThreadId(), tt = GetWindowThreadProcessId(h, IntPtr.Zero);
        AttachThreadInput(me, ft, true); AttachThreadInput(tt, ft, true);
        BringWindowToTop(h); SetForegroundWindow(h);
        AttachThreadInput(me, ft, false); AttachThreadInput(tt, ft, false);
        return GetForegroundWindow() == h;
    }

    /// <summary>Key mode: an F11 press in the focused fixture window arrives as PIX's NewGpuCaptureFromTarget capture.
    /// Without keyboard focus (a locked or remote session) the test cannot press the key and returns.</summary>
    [Fact]
    public async Task KeyPressDeliversACapture()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string outPath = Path.Combine(Directory.CreateTempSubdirectory("pix-cli-acq-").FullName, "key.wpix");
        var run = Task.Run(() => PixRun.Run(new[] { "acquire.launch-capture", "--workspace", ws, "--exe", exe, "--setenv", "FIXTURE_SECONDS=40",
            "--capture-key", "F11", "--key-wait-seconds", "30", "--out", outPath }));
        Process? app = null;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(20) && (app == null || app.MainWindowHandle == IntPtr.Zero))
        {
            Thread.Sleep(500);
            app = Process.GetProcessesByName("d3d12-fixture").FirstOrDefault();
            app?.Refresh();
        }
        Assert.NotNull(app);
        Thread.Sleep(5000); // PIX's hotkey did not fire when pressed ~1.5 s after the window appeared; at ~6 s it did
        bool focused = Focus(app!.MainWindowHandle);
        if (focused)
        {
            keybd_event(0x7A, 0x57, 0, UIntPtr.Zero);
            Thread.Sleep(400);
            keybd_event(0x7A, 0x57, 2, UIntPtr.Zero);
        }
        var (text, exit) = await run;
        if (!focused) throw new FixtureUnavailableException("Fixture window did not receive keyboard focus.");
        Assert.True(exit == Program.ExitOk, text);
        var d = JsonNode.Parse(text)!["data"]!;
        Assert.Equal("key", d["mode"]!.GetValue<string>());
        Assert.Equal(outPath, Assert.Single(d["captures"]!.AsArray())!["capture"]!["path"]!.GetValue<string>());
        AssertLaterFrame(Data("gpu.events", "--capture", outPath, "--workspace", ws, "--limit", "3"));
    }

    /// <summary>Trigger-file mode: each appearance of the file takes one capture (the file is consumed).</summary>
    [Fact]
    public async Task TriggerFileTakesOneCapturePerAppearance()
    {
        FixtureUnavailableException.RequireInteractiveDesktop();
        string? exe = FixtureExe();
        if (exe == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string dir = Directory.CreateTempSubdirectory("pix-cli-acq-").FullName;
        string trigger = Path.Combine(dir, "go.trigger"), outDir = Path.Combine(dir, "caps");
        var run = Task.Run(() => PixRun.Run(new[] { "acquire.launch-capture", "--workspace", ws, "--exe", exe, "--setenv", "FIXTURE_SECONDS=40",
            "--trigger-file", trigger, "--captures", "2", "--key-wait-seconds", "30", "--out-dir", outDir }));
        await Task.Delay(4000);
        File.WriteAllText(trigger, "");
        var sw = Stopwatch.StartNew();
        while (File.Exists(trigger) && sw.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(100);
        Assert.False(File.Exists(trigger), "the host did not consume the trigger file");
        File.WriteAllText(trigger, "");
        var (text, exit) = await run;
        Assert.True(exit == Program.ExitOk, text);
        var d = JsonNode.Parse(text)!["data"]!;
        Assert.Equal("trigger-file", d["mode"]!.GetValue<string>());
        Assert.Equal(2, d["captures"]!.AsArray().Count);
        Assert.Equal(2, d["timeline"]!.AsArray().Count(t => t!["step"]!.GetValue<string>() == "trigger"));
        Assert.False(File.Exists(trigger));
    }

    [Fact]
    public void TriggerFileThatAlreadyExistsIsRefused()
    {
        string? exe = FixtureExe();
        if (exe == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string dir = Directory.CreateTempSubdirectory("pix-cli-acq-").FullName;
        string trigger = Path.Combine(dir, "go.trigger");
        File.WriteAllText(trigger, "");
        var (text, exit) = PixRun.Run(new[] { "acquire.launch-capture", "--exe", exe, "--trigger-file", trigger, "--out", Path.Combine(dir, "x.wpix") });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("--capture-key", "F13")]
    [InlineData("--capture-key", "G1")]
    [InlineData("--delay-seconds", "-1")]
    public void BadArgumentsAreUsageErrors(string name, string value)
    {
        string? exe = FixtureExe();
        if (exe == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string outPath = Path.Combine(Directory.CreateTempSubdirectory("pix-cli-acq-").FullName, "x.wpix");
        var (text, exit) = PixRun.Run(new[] { "acquire.launch-capture", "--exe", exe, name, value, "--out", outPath });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public void KeyModeTakesNoDelay()
    {
        string? exe = FixtureExe();
        if (exe == null) throw new FixtureUnavailableException("Required fixture executable or host unavailable.");
        string outPath = Path.Combine(Directory.CreateTempSubdirectory("pix-cli-acq-").FullName, "x.wpix");
        var (text, exit) = PixRun.Run(new[] { "acquire.launch-capture", "--exe", exe, "--capture-key", "F11", "--delay-seconds", "5", "--out", outPath });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
