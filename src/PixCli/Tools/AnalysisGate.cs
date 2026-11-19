using PixCli.Contracts;

namespace PixCli.Tools;

/// <summary>
/// The machine-wide "one PIX analysis at a time" lock shared by pix-api-host, pix-l2-host and the
/// pixtool runner (AGENTS.md rule 13): overlapping analyses silently changed results (the counter
/// catalog came back as 22, 3,176 or 3,235 counters). Held by the calling thread for the duration
/// of one bounded run.
/// </summary>
public sealed class AnalysisGate : IDisposable
{
    public const string Name = "pix-cli-pix-analysis";
    private Mutex? mutex;

    public long WaitMs { get; }

    private AnalysisGate(Mutex mutex, long waitMs)
    {
        this.mutex = mutex;
        WaitMs = waitMs;
    }

    public static AnalysisGate Acquire(TimeSpan timeout)
    {
        Mutex m;
        try { m = new Mutex(false, @"Global\" + Name); }
        catch (UnauthorizedAccessException) { m = new Mutex(false, @"Local\" + Name); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool owned;
        try { owned = m.WaitOne(timeout); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            m.Dispose();
            throw new PixCliException(ErrorCodes.ReplayBusy, $"Another PIX analysis held the pix-cli analysis lock for {timeout.TotalSeconds:0}s.",
                PixCliException.RecoveryAction("retry_later", "Another pix-cli replay is running on this machine; retry when it finishes."));
        }
        return new AnalysisGate(m, sw.ElapsedMilliseconds);
    }

    public void Dispose()
    {
        if (mutex == null) return;
        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        mutex.Dispose();
        mutex = null;
    }
}
