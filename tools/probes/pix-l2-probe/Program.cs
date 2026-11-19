// L2 feasibility probe, PIX 2610.28. Question: can an external process host PIX headless, open a
// GPU capture through PIX's own document path, start analysis and get a GUI-only fact (pixel
// history) from PIX's engine requests, with clean shutdown?
//
//   pix-l2-probe --pix-dir <dir> --capture <file.wpix> --work <empty dir>
//                --api-object-id <id> --pixels "x,y;x,y" [--timeout-seconds 180]
//
// The capture is copied into --work and PIX only ever sees the copy. Arguments are --key value
// pairs only (PIX forwards a single command-line argument to a running PIX GUI). One JSON report
// on stdout; PIX's own Console.Out output goes to stderr.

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
using System.Threading.Tasks;

namespace PixL2Probe;

internal static class Program
{
    private static readonly TextWriter Stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
    internal static readonly TextWriter Stderr = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
    internal static readonly JsonObject Report = new() { ["probe"] = "pix-l2-probe", ["probeVersion"] = "0.1" };
    internal static readonly JsonArray Steps = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object EmitLock = new();
    internal static string? CurrentStep;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    private static int Main(string[] args)
    {
        Console.SetOut(Stderr);
        try
        {
            if (args.Length % 2 != 0) throw new ArgumentException("Arguments must be --key value pairs.");
            var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i += 2) o[args[i].TrimStart('-')] = args[i + 1];
            string pixDir = Path.GetFullPath(o["pix-dir"]);
            int timeout = o.TryGetValue("timeout-seconds", out var t) ? int.Parse(t) : 180;
            StartWatchdog(TimeSpan.FromSeconds(timeout));

            var files = new JsonObject();
            foreach (var f in new[] { "Microsoft.PIX.UI.dll", "Microsoft.PIX.Core.dll", "WinPixEngineHost.exe" })
            {
                var v = FileVersionInfo.GetVersionInfo(Path.Combine(pixDir, f));
                files[f] = new JsonObject { ["fileVersion"] = v.FileVersion, ["buildTag"] = v.Comments };
            }
            Report["pixFiles"] = files;
            Report["processesBefore"] = PixProcesses();

            string work = Path.GetFullPath(o["work"]);
            Directory.CreateDirectory(work);
            string copy = Path.Combine(work, Path.GetFileName(o["capture"]));
            File.Copy(o["capture"], copy, overwrite: false);
            Report["captureCopy"] = copy;

            SetDllDirectoryW(pixDir);
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                string p = Path.Combine(pixDir, name.Name + ".dll");
                return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
            };

            var pixels = o["pixels"].Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(',')).Select(p => (X: uint.Parse(p[0]), Y: uint.Parse(p[1]))).ToList();
            L2.Run(copy, ulong.Parse(o["api-object-id"]), pixels, TimeSpan.FromSeconds(timeout / 3.0));

            Thread.Sleep(1500);
            Report["processesAfter"] = PixProcesses();
            Report["captureCopyExistsAfterClose"] = File.Exists(copy);
            Emit(0);
        }
        catch (Exception ex)
        {
            Report["fatal"] = Describe(ex);
            Emit(2);
        }
        return 0;
    }

    internal static void Emit(int code)
    {
        lock (EmitLock)
        {
            lock (Steps) Report["steps"] = Steps.DeepClone();
            bool ok = code == 0 && Steps.All(s => s!["ok"]!.GetValue<bool>());
            Report["ok"] = ok;
            Stdout.Write(Report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Stdout.Flush();
            Environment.Exit(ok ? 0 : (code == 0 ? 1 : code));
        }
    }

    private static void StartWatchdog(TimeSpan limit) => new Thread(() =>
    {
        Thread.Sleep(limit);
        Report["watchdog"] = new JsonObject { ["limitSeconds"] = limit.TotalSeconds, ["hungStep"] = CurrentStep };
        Report["processesAtWatchdog"] = PixProcesses();
        Emit(4);
    }) { IsBackground = true }.Start();

    internal static void Trace(string m)
    {
        lock (Stderr) Stderr.WriteLine($"[{Clock.ElapsedMilliseconds,7} ms] {m}");
    }

    internal static T? Step<T>(string name, Func<T> body)
    {
        Trace("step " + name);
        CurrentStep = name;
        var sw = Stopwatch.StartNew();
        var s = new JsonObject { ["name"] = name };
        T? r = default;
        try
        {
            r = body();
            s["ok"] = true;
            if (r is JsonNode n) s["result"] = n.DeepClone();
        }
        catch (Exception ex)
        {
            s["ok"] = false;
            s["error"] = Describe(ex);
            Trace($"  failed: {ex.GetType().Name}: {ex.Message}");
        }
        s["ms"] = sw.ElapsedMilliseconds;
        lock (Steps) Steps.Add(s);
        CurrentStep = null;
        return r;
    }

    internal static JsonObject Describe(Exception ex)
    {
        var o = new JsonObject { ["type"] = ex.GetType().FullName, ["message"] = ex.Message, ["hresult"] = $"0x{ex.HResult:X8}", ["stack"] = ex.StackTrace?.Length > 3000 ? ex.StackTrace[..3000] : ex.StackTrace };
        if (ex.InnerException != null) o["inner"] = Describe(ex.InnerException);
        return o;
    }

    internal static JsonArray PixProcesses() => new(Process.GetProcesses()
        .Where(p => p.ProcessName.StartsWith("WinPix", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("pixtool", StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p.Id).Select(p => (JsonNode)new JsonObject { ["pid"] = p.Id, ["name"] = p.ProcessName }).ToArray());
}
