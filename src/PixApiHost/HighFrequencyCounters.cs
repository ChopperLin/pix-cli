using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.GpuCapture.Analysis.HighFrequencyCounters;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Timing;

namespace PixApiHost;

/// <summary>
/// G5.3: high-frequency (time-series) GPU counters (IPixGpuCaptureAnalysis::GetHighFrequencyCounters).
/// Catalog: counters, counter groups, PIX's curated counter sets for this GPU. Collection:
/// CollectCounterData over named curated sets and/or one user-defined set built from named
/// counters (CreateGpuCounterSet), or the timing pass's pre-determined sets. Counters and sets are
/// resolved by name inside this session (ids are only valid per session). Samples go to a CSV
/// artifact; each series reports exact count, batch, first/last timestamp and min/max inline.
/// </summary>
internal static class HighFrequencyCounters
{
    public static JsonObject Get(IPixGpuCaptureDocument doc, JsonObject request)
    {
        bool collect = request["collect"]?.GetValue<bool>() ?? false;
        string source = request["source"]?.GetValue<string>() ?? "standalone";
        if (source is not ("standalone" or "timing-pass")) throw new HostException("host.usage", "request.source must be standalone or timing-pass.");
        var setNames = Strings(request["counterSets"]);
        var counterNames = Strings(request["counters"]);
        int maxInline = request["maxInlineSamples"]?.GetValue<int>() ?? 0;
        if (collect && source == "standalone" && setNames.Count == 0 && counterNames.Count == 0)
            throw new HostException("host.usage", "Standalone collection needs counterSets and/or counters (names from the catalog).");

        using var session = AnalysisSession.Start(doc, request);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hfc = PerfGate.Collect("GetHighFrequencyCounters", () => PixApiExtensionsGpuCaptureAnalysis.GetHighFrequencyCounters(session.Analysis), session);
        var counters = PerfGate.Collect("GetCounters", () => hfc.GetCounters(), session);
        var groups = PerfGate.Collect("GetCounterGroups", () => hfc.GetCounterGroups(), session);
        var sets = PerfGate.Collect("GetGpuCounterSets", () => hfc.GetGpuCounterSets(), session);
        var result = new JsonObject
        {
            ["counters"] = new JsonArray(counters.Select(c => (JsonNode)CounterJson(c)).ToArray()),
            ["groups"] = new JsonArray(groups.Select(g => (JsonNode)CollectionJson(g)).ToArray()),
            ["counterSets"] = new JsonArray(sets.Select(s => (JsonNode)CollectionJson(s)).ToArray()),
            ["catalogMs"] = sw.ElapsedMilliseconds,
        };

        if (collect)
        {
            sw.Restart();
            IPixGpuCaptureHighFrequencyCounterData data;
            if (source == "standalone")
            {
                var chosen = new List<IPixGpuCaptureHighFrequencyCounterCollection>();
                foreach (var n in setNames)
                    chosen.Add(sets.FirstOrDefault(s => s.GetName().ToString() == n)
                        ?? throw new HostException("counter.not_found", $"No curated counter set named '{n}'.", new JsonObject { ["kind"] = "counterSet", ["name"] = n }));
                if (counterNames.Count > 0)
                {
                    var picked = counterNames.Select(n => counters.FirstOrDefault(c => c.GetName().ToString() == n)
                        ?? throw new HostException("counter.not_found", $"No high-frequency counter named '{n}'.", new JsonObject { ["kind"] = "counter", ["name"] = n })).ToList();
                    chosen.Add(PerfGate.Collect("CreateGpuCounterSet", () => hfc.CreateGpuCounterSet(picked, "pix-cli", "Counters selected by name through pix-cli"), session));
                }
                data = PerfGate.Collect("CollectCounterData", () => hfc.CollectCounterData(chosen), session);
            }
            else
            {
                var timing = PerfGate.Collect("CollectTiming(collectAdditionalDataSources=true)",
                    () => PixApiExtensionsGpuCaptureAnalysis.CollectTiming<IPixGpuCaptureTiming>(session.Analysis, true), session);
                if (!timing.HasHighFrequencyCounterData())
                    throw new HostException("perf.data_absent", "The timing pass collected no high-frequency counter data (IPixGpuCaptureTiming::HasHighFrequencyCounterData is FALSE).");
                data = PerfGate.Collect("GetHighFrequencyCounterData", () => timing.GetHighFrequencyCounterData(), session);
            }
            result["collectMs"] = sw.ElapsedMilliseconds;
            result["source"] = source;
            result["collectedInTimingPass"] = (bool)data.IsCollectedInTimingPass();
            sw.Restart();
            result["series"] = Series(data, maxInline, PerfGate.ArtifactPath(request, "hf-counter-samples.csv"), result);
            result["readMs"] = sw.ElapsedMilliseconds;
        }
        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        result["analysis"] = report;
        return result;
    }

    private static JsonArray Series(IPixGpuCaptureHighFrequencyCounterData data, int maxInline, string? csvPath, JsonObject result)
    {
        var series = new JsonArray();
        var csv = csvPath == null ? null : new StreamWriter(csvPath, false, new UTF8Encoding(false));
        try
        {
            csv?.WriteLine("setName,counterName,batchId,timestampNanoseconds,value");
            foreach (var set in data.GetCollectedCounterSets())
            {
                string setName = set.GetName().ToString() ?? "";
                foreach (var c in set.GetCounters())
                {
                    string name = c.GetName().ToString() ?? "";
                    var o = new JsonObject { ["counterSet"] = setName, ["counter"] = name, ["counterId"] = c.GetId() };
                    try
                    {
                        data.GetSamples(set, c, out ulong batch, out var ts, out var values);
                        o["state"] = ts.Count == 0 ? "empty" : "ok";
                        o["batchId"] = batch;
                        o["sampleCount"] = ts.Count;
                        if (ts.Count > 0)
                        {
                            o["firstTimestampNanoseconds"] = ts[0];
                            o["lastTimestampNanoseconds"] = ts[^1];
                            o["min"] = Num(values.Min());
                            o["max"] = Num(values.Max());
                        }
                        if (maxInline > 0)
                        {
                            o["samples"] = new JsonArray(ts.Take(maxInline).Select((t, i) => (JsonNode)new JsonArray(t, Num(values[i]))).ToArray());
                            o["samplesTruncated"] = ts.Count > maxInline;
                        }
                        if (csv != null)
                            for (int i = 0; i < ts.Count; i++)
                                csv.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Csv(setName)},{Csv(name)},{batch},{ts[i]},{values[i]:R}"));
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
                    {
                        o["state"] = "error";
                        o["error"] = PerfGate.Error(ex);
                    }
                    series.Add(o);
                }
            }
        }
        finally { csv?.Dispose(); }
        result["samplesCsv"] = csvPath;
        return series;
    }

    private static JsonNode? Num(double v) => double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture));

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static JsonObject CounterJson(IPixGpuCaptureHighFrequencyCounter c) => new()
    {
        ["id"] = c.GetId(),
        ["name"] = c.GetName().ToString(),
        ["description"] = c.GetDescription().ToString(),
        ["algorithmDescription"] = c.GetAlgorithmDescription().ToString(),
        ["providerId"] = c.GetProviderId().ToString(),
        ["maximumValue"] = c.HasMaximumValue() ? c.GetMaximumValue() : null,
    };

    private static JsonObject CollectionJson(IPixGpuCaptureHighFrequencyCounterCollection g) => new()
    {
        ["id"] = g.GetId(),
        ["name"] = g.GetName().ToString(),
        ["description"] = g.GetDescription().ToString(),
        ["supportedInTimingPass"] = (bool)g.IsSupportedInTimingPass(),
        ["combiner"] = g.GetCombiner() switch
        {
            PIX_GPU_COUNTER_SET_COMBINER.PIX_GPU_COUNTER_SET_COMBINER_OVERLAID => "overlaid",
            PIX_GPU_COUNTER_SET_COMBINER.PIX_GPU_COUNTER_SET_COMBINER_STACKED => "stacked",
            var other => ((uint)other).ToString(CultureInfo.InvariantCulture),
        },
        // Members as PIX lists them in this collection (names can differ from the catalog's, e.g.
        // "NVIDIA: VRAM(%)" in a set vs "VRAM Throughput(%)" in the catalog); ids join them within this session.
        ["counterNames"] = new JsonArray(g.GetCounters().Select(c => (JsonNode)JsonValue.Create(c.GetName().ToString())!).ToArray()),
        ["counterIds"] = new JsonArray(g.GetCounters().Select(c => (JsonNode)JsonValue.Create(c.GetId())).ToArray()),
    };

    private static List<string> Strings(JsonNode? n) => n is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
}
