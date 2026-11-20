using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.DeviceConnection;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;

namespace PixApiHost;

/// <summary>
/// X5: the D3D settings PIX's connection dialog shows for the local machine, read through the
/// official IPixConnectionDocument::GetD3DSettings → IPixD3DSettings getters, one call per
/// documented setting id. Read only: the Set* methods are never called. Each value is reported
/// with PIX's value type and API constraint; a getter that fails is kept as its own state.
/// </summary>
internal static class DeviceSettings
{
    public static unsafe JsonObject D3DSettings()
    {
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        var conn = PixApiExtensions.OpenConnectionDocument<IPixConnectionDocument>(factory, desc, new ConnectionSink(), null);
        conn.Connect(null!);
        try
        {
            Guid iid = typeof(IPixD3DSettings).GUID;
            conn.GetD3DSettings(in iid, out object o);
            var s = (IPixD3DSettings)o;
            var debugLayer = new JsonArray();
            foreach (PIX_D3D_SETTING_DEBUG_LAYER id in Enum.GetValues<PIX_D3D_SETTING_DEBUG_LAYER>())
            {
                debugLayer.Add(Read(id.ToString(), "PIX_D3D_SETTING_DEBUG_LAYER_", () =>
                {
                    PIX_D3D_SETTING_DEBUG_LAYER_DESC d = default;
                    s.GetDebugLayerSetting(id, &d);
                    if (d.Setting != id) throw new HostException("api.inconsistent", $"GetDebugLayerSetting({id}) returned setting {d.Setting}.");
                    JsonNode? value = d.Type switch
                    {
                        PIX_D3D_SETTING_DEBUG_LAYER_TYPE.PIX_D3D_SETTING_DEBUG_LAYER_TYPE_ENABLE => d.Anonymous.Enable.Value != 0,
                        PIX_D3D_SETTING_DEBUG_LAYER_TYPE.PIX_D3D_SETTING_DEBUG_LAYER_TYPE_APP_OPTION => Strip(d.Anonymous.AppOption.ToString(), "PIX_D3D_SETTING_APP_OPTION_"),
                        PIX_D3D_SETTING_DEBUG_LAYER_TYPE.PIX_D3D_SETTING_DEBUG_LAYER_TYPE_PERCENTAGE_FACTOR => d.Anonymous.PercentageFactor,
                        PIX_D3D_SETTING_DEBUG_LAYER_TYPE.PIX_D3D_SETTING_DEBUG_LAYER_TYPE_SHADER_PATCH_MODE => d.Anonymous.ShaderPatchMode.ToString(),
                        _ => null,
                    };
                    return (Strip(d.Type.ToString(), "PIX_D3D_SETTING_DEBUG_LAYER_TYPE_"), value, d.ApiConstraint);
                }));
            }
            var device = new JsonArray();
            foreach (PIX_D3D_SETTING_DEVICE id in Enum.GetValues<PIX_D3D_SETTING_DEVICE>())
            {
                device.Add(Read(id.ToString(), "PIX_D3D_SETTING_DEVICE_", () =>
                {
                    PIX_D3D_SETTING_DEVICE_DESC d = default;
                    s.GetDeviceSetting(id, &d);
                    if (d.Setting != id) throw new HostException("api.inconsistent", $"GetDeviceSetting({id}) returned setting {d.Setting}.");
                    JsonNode? value = d.Type switch
                    {
                        PIX_D3D_SETTING_DEVICE_TYPE.PIX_D3D_SETTING_DEVICE_TYPE_ENABLE => d.Anonymous.Enable.Value != 0,
                        PIX_D3D_SETTING_DEVICE_TYPE.PIX_D3D_SETTING_DEVICE_TYPE_APP_OPTION => Strip(d.Anonymous.AppOption.ToString(), "PIX_D3D_SETTING_APP_OPTION_"),
                        PIX_D3D_SETTING_DEVICE_TYPE.PIX_D3D_SETTING_DEVICE_TYPE_D3D_FEATURE_LEVEL => d.Anonymous.FeatureLevel.ToString(),
                        PIX_D3D_SETTING_DEVICE_TYPE.PIX_D3D_SETTING_DEVICE_TYPE_DUMP_FILE_DRIVER_OPTIONS => d.Anonymous.DumpFileDriverOptions.ToString(),
                        _ => null,
                    };
                    return (Strip(d.Type.ToString(), "PIX_D3D_SETTING_DEVICE_TYPE_"), value, d.ApiConstraint);
                }));
            }
            var dred = new JsonArray();
            foreach (PIX_D3D_SETTING_DRED id in Enum.GetValues<PIX_D3D_SETTING_DRED>())
            {
                dred.Add(Read(id.ToString(), "PIX_D3D_SETTING_DRED_", () =>
                {
                    PIX_D3D_SETTING_DRED_DESC d = default;
                    s.GetDredSetting(id, &d);
                    if (d.Setting != id) throw new HostException("api.inconsistent", $"GetDredSetting({id}) returned setting {d.Setting}.");
                    JsonNode? value = d.Type switch
                    {
                        PIX_D3D_SETTING_DRED_TYPE.PIX_D3D_SETTING_DRED_TYPE_DRED_ENABLEMENT => d.Anonymous.DredEnablement.ToString(),
                        PIX_D3D_SETTING_DRED_TYPE.PIX_D3D_SETTING_DRED_TYPE_APP_OPTION => Strip(d.Anonymous.AppOption.ToString(), "PIX_D3D_SETTING_APP_OPTION_"),
                        _ => null,
                    };
                    return (Strip(d.Type.ToString(), "PIX_D3D_SETTING_DRED_TYPE_"), value, d.ApiConstraint);
                }));
            }
            return new JsonObject { ["debugLayer"] = debugLayer, ["device"] = device, ["dred"] = dred };
        }
        finally
        {
            try { conn.Disconnect(); } catch (COMException) { }
        }
    }

    private static JsonObject Read(string id, string prefix, Func<(string Type, JsonNode? Value, PIX_D3D_SETTING_API_CONSTRAINT Constraint)> get)
    {
        var o = new JsonObject { ["setting"] = Strip(id, prefix), ["pixId"] = id };
        try
        {
            var (type, value, constraint) = get();
            o["state"] = "present";
            o["valueType"] = type;
            o["value"] = value;
            o["apiConstraint"] = Strip(constraint.ToString(), "PIX_D3D_SETTING_API_CONSTRAINT_");
        }
        catch (COMException ex)
        {
            o["state"] = "unavailable";
            o["hresult"] = $"0x{ex.HResult:X8}";
            o["message"] = ex.Message;
        }
        return o;
    }

    /// <summary>
    /// G5.6 (connection side): power states PIX offers for an adapter of the local machine
    /// (IPixConnectionDocument::GetAdapters / GetPowerStates). No capture, no analysis.
    /// </summary>
    public static unsafe JsonObject ConnectionPowerStates()
    {
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        var conn = PixApiExtensions.OpenConnectionDocument<IPixConnectionDocument>(factory, desc, new ConnectionSink(), null);
        conn.Connect(null!);
        try
        {
            Guid aiid = typeof(IPixAdapters).GUID;
            conn.GetAdapters(in aiid, out object ao);
            var adapters = (IPixAdapters)ao;
            var list = new JsonArray();
            for (ulong i = 0; i < adapters.GetCount(); i++)
            {
                PIX_ADAPTER a;
                adapters.GetAdapter(i, &a);
                var entry = new JsonObject { ["id"] = a.Id, ["name"] = a.Name.ToString() };
                try
                {
                    Guid piid = typeof(IPixPowerStates).GUID;
                    conn.GetPowerStates(ref a, in piid, out object po);
                    entry["powerStates"] = PowerStateList((IPixPowerStates)po);
                    entry["state"] = "present";
                }
                catch (COMException ex)
                {
                    entry["state"] = "unavailable";
                    entry["hresult"] = $"0x{ex.HResult:X8}";
                    entry["message"] = ex.Message;
                }
                list.Add(entry);
            }
            return new JsonObject { ["adapters"] = list };
        }
        finally
        {
            try { conn.Disconnect(); } catch (COMException) { }
        }
    }

    /// <summary>
    /// G5.6 (analysis side): IPixGpuCaptureAnalysis::GetPowerStates in a running analysis. Analysis
    /// always starts at PIX_POWER_STATE_ID_DEFAULT (0) per the SDK; --set applies one id with
    /// SetPowerState for this session only (effectful: driver power state while the session runs)
    /// and reports PIX's HRESULT.
    /// </summary>
    public static JsonObject AnalysisPowerStates(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint? set = request["setPowerState"]?.GetValue<uint>();
        using var session = AnalysisSession.Start(doc, request);
        var result = new JsonObject { ["startedAt"] = new JsonObject { ["id"] = 0, ["basis"] = "SDK: StartAnalysis always starts at the adapter's default power state (PIX_POWER_STATE_ID_DEFAULT = 0)" } };
        try
        {
            result["powerStates"] = PowerStateList(PixApiExtensionsGpuCaptureAnalysis.GetPowerStates(session.Analysis));
            result["state"] = "present";
        }
        catch (COMException ex)
        {
            result["state"] = "unavailable";
            result["hresult"] = $"0x{ex.HResult:X8}";
            result["message"] = ex.Message;
        }
        if (set is uint id)
        {
            try
            {
                session.Analysis.SetPowerState(id);
                result["setPowerState"] = new JsonObject { ["id"] = id, ["hresult"] = "0x00000000" };
            }
            catch (COMException ex)
            {
                result["setPowerState"] = new JsonObject { ["id"] = id, ["hresult"] = $"0x{ex.HResult:X8}", ["message"] = ex.Message };
            }
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        result["analysis"] = report;
        return result;
    }

    private static unsafe JsonArray PowerStateList(IPixPowerStates states)
    {
        var list = new JsonArray();
        for (ulong i = 0; i < states.GetCount(); i++)
        {
            PIX_POWER_STATE p;
            states.GetPowerState(i, &p);
            list.Add(new JsonObject { ["id"] = p.Id, ["name"] = p.Name.ToString(), ["description"] = p.Description.ToString() });
        }
        return list;
    }

    /// <summary>
    /// G0.9: the captured screenshot (IPixGpuCaptureDocument::GetCapturedScreenshot →
    /// IPixCapturedScreenshot): width, height, DXGI format, row pitch and the raw pixel bytes,
    /// written to the caller's run directory. ERROR_NOT_FOUND (no screenshot) is its own state.
    /// </summary>
    public static JsonObject Screenshot(IPixGpuCaptureDocument doc, JsonObject request)
    {
        string outPath = request["outPath"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.outPath is required.");
        IPixCapturedScreenshot shot;
        try { shot = PixApiExtensionsGpuCapture.GetCapturedScreenshot(doc); }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070490)
        {
            return new JsonObject { ["state"] = "absent", ["hresult"] = $"0x{ex.HResult:X8}", ["message"] = "The PIX API reports no screenshot in this capture (ERROR_NOT_FOUND)." };
        }
        var info = shot.GetInfo();
        byte[] bytes = PixApiExtensionsGpuCapture.GetPixelBytes(shot);
        File.WriteAllBytes(outPath, bytes);
        return new JsonObject
        {
            ["state"] = "present",
            ["width"] = info.Width,
            ["height"] = info.Height,
            ["format"] = info.Format.ToString(),
            ["rowPitchBytes"] = info.RowPitchBytes,
            ["pixelDataSizeInBytes"] = info.PixelDataSizeInBytes,
            ["artifact"] = new JsonObject
            {
                ["path"] = outPath,
                ["bytes"] = bytes.LongLength,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            },
        };
    }

    private static string Strip(string s, string prefix) => s.StartsWith(prefix, StringComparison.Ordinal) ? s[prefix.Length..] : s;
}
