using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.DrPix;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Analysis;

namespace PixApiHost;

/// <summary>
/// G5.4: Dr. PIX (IPixGpuCaptureAnalysis::GetDrPix). Lists the experiments PIX and the GPU plugin
/// offer for this capture on the analysis adapter (GUID, name, category, help text, source), and
/// runs named experiments over an event range of one queue (RunExperiments), returning each
/// experiment's status HRESULT, metrics (group, name, label, typed value, depth) and messages.
/// </summary>
internal static class DrPix
{
    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        var wanted = request["experiments"] is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
        bool run = wanted.Count > 0;
        EventScope.Event? first = null, last = null;
        if (run)
        {
            first = EventScope.Resolve(queues, request, "firstIndex", "expectFirstName") ?? throw new HostException("host.usage", "request.firstIndex is required to run experiments.");
            last = EventScope.Resolve(queues, request, "lastIndex", "expectLastName") ?? throw new HostException("host.usage", "request.lastIndex is required to run experiments.");
            if (first.Value.Info.Index > last.Value.Info.Index) throw new HostException("host.usage", "firstIndex must not be after lastIndex.");
        }

        using var session = AnalysisSession.Start(doc, request);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var drPix = PixApiExtensionsGpuCaptureAnalysis.GetDrPix(session.Analysis);
        ulong n = drPix.GetExperimentCount();
        var experiments = new List<(Guid Guid, string Name, JsonObject Json)>();
        for (ulong i = 0; i < n; i++)
        {
            PIX_EXPERIMENT_DESC d = default;
            unsafe { drPix.GetExperiment(i, &d); }
            string name = d.Name.ToString() ?? "";
            experiments.Add((d.Guid, name, new JsonObject
            {
                ["guid"] = d.Guid.ToString("D"),
                ["name"] = name,
                ["category"] = d.Category.ToString(),
                ["helpText"] = d.HelpText.ToString(),
                ["source"] = d.Source switch
                {
                    PIX_EXPERIMENT_SOURCE.PIX_EXPERIMENT_SOURCE_PIX => "pix",
                    PIX_EXPERIMENT_SOURCE.PIX_EXPERIMENT_SOURCE_GPU_PLUGIN => "gpu-plugin",
                    var other => ((int)other).ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            }));
        }
        var result = new JsonObject
        {
            ["experimentCount"] = n,
            ["experiments"] = new JsonArray(experiments.Select(e => (JsonNode)e.Json.DeepClone()).ToArray()),
            ["catalogMs"] = sw.ElapsedMilliseconds,
        };

        if (run)
        {
            var runParams = wanted.Select(w =>
            {
                var match = experiments.Where(e => e.Name == w || string.Equals(e.Guid.ToString("D"), w, StringComparison.OrdinalIgnoreCase)).ToList();
                if (match.Count != 1)
                    throw new HostException("experiment.not_found", match.Count == 0 ? $"No Dr. PIX experiment named '{w}' (or with that GUID)." : $"'{w}' names {match.Count} experiments; pass the GUID.",
                        new JsonObject { ["name"] = w });
                return new PIX_EXPERIMENT_RUN_PARAMS { ExperimentGuid = match[0].Guid, FirstEvent = first!.Value.Info, LastEvent = last!.Value.Info };
            }).ToArray();

            var fromCallback = new List<IPixGpuCaptureExperimentResult>();
            var callback = new DelegateExperimentCallback { OnResultAvailable = r => { lock (fromCallback) fromCallback.Add(r); } };
            var progress = new ProgressSink();
            sw.Restart();
            var collection = PerfGate.Collect("RunExperiments", () => drPix.RunExperiments(runParams, callback, progress, null), session);
            result["runMs"] = sw.ElapsedMilliseconds;
            result["progress"] = progress.ToJson();

            var results = new List<IPixGpuCaptureExperimentResult>();
            ulong count = collection.GetCount();
            for (ulong i = 0; i < count; i++)
            {
                try { results.Add(PixApiExtensions.Get<IPixGpuCaptureExperimentResult>(collection, i)); }
                catch (InvalidCastException) { }
            }
            result["resultSource"] = results.Count > 0 ? "RunExperiments collection" : "experiment callback";
            if (results.Count == 0) lock (fromCallback) results.AddRange(fromCallback);
            result["resultCollectionCount"] = count;
            result["callbackResultCount"] = fromCallback.Count;
            result["range"] = new JsonObject { ["first"] = first!.Value.Json, ["last"] = last!.Value.Json };
            result["results"] = new JsonArray(results.Select(r => (JsonNode)ResultJson(r, experiments)).ToArray());
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        result["analysis"] = report;
        return result;
    }

    private static JsonObject ResultJson(IPixGpuCaptureExperimentResult r, List<(Guid Guid, string Name, JsonObject Json)> experiments)
    {
        var o = new JsonObject();
        try
        {
            var p = r.GetExperimentRunParams();
            o["guid"] = p.ExperimentGuid.ToString("D");
            o["name"] = experiments.FirstOrDefault(e => e.Guid == p.ExperimentGuid).Name;
            o["firstEventIndex"] = p.FirstEvent.Index;
            o["lastEventIndex"] = p.LastEvent.Index;
        }
        catch (COMException ex) { o["runParamsError"] = PerfGate.Error(ex); }
        try
        {
            int hr = r.GetExperimentStatus();
            o["status"] = PerfGate.Hex(hr);
            o["statusName"] = hr == 0 ? "S_OK" : PerfGate.Name(hr);
            o["state"] = hr >= 0 ? "ok" : (uint)hr == PerfGate.MissingPerformanceLoggingPermissions ? "permission_missing" : "failed";
        }
        catch (COMException ex) { o["statusError"] = PerfGate.Error(ex); o["state"] = "unknown"; }
        var metrics = new JsonArray();
        ulong mc = r.GetExperimentMetricCount();
        for (ulong i = 0; i < mc; i++)
        {
            try
            {
                var m = r.GetExperimentMetric(i);
                metrics.Add(new JsonObject
                {
                    ["group"] = m.GroupName.ToString(),
                    ["name"] = m.Name.ToString(),
                    ["valueLabel"] = m.ValueLabel.ToString(),
                    ["value"] = Value(m.Value),
                    ["depth"] = m.Depth,
                });
            }
            catch (COMException ex) { metrics.Add(new JsonObject { ["index"] = i, ["error"] = PerfGate.Error(ex) }); }
        }
        o["metricCount"] = mc;
        o["metrics"] = metrics;
        var messages = new JsonArray();
        ulong nm = r.GetExperimentMessageCount();
        for (ulong i = 0; i < nm; i++)
        {
            try
            {
                var m = r.GetExperimentMessage(i);
                messages.Add(new JsonObject
                {
                    ["type"] = m.Type switch
                    {
                        PIX_MESSAGE_TYPE.PIX_MESSAGE_TYPE_INFO => "info",
                        PIX_MESSAGE_TYPE.PIX_MESSAGE_TYPE_WARNING => "warning",
                        PIX_MESSAGE_TYPE.PIX_MESSAGE_TYPE_ERROR => "error",
                        var other => ((int)other).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                    ["message"] = m.Message.ToString(),
                });
            }
            catch (COMException ex) { messages.Add(new JsonObject { ["index"] = i, ["error"] = PerfGate.Error(ex) }); }
        }
        o["messageCount"] = nm;
        o["messages"] = messages;
        return o;
    }

    internal static JsonNode? Value(PIX_VALUE v) => v.ValueType switch
    {
        PIX_VALUE_TYPE.PIX_VALUE_NUMERIC => PerfGate.NumericValue(v.Value.ValueNumeric.Bits, (uint)v.Value.ValueNumeric.FormatSpecifier),
        PIX_VALUE_TYPE.PIX_VALUE_STRING => new JsonObject { ["kind"] = "string", ["value"] = v.Value.ValueString.ToString() },
        _ => new JsonObject { ["kind"] = "unknown", ["valueTypeRaw"] = (int)v.ValueType },
    };

    [ComVisible(true)]
    private sealed class ProgressSink : IPixProgressNotifications
    {
        private readonly object gate = new();
        private readonly List<string> status = new();
        private float last = -1;
        public void OnStatus(Windows.Win32.Foundation.PCWSTR s) { string t = s.ToString(); lock (gate) if (status.Count < 100) status.Add(t); }
        public void OnProgress(float p) { lock (gate) last = p; }
        public JsonObject ToJson()
        {
            lock (gate) return new JsonObject
            {
                ["lastProgress"] = last < 0 ? null : last,
                ["status"] = new JsonArray(status.TakeLast(20).Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            };
        }
    }
}
