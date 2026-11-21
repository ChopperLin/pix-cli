using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.DeviceConnection;

namespace PixApiHost;

/// <summary>
/// X2 for real applications: launch an executable under PIX GPU capture through the official
/// connection document (LaunchProcess with PIX_APPLICATION_LAUNCH_FLAG_UNDER_GPU_CAPTURE), wait until
/// PIX reports the target as capturable (NotifyGpuCaptureTargetProcessesStatus, reason NONE), then either
/// (timed mode) wait a caller-given delay (a game needs time to load) and take N captures at an interval
/// (TakeGpuCapture), or (key mode) let the person at the target press PIX's capture key and collect the
/// captures PIX delivers through NewGpuCaptureFromTarget. Each capture is copied into the stage directory,
/// PIX's %TEMP% copy is removed, then DetachFromAllProcesses(terminate) and the target's exit is confirmed.
/// pixtool launch + take-capture has neither: it captures the first frames (loading).
/// </summary>
internal static class LaunchCapture
{
    public static unsafe JsonObject Run(JsonObject request)
    {
        string exe = request["exe"]!.GetValue<string>();
        string? workingDirectory = request["workingDirectory"]?.GetValue<string>();
        string? commandLine = request["commandLine"]?.GetValue<string>();
        var env = (request["env"]?.AsArray() ?? new JsonArray())
            .Select(e => Tuple.Create(e!["name"]!.GetValue<string>(), e["value"]!.GetValue<string>())).ToArray();
        uint frames = request["frames"]?.GetValue<uint>() ?? 1;
        int captures = request["captures"]?.GetValue<int>() ?? 1;
        int readyTimeoutMs = request["readyTimeoutMs"]?.GetValue<int>() ?? 120_000;
        int delayMs = request["delayMs"]?.GetValue<int>() ?? 0;
        int intervalMs = request["intervalMs"]?.GetValue<int>() ?? 0;
        string stage = request["stageDirectory"]!.GetValue<string>();
        string? captureKey = request["captureKey"]?.GetValue<string>();
        int keyWaitMs = request["keyWaitMs"]?.GetValue<int>() ?? 600_000;
        string? triggerFile = request["triggerFile"]?.GetValue<string>();
        Directory.CreateDirectory(stage);

        var clock = Stopwatch.StartNew();
        var sink = new LaunchSink(clock);
        var timeline = new JsonArray();
        void Step(string what, JsonNode? detail = null) => timeline.Add(new JsonObject { ["ms"] = clock.ElapsedMilliseconds, ["step"] = what, ["detail"] = detail });
        JsonObject Evidence(JsonArray written, uint pid) => new()
        {
            ["timeline"] = timeline.DeepClone(), ["statuses"] = sink.Statuses(), ["written"] = written.DeepClone(), ["exitCode"] = pid == 0 ? null : ExitCode(pid),
        };

        IPixConnectionDocument? connRef = null;
        uint pidRef = 0;
        JsonArray? writtenRef = null;
        JsonObject Take(int i)
        {
            var cs = Stopwatch.StartNew();
            var cap = PixApiExtensionsDeviceConnection.TakeGpuCaptureResult(connRef!, pidRef, null);
            string pixFile = cap?.GetFilename().ToString() ?? "";
            if (cap == null || pixFile.Length == 0 || !File.Exists(pixFile))
                throw new HostException("acquire.capture_failed", $"TakeGpuCapture returned no capture file for capture {i + 1} of {captures} ('{pixFile}').", Evidence(writtenRef!, pidRef));
            PIX_SCREENSHOT_PNG_DATA png;
            cap.GetScreenshotPngData(&png);
            byte[]? shot = png.Data != null && png.Size > 0 ? new ReadOnlySpan<byte>(png.Data, (int)png.Size).ToArray() : null;
            return Stage(stage, i, pixFile, cap.GetFlags(), shot, clock.ElapsedMilliseconds, cs.ElapsedMilliseconds);
        }

        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        var conn = PixApiExtensions.OpenConnectionDocument<IPixConnectionDocument>(factory, desc, sink, null);
        connRef = conn;
        conn.Connect(null!);
        Step("connected");
        uint pid = 0;
        var result = new JsonObject { ["mode"] = captureKey != null ? "key" : triggerFile != null ? "trigger-file" : "timed" };
        var written = new JsonArray();
        writtenRef = written;
        try
        {
            // Key mode only: options before launch too (no target pid yet), the capture key may be read when the
            // target starts. Not in the other modes: with this call the game hung on a black loading screen twice
            // (trigger-file and key mode), without it the timed capture reached the title screen.
            if (captureKey != null) PixApiExtensionsDeviceConnection.SetGpuCaptureOptions(conn, new PIX_GPU_CAPTURE_OPTIONS
            {
                Delimiter = PIX_GPU_CAPTURE_DELIMITER.PIX_GPU_CAPTURE_DELIMITER_PRESENT,
                FrameCount = frames,
                CaptureKey = captureKey == null ? PIX_GPU_CAPTURE_KEY.PIX_GPU_CAPTURE_KEY_NONE
                    : Enum.Parse<PIX_GPU_CAPTURE_KEY>("PIX_GPU_CAPTURE_KEY_" + captureKey.ToUpperInvariant()),
                TargetProcessId = 0,
            });
            var launch = new Microsoft.PIX.Extension.DeviceConnection.PIX_LAUNCH_PROCESS_DESC
            {
                LaunchMode = PIX_APPLICATION_LAUNCH_MODE.PIX_APPLICATION_LAUNCH_MODE_WIN32_EXECUTABLE,
                LaunchFlags = PIX_APPLICATION_LAUNCH_FLAGS.PIX_APPLICATION_LAUNCH_FLAG_UNDER_GPU_CAPTURE,
            };
            launch.LaunchInfo.Win32.ExecutablePath = exe;
            launch.LaunchInfo.Win32.InitialWorkingDirectory = workingDirectory ?? Path.GetDirectoryName(exe)!;
            launch.LaunchInfo.Win32.CommandLineArguments = commandLine ?? "";
            launch.LaunchInfo.Win32.EnvironmentVariables = env;
            var launched = PixApiExtensionsDeviceConnection.LaunchProcess<IPixLaunchProcessResults>(conn, ref launch);
            pid = launched.GetProcessId();
            pidRef = pid;
            result["target"] = new JsonObject
            {
                ["pid"] = pid,
                ["processName"] = launched.GetProcessName().ToString(),
                ["unsupportedReasonAtLaunch"] = launched.GetUnsupportedReason().ToString().Replace("PIX_PROCESS_UNSUPPORTED_REASON_", ""),
            };
            Step("launched", new JsonObject { ["pid"] = pid });

            PixApiExtensionsDeviceConnection.SetGpuCaptureOptions(conn, new PIX_GPU_CAPTURE_OPTIONS
            {
                Delimiter = PIX_GPU_CAPTURE_DELIMITER.PIX_GPU_CAPTURE_DELIMITER_PRESENT,
                FrameCount = frames,
                CaptureKey = captureKey == null ? PIX_GPU_CAPTURE_KEY.PIX_GPU_CAPTURE_KEY_NONE
                    : Enum.Parse<PIX_GPU_CAPTURE_KEY>("PIX_GPU_CAPTURE_KEY_" + captureKey.ToUpperInvariant()),
                TargetProcessId = pid,
            });
            Step("capture options set", new JsonObject { ["frames"] = frames, ["captureKey"] = captureKey });

            // Ready = PIX reports the target capturable (a D3D12 device exists). Bounded; the target may exit.
            var readySw = Stopwatch.StartNew();
            while (true)
            {
                string? state = sink.LastReason(pid);
                if (state == "NONE") break;
                if (state == "TERMINATED" || Exited(pid))
                    throw new HostException("acquire.target_exited", $"The target exited before PIX reported it capturable (last PIX status: {state ?? "none"}).", Evidence(written, pid));
                if (readySw.ElapsedMilliseconds > readyTimeoutMs)
                    throw new HostException("acquire.target_not_capturable", $"PIX did not report the target capturable within {readyTimeoutMs / 1000} s (last PIX status: {state ?? "none"}; NOT_USING_D3D12 means no D3D12 device yet: the target may use another API, need a switch for D3D12, or wait on a dialog).", Evidence(written, pid));
                Thread.Sleep(100);
            }
            Step("capturable", new JsonObject { ["afterLaunchMs"] = readySw.ElapsedMilliseconds });

            if (captureKey != null)
            {
                // Key mode: the person at the target presses the key; PIX delivers each capture through
                // NewGpuCaptureFromTarget. Bounded by keyWaitMs; the person may also close the target.
                Step("waiting for capture key", new JsonObject { ["key"] = captureKey, ["boundMs"] = keyWaitMs });
                var kw = Stopwatch.StartNew();
                while (sink.KeyCaptureCount < captures)
                {
                    if (Exited(pid)) { Step("target exited while waiting for the key"); break; }
                    if (kw.ElapsedMilliseconds > keyWaitMs) { Step("key wait bound reached"); break; }
                    Thread.Sleep(200);
                }
                Thread.Sleep(500); // a notification racing the exit check
                var got = sink.KeyCaptures();
                for (int i = 0; i < got.Count && i < captures; i++)
                {
                    var k = got[i];
                    if (k.Hr < 0 || k.File.Length == 0 || !File.Exists(k.File))
                        throw new HostException("acquire.capture_failed", $"PIX reported capture {i + 1} with HRESULT 0x{k.Hr:X8} and file '{k.File}'.", Evidence(written, pid));
                    written.Add(Stage(stage, i, k.File, null, k.Png, k.Ms, null));
                    Step("captured", new JsonObject { ["index"] = i, ["bytes"] = written[i]!["bytes"]!.DeepClone() });
                }
                if (written.Count < captures)
                    throw new HostException("acquire.key_not_pressed",
                        $"{written.Count} of {captures} capture(s) arrived before " + (Exited(pid) ? "the target exited." : $"the {keyWaitMs / 1000} s bound."), Evidence(written, pid));
            }
            else if (triggerFile != null)
            {
                // Trigger-file mode: whoever drives the target (an Agent sending input, a script) creates the file
                // at the moment to capture; each appearance takes one capture and the file is deleted. Bounded
                // by keyWaitMs; the target may exit.
                Step("waiting for trigger file", new JsonObject { ["path"] = triggerFile, ["boundMs"] = keyWaitMs });
                var tw = Stopwatch.StartNew();
                while (written.Count < captures)
                {
                    if (File.Exists(triggerFile))
                    {
                        try { File.Delete(triggerFile); } catch (IOException) { }
                        Step("trigger", new JsonObject { ["index"] = written.Count });
                        written.Add(Take(written.Count));
                        Step("captured", new JsonObject { ["index"] = written.Count - 1, ["bytes"] = written[^1]!["bytes"]!.DeepClone() });
                        continue;
                    }
                    if (Exited(pid)) { Step("target exited while waiting for the trigger file"); break; }
                    if (tw.ElapsedMilliseconds > keyWaitMs) { Step("trigger wait bound reached"); break; }
                    Thread.Sleep(100);
                }
                if (written.Count < captures)
                    throw new HostException("acquire.not_triggered",
                        $"{written.Count} of {captures} capture(s) were triggered before " + (Exited(pid) ? "the target exited." : $"the {keyWaitMs / 1000} s bound."), Evidence(written, pid));
            }
            else
            {
                for (int i = 0; i < captures; i++)
                {
                    int wait = i == 0 ? delayMs : intervalMs;
                    if (wait > 0)
                    {
                        Step(i == 0 ? "delay" : "interval", new JsonObject { ["ms"] = wait });
                        var w = Stopwatch.StartNew();
                        while (w.ElapsedMilliseconds < wait)
                        {
                            if (Exited(pid))
                                throw new HostException("acquire.target_exited", $"The target exited while waiting before capture {i + 1} of {captures}.", Evidence(written, pid));
                            Thread.Sleep(Math.Min(200, Math.Max(1, wait - (int)w.ElapsedMilliseconds)));
                        }
                    }
                    Step("take capture", new JsonObject { ["index"] = i });
                    written.Add(Take(i));
                    Step("captured", new JsonObject { ["index"] = i, ["bytes"] = written[i]!["bytes"]!.DeepClone() });
                }
            }
            result["captures"] = written;
        }
        finally
        {
            try { conn.DetachFromAllProcesses(true); Step("detached (terminate)"); }
            catch (Exception ex) { Step("detach failed", ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
            result["targetTeardown"] = pid == 0 ? new JsonObject { ["state"] = "not_launched" } : Teardown(pid);
            try { conn.Disconnect(); } catch (System.Runtime.InteropServices.COMException) { }
        }
        result["statuses"] = sink.Statuses();
        result["timeline"] = timeline;
        result["fatalErrors"] = sink.Fatal();
        return result;
    }

    /// <summary>
    /// Copy PIX's capture into the stage directory and remove PIX's own copy (PIX writes each capture to
    /// %TEMP%; a game capture is GBs) once ours has the same length. That copy was created by this run.
    /// </summary>
    private static JsonObject Stage(string stage, int i, string pixFile, PIX_GPU_CAPTURE_RESULT_FLAGS? flags, byte[]? png, long afterLaunchMs, long? takeMs)
    {
        string dest = Path.Combine(stage, $"capture-{i + 1}.wpix");
        File.Copy(pixFile, dest);
        bool removed = false;
        if (new FileInfo(dest).Length == new FileInfo(pixFile).Length
            && Path.GetFullPath(pixFile).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(pixFile); removed = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        string? shot = null;
        if (png != null)
        {
            shot = Path.Combine(stage, $"capture-{i + 1}.screenshot.png");
            File.WriteAllBytes(shot, png);
        }
        return new JsonObject
        {
            ["index"] = i,
            ["stagedPath"] = dest,
            ["pixFile"] = pixFile,
            ["pixFileRemoved"] = removed,
            ["bytes"] = new FileInfo(dest).Length,
            // Key-mode captures arrive through a notification that carries no result flags.
            ["flags"] = flags?.ToString(),
            ["possiblyTruncated"] = flags?.HasFlag(PIX_GPU_CAPTURE_RESULT_FLAGS.PIX_GPU_CAPTURE_RESULT_FLAG_POSSIBLY_TRUNCATED),
            ["takeMs"] = takeMs,
            ["afterLaunchMs"] = afterLaunchMs,
            ["screenshot"] = shot,
        };
    }

    private static bool Exited(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.HasExited; }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    private static JsonNode? ExitCode(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.HasExited ? p.ExitCode : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Rule 8: the target must be gone when the request returns. Wait for PIX's terminate, then end it.</summary>
    private static JsonObject Teardown(uint pid)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15_000)
        {
            if (Exited(pid)) return new JsonObject { ["state"] = "exited", ["waitMs"] = sw.ElapsedMilliseconds };
            Thread.Sleep(200);
        }
        try
        {
            using var p = Process.GetProcessById((int)pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(10_000);
            return new JsonObject { ["state"] = p.HasExited ? "killed" : "still_running", ["waitMs"] = sw.ElapsedMilliseconds };
        }
        catch (ArgumentException) { return new JsonObject { ["state"] = "exited", ["waitMs"] = sw.ElapsedMilliseconds }; }
    }
}

/// <summary>Records PIX's notifications with their time; read from the request thread.</summary>
internal sealed unsafe class LaunchSink : IPixConnectionNotifications
{
    public sealed record KeyCapture(long Ms, int Hr, string File, byte[]? Png);

    private readonly Stopwatch clock;
    private readonly object gate = new();
    private readonly List<(long Ms, uint Pid, string Name, string Reason)> statuses = new();
    private readonly List<string> fatal = new();
    private readonly List<KeyCapture> keyCaptures = new();

    public LaunchSink(Stopwatch clock) => this.clock = clock;

    public string? LastReason(uint pid)
    {
        lock (gate) return statuses.LastOrDefault(s => s.Pid == pid).Reason;
    }

    public int KeyCaptureCount { get { lock (gate) return keyCaptures.Count; } }

    public List<KeyCapture> KeyCaptures() { lock (gate) return keyCaptures.ToList(); }

    /// <summary>
    /// PIX resends every known process with each notification (a game run: 532 entries, mostly NGX Updater
    /// children); only changes are kept: the first status of each pid and each later change of its reason.
    /// </summary>
    public JsonArray Statuses()
    {
        lock (gate)
        {
            var last = new Dictionary<uint, string>();
            var changes = new JsonArray();
            foreach (var s in statuses)
            {
                if (last.TryGetValue(s.Pid, out var prev) && prev == s.Reason) continue;
                last[s.Pid] = s.Reason;
                changes.Add(new JsonObject { ["ms"] = s.Ms, ["pid"] = s.Pid, ["name"] = s.Name, ["reason"] = s.Reason });
            }
            return changes;
        }
    }

    public JsonArray Fatal()
    {
        lock (gate) return new JsonArray(fatal.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
    }

    public void NotifyGpuCaptureTargetProcessesStatus(uint processCount, PIX_TARGET_PROCESS_STATUS* processStatuses)
    {
        lock (gate)
            for (uint i = 0; i < processCount; i++)
            {
                var s = processStatuses[i];
                statuses.Add((clock.ElapsedMilliseconds, s.ProcessId, s.ProcessName.ToString(), s.UnsupportedReason.ToString().Replace("PIX_PROCESS_UNSUPPORTED_REASON_", "")));
            }
    }

    public void NewGpuCaptureFromTarget(Windows.Win32.Foundation.HRESULT hr, Windows.Win32.Foundation.PCWSTR filename, PIX_SCREENSHOT_PNG_DATA* screenshot)
    {
        byte[]? png = screenshot != null && screenshot->Data != null && screenshot->Size > 0
            ? new ReadOnlySpan<byte>(screenshot->Data, (int)screenshot->Size).ToArray() : null;
        string file = filename.Value == null ? "" : filename.ToString();
        lock (gate) keyCaptures.Add(new KeyCapture(clock.ElapsedMilliseconds, hr.Value, file, png));
    }

    public void FatalError(Windows.Win32.Foundation.HRESULT reason) { lock (gate) fatal.Add($"FatalError 0x{reason.Value:X8} at {clock.ElapsedMilliseconds} ms"); }
    public void DeviceDisconnected(Windows.Win32.Foundation.HRESULT reason) { lock (gate) fatal.Add($"DeviceDisconnected 0x{reason.Value:X8} at {clock.ElapsedMilliseconds} ms"); }
    public void AllTargetProcessesTerminated() { }
    public void DeviceCounterCollectionStarted() { }
    public void DeviceCounterCollectionStopped() { }
    public void DeviceCounterDescriptionsUpdated() { }
    public void NewTimingCaptureError(Windows.Win32.Foundation.HRESULT errorCode, Windows.Win32.Foundation.PCWSTR message) { }
}
