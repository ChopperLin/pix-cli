using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PixCli.Tools;

/// <summary>
/// A Win32 job object that contains one child process and its descendants. Closing the job
/// kills anything still inside it, so a run never leaks processes it started. Processes that
/// a child activates through COM (e.g. PIX's WinPixServices) are not descendants and stay outside.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    private readonly IntPtr handle;

    public ProcessJob()
    {
        handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject");
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, (uint)size))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject");
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(handle, process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject");
    }

    public int ActiveProcessCount()
    {
        if (!QueryInformationJobObject(handle, JobObjectBasicAccountingInformation, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info,
                (uint)Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject");
        return (int)info.ActiveProcesses;
    }

    /// <summary>Process ids currently in the job.</summary>
    public IReadOnlyList<int> ProcessIds()
    {
        const int max = 256;
        int size = 8 + max * IntPtr.Size;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObjectRaw(handle, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject(ProcessIdList)");
            int count = Marshal.ReadInt32(buffer, 4); // NumberOfProcessIdsInList
            var ids = new List<int>(count);
            for (int i = 0; i < count; i++) ids.Add((int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size));
            return ids;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Waits up to <paramref name="grace"/> for descendants to exit, ignoring conhost.exe (the
    /// console host every console child gets). Returns the names of processes still running.
    /// </summary>
    public IReadOnlyList<string> WaitForDescendants(TimeSpan grace)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var remaining = new List<string>();
            foreach (int id in ProcessIds())
            {
                try
                {
                    using var p = Process.GetProcessById(id);
                    if (!p.HasExited && !p.ProcessName.Equals("conhost", StringComparison.OrdinalIgnoreCase))
                        remaining.Add(p.ProcessName + ":" + id);
                }
                catch (ArgumentException) { }          // already gone
                catch (InvalidOperationException) { }
            }
            if (remaining.Count == 0 || sw.Elapsed >= grace) return remaining;
            Thread.Sleep(100);
        }
    }

    public void Dispose() => CloseHandle(handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryInformationJobObject")]
    private static extern bool QueryInformationJobObjectRaw(IntPtr job, int infoClass, IntPtr info, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
