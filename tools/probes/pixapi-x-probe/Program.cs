// Experimental PIX API probe (batch D, PIX 2610.28). Questions:
//   1. Does IPixGpuCaptureAnalysisExperimental::GenerateShaderDebuggingTrace work on a replayed
//      fixture for CS (thread), PS (pixel) and VS (vertex), and what do the returned waves, lanes,
//      variables and code locations hold (G4.3)?
//   2. Does the wave report exceptions (PIX_SHADER_EXCEPTION) for a traced invocation (G4.4)?
//   3. Is IPixShaderProfilingLive supported on this adapter and what does ProfilePipeline return
//      for one event (G4.5)?
// Holds Global\pix-cli-pix-analysis for the whole analysis (AGENTS.md rule 13).
//
// Usage: pixapi-x-probe --capture <copy.wpix> --mode trace|profile|counters [--group <counter group name>]
//          [--gid N] [--stage cs|ps|vs] [--x N --y N --z N] [--vertex N --instance N]

using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.ShaderDebugging;
using Microsoft.PIX.Extension.Shaders;
using Microsoft.PIX.Internal;
using XGpu = Microsoft.PIX.Internal.Extension.GpuCapture.PixApiExtensionsGpuCapture;
using Windows.Win32.Foundation;

namespace PixApiXProbe;

[ComVisible(true)]
internal sealed class Sink : IPixGpuCaptureAnalysisNotifications
{
    public readonly List<string> Log = new();
    public void OnStatus(PCWSTR status) { lock (Log) Log.Add("status: " + status.ToString()); }
    public void OnProgress(float progress) { }
    public void OnIncompatibleDevice(PCWSTR message) { lock (Log) Log.Add("incompatible: " + message.ToString()); }
}

internal static class Program
{
    public static string GroupFilter = "D3D: Pipeline Statistics";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    private static int Main(string[] args)
    {
        var realOut = Console.Out;
        Console.SetOut(Console.Error);
        var a = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length; i += 2) a[args[i].TrimStart('-')] = args[i + 1];
        string pixDir = a.GetValueOrDefault("pix-dir") ?? @"C:\Program Files\Microsoft PIX\2610.28";
        SetDllDirectory(pixDir);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = Path.Combine(pixDir, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        var result = new JsonObject();
        using var gate = new Mutex(false, @"Global\pix-cli-pix-analysis");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { gate.WaitOne(); } catch (AbandonedMutexException) { }
        result["lockWaitMs"] = sw.ElapsedMilliseconds;
        try
        {
            Run(a, result);
            result["ok"] = true;
        }
        catch (Exception ex)
        {
            result["ok"] = false;
            result["exception"] = ex.ToString();
            result["hresult"] = $"0x{ex.HResult:X8}";
        }
        finally { gate.ReleaseMutex(); }
        realOut.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static unsafe void Run(Dictionary<string, string> a, JsonObject result)
    {
        string capture = Path.GetFullPath(a["capture"]);
        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var doc = PixApiExtensions.OpenGpuCaptureDocument<IPixGpuCaptureDocument>(factory, capture, null, null);
        var analysis = XGpu.GetAnalysisExperimental(doc);
        var sink = new Sink();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        PixApiExtensionsGpuCaptureAnalysis.Connect(analysis, desc, null!);
        var p = new PIX_ANALYSIS_PARAMS { Adapter = 0, Flags = PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES };
        PixApiExtensionsGpuCaptureAnalysis.StartAnalysis(analysis, p, sink, null!);
        result["startMs"] = sw.ElapsedMilliseconds;
        try
        {
            uint gid = uint.Parse(a.GetValueOrDefault("gid") ?? "2");
            var ev = FindEvent(doc, gid, out var queueName);
            result["event"] = new JsonObject { ["name"] = ev.Name.ToString(), ["index"] = ev.Index, ["gid"] = ev.GpuId, ["queue"] = queueName };
            string mode = a.GetValueOrDefault("mode") ?? "trace";
            GroupFilter = a.GetValueOrDefault("group") ?? GroupFilter;
            if (mode == "trace") Trace(analysis, ev, a, result);
            else if (mode == "profile") Profile(analysis, ev, doc, a, result);
            else if (mode == "counters") CountersMode(analysis, ev, result);
            else if (mode == "rootconst") RootConstMode(doc, ev, result);
        }
        finally
        {
            result["sink"] = new JsonArray(sink.Log.TakeLast(30).Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            try { analysis.StopAnalysis(); } catch (COMException) { }
            try { analysis.Disconnect(); } catch (COMException) { }
        }
    }

    /// <summary>
    /// Batch I (G2.12, rule 1): does IPixRootConstants::GetValue answer once an analysis is running?
    /// (The static document answers E_INVALIDARG for every index.)
    /// </summary>
    private static unsafe void RootConstMode(IPixGpuCaptureDocument doc, PIX_EVENT_INFO ev, JsonObject result)
    {
        var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref ev);
        var pipeline = Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
        var views = Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
        Guid viewIid = typeof(IPixResourceView).GUID;
        var arr = new JsonArray();
        for (uint i = 0; i < views.GetCount(); i++)
        {
            views.GetView(i, &viewIid, out object viewObj);
            if (viewObj is not IPixRootConstants rc) continue;
            var desc = Microsoft.PIX.Extension.GpuCapture.Resources.PixApiExtensionsGpuCaptureResources.GetRootConstantsDesc(rc);
            var vals = new JsonArray();
            for (uint k = 0; k < Math.Max(1u, desc.Num32BitValues); k++)
            {
                uint v = 0;
                try { rc.GetValue(k, ref v); vals.Add(v); }
                catch (Exception ex) { vals.Add($"0x{ex.HResult:X8} {ex.GetType().Name}"); }
            }
            arr.Add(new JsonObject { ["slot"] = i, ["register"] = desc.ShaderRegister, ["num32BitValues"] = desc.Num32BitValues, ["values"] = vals });
        }
        result["rootConstants"] = arr;
    }

    private static PIX_EVENT_INFO FindEvent(IPixGpuCaptureDocument doc, uint gid, out string queueName)
    {
        var qs = PixApiExtensionsGpuCapture.GetQueues(doc);
        for (ulong i = 0; i < qs.GetCount(); i++)
        {
            var q = PixApiExtensions.Get<IPixGpuCaptureQueueInfo>(qs, i);
            if (q.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU) continue;
            for (uint j = 0; j < q.GetEventCount(); j++)
            {
                var e = PixApiExtensionsGpuCapture.GetEvent(q, j);
                if (e.GpuId == gid) { queueName = q.GetName().ToString(); return e; }
            }
        }
        throw new InvalidOperationException("no event with gid " + gid);
    }

    private static void Trace(IPixGpuCaptureAnalysisExperimental analysis, PIX_EVENT_INFO ev, Dictionary<string, string> a, JsonObject result)
    {
        string stageName = a.GetValueOrDefault("stage") ?? "cs";
        var prm = new PIX_SHADER_PARAMS();
        PIX_SHADER_STAGE stage;
        switch (stageName)
        {
            case "cs":
                stage = PIX_SHADER_STAGE.PIX_SHADER_STAGE_COMPUTE;
                prm.CS = new PIX_COMPUTE_SHADER_PARAMS { ThreadIdX = U(a, "x"), ThreadIdY = U(a, "y"), ThreadIdZ = U(a, "z") };
                break;
            case "ps":
                stage = PIX_SHADER_STAGE.PIX_SHADER_STAGE_PIXEL;
                prm.PS = new PIX_PIXEL_SHADER_PARAMS { X = U(a, "x"), Y = U(a, "y") };
                break;
            default:
                stage = PIX_SHADER_STAGE.PIX_SHADER_STAGE_VERTEX;
                prm.VS = new PIX_VERTEX_SHADER_PARAMS { VertexId = U(a, "vertex"), InstanceId = U(a, "instance") };
                break;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        analysis.GenerateShaderDebuggingTrace(in ev, stage, in prm, null, null, typeof(IPixShaderDebuggingData).GUID, out var dataObj);
        result["traceMs"] = sw.ElapsedMilliseconds;
        var data = (IPixShaderDebuggingData)dataObj;
        result["capabilities"] = data.GetCapabilities().ToString();
        var waves = data.GetWaves();
        ulong wc = waves.GetCount();
        result["waveCount"] = wc;
        var arr = new JsonArray();
        for (ulong w = 0; w < wc && w < 4; w++)
        {
            var wave = waves.GetWave((uint)w);
            var o = new JsonObject();
            o["id"] = T(() => JsonValue.Create(wave.GetId().ToString()));
            o["coordinates"] = T(() => JsonValue.Create(wave.GetCoordinates()));
            o["stage"] = T(() => JsonValue.Create(wave.GetStage().ToString()));
            o["status"] = T(() => JsonValue.Create(wave.GetStatus().ToString()));
            o["exceptions"] = T(() => JsonValue.Create(wave.GetExceptionsHit().ToString()));
            o["ip"] = T(() => JsonValue.Create(wave.GetInstructionPointer()));
            foreach (var ct in new[] { PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_SOURCE_CODE, PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_IL, PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_ISA })
            {
                var c = new JsonObject();
                c["ipLocation"] = T(() => Loc(wave.GetInstructionPointerCodeLocation(ct)));
                c["nodes"] = T(() =>
                {
                    var nodes = wave.GetNodes(ct);
                    var na = new JsonArray();
                    for (ulong i = 0; i < nodes.GetCount() && i < 8; i++)
                    {
                        var n = PixApiExtensions.Get<IPixShaderNode>(nodes, i);
                        string text = "";
                        try { text = PixApiExtensionsShaders.GetCode(n).GetString().ToString() ?? ""; } catch (Exception ex) { text = "ERR " + ex.Message; }
                        na.Add(new JsonObject { ["id"] = n.GetId(), ["name"] = n.GetName().ToString(), ["chars"] = text.Length, ["head"] = text.Length > 6000 ? text[..6000] : text });
                    }
                    return new JsonObject { ["count"] = nodes.GetCount(), ["nodes"] = na };
                });
                c["waveVariables"] = T(() => Vars(wave.GetVariables(ct), 0));
                c["offending"] = T(() => JsonValue.Create(wave.GetOffendingCodeLocations(ct).GetCount()));
                o[ct.ToString()] = c;
            }
            o["shader"] = T(() =>
            {
                var s = wave.GetShader();
                return new JsonObject { ["id"] = s.GetId().ToString(), ["entry"] = s.GetEntryPoint().ToString(), ["target"] = s.GetTarget().ToString(), ["stage"] = s.GetStage().ToString() };
            });
            o["lanes"] = T(() =>
            {
                var lanes = wave.GetLanes();
                var la = new JsonArray();
                ulong lc = lanes.GetCount();
                for (ulong l = 0; l < lc && l < 4; l++)
                {
                    var lane = lanes.GetLane((uint)l);
                    var lo = new JsonObject
                    {
                        ["index"] = lane.GetIndex(),
                        ["status"] = T(() => JsonValue.Create(lane.GetStatus().ToString())),
                        ["params"] = T(() => { var sp = lane.GetShaderParams(); return new JsonObject { ["cs"] = $"{sp.CS.ThreadIdX},{sp.CS.ThreadIdY},{sp.CS.ThreadIdZ}", ["ps"] = $"{sp.PS.X},{sp.PS.Y}", ["vs"] = $"{sp.VS.VertexId},{sp.VS.InstanceId}" }; }),
                        ["srcVariables"] = T(() => Vars(lane.GetVariables(PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_SOURCE_CODE), 0)),
                        ["ilVariables"] = T(() => Vars(lane.GetVariables(PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_IL), 0)),
                    };
                    la.Add(lo);
                }
                return new JsonObject { ["count"] = lc, ["lanes"] = la };
            });
            arr.Add(o);
        }
        result["waves"] = arr;
    }

    private static uint U(Dictionary<string, string> a, string k) => uint.Parse(a.GetValueOrDefault(k) ?? "0");

    private static JsonNode Loc(IPixShaderCodeLocation loc) => new JsonObject
    {
        ["codeType"] = loc.GetCodeType().ToString(),
        ["line"] = loc.GetLineNumber(),
        ["statement"] = loc.GetStatement().ToString(),
    };

    private static JsonNode Vars(IPixCollection vars, int depth)
    {
        var arr = new JsonArray();
        ulong n = vars.GetCount();
        for (ulong i = 0; i < n && i < 64; i++)
        {
            var v = PixApiExtensions.Get<IPixShaderVariable>(vars, i);
            var o = new JsonObject { ["name"] = v.GetName().ToString(), ["location"] = v.GetLocation().ToString() };
            o["values"] = T(() =>
            {
                var vals = v.GetValues();
                var va = new JsonArray();
                for (ulong j = 0; j < vals.GetCount() && j < 4; j++)
                {
                    var lv = PixApiExtensions.Get<IPixShaderVariableLaneValue>(vals, j);
                    var pv = lv.GetValue();
                    va.Add(new JsonObject
                    {
                        ["lane"] = lv.GetLaneIndex(),
                        ["type"] = pv.ValueType.ToString(),
                        ["bits"] = pv.ValueType == PIX_VALUE_TYPE.PIX_VALUE_NUMERIC ? $"0x{pv.NumericValue.Bits:X}" : null,
                        ["format"] = pv.ValueType == PIX_VALUE_TYPE.PIX_VALUE_NUMERIC ? pv.NumericValue.FormatSpecifier.ToString() : null,
                        ["string"] = pv.StringValue,
                    });
                }
                return new JsonObject { ["count"] = vals.GetCount(), ["values"] = va };
            });
            if (depth < 3) o["components"] = T(() => Vars(v.GetComponents(), depth + 1));
            arr.Add(o);
        }
        return new JsonObject { ["count"] = n, ["vars"] = arr };
    }

    private static void Profile(IPixGpuCaptureAnalysisExperimental analysis, PIX_EVENT_INFO ev, IPixGpuCaptureDocument doc, Dictionary<string, string> a, JsonObject result)
    {
        var prof = PixApiExtensionsGpuCaptureAnalysis.GetShaderProfiling(analysis);
        bool sup = prof.IsSupported(out var reason);
        result["supported"] = sup;
        result["unsupportedReason"] = reason;
        if (!sup && a.GetValueOrDefault("force") != "1") return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = PixApiExtensionsGpuCaptureAnalysis.ProfilePipeline(prof, ev, ev, null, null);
        result["profileMs"] = sw.ElapsedMilliseconds;
        result["fidelity"] = r.GetFidelity().ToString();
        result["family"] = r.GetAdapterFamily().ToString();
        var shaders = Microsoft.PIX.Extension.ShaderProfiling.PixApiExtensionsShaderProfiling.GetShaders(r);
        var sa = new JsonArray();
        foreach (var s in shaders)
        {
            var ins = Microsoft.PIX.Extension.ShaderProfiling.PixApiExtensionsShaderProfiling.GetInstructions(s);
            sa.Add(new JsonObject
            {
                ["id"] = s.GetId().ToString(),
                ["stage"] = s.GetStage().ToString(),
                ["instructions"] = ins.Count,
                ["samples"] = ins.Sum(i => (long)i.GetSampleCount()),
                ["first"] = new JsonArray(ins.Take(8).Select(i => (JsonNode)new JsonObject { ["id"] = i.GetId().ToString(), ["off"] = i.GetOffsetBytes(), ["samples"] = i.GetSampleCount(), ["stalls"] = i.GetStallCount() }).ToArray()),
            });
        }
        result["shaders"] = sa;
    }

    private static void CountersMode(IPixGpuCaptureAnalysisExperimental analysis, PIX_EVENT_INFO ev, JsonObject result)
    {
        var gc = PixApiExtensionsGpuCaptureAnalysis.GetGpuCounters(analysis);
        var all = Microsoft.PIX.Extension.GpuCapture.Analysis.Counters.PixApiExtensionsGpuCaptureCounters.GetCounters(gc);
        var picked = new List<IPixGpuCaptureCounter>();
        var names = new JsonArray();
        for (ulong i = 0; i < all.GetCount(); i++)
        {
            var c = PixApiExtensions.Get<IPixGpuCaptureCounter>(all, i);
            string n = c.GetName().ToString() ?? "";
            if (n.Length < 0) { picked.Add(c); names.Add(n + " #" + (uint)c.GetId()); }
        }
        var groupsJson = new JsonArray();
        var groups = Microsoft.PIX.Extension.GpuCapture.Analysis.Counters.PixApiExtensionsGpuCaptureCounters.GetCounterGroups(gc);
        for (ulong gi = 0; gi < groups.GetCount(); gi++)
        {
            var g = PixApiExtensions.Get<IPixGpuCaptureCounterGroup>(groups, gi);
            string gname = g.GetName().ToString() ?? "";
            var mem = Microsoft.PIX.Extension.GpuCapture.Analysis.Counters.PixApiExtensionsGpuCaptureCounters.GetCounters(g);
            var mn = new JsonArray();
            if (gname.StartsWith("D3D", StringComparison.Ordinal))
                for (ulong k = 0; k < mem.GetCount(); k++) mn.Add(PixApiExtensions.Get<IPixGpuCaptureCounter>(mem, k).GetName().ToString());
            groupsJson.Add(new JsonObject { ["id"] = (uint)g.GetId(), ["name"] = gname, ["count"] = mem.GetCount(), ["members"] = mn });
            if (gname.Contains(GroupFilter, StringComparison.OrdinalIgnoreCase))
                for (ulong k = 0; k < mem.GetCount(); k++) { var c = PixApiExtensions.Get<IPixGpuCaptureCounter>(mem, k); if (!picked.Any(x => x.GetId() == c.GetId())) { picked.Add(c); names.Add(c.GetName().ToString() + " #" + (uint)c.GetId()); } }
        }
        result["groups"] = groupsJson;
        result["picked"] = names;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var riid = typeof(IPixGpuCaptureCounterData).GUID; object dataObj; unsafe { gc.CollectCounters((ulong)picked.Count, picked.ToArray(), &riid, out dataObj); }
        result["collectMs"] = sw.ElapsedMilliseconds;
        var data = (IPixGpuCaptureCounterData)dataObj;
        var vals = new JsonObject();
        foreach (var c in picked)
            vals[c.GetName().ToString()! + " #" + (uint)c.GetId()] = T(() => JsonValue.Create(Microsoft.PIX.Extension.GpuCapture.Analysis.Counters.PixApiExtensionsGpuCaptureCounters.GetEventData(data, c.GetId(), ev)));
        result["values"] = vals;
    }

    private static JsonNode? T(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) { return new JsonObject { ["error"] = ex.GetType().Name + ": " + ex.Message, ["hresult"] = $"0x{ex.HResult:X8}" }; }
    }
}
