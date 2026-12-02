using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PixCli.Contracts;

namespace PixCli.Tools;

/// <summary>Start an offline PIX tool on a fresh desktop in this window station. Never activate the desktop.
/// Keep the normal process identity, redirected streams and job containment for timeout and cleanup.</summary>
internal sealed class DesktopProcess : IDisposable
{
    private readonly DesktopHandle desktop;
    public Process Process { get; }
    public StreamReader Stdout { get; }
    public StreamReader Stderr { get; }

    private DesktopProcess(DesktopHandle desktop, Process process, Stream stdout, Stream stderr)
    {
        this.desktop = desktop;
        Process = process;
        Stdout = new StreamReader(stdout, Encoding.UTF8);
        Stderr = new StreamReader(stderr, Encoding.UTF8);
    }

    public static DesktopProcess Start(ProcessStartInfo psi, ProcessJob job)
    {
        string name = "pix-cli-" + Guid.NewGuid().ToString("N");
        var desktop = CreateDesktopW(name, null, IntPtr.Zero, 0, 0x000F01FF, IntPtr.Zero);
        if (desktop.IsInvalid)
        {
            var cause = new Win32Exception();
            desktop.Dispose();
            throw new PixCliException(ErrorCodes.HostDesktopUnavailable, $"Could not create a background desktop: {cause.Message} ({cause.NativeErrorCode}).");
        }

        var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        try
        {
            using var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var handles = new InheritedHandles(stdin.ClientSafePipeHandle, stdout.ClientSafePipeHandle, stderr.ClientSafePipeHandle);
            var startup = new StartupInfoEx
            {
                Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Desktop = name,
                    Flags = 0x101, // STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW, SW_HIDE
                    StdIn = stdin.ClientSafePipeHandle.DangerousGetHandle(), StdOut = stdout.ClientSafePipeHandle.DangerousGetHandle(),
                    StdErr = stderr.ClientSafePipeHandle.DangerousGetHandle() },
                Attributes = handles.List,
            };
            var command = new StringBuilder(Quote(psi.FileName));
            if (psi.Arguments.Length > 0) command.Append(' ').Append(psi.Arguments);
            foreach (string arg in psi.ArgumentList) command.Append(' ').Append(Quote(arg));
            // CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED
            if (!CreateProcessW(psi.FileName, command, IntPtr.Zero, IntPtr.Zero, true, 0x08080004,
                    IntPtr.Zero, psi.WorkingDirectory, ref startup, out var pi))
                throw new Win32Exception();
            using var processHandle = new SafeProcessHandle(pi.Process, true);
            using var thread = new SafeWaitHandle(pi.Thread, true);
            Process? process = null;
            try
            {
                process = Process.GetProcessById(pi.ProcessId);
                job.Assign(process);
                stdout.DisposeLocalCopyOfClientHandle();
                stderr.DisposeLocalCopyOfClientHandle();
                if (ResumeThread(thread) == uint.MaxValue) throw new Win32Exception();
                return new DesktopProcess(desktop, process, stdout, stderr);
            }
            catch
            {
                TerminateProcess(processHandle, 1);
                process?.Dispose();
                throw;
            }
        }
        catch
        {
            stdout.Dispose();
            stderr.Dispose();
            desktop.Dispose();
            throw;
        }
    }

    // Windows argv quoting. pixtool passes its own raw command through unchanged.
    private static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            result.Append('\\', ch == '"' ? 2 * slashes + 1 : slashes).Append(ch);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }

    public void Dispose()
    {
        Stdout.Dispose();
        Stderr.Dispose();
        desktop.Dispose();
    }

    // Restrict inheritance to this run's three pipe ends, including during concurrent launches.
    private sealed class InheritedHandles : IDisposable
    {
        public IntPtr List { get; }
        private readonly IntPtr array;
        public InheritedHandles(params SafePipeHandle[] handles)
        {
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            List = Marshal.AllocHGlobal(size);
            array = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            if (!InitializeProcThreadAttributeList(List, 1, 0, ref size))
            {
                var error = new Win32Exception();
                Marshal.FreeHGlobal(array);
                Marshal.FreeHGlobal(List);
                throw error;
            }
            for (int i = 0; i < handles.Length; i++) Marshal.WriteIntPtr(array, i * IntPtr.Size, handles[i].DangerousGetHandle());
            if (!UpdateProcThreadAttribute(List, 0, (IntPtr)0x20002, array, (IntPtr)(handles.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
            {
                var error = new Win32Exception();
                Dispose();
                throw error;
            }
        }
        public void Dispose()
        {
            DeleteProcThreadAttributeList(List);
            Marshal.FreeHGlobal(array);
            Marshal.FreeHGlobal(List);
        }
    }

    private sealed class DesktopHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private DesktopHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseDesktop(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern DesktopHandle CreateDesktopW(string name, string? device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32")] private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
}
