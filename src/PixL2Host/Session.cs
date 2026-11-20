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
    private readonly JsonArray pluginLog = new();
    public JsonObject Steps { get; } = new();

    /// <summary>
    /// Analysis adapter: PIX's adapter LUID as the PIX API lists it (gpu.replay-check adapters[].id).
    /// null = PIX's own choice (the capture's adapter, else the first). Set per request.
    /// </summary>
    public static ulong? AdapterId { get; set; }

    private Session(TimeSpan timeout) => this.timeout = timeout;

    public GpuBaseDocument Document => doc!;

    /// <summary>
    /// The one session of a gpu.l2-batch request (U3): while set, <see cref="Open"/> hands every batch
    /// item this already-open document with its running analysis instead of starting PIX again, and
    /// the item's Dispose leaves it open. Items still re-establish their own scope (resource table,
    /// trace, Global ID) on it; only the open + StartAnalysis is shared.
    /// </summary>
    internal static Session? Shared { get; set; }

    private bool ignoresIncompatibilities;

    /// <param name="startAnalysis">false: open the document only (no replay), for engine requests PIX itself sends without a running analysis.</param>
    public static Session Open(string capture, TimeSpan timeout, bool ignoreIncompatibilities, int analysisLockTimeoutMs, bool startAnalysis = true)
    {
        if (Shared is { } shared)
        {
            if (!startAnalysis)
                throw new HostException("host.usage", "A batch item asked for a session without analysis; batch items run on the batch's running analysis.");
            if (ignoreIncompatibilities != shared.ignoresIncompatibilities)
                throw new HostException("host.usage", "A batch item's ignoreIncompatibilities differs from the batch's.");
            Trace("batch item on the shared session");
            return shared;
        }
        var s = new Session(timeout) { ignoresIncompatibilities = ignoreIncompatibilities };
        try
        {
            // The lock is taken before PIX starts, so L2 hosts never overlap each other or a PIX API analysis.
            s.Timed("analysisLockWaitMs", () => s.AcquireAnalysisGate(analysisLockTimeoutMs));
            s.Timed("startHeadlessMs", s.StartHeadless);
            s.Timed("detachLayoutMs", s.DetachLayout);
            s.Timed("preflightMs", () => s.Preflight(capture));
            s.Timed("openMs", () => s.OpenDocument(capture));
            s.ObserveLog();
            if (startAnalysis && AdapterId != null) s.Timed("selectAdapterMs", () => s.SelectAdapter(AdapterId.Value));
            if (startAnalysis) s.Timed("startAnalysisMs", () => s.StartAnalysis(ignoreIncompatibilities));
            else
            {
                EngineReaper.Requested = true;
                s.Timed("openCompleteMs", s.WaitOpenComplete);
                s.Steps["analysis"] = "not started (no replay)";
            }
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Step trace on stderr (the CLI keeps it in the run directory): the last line names a hung step.</summary>
    internal static void Trace(string message) => Console.Error.WriteLine($"[{Clock.ElapsedMilliseconds,8} ms] {message}");

    private void Timed(string key, Action step)
    {
        Trace("begin " + key);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        step();
        Steps[key] = sw.ElapsedMilliseconds;
        Trace($"end {key} ({sw.ElapsedMilliseconds} ms)");
    }

    /// <summary>Bounded call on PIX's dispatcher, for reads of document state (event data, work collection).</summary>
    public T OnUi<T>(Func<T> f, string what) => Ui(f, what);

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
        Steps["analysisAdapter"] = Ui(() => doc!.AnalysisAdapter == null ? null : new JsonObject
        {
            ["id"] = doc.AnalysisAdapterLuid,
            ["name"] = doc.AnalysisAdapter.AdapterDescription,
            ["chosenBy"] = AdapterId == null ? "pix-default" : "request",
        }, "analysis adapter");
        lock (pluginLog)
            if (pluginLog.Count > 0) Steps["pixLogPluginLines"] = pluginLog.DeepClone();
    }

    /// <summary>
    /// PIX's Output-view lines go to the stderr trace; the GPU-plugin and adapter lines (bounded) are
    /// also kept, since they are PIX's only statement of which plugin the analysis loaded.
    /// </summary>
    private void ObserveLog() => Ui(() =>
    {
        doc!.LoggingService.MessageLogged += (_, e) =>
        {
            string line = e.LineLogged?.TrimEnd() ?? "";
            Trace("pix-log " + line);
            if (line.Length == 0) return;
            if (!line.Contains("plugin", StringComparison.OrdinalIgnoreCase) && !line.Contains("AdapterSelector", StringComparison.Ordinal)
                && !line.Contains("Starting analysis on", StringComparison.Ordinal)) return;
            lock (pluginLog)
                if (pluginLog.Count < 40) pluginLog.Add(line.Length > 400 ? line[..400] : line);
        };
        return true;
    }, "observe log");

    /// <summary>
    /// The GUI's adapter selector: connect the analysis device (PIX then lists its adapters and picks
    /// the capture's), then choose the requested one. StartAnalysis reuses the connection and sends
    /// AnalysisAdapterLuid as PIX_ANALYSIS_PARAMS.Adapter, the id the PIX API lists.
    /// </summary>
    private void SelectAdapter(ulong id)
    {
        var task = Ui(() => doc!.EnsureAnalysisConnectedAsync(doc.AnalysisDevice), "connect analysis device");
        if (!task.Wait(timeout)) throw new HostException("l2.timeout", "PIX did not connect the analysis device in time.");
        if (task.Result.Failed)
            throw new HostException("replay.failed", $"PIX could not connect the analysis device: {task.Result.ErrorCodeName} ({task.Result})",
                new JsonObject { ["hresult"] = $"0x{task.Result.ErrorCode:X8}" });
        var adapters = Ui(() => doc!.AnalysisAdapters.ToList(), "analysis adapters");
        var list = new JsonArray(adapters.Select(a => (JsonNode)new JsonObject { ["id"] = a.Luid, ["name"] = a.AdapterDescription }).ToArray());
        Steps["adapters"] = list;
        var match = adapters.FirstOrDefault(a => unchecked((ulong)a.Luid) == id)
            ?? throw new HostException("adapter.not_found", $"PIX lists no analysis adapter with id {id}.", new JsonObject { ["adapters"] = list.DeepClone() });
        Ui(() => { doc!.SetAnalysisAdapter(match); return true; }, "set analysis adapter");
        long chosen = Ui(() => doc!.AnalysisAdapterLuid, "analysis adapter luid");
        if (unchecked((ulong)chosen) != id) throw new HostException("l2.unexpected_shape", $"PIX kept adapter {chosen} after selecting {id}.");
    }

    /// <summary>Without StartAnalysis nothing else waits for the engine's open request: the GUI's views wait for IsOpenRequestComplete.</summary>
    private void WaitOpenComplete()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!Ui(() => doc!.IsOpenRequestComplete, "open complete"))
        {
            if (sw.Elapsed > timeout) throw new HostException("l2.timeout", "PIX did not complete the capture's open request in time.");
            Thread.Sleep(50);
        }
    }

    public RawEngineRequest Send(PixOpcode op, byte[] blob)
    {
        var req = new RawEngineRequest(doc!, op, blob);
        Trace("request " + op);
        Ui(() => doc!.RequestProcessor.Enqueue(req), op.ToString());
        if (!Wait(req.Task, op.ToString())) throw new HostException("l2.timeout", $"{op} did not complete within {timeout.TotalSeconds:0}s.");
        if (req.Result.Failed)
            throw new HostException("l2.request_failed", $"{op} failed: {req.Result.ErrorCodeName} ({req.Result})",
                new JsonObject { ["opcode"] = op.ToString(), ["hresult"] = $"0x{req.Result.ErrorCode:X8}" });
        return req;
    }

    /// <summary>Like <see cref="Send"/>, but a failed HRESULT is returned to the caller (its response blob may carry PIX's error text).</summary>
    public RawEngineRequest TrySend(PixOpcode op, byte[] blob)
    {
        var req = new RawEngineRequest(doc!, op, blob);
        Trace("request " + op);
        Ui(() => doc!.RequestProcessor.Enqueue(req), op.ToString());
        if (!Wait(req.Task, op.ToString())) throw new HostException("l2.timeout", $"{op} did not complete within {timeout.TotalSeconds:0}s.");
        return req;
    }

    /// <summary>Bounded wait; PIX cancelling the request (observed for the GPU-validation warning group) is its own state.</summary>
    private bool Wait(Task task, string what)
    {
        try { return task.Wait(timeout); }
        catch (AggregateException ex) when (ex.InnerException is TaskCanceledException)
        {
            throw new HostException("l2.request_cancelled", $"PIX cancelled {what} (it may need an analysis mode this host does not start).");
        }
    }

    /// <summary>Runs one of PIX's own (public) request objects on the document's processor and waits for it.</summary>
    public T Run<T>(T req, string what) where T : EngineRequestBase
    {
        Trace("request " + what);
        Ui(() => doc!.RequestProcessor.Enqueue(req), what);
        if (!Wait(req.Task, what)) throw new HostException("l2.timeout", $"{what} did not complete within {timeout.TotalSeconds:0}s.");
        if (req.Result.ErrorCode == unchecked((int)0x80004001))
            throw new HostException("feature.unsupported_by_adapter", $"{what}: PIX or its GPU plugin does not implement this on the analysis adapter (E_NOTIMPL).",
                new JsonObject { ["request"] = what, ["hresult"] = "0x80004001" });
        if (req.Result.Failed)
            throw new HostException("l2.request_failed", $"{what} failed: {req.Result.ErrorCodeName} ({req.Result})",
                new JsonObject { ["request"] = what, ["hresult"] = $"0x{req.Result.ErrorCode:X8}" });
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

    /// <summary>
    /// Optional bounded teardown: close, release the analysis lock, shut PIX down. Every step has its own
    /// short bound, so a PIX hang here can never hold back the response (the process exits right
    /// after writing it and the CLI's job object reaps anything left).
    /// </summary>
    /// <summary>
    /// Off by default: the host writes its response and exits, and process exit releases the
    /// analysis lock (abandoned-mutex waits count as acquired) and ends PIX. Observed on DLSSRR-OFF:
    /// after the SDK-layer warnings request, PIX's own document close and shutdown never finished,
    /// which cost 120 s of bounded waiting per call. request.cleanTeardown = true restores it.
    /// </summary>
    public static bool CleanTeardown { get; set; }

    public void Dispose()
    {
        if (ReferenceEquals(this, Shared)) return; // a batch item: the batch owns the session
        if (!CleanTeardown)
        {
            Trace("teardown left to process exit");
            return;
        }
        var bound = TimeSpan.FromSeconds(Math.Min(60, timeout.TotalSeconds));
        try
        {
            if (doc != null && app != null)
            {
                Trace("begin close");
                var op = app.Dispatcher.InvokeAsync(() => doc.CloseAsync());
                if (op.Wait(bound) == System.Windows.Threading.DispatcherOperationStatus.Completed)
                    Trace(op.Result.Wait(bound) ? "end close" : "close did not finish (abandoned)");
                else Trace("close dispatch did not run (abandoned)");
            }
        }
        catch (Exception ex) { Trace("close failed: " + ex.GetBaseException().Message); }
        doc = null;
        if (analysisGate != null)
        {
            try { analysisGate.ReleaseMutex(); } catch (ApplicationException) { }
            analysisGate.Dispose();
            analysisGate = null;
            Trace("analysis lock released");
        }
        try
        {
            if (app != null)
            {
                Trace("begin shutdown");
                var op = app.Dispatcher.InvokeAsync(() => app.Shutdown());
                bool ran = op.Wait(bound) == System.Windows.Threading.DispatcherOperationStatus.Completed;
                bool joined = ran && (thread?.Join(bound) ?? true);
                Trace(joined ? "end shutdown" : "shutdown did not finish (abandoned; process exit reaps it)");
            }
        }
        catch (Exception ex) { Trace("shutdown failed: " + ex.GetBaseException().Message); }
        app = null;
    }
}
