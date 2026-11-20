using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.DeviceConnection;

namespace PixApiHost;

/// <summary>
/// X1: PIX's process list for the local machine (IPixConnectionDocument::GetRunningProcesses):
/// pid, executable, friendly name, packaged-app flag, architecture and PIX's own reason when it
/// cannot attach (GetUnsupportedReason). Needs no capture and starts no analysis.
/// </summary>
internal static class Connection
{
    public static JsonObject Processes()
    {
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        var conn = PixApiExtensions.OpenConnectionDocument<IPixConnectionDocument>(factory, desc, new ConnectionSink(), null);
        conn.Connect(null!);
        try
        {
            var results = PixApiExtensionsDeviceConnection.GetRunningProcesses<IPixGetRunningProcessesResults>(conn);
            var list = new JsonArray();
            ulong n = results.GetNumProcesses();
            for (ulong i = 0; i < n; i++)
            {
                Guid iid = typeof(IPixProcessInfo).GUID;
                results.GetProcessInfo(i, in iid, out object po);
                var p = (IPixProcessInfo)po;
                var reason = p.GetUnsupportedReason();
                list.Add(new JsonObject
                {
                    ["pid"] = p.GetProcessId(),
                    ["exe"] = p.GetExeName().ToString(),
                    ["friendlyName"] = p.GetFriendlyName().ToString(),
                    ["packagedApp"] = (bool)p.IsPackagedApp(),
                    ["architecture"] = p.GetArchitecture().ToString(),
                    ["unsupportedReason"] = reason.ToString(),
                    ["commandLineArgs"] = p.GetExeCmdLineArgs().ToString(),
                });
            }
            return new JsonObject { ["count"] = n, ["processes"] = list };
        }
        finally
        {
            try { conn.Disconnect(); } catch (System.Runtime.InteropServices.COMException) { }
        }
    }
}

/// <summary>
/// O1: PIX's System Monitor surface on the local machine: device metrics (IPixGetMetricsResults:
/// machine and per-GPU info strings) and the System Monitor counter catalog
/// (GetCounterDescriptions: counters with id, group, names, units, range, process type; groups).
/// Sampled values: StartCounterCollection / GetCounterData / StopCounterCollection are attempted
/// once and PIX's answer is reported as is (2610.28 declares PIX_GET_COUNTER_DATA_DESC as a
/// placeholder struct and ships no result interface for it).
/// </summary>
internal static class SystemMonitor
{
    public static unsafe JsonObject Run(JsonObject request)
    {
        int sampleMs = request["sampleMs"]?.GetValue<int>() ?? 1000;
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        var conn = PixApiExtensions.OpenConnectionDocument<IPixConnectionDocument>(factory, desc, new ConnectionSink(), null);
        conn.Connect(null!);
        try
        {
            var result = new JsonObject();
            result["metrics"] = Section(() =>
            {
                var m = PixApiExtensionsDeviceConnection.GetMetrics<IPixGetMetricsResults>(conn);
                var info = new JsonArray();
                for (ulong i = 0; i < m.GetNumInfoStrings(); i++)
                {
                    PIX_STRING_PAIR pair;
                    m.GetInfoString(i, &pair);
                    info.Add(new JsonObject { ["name"] = pair.Name.ToString(), ["value"] = pair.Value.ToString() });
                }
                var gpus = new JsonArray();
                for (ulong g = 0; g < m.GetNumGpus(); g++)
                {
                    var gi = new JsonArray();
                    for (ulong i = 0; i < m.GetNumGpuInfoStrings(g); i++)
                    {
                        PIX_STRING_PAIR pair;
                        m.GetGpuInfoString(g, i, &pair);
                        gi.Add(new JsonObject { ["name"] = pair.Name.ToString(), ["value"] = pair.Value.ToString() });
                    }
                    gpus.Add(new JsonObject { ["index"] = g, ["info"] = gi });
                }
                return new JsonObject { ["info"] = info, ["gpus"] = gpus };
            });
            result["counterCatalog"] = Section(() =>
            {
                var d = PixApiExtensionsDeviceConnection.GetCounterDescriptions<IPixGetCounterDescriptionsResults>(conn);
                var counters = new JsonArray();
                Guid ci = typeof(IPixSystemMonitorCounter).GUID, gi = typeof(IPixSystemMonitorCounterGroup).GUID;
                for (ulong i = 0; i < d.GetNumCounters(); i++)
                {
                    d.GetCounterDescription(i, in ci, out object o);
                    var c = (IPixSystemMonitorCounter)o;
                    counters.Add(new JsonObject
                    {
                        ["id"] = c.GetCounterId(), ["groupId"] = c.GetCounterGroupId(),
                        ["displayName"] = c.GetDisplayName().ToString(), ["internalName"] = c.GetInternalName().ToString(),
                        ["description"] = c.GetDescription().ToString(), ["units"] = c.GetUnits().ToString(),
                        ["displayFormat"] = c.GetDisplayFormat().ToString(), ["designation"] = c.GetDesignation().ToString(),
                        ["definedMin"] = c.GetDefinedMin(), ["definedMax"] = c.GetDefinedMax(),
                        ["isDefault"] = (bool)c.GetIsDefault(), ["isDynamic"] = (bool)c.GetIsDynamic(), ["isVisible"] = (bool)c.GetIsVisible(), ["isInternal"] = (bool)c.GetIsInternal(),
                        ["processType"] = c.GetProcessType().ToString(),
                    });
                }
                var groups = new JsonArray();
                for (ulong i = 0; i < d.GetNumCounterGroups(); i++)
                {
                    d.GetCounterGroupDescription(i, in gi, out object o);
                    var g = (IPixSystemMonitorCounterGroup)o;
                    groups.Add(new JsonObject { ["id"] = g.GetCounterGroupId(), ["parentId"] = g.GetParentGroupId(), ["name"] = g.GetName().ToString(), ["description"] = g.GetDescription().ToString() });
                }
                return new JsonObject { ["counters"] = counters, ["groups"] = groups };
            });
            result["sampling"] = Section(() =>
            {
                var o = new JsonObject();
                try { conn.StartCounterCollection(); o["start"] = "ok"; }
                catch (System.Runtime.InteropServices.COMException ex) { o["start"] = $"0x{ex.HResult:X8}"; return o; }
                Thread.Sleep(sampleMs);
                try
                {
                    var dd = new PIX_GET_COUNTER_DATA_DESC();
                    Guid unk = new("00000000-0000-0000-C000-000000000046");
                    conn.GetCounterData(&dd, &unk, out object data);
                    o["getCounterData"] = data == null ? "null" : "object (no result interface in the 2610.28 API)";
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotImplementedException)
                {
                    o["getCounterData"] = $"{ex.GetType().Name} 0x{ex.HResult:X8}";
                }
                try { conn.StopCounterCollection(); o["stop"] = "ok"; }
                catch (System.Runtime.InteropServices.COMException ex) { o["stop"] = $"0x{ex.HResult:X8}"; }
                return o;
            });
            return result;
        }
        finally
        {
            try { conn.Disconnect(); } catch (System.Runtime.InteropServices.COMException) { }
        }
    }

    private static JsonNode? Section(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new JsonObject { ["error"] = ex.GetType().Name + ": " + ex.Message, ["hresult"] = $"0x{ex.HResult:X8}" };
        }
    }
}

/// <summary>Connection notifications are not needed for a process list; all callbacks are ignored.</summary>
[System.Runtime.InteropServices.ComVisible(true)]
internal sealed unsafe class ConnectionSink : IPixConnectionNotifications
{
    public void AllTargetProcessesTerminated() { }
    public void DeviceCounterCollectionStarted() { }
    public void DeviceCounterCollectionStopped() { }
    public void DeviceCounterDescriptionsUpdated() { }
    public void DeviceDisconnected(Windows.Win32.Foundation.HRESULT reason) { }
    public void FatalError(Windows.Win32.Foundation.HRESULT reason) { }
    public void NewGpuCaptureFromTarget(Windows.Win32.Foundation.HRESULT hr, Windows.Win32.Foundation.PCWSTR filename, PIX_SCREENSHOT_PNG_DATA* screenshot) { }
    public void NewTimingCaptureError(Windows.Win32.Foundation.HRESULT errorCode, Windows.Win32.Foundation.PCWSTR message) { }
    public void NotifyGpuCaptureTargetProcessesStatus(uint processCount, PIX_TARGET_PROCESS_STATUS* statuses) { }
}
