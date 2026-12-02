using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Windows.Win32.Foundation;

namespace PixApiHost;

/// <summary>
/// Collects analysis notifications. PIX calls these on its own (non-COM-initialised) threads,
/// so the sink only appends under a lock.
/// </summary>
[ComVisible(true)]
internal sealed class AnalysisSink : IPixGpuCaptureAnalysisNotifications
{
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    public List<(long Ms, string Text)> Status { get; } = new();
    public List<string> Incompatibilities { get; } = new();
    public float LastProgress { get; private set; } = -1;

    public void OnStatus(PCWSTR status)
    {
        string s = status.ToString();
        lock (gate) { if (Status.Count < 200) Status.Add((clock.ElapsedMilliseconds, s)); }
    }

    public void OnProgress(float progress)
    {
        lock (gate) LastProgress = progress;
    }

    public void OnIncompatibleDevice(PCWSTR message)
    {
        string s = message.ToString();
        lock (gate) Incompatibilities.Add(s);
    }

    public JsonObject ToJson()
    {
        lock (gate)
        {
            return new JsonObject
            {
                ["incompatibleDevice"] = new JsonArray(Incompatibilities.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                ["lastProgress"] = LastProgress < 0 ? null : LastProgress,
                ["status"] = new JsonArray(Status.TakeLast(40).Select(s => (JsonNode)new JsonObject { ["ms"] = s.Ms, ["text"] = s.Text }).ToArray()),
            };
        }
    }
}

/// <summary>
/// Replay (analysis) session over one capture document: local connection, adapter choice,
/// StartAnalysis with PIX's own incompatibility notifications, always stopped and disconnected.
/// Sessions are serialized machine-wide through a named mutex held from Start to Dispose:
/// overlapping analyses on 2610.28 silently changed results (the counter catalog came back with
/// only the 22 D3D counters, or with 59 extra NVIDIA metrics and different ids, instead of 3,176).
/// </summary>
internal sealed class AnalysisSession : IDisposable
{
    public static readonly Dictionary<string, PIX_ANALYSIS_FLAGS> FlagNames = new(StringComparer.Ordinal)
    {
        ["ignore-incompatibilities"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES,
        ["disable-gpu-plugins"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_DISABLE_GPU_PLUGINS,
        ["recreate-at-gpuva"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_ENABLE_RECREATE_AT_GPUVA,
        ["replay-argument-buffers"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_USE_REPLAY_ARGUMENT_BUFFERS,
        ["single-command-queue"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_USE_SINGLE_COMMAND_QUEUE,
        ["disable-app-driver-state"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_DISABLE_APPLICATION_SPECIFIC_DRIVER_STATE,
        ["debug-layer"] = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_ENABLE_DEBUG_LAYER,
    };

    public IPixGpuCaptureAnalysis Analysis { get; }
    public AnalysisSink Sink { get; } = new();
    public JsonObject Report { get; } = new();
    private bool connected, started;
    private Mutex? gate;

    /// <summary>Machine-wide name; falls back to the session namespace if Global\ is denied.</summary>
    private static Mutex OpenGate()
    {
        try { return new Mutex(false, @"Global\pix-cli-pix-analysis"); }
        catch (UnauthorizedAccessException) { return new Mutex(false, @"Local\pix-cli-pix-analysis"); }
    }

    private AnalysisSession(IPixGpuCaptureAnalysis analysis) => Analysis = analysis;

    /// <summary>Connects locally and starts analysis. Throws HostException with the full report on failure.</summary>
    public static unsafe AnalysisSession Start(IPixGpuCaptureDocument doc, JsonObject request)
    {
        var s = new AnalysisSession(PixApiExtensionsGpuCapture.GetAnalysis(doc));
        var sw = Stopwatch.StartNew();
        int lockTimeoutMs = request["analysisLockTimeoutMs"]?.GetValue<int>() ?? 15 * 60 * 1000;
        var gate = OpenGate();
        bool owned;
        try { owned = gate.WaitOne(lockTimeoutMs); }
        catch (AbandonedMutexException) { owned = true; s.Report["analysisLockAbandoned"] = true; }
        s.Report["analysisLockWaitMs"] = sw.ElapsedMilliseconds;
        if (!owned)
        {
            gate.Dispose();
            throw new HostException("replay.busy", $"Another PIX analysis held the pix-cli analysis lock for {lockTimeoutMs} ms.", s.Report);
        }
        s.gate = gate;
        sw.Restart();
        string stage = "connect";
        try
        {
            var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
            PixApiExtensionsGpuCaptureAnalysis.Connect(s.Analysis, desc, null!);
            s.connected = true;
            s.Report["connectMs"] = sw.ElapsedMilliseconds;

            stage = "enumerateAdapters";
            var adapters = PixApiExtensionsGpuCaptureAnalysis.GetAdapters(s.Analysis);
            var list = new JsonArray();
            for (ulong i = 0; i < adapters.GetCount(); i++)
            {
                PIX_ADAPTER a;
                adapters.GetAdapter(i, &a);
                list.Add(new JsonObject { ["id"] = a.Id, ["name"] = a.Name.ToString() });
            }
            s.Report["adapters"] = list;

            ulong adapter = request["adapterId"]?.GetValue<ulong>() ?? 0; // 0 = PIX_ADAPTER_ID_DEFAULT
            var flags = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_NONE;
            var flagNames = new JsonArray();
            foreach (var f in request["flags"]?.AsArray() ?? new JsonArray())
            {
                string name = f!.GetValue<string>();
                if (!FlagNames.TryGetValue(name, out var v)) throw new HostException("host.usage", $"Unknown analysis flag '{name}'.");
                flags |= v;
                flagNames.Add(name);
            }
            s.Report["adapterId"] = adapter;
            s.Report["flags"] = flagNames;

            stage = "startAnalysis";
            sw.Restart();
            var parameters = new PIX_ANALYSIS_PARAMS { Adapter = adapter, Flags = flags };
            try
            {
                PixApiExtensionsGpuCaptureAnalysis.StartAnalysis(s.Analysis, parameters, s.Sink, null!);
                s.started = true;
            }
            finally
            {
                s.Report["startAnalysisMs"] = sw.ElapsedMilliseconds;
                s.Report["notifications"] = s.Sink.ToJson();
            }
            stage = "setPowerState";
            ApplyPowerState(s, request);
            return s;
        }
        // COM interop projects E_NOTIMPL as NotImplementedException. Keep the SDK's
        // notifications and HRESULT for that failure just as for a COMException.
        catch (Exception ex) when (ex is COMException or NotImplementedException)
        {
            s.Report["stage"] = stage;
            s.Report["hresult"] = $"0x{ex.HResult:X8}";
            s.Report["notifications"] = s.Sink.ToJson();
            s.Dispose();
            string code = (uint)ex.HResult switch
            {
                0x8ABC006F => "replay.incompatible_device",
                0x887A0005 or 0x887A0006 or 0x887A0007 => "replay.device_removed",
                _ => "replay.failed",
            };
            throw new HostException(code, $"PIX analysis failed at {stage} (0x{ex.HResult:X8}): {ex.Message}", s.Report);
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>The power state a request applied (one request per host process), reported in the response.</summary>
    public static JsonObject? AppliedPowerState { get; private set; }

    /// <summary>
    /// request.powerState: IPixGpuCaptureAnalysis::SetPowerState right after StartAnalysis, for this
    /// session only (effectful: the driver power state while the session replays). StartAnalysis's
    /// own initial playback has already run at PIX_POWER_STATE_ID_DEFAULT (0). A failed set fails the
    /// request: work never silently runs at a state the caller did not ask for.
    /// </summary>
    private static void ApplyPowerState(AnalysisSession s, JsonObject request)
    {
        if (request["powerState"] is not JsonNode node) return;
        uint id = node.GetValue<uint>();
        try
        {
            s.Analysis.SetPowerState(id);
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException)
        {
            s.Report["stage"] = "setPowerState";
            s.Report["powerState"] = new JsonObject { ["id"] = id, ["hresult"] = $"0x{ex.HResult:X8}", ["message"] = ex.Message };
            // Observed (Batch S): 0x887A0006 DXGI_ERROR_DEVICE_HUNG when a driver fault hit StartAnalysis's playback.
            string code = (uint)ex.HResult is 0x887A0005 or 0x887A0006 or 0x887A0007 ? "replay.device_removed" : "replay.power_state_failed";
            throw new HostException(code, $"SetPowerState({id}) failed (0x{ex.HResult:X8}): {ex.Message}", s.Report);
        }
        AppliedPowerState = new JsonObject
        {
            ["id"] = id,
            ["hresult"] = "0x00000000",
            ["call"] = "IPixGpuCaptureAnalysis::SetPowerState after StartAnalysis (session only; StartAnalysis's initial playback ran at id 0)",
        };
        s.Report["powerState"] = AppliedPowerState.DeepClone();
    }

    public void Dispose()
    {
        try { if (started) Analysis.StopAnalysis(); } catch (Exception ex) when (ex is COMException or NotImplementedException) { }
        try { if (connected) Analysis.Disconnect(); } catch (Exception ex) when (ex is COMException or NotImplementedException) { }
        started = connected = false;
        if (gate != null)
        {
            gate.ReleaseMutex();
            gate.Dispose();
            gate = null;
        }
    }
}
