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

    private AnalysisSession(IPixGpuCaptureAnalysis analysis) => Analysis = analysis;

    /// <summary>Connects locally and starts analysis. Throws HostException with the full report on failure.</summary>
    public static unsafe AnalysisSession Start(IPixGpuCaptureDocument doc, JsonObject request)
    {
        var s = new AnalysisSession(PixApiExtensionsGpuCapture.GetAnalysis(doc));
        var sw = Stopwatch.StartNew();
        try
        {
            var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
            PixApiExtensionsGpuCaptureAnalysis.Connect(s.Analysis, desc, null!);
            s.connected = true;
            s.Report["connectMs"] = sw.ElapsedMilliseconds;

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
            return s;
        }
        catch (COMException ex)
        {
            s.Report["hresult"] = $"0x{ex.HResult:X8}";
            s.Report["notifications"] = s.Sink.ToJson();
            s.Dispose();
            string code = s.Sink.Incompatibilities.Count > 0 ? "replay.incompatible_device"
                        : (uint)ex.HResult is 0x887A0005 or 0x887A0006 or 0x887A0007 ? "replay.device_removed"
                        : "replay.failed";
            throw new HostException(code, $"Analysis did not start (0x{ex.HResult:X8}): {ex.Message}", s.Report);
        }
    }

    public void Dispose()
    {
        try { if (started) Analysis.StopAnalysis(); } catch (COMException) { }
        try { if (connected) Analysis.Disconnect(); } catch (COMException) { }
        started = connected = false;
    }
}
