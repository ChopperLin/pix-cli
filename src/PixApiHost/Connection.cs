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
