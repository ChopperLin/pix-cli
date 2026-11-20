using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace PixCli.Tools;

/// <summary>
/// U15 / rule 8: after a PIX host process exits, its own WinPixEngineHost.exe children can outlive it
/// for a few seconds (batch U: still listed right after 5 of 13 L2 replays, gone within ~5 s). The CLI
/// does not return while one is alive: it waits, bounded, for every WinPixEngineHost.exe whose parent
/// process id is the host's and that started after the host (PID-reuse guard), then ends the ones
/// still running. Engines of other processes (another pix-cli, a PIX GUI) are never touched.
/// </summary>
public static class EngineTeardown
{
    public const string EngineImage = "winpixenginehost.exe";

    public sealed record Engine(int Pid, int ParentPid, string Name);

    /// <summary>Waits up to <paramref name="bound"/>; returns the provenance record (always, also when none was found).</summary>
    public static JsonObject WaitForEngines(int? hostPid, DateTime hostStartedUtc, TimeSpan bound)
    {
        var o = new JsonObject { ["boundMs"] = (long)bound.TotalMilliseconds };
        if (hostPid is not int pid)
        {
            o["state"] = "unknown";
            o["reason"] = "the host's process id is unknown";
            return o;
        }
        var sw = Stopwatch.StartNew();
        var found = Children(pid, hostStartedUtc);
        o["engineProcesses"] = found.Count;
        if (found.Count == 0)
        {
            o["state"] = "none_alive";
            return o;
        }
        var alive = found;
        while (alive.Count > 0 && sw.Elapsed < bound)
        {
            Thread.Sleep(100);
            alive = alive.Where(IsAlive).ToList();
        }
        o["waitedMs"] = sw.ElapsedMilliseconds;
        var killed = new JsonArray();
        foreach (var e in alive)
        {
            try
            {
                using var p = Process.GetProcessById(e.Pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(TimeSpan.FromSeconds(5));
                killed.Add(e.Pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        o["state"] = alive.Count == 0 ? "exited_within_bound" : "killed_after_bound";
        o["killed"] = killed;
        o["pids"] = new JsonArray(found.Select(f => (JsonNode)JsonValue.Create(f.Pid)!).ToArray());
        return o;
    }

    private static bool IsAlive(Engine e)
    {
        try
        {
            using var p = Process.GetProcessById(e.Pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>WinPixEngineHost.exe processes whose parent is <paramref name="parentPid"/> and that started at or after the parent.</summary>
    public static List<Engine> Children(int parentPid, DateTime parentStartedUtc)
    {
        var list = new List<Engine>();
        foreach (var (pid, ppid, name) in Snapshot())
        {
            if (ppid != parentPid || !string.Equals(name, EngineImage, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited || p.StartTime.ToUniversalTime() < parentStartedUtc.AddSeconds(-1)) continue;
                list.Add(new Engine(pid, ppid, name));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return list;
    }

    private static List<(int Pid, int ParentPid, string Name)> Snapshot()
    {
        var list = new List<(int, int, string)>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == new IntPtr(-1)) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                list.Add(((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
}
