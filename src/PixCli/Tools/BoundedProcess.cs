using System.Diagnostics;
using System.Text;

namespace PixCli.Tools;

public sealed record BoundedProcessResult(
    int? ExitCode,
    bool TimedOut,
    long ElapsedMs,
    string StdoutPath,
    string StderrPath,
    long StdoutBytes,
    long StderrBytes,
    bool StdoutTruncated,
    bool StderrTruncated,
    string StdoutHead,
    string StderrHead);

/// <summary>
/// Runs a child process with a hard timeout, kills the whole tree on timeout, and captures
/// stdout/stderr to files (byte-capped) instead of forwarding them to our stdout.
/// </summary>
public static class BoundedProcess
{
    public const long DefaultMaxCaptureBytes = 16L * 1024 * 1024;
    private const int HeadChars = 4096;

    public static BoundedProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string runDirectory,
        string label,
        TimeSpan timeout,
        string? workingDirectory = null,
        long maxCaptureBytes = DefaultMaxCaptureBytes)
    {
        Directory.CreateDirectory(runDirectory);
        string stdoutPath = Path.Combine(runDirectory, label + ".stdout.txt");
        string stderrPath = Path.Combine(runDirectory, label + ".stderr.txt");

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? runDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        process.Start();
        process.StandardInput.Close();

        using var stdoutSink = new CappedSink(stdoutPath, maxCaptureBytes);
        using var stderrSink = new CappedSink(stderrPath, maxCaptureBytes);
        var stdoutTask = stdoutSink.PumpAsync(process.StandardOutput);
        var stderrTask = stderrSink.PumpAsync(process.StandardError);

        bool exited = process.WaitForExit(timeout);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        else
        {
            process.WaitForExit(); // drains async readers
        }
        Task.WaitAll(new[] { stdoutTask, stderrTask }, TimeSpan.FromSeconds(10));
        sw.Stop();

        return new BoundedProcessResult(
            ExitCode: exited ? process.ExitCode : null,
            TimedOut: !exited,
            ElapsedMs: sw.ElapsedMilliseconds,
            StdoutPath: stdoutPath,
            StderrPath: stderrPath,
            StdoutBytes: stdoutSink.TotalBytes,
            StderrBytes: stderrSink.TotalBytes,
            StdoutTruncated: stdoutSink.Truncated,
            StderrTruncated: stderrSink.Truncated,
            StdoutHead: stdoutSink.Head,
            StderrHead: stderrSink.Head);
    }

    private sealed class CappedSink : IDisposable
    {
        private readonly FileStream file;
        private readonly long cap;
        private readonly StringBuilder head = new();

        public long TotalBytes { get; private set; }
        public bool Truncated { get; private set; }
        public string Head => head.ToString();

        public CappedSink(string path, long cap)
        {
            file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            this.cap = cap;
        }

        public async Task PumpAsync(StreamReader reader)
        {
            var buffer = new char[8192];
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                if (head.Length < HeadChars) head.Append(buffer, 0, Math.Min(n, HeadChars - head.Length));
                byte[] bytes = Encoding.UTF8.GetBytes(buffer, 0, n);
                TotalBytes += bytes.Length;
                long room = cap - file.Length;
                if (room <= 0) { Truncated = true; continue; }
                int write = (int)Math.Min(room, bytes.Length);
                if (write < bytes.Length) Truncated = true;
                await file.WriteAsync(bytes.AsMemory(0, write)).ConfigureAwait(false);
            }
            await file.FlushAsync().ConfigureAwait(false);
        }

        public void Dispose() => file.Dispose();
    }
}
