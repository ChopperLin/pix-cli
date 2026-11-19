using System;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>Engine request with an explicit opcode and blob, the shape of PIX's own private request classes.</summary>
internal sealed class RawEngineRequest : EngineRequest<GpuBaseDocument>
{
    public RawEngineRequest(GpuBaseDocument doc, PixOpcode opcode, byte[] blob) : base(doc, false)
    {
        RequestOpcode = opcode;
        RequestBlob = blob;
    }
}

/// <summary>
/// Headless PIX with one open GPU capture document and a running analysis. Created once per host
/// process (one request per process); every step is bounded and recorded in <see cref="Steps"/>.
/// </summary>
internal sealed class Session : IDisposable
{
    private PIXApp? app;
    private Thread? thread;
    private GpuBaseDocument? doc;
    private Mutex? analysisGate;
    private readonly TimeSpan timeout;
    public JsonObject Steps { get; } = new();

    private Session(TimeSpan timeout) => this.timeout = timeout;

    public GpuBaseDocument Document => doc!;

    public static Session Open(string capture, TimeSpan timeout, bool ignoreIncompatibilities, int analysisLockTimeoutMs)
    {
        var s = new Session(timeout);
        try
        {
            // The lock is taken before PIX starts, so L2 hosts never overlap each other or a PIX API analysis.
            s.Timed("analysisLockWaitMs", () => s.AcquireAnalysisGate(analysisLockTimeoutMs));
            s.Timed("startHeadlessMs", s.StartHeadless);
            s.Timed("detachLayoutMs", s.DetachLayout);
            s.Timed("preflightMs", () => s.Preflight(capture));
            s.Timed("openMs", () => s.OpenDocument(capture));
            s.Timed("startAnalysisMs", () => s.StartAnalysis(ignoreIncompatibilities));
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    private void Timed(string key, Action step)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        step();
        Steps[key] = sw.ElapsedMilliseconds;
    }

    private T Ui<T>(Func<T> f, string what)
    {
        var op = app!.Dispatcher.InvokeAsync(f);
        if (op.Wait(timeout) != System.Windows.Threading.DispatcherOperationStatus.Completed)
            throw new HostException("l2.timeout", $"PIX dispatcher did not complete '{what}' within {timeout.TotalSeconds:0}s.");
        return op.Result;
    }

    private void StartHeadless()
    {
        using var started = new ManualResetEventSlim(false);
        Exception? failure = null;
        thread = new Thread(() =>
        {
            try
            {
                PIX.PixAppMode = AppMode.Headless;
                app = new PIXApp();
                app.CommandLineArgs = new[] { "HeadlessApi" };
                PixOptions.Instance.DebugEnginePrompt = false;
                app.Startup += (_, _) => started.Set();
                app.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
                started.Set();
            }
        }) { Name = "PIX headless", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!started.Wait(timeout)) throw new HostException("l2.timeout", "Headless PIX did not start.");
        if (failure != null) throw new HostException("l2.startup_failed", "Headless PIX failed to start: " + failure.GetBaseException().GetType().Name + ": " + failure.GetBaseException().Message, new JsonObject { ["exception"] = failure.ToString().Length > 4000 ? failure.ToString()[..4000] : failure.ToString() });
        // Not owning the launch monitor (a PIX GUI is open) is harmless: PIX only forwards when it
        // was started with exactly one argument, which this host never is. Recorded, not fatal.
        Steps["launchMonitorOwner"] = Ui(() => app!.LaunchMonitor?.IsOwner, "LaunchMonitor");
    }

    /// <summary>LayoutManager reacts to ActiveDocumentChanged and throws on the never-shown main window (2505.30 and 2610.28).</summary>
    private void DetachLayout() => Ui(() =>
    {
        var dm = app!.DocumentManager;
        var field = typeof(DocumentManager).GetField("ActiveDocumentChanged", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new HostException("l2.unexpected_shape", "DocumentManager.ActiveDocumentChanged backing field not found.");
        int removed = 0;
        foreach (var h in ((Delegate?)field.GetValue(dm))?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            if (h.Target?.GetType().FullName != "Microsoft.PIX.Docking.LayoutManager") continue;
            dm.ActiveDocumentChanged -= (EventHandler<ActiveDocumentChangedEventArgs>)h;
            removed++;
        }
        if (removed != 1) throw new HostException("l2.unexpected_shape", $"Expected one LayoutManager handler, found {removed}.");
        return true;
    }, "detach layout");

    /// <summary>OpenDocument never calls its completion when identity creation fails, so check first.</summary>
    private void Preflight(string capture)
    {
        var hr = Ui(() => CaptureDocumentIdentity.TryCreateCaptureDocumentIdentity(capture, false, false, out _, out _), "preflight");
        if (!hr.Failed) return;
        string code = hr.ErrorCode == HResult.E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE.ErrorCode ? "capture.needs_migration" : "capture.invalid";
        throw new HostException(code, $"PIX cannot open the capture: {hr.ErrorCodeName} ({hr})", new JsonObject { ["hresult"] = $"0x{hr.ErrorCode:X8}" });
    }

    private void OpenDocument(string capture)
    {
        var done = new TaskCompletionSource<(HResult, Document?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            app!.PixMainWindow.OpenDocument(capture, false, (hr, d) => done.TrySetResult((hr, d)));
            return true;
        }, "open");
        if (!done.Task.Wait(timeout)) throw new HostException("l2.timeout", "PIX did not finish opening the capture.");
        var (hr, d) = done.Task.Result;
        if (hr.Failed || d == null)
        {
            string code = hr.ErrorCode == HResult.E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE.ErrorCode ? "capture.needs_migration" : "capture.invalid";
            throw new HostException(code, $"PIX failed to open the capture: {hr.ErrorCodeName} ({hr})");
        }
        doc = d as GpuBaseDocument ?? throw new HostException("capture.wrong_kind", "The capture opened as " + d.GetType().Name + ", not a GPU capture.");
    }

    /// <summary>Same machine-wide gate as pix-api-host: overlapping analyses changed results.</summary>
    private void AcquireAnalysisGate(int lockTimeoutMs)
    {
        Mutex gate;
        try { gate = new Mutex(false, @"Global\pix-cli-pix-analysis"); }
        catch (UnauthorizedAccessException) { gate = new Mutex(false, @"Local\pix-cli-pix-analysis"); }
        bool owned;
        try { owned = gate.WaitOne(lockTimeoutMs); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            gate.Dispose();
            throw new HostException("replay.busy", $"Another PIX analysis held the pix-cli analysis lock for {lockTimeoutMs} ms.");
        }
        analysisGate = gate;
    }

    private void StartAnalysis(bool ignoreIncompatibilities)
    {
        var task = Ui(() => doc!.StartAnalysis(false, ignoreIncompatibilities), "start analysis");
        if (!task.Wait(timeout)) throw new HostException("l2.timeout", "PIX analysis did not start in time.");
        var hr = task.Result;
        if (hr.Failed)
            throw new HostException(ignoreIncompatibilities ? "replay.failed" : "replay.failed_or_incompatible",
                $"PIX analysis did not start: {hr.ErrorCodeName} ({hr})", new JsonObject { ["hresult"] = $"0x{hr.ErrorCode:X8}" });
        Steps["analysisDevice"] = Ui(() => doc!.ActiveAnalysisDevice?.ToString(), "analysis device");
    }

    public RawEngineRequest Send(PixOpcode op, byte[] blob)
    {
        var req = new RawEngineRequest(doc!, op, blob);
        Ui(() => doc!.RequestProcessor.Enqueue(req), op.ToString());
        if (!req.Task.Wait(timeout)) throw new HostException("l2.timeout", $"{op} did not complete within {timeout.TotalSeconds:0}s.");
        if (req.Result.Failed)
            throw new HostException("l2.request_failed", $"{op} failed: {req.Result.ErrorCodeName} ({req.Result})",
                new JsonObject { ["opcode"] = op.ToString(), ["hresult"] = $"0x{req.Result.ErrorCode:X8}" });
        return req;
    }

    /// <summary>Engine resource table: engine id, API object id (ApiRef), type and image description.</summary>
    public PixGpuResourceDesc[] EngineResources()
    {
        var req = Send(PixOpcode.PIX_OP_PREFETCH_ALL_RESOURCES, new BlobBuilder().Append(0).ToBlob());
        var p = new BlobParser(req.ResponseBlob);
        if (!p.ParseStruct<uint>(out uint n)) throw new HostException("l2.unexpected_shape", "Resource table has no count.");
        var arr = new PixGpuResourceDesc[n];
        if (!p.ParseStructArray(arr)) throw new HostException("l2.unexpected_shape", "Resource table did not parse.");
        return arr;
    }

    public void Dispose()
    {
        try
        {
            if (doc != null && app != null)
            {
                var close = Ui(() => doc.CloseAsync(), "close");
                close.Wait(timeout);
            }
        }
        catch (Exception) { }
        doc = null;
        if (analysisGate != null)
        {
            try { analysisGate.ReleaseMutex(); } catch (ApplicationException) { }
            analysisGate.Dispose();
            analysisGate = null;
        }
        try
        {
            if (app != null)
            {
                app.Dispatcher.Invoke(() => app.Shutdown());
                thread?.Join(timeout);
            }
        }
        catch (Exception) { }
        app = null;
    }
}
