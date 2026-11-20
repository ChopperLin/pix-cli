using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PixL2Host;

/// <summary>
/// Ends this host's own PIX helper processes after the response file is written. Needed for
/// sessions that open a capture without starting an analysis: a dxdiag.exe that PIX starts under the
/// host keeps the inherited stdio pipes open for ~15 s after the host exits (observed on 2610.28),
/// and the CLI's bounded runner waits for those pipes. Only descendants of this process named
/// WinPixEngineHost.exe or dxdiag.exe are touched, and only ones started after this host (PID-reuse guard).
/// Holds no PIX types, so Program can call it on every path.
/// </summary>
internal static class EngineReaper
{
    /// <summary>PIX helpers seen outliving a no-analysis host: the document's engine and the dxdiag PIX starts for system information.</summary>
    private static readonly string[] Names = { "winpixenginehost.exe", "dxdiag.exe" };

    public static bool Requested { get; set; }

    public static int ReapChildren()
    {
        if (!Requested) return 0;
        var self = Process.GetCurrentProcess();
        DateTime started = self.StartTime;
        var parents = new Dictionary<int, int>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == new IntPtr(-1)) return 0;
        var names = new Dictionary<int, string>();
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
            {
                parents[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
                names[(int)e.th32ProcessID] = e.szExeFile;
            }
        }
        finally { CloseHandle(snap); }

        int killed = 0;
        foreach (var (pid, parent) in parents)
        {
            if (!IsDescendant(pid, self.Id, parents)) continue;
            if (Array.IndexOf(Names, names[pid].ToLowerInvariant()) < 0)
            {
                Console.Error.WriteLine($"[reaper] left descendant {pid} {names[pid]} (not a PIX helper)");
                continue;
            }
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.StartTime < started) continue;
                p.Kill(entireProcessTree: true);
                killed++;
                Console.Error.WriteLine($"[reaper] ended {names[pid]} {pid} (descendant of this host; no analysis was running)");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return killed;
    }

    private static bool IsDescendant(int pid, int root, Dictionary<int, int> parents)
    {
        for (int i = 0, cur = pid; i < 16 && parents.TryGetValue(cur, out int parent); i++, cur = parent)
        {
            if (parent == root) return true;
            if (parent == cur || parent == 0) return false;
        }
        return false;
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
