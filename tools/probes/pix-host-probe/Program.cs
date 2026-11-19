// P2 probe: host the installed PIX headless in this process and exercise the
// Microsoft.PIX.Automation surface without the PIX GUI.
//
// Why a custom bootstrap: on PIX 2505.30, Automation's own hosted path constructs the bare
// Microsoft.PIX.PIX application, whose startup needs WPF resources (settings.xaml via
// resources.xaml) that only the PIXApp subclass merges in InitializeComponent. That path fails
// with ResourceReferenceKeyNotFoundException('BooleanSettingTemplate'). Here we start PIXApp in
// AppMode.Headless ourselves. PIX.Initialize() then sets Automation's PixRuntime.ProcessRuntime,
// and the public Automation API reuses that in-process runtime.
//
// Arguments are always --key value pairs (never exactly one argument): PIX's OnStartup forwards
// a single command-line argument to a running PIX GUI instance through LaunchMonitor.
//
//   pix-host-probe [--pix-dir <dir>] [--list-processes true] [--capture <file.wpix>]
//                  [--max-events <n>] [--timeout-seconds <n>]
//
// Output: one JSON document on stdout with every step, its duration and outcome.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace PixHostProbe;

internal static class Program
{
    private static readonly JsonArray Steps = new();
    private static readonly JsonArray Notifications = new();
    private const int MaxNotifications = 200;

    [STAThread]
    private static int Main(string[] args)
    {
        var report = Report;
        int exitCode = 0;
        try
        {
            // PIX writes exception text to Console.Out; keep protocol stdout exclusive.
            Console.SetOut(Stderr);
            var options = ParseArgs(args);
            string pixDir = options.TryGetValue("pix-dir", out var d) ? Path.GetFullPath(d) : FindLatestPixDir();
            int timeoutSeconds = options.TryGetValue("timeout-seconds", out var t) ? int.Parse(t) : 120;
            StartWatchdog(TimeSpan.FromSeconds(timeoutSeconds * 2 + 30));
            report["pixDir"] = pixDir;
            report["pixFiles"] = DescribePixFiles(pixDir);

            var before = SnapshotPixProcesses();
            report["pixProcessesBefore"] = ToJson(before);

            InstallResolver(pixDir);

            HeadlessPix? host = null;
            Step("startHeadlessPix", () =>
            {
                host = HeadlessPix.Start(pixDir, TimeSpan.FromSeconds(timeoutSeconds));
                string fix = options.TryGetValue("headless-fix", out var hf) ? hf : "detach-layout";
                var fixResult = host.ApplyHeadlessFix(fix, TimeSpan.FromSeconds(timeoutSeconds));
                return new JsonObject
                {
                    ["uiAssembly"] = host.UiAssembly.Location,
                    ["uiAssemblyLoadContext"] = AssemblyLoadContext.GetLoadContext(host.UiAssembly)?.Name,
                    ["launchMonitorIsOwner"] = host.LaunchMonitorIsOwner(),
                    ["stateStorageDirectory"] = host.TryGetStatic("StateStorageDirectory"),
                    ["tempPath"] = host.TryGetStatic("TempPath"),
                    ["headlessFix"] = fixResult,
                };
            });

            if (host != null)
            {
                try
                {
                    AutomationProbe.Run(host, options, timeoutSeconds);
                }
                finally
                {
                    Step("shutdownHeadlessPix", () => host.Shutdown(TimeSpan.FromSeconds(30)));
                }
            }

            // PIX helper processes (e.g. WinPixServices) exit asynchronously after shutdown.
            // Poll up to 20 s; only processes still alive after that count as leftovers.
            var settle = Stopwatch.StartNew();
            List<ProcInfo> after, leftovers;
            do
            {
                Thread.Sleep(500);
                after = SnapshotPixProcesses();
                leftovers = after.Where(p => !before.Any(b => b.Id == p.Id) && !IsComHelper(p)).ToList();
            } while (leftovers.Count > 0 && settle.Elapsed < TimeSpan.FromSeconds(20));
            report["processSettleMs"] = settle.ElapsedMilliseconds;
            // WinPixServices is PIX's out-of-proc COM server. It holds references from this process
            // and exits on its own after this process ends, so only the parent can verify it.
            report["comHelpersAtExit"] = ToJson(after.Where(p => !before.Any(b => b.Id == p.Id) && IsComHelper(p)));
            report["pixProcessesAfter"] = ToJson(after);
            report["leftoverProcesses"] = ToJson(leftovers);
            if (leftovers.Count > 0) exitCode = 3;
        }
        catch (Exception ex)
        {
            report["fatal"] = DescribeException(ex);
            exitCode = 2;
        }

        EmitAndExit(exitCode);
        return exitCode;
    }

    // Captured before PIX starts: PIX may replace Console.Out while it runs and on shutdown.
    private static readonly TextWriter Stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
    private static readonly TextWriter Stderr = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };

    private static readonly JsonObject Report = new() { ["probe"] = "pix-host-probe", ["probeVersion"] = "0.1" };
    private static readonly object EmitLock = new();
    private static string? currentStep;

    // Emits the report exactly once, then terminates the process. PIX leaves background threads
    // (engine pumps, flight recorder), so the process never waits for them.
    private static void EmitAndExit(int exitCode)
    {
        lock (EmitLock)
        {
            JsonArray steps;
            lock (Steps) steps = (JsonArray)Steps.DeepClone();
            Report["steps"] = steps;
            lock (Notifications) Report["notifications"] = Notifications.DeepClone();
            bool allOk = steps.All(s => s!["ok"]!.GetValue<bool>());
            Report["ok"] = exitCode == 0 && allOk;
            Stdout.Write(Report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Stdout.Flush();
            Environment.Exit(exitCode == 0 && !allOk ? 1 : exitCode);
        }
    }

    private static void StartWatchdog(TimeSpan limit)
    {
        var t = new Thread(() =>
        {
            Thread.Sleep(limit);
            Trace($"watchdog: overall limit {limit.TotalSeconds:0}s exceeded during step '{currentStep}'");
            Report["watchdog"] = new JsonObject { ["limitSeconds"] = limit.TotalSeconds, ["hungStep"] = currentStep };
            EmitAndExit(4);
        }) { IsBackground = true, Name = "watchdog" };
        t.Start();
    }

    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    internal static void Trace(string message)
    {
        lock (Stderr) Stderr.WriteLine($"[{Clock.ElapsedMilliseconds,7} ms] {message}");
    }

    internal static void Step(string name, Func<JsonNode?> body)
    {
        Trace("step begin: " + name);
        currentStep = name;
        var sw = Stopwatch.StartNew();
        var step = new JsonObject { ["name"] = name };
        try
        {
            step["result"] = body();
            step["ok"] = true;
        }
        catch (Exception ex)
        {
            step["ok"] = false;
            step["error"] = DescribeException(ex);
            Trace($"step error: {name}: {ex.GetType().Name}: {ex.Message}" + (ex.InnerException != null ? $" <- {ex.InnerException.GetType().Name}: {ex.InnerException.Message}" : ""));
        }
        step["ms"] = sw.ElapsedMilliseconds;
        Trace($"step end: {name} ok={step["ok"]} ({sw.ElapsedMilliseconds} ms)");
        lock (Steps) Steps.Add(step);
        currentStep = null;
    }

    internal static void AddNotification(string text)
    {
        lock (Notifications)
        {
            if (Notifications.Count < MaxNotifications) Notifications.Add(text);
        }
    }

    internal static JsonObject DescribeException(Exception ex)
    {
        var o = new JsonObject
        {
            ["type"] = ex.GetType().FullName,
            ["message"] = ex.Message,
            ["hresult"] = ex.HResult,
            ["stack"] = Truncate(ex.StackTrace, 4000),
        };
        if (ex.InnerException != null) o["inner"] = DescribeException(ex.InnerException);
        return o;
    }

    private static string? Truncate(string? s, int max) => s == null || s.Length <= max ? s : s[..max] + "…";

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        if (args.Length % 2 != 0)
            throw new ArgumentException("Arguments must be --key value pairs (an odd argument count is rejected; a single argument would be forwarded to a running PIX GUI).");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Expected --key at position {i}, got '{args[i]}'.");
            result[args[i][2..]] = args[i + 1];
        }
        return result;
    }

    // Same discovery rule as Microsoft.PIX.Automation.PixRuntime.GetForWindows().
    private static string FindLatestPixDir()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PIX\InstalledVersions")
            ?? throw new InvalidOperationException("No PIX installation registered under HKLM\\SOFTWARE\\Microsoft\\PIX\\InstalledVersions.");
        string? latest = key.GetSubKeyNames().OrderBy(n => n, StringComparer.Ordinal).LastOrDefault()
            ?? throw new InvalidOperationException("PIX InstalledVersions key has no versions.");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft PIX", latest);
    }

    private static JsonObject DescribePixFiles(string pixDir)
    {
        var o = new JsonObject();
        foreach (var f in new[] { "Microsoft.PIX.UI.dll", "Microsoft.PIX.Core.dll", "Microsoft.PIX.Automation.dll", "WinPixEngineHost.exe", "pixtool.exe" })
        {
            string p = Path.Combine(pixDir, f);
            if (!File.Exists(p)) { o[f] = null; continue; }
            var v = FileVersionInfo.GetVersionInfo(p);
            o[f] = new JsonObject { ["fileVersion"] = v.FileVersion, ["productVersion"] = v.ProductVersion, ["comments"] = v.Comments };
        }
        return o;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    private static void InstallResolver(string pixDir)
    {
        SetDllDirectoryW(pixDir);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string candidate = Path.Combine(pixDir, name.Name + ".dll");
            return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
        };
    }

    private record ProcInfo(int Id, string Name);

    private static bool IsComHelper(ProcInfo p) => p.Name.Equals("WinPixServices", StringComparison.OrdinalIgnoreCase);

    private static List<ProcInfo> SnapshotPixProcesses() =>
        Process.GetProcesses()
            .Where(p => p.ProcessName.StartsWith("WinPix", StringComparison.OrdinalIgnoreCase)
                     || p.ProcessName.Equals("pixtool", StringComparison.OrdinalIgnoreCase))
            .Select(p => new ProcInfo(p.Id, p.ProcessName))
            .OrderBy(p => p.Id)
            .ToList();

    private static JsonArray ToJson(IEnumerable<ProcInfo> procs) =>
        new(procs.Select(p => (JsonNode)new JsonObject { ["pid"] = p.Id, ["name"] = p.Name }).ToArray());
}

/// <summary>Starts Microsoft.PIX.PIXApp in AppMode.Headless on a dedicated STA thread.</summary>
internal sealed class HeadlessPix
{
    public Assembly UiAssembly { get; }
    private readonly Type pixType;
    private Application? app;
    private Thread? thread;
    private Exception? startupException;

    private HeadlessPix(Assembly ui)
    {
        UiAssembly = ui;
        pixType = ui.GetType("Microsoft.PIX.PIX", throwOnError: true)!;
    }

    public static HeadlessPix Start(string pixDir, TimeSpan timeout)
    {
        var ui = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(pixDir, "Microsoft.PIX.UI.dll"));
        var host = new HeadlessPix(ui);
        using var started = new ManualResetEventSlim(false);
        host.thread = new Thread(() => host.Run(started)) { Name = "pix-host-probe PIX", IsBackground = true };
        host.thread.SetApartmentState(ApartmentState.STA);
        host.thread.Start();
        if (!started.Wait(timeout))
            throw new TimeoutException($"Headless PIX did not raise Startup within {timeout.TotalSeconds:0}s.");
        if (host.startupException != null)
            throw new InvalidOperationException("Headless PIX startup failed.", host.startupException);
        return host;
    }

    private void Run(ManualResetEventSlim started)
    {
        try
        {
            Program.Trace("PIX thread: setting AppMode.Headless");
            var appModeType = UiAssembly.GetType("Microsoft.PIX.AppMode", throwOnError: true)!;
            pixType.GetProperty("PixAppMode", BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, Enum.Parse(appModeType, "Headless"));

            var appType = UiAssembly.GetType("Microsoft.PIX.PIXApp", throwOnError: true)!;
            Program.Trace("PIX thread: constructing PIXApp");
            app = (Application)Activator.CreateInstance(appType)!;
            Program.Trace("PIX thread: PIXApp constructed");
            pixType.GetProperty("CommandLineArgs")!.SetValue(app, new[] { "HeadlessApi" });

            var optionsType = UiAssembly.GetType("Microsoft.PIX.PixOptions", throwOnError: true)!;
            var optionsInstance = optionsType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
            optionsType.GetProperty("DebugEnginePrompt")?.SetValue(optionsInstance, false);

            app.Startup += (_, _) => { Program.Trace("PIX thread: Startup raised"); started.Set(); };
            Program.Trace("PIX thread: Application.Run");
            int rc = app.Run();
            Program.Trace("PIX thread: Application.Run returned " + rc);
        }
        catch (Exception ex)
        {
            Program.Trace("PIX thread: exception " + ex.GetType().Name + ": " + ex.Message);
            startupException = ex;
            started.Set();
        }
    }

    /// <summary>Runs a function on the PIX dispatcher thread with a hard timeout.</summary>
    public T InvokeOnPix<T>(Func<T> body, TimeSpan timeout)
    {
        var op = app!.Dispatcher.InvokeAsync(body);
        if (op.Wait(timeout) != System.Windows.Threading.DispatcherOperationStatus.Completed)
            throw new TimeoutException($"PIX dispatcher did not complete the call within {timeout.TotalSeconds:0}s (status {op.Status}).");
        return op.Result;
    }

    /// <summary>
    /// PIX's own capture identification (CaptureDocumentIdentity.TryCreateCaptureDocumentIdentity).
    /// Must run before any Automation Open: Automation's GpuCaptureDocument.Open deadlocks when
    /// this step fails (SyncObject is signalled inside a synchronous Dispatcher.Invoke while the
    /// caller still holds its monitor).
    /// </summary>
    public JsonObject PreflightCapture(string path, TimeSpan timeout) => InvokeOnPix(() =>
    {
        var identityType = UiAssembly.GetType("Microsoft.PIX.CaptureDocumentIdentity", throwOnError: true)!;
        var method = identityType.GetMethod("TryCreateCaptureDocumentIdentity", BindingFlags.Public | BindingFlags.Static)!;
        var callArgs = new object?[] { path, false, null, null };
        object hr = method.Invoke(null, callArgs)!;
        bool failed = (bool)hr.GetType().GetProperty("Failed")!.GetValue(hr)!;
        var identity = callArgs[2];
        var result = new JsonObject
        {
            ["hresult"] = hr.ToString(),
            ["failed"] = failed,
        };
        if (identity != null)
        {
            result["fileType"] = identity.GetType().GetProperty("FileType")?.GetValue(identity)?.ToString();
            result["documentFactory"] = identity.GetType().GetProperty("DocumentFactory")?.GetValue(identity)?.GetType().FullName;
        }
        return result;
    }, timeout);

    /// <summary>
    /// Headless PIXApp creates PixMainWindow but never shows it, so its template part
    /// (layoutContentControl) stays null. Any document creation then raises
    /// DocumentManager.ActiveDocumentChanged, LayoutManager applies a docking layout, and
    /// PixMainWindow.RemoveDockingManager throws NullReferenceException.
    ///   detach-layout : unsubscribe LayoutManager from ActiveDocumentChanged (no UI layout work)
    ///   apply-template: call ApplyTemplate() on the hidden main window
    ///   none          : leave PIX as is (reproduces the failure)
    /// </summary>
    public JsonObject ApplyHeadlessFix(string fix, TimeSpan timeout) => InvokeOnPix(() =>
    {
        var result = new JsonObject { ["mode"] = fix };
        var window = app!.MainWindow ?? (Window?)pixType.GetField("mainWindow", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(app);
        result["mainWindowType"] = window?.GetType().FullName;
        result["mainWindowVisible"] = window?.IsVisible;
        switch (fix)
        {
            case "none":
                break;
            case "apply-template":
                if (window == null) throw new InvalidOperationException("No PIX main window to template.");
                result["templateApplied"] = window.ApplyTemplate();
                break;
            case "detach-layout":
            {
                var docManager = pixType.GetProperty("DocumentManager", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)
                    ?? throw new InvalidOperationException("PIX.DocumentManager is null.");
                var evtField = FindField(docManager.GetType(), "ActiveDocumentChanged")
                    ?? throw new InvalidOperationException("DocumentManager.ActiveDocumentChanged backing field not found.");
                var handlers = (Delegate?)evtField.GetValue(docManager);
                int removed = 0;
                var kept = new JsonArray();
                foreach (var h in handlers?.GetInvocationList() ?? Array.Empty<Delegate>())
                {
                    if (h.Target?.GetType().FullName == "Microsoft.PIX.Docking.LayoutManager")
                    {
                        docManager.GetType().GetEvent("ActiveDocumentChanged")!.RemoveEventHandler(docManager, h);
                        removed++;
                    }
                    else kept.Add(h.Target?.GetType().FullName + "." + h.Method.Name);
                }
                if (removed == 0) throw new InvalidOperationException("No LayoutManager handler found on ActiveDocumentChanged.");
                result["removedLayoutHandlers"] = removed;
                result["remainingHandlers"] = kept;
                break;
            }
            default:
                throw new ArgumentException("Unknown --headless-fix: " + fix);
        }
        return result;
    }, timeout);

    private static FieldInfo? FindField(Type? t, string name)
    {
        for (; t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) return f;
        }
        return null;
    }

    public bool? LaunchMonitorIsOwner()
    {
        var lm = pixType.GetProperty("LaunchMonitor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(app);
        return lm?.GetType().GetProperty("IsOwner")?.GetValue(lm) as bool?;
    }

    public string? TryGetStatic(string name)
    {
        try
        {
            var p = pixType.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
            if (p == null) return null;
            return p.GetValue(p.GetMethod!.IsStatic ? null : app)?.ToString();
        }
        catch (Exception ex)
        {
            return "<error: " + ex.Message + ">";
        }
    }

    public JsonNode? Shutdown(TimeSpan timeout)
    {
        if (app == null) return null;
        app.Dispatcher.Invoke(() => app.Shutdown());
        bool joined = thread!.Join(timeout);
        if (!joined) throw new TimeoutException("PIX dispatcher thread did not exit after Shutdown().");
        return new JsonObject { ["threadJoined"] = joined };
    }
}

/// <summary>Everything that touches Microsoft.PIX.Automation types; JIT-compiled only after the resolver is installed.</summary>
internal static class AutomationProbe
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run(HeadlessPix host, Dictionary<string, string> options, int timeoutSeconds)
    {
        var callTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        Microsoft.PIX.Automation.PixRuntime? runtime = null;

        Program.Step("automation.processRuntimeSet", () =>
        {
            var prop = typeof(Microsoft.PIX.Automation.PixRuntime).GetProperty("ProcessRuntime", BindingFlags.NonPublic | BindingFlags.Static);
            var value = prop?.GetValue(null);
            if (value == null) throw new InvalidOperationException("PixRuntime.ProcessRuntime is null; headless PIX did not register itself.");
            return new JsonObject
            {
                ["type"] = value.GetType().FullName,
                ["automationAssemblyLoadContext"] = AssemblyLoadContext.GetLoadContext(typeof(Microsoft.PIX.Automation.PixRuntime).Assembly)?.Name,
            };
        });

        Program.Step("automation.getForWindows", () =>
        {
            runtime = Microsoft.PIX.Automation.PixRuntime.GetForWindows();
            runtime.Notification += (_, e) => Program.AddNotification(e.GetType().Name + ": " + e);
            // PixStoragePath throws NotImplementedException on the in-process (ProcessRuntime) path.
            return new JsonObject { ["runtimeType"] = runtime.GetType().FullName };
        });
        if (runtime == null) return;

        Program.Step("pix.dispatcherPing", () =>
            new JsonObject { ["threadName"] = host.InvokeOnPix(() => Thread.CurrentThread.Name, callTimeout) });

        Program.Step("pix.preflightMissingCapture", () =>
        {
            string missing = Path.Combine(Path.GetTempPath(), "pix-cli-probe-does-not-exist-" + Guid.NewGuid().ToString("N") + ".wpix");
            var r = host.PreflightCapture(missing, callTimeout);
            if (!r["failed"]!.GetValue<bool>()) throw new InvalidOperationException("Preflight unexpectedly succeeded for a missing file.");
            return r;
        });

        if (options.TryGetValue("list-processes", out var lp) && bool.Parse(lp))
        {
            Program.Step("automation.listRunningProcesses", () =>
            {
                using var conn = runtime.OpenConnection<Microsoft.PIX.Automation.PixWindowsConnection>("localhost");
                var procs = conn.ListRunningProcesses(false);
                return new JsonObject
                {
                    ["total"] = procs.Count,
                    ["attachable"] = procs.Count(p => p.CanAttach),
                    ["sample"] = new JsonArray(procs.Where(p => p.CanAttach).Take(10)
                        .Select(p => (JsonNode)new JsonObject { ["exe"] = p.ExeName, ["pid"] = p.ProcessId }).ToArray()),
                };
            });
        }

        if (options.TryGetValue("capture", out var capturePath))
        {
            int maxEvents = options.TryGetValue("max-events", out var me) ? int.Parse(me) : 50;
            // PIX Automation opens a path as an *untitled new capture* (isUntitled = !IsSaved) and
            // deletes that file when the document closes. Never hand PIX the caller's file:
            // open a run-local copy and verify the original is byte-identical afterwards.
            string original = Path.GetFullPath(capturePath);
            string originalHash = Sha256(original);
            string runDir = Path.Combine(Path.GetTempPath(), "pix-cli-probe", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(runDir);
            string copy = Path.Combine(runDir, Path.GetFileName(original));
            File.Copy(original, copy);
            bool admissible = false;
            Program.Step("capture.preflight", () =>
            {
                var r = host.PreflightCapture(copy, callTimeout);
                admissible = !r["failed"]!.GetValue<bool>();
                if (!admissible) throw new InvalidOperationException("PIX rejected the capture: " + r["hresult"]);
                r["original"] = original;
                r["runLocalCopy"] = copy;
                r["sha256"] = originalHash;
                return r;
            });
            try
            {
                if (admissible) CaptureProbe(runtime, copy, maxEvents);
            }
            finally
            {
                Program.Step("capture.originalUntouched", () =>
                {
                    string after = Sha256(original);
                    if (after != originalHash) throw new InvalidOperationException("Original capture changed or vanished.");
                    return new JsonObject
                    {
                        ["sha256"] = after,
                        ["runLocalCopyExistsAfterClose"] = File.Exists(copy),
                    };
                });
                try { Directory.Delete(runDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string Sha256(string path)
    {
        if (!File.Exists(path)) return "<missing>";
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CaptureProbe(Microsoft.PIX.Automation.PixRuntime runtime, string capturePath, int maxEvents)
    {
        Microsoft.PIX.Automation.GpuCaptureDocument? doc = null;
        Program.Step("capture.open", () =>
        {
            doc = runtime.Open<Microsoft.PIX.Automation.GpuCaptureDocument>(capturePath);
            return new JsonObject { ["path"] = capturePath, ["bytes"] = new FileInfo(capturePath).Length };
        });
        if (doc == null) return;
        try
        {
            Program.Step("capture.startAnalysis", () => { doc.StartAnalysis(); return null; });

            Program.Step("capture.eventListCounters", () =>
                new JsonArray(doc.EventListCounters.Select(c => (JsonNode)JsonValue.Create(c.Name)!).ToArray()));

            Program.Step("capture.eventLists", () =>
            {
                var lists = new JsonArray();
                foreach (var list in doc.GpuEventLists)
                {
                    var events = list.Events;
                    lists.Add(new JsonObject
                    {
                        ["eventCount"] = events.Count,
                        ["first"] = new JsonArray(events.Take(maxEvents).Select(e => (JsonNode)new JsonObject
                        {
                            ["id"] = e.Id,
                            ["name"] = e.Name,
                            ["counters"] = new JsonObject(e.Counters.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value?.ToString())))),
                        }).ToArray()),
                    });
                }
                return lists;
            });
        }
        finally
        {
            Program.Step("capture.close", () => { doc.Close(); return null; });
        }
    }
}
