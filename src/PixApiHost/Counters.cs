using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture.Analysis;
using Microsoft.PIX.Extension.GpuCapture.Analysis.Counters;

namespace PixApiHost;

/// <summary>
/// G0.2: the GPU counter catalog PIX offers for this capture on the analysis adapter
/// (<c>IPixGpuCaptureAnalysis::GetGpuCounters</c> → counters and counter groups). Needs a running
/// analysis; collects nothing. Counter ids are per capture/adapter and are never hardcoded.
/// </summary>
internal static class Counters
{
    public static JsonObject Catalog(IPixGpuCaptureDocument doc, JsonObject request)
    {
        using var session = AnalysisSession.Start(doc, request);
        var gpuCounters = PixApiExtensionsGpuCaptureAnalysis.GetGpuCounters(session.Analysis);

        var counters = new JsonArray();
        var all = PixApiExtensionsGpuCaptureCounters.GetCounters(gpuCounters);
        ulong n = all.GetCount();
        for (ulong i = 0; i < n; i++)
            counters.Add(CounterJson(PixApiExtensions.Get<IPixGpuCaptureCounter>(all, i)));

        var groups = new JsonArray();
        var allGroups = PixApiExtensionsGpuCaptureCounters.GetCounterGroups(gpuCounters);
        ulong g = allGroups.GetCount();
        for (ulong i = 0; i < g; i++)
        {
            var group = PixApiExtensions.Get<IPixGpuCaptureCounterGroup>(allGroups, i);
            var members = PixApiExtensionsGpuCaptureCounters.GetCounters(group);
            var ids = new JsonArray();
            ulong m = members.GetCount();
            for (ulong j = 0; j < m; j++)
                ids.Add((uint)PixApiExtensions.Get<IPixGpuCaptureCounter>(members, j).GetId());
            groups.Add(new JsonObject
            {
                ["id"] = (uint)group.GetId(),
                ["name"] = group.GetName().ToString(),
                ["description"] = group.GetDescription().ToString(),
                ["counterIds"] = ids,
            });
        }

        var report = (JsonObject)session.Report.DeepClone();
        report["notifications"] = session.Sink.ToJson();
        return new JsonObject
        {
            ["counterCount"] = n,
            ["counters"] = counters,
            ["groupCount"] = g,
            ["groups"] = groups,
            ["analysis"] = report,
        };
    }

    private static JsonObject CounterJson(IPixGpuCaptureCounter c) => new()
    {
        ["id"] = (uint)c.GetId(),
        ["name"] = c.GetName().ToString(),
        ["description"] = c.GetDescription().ToString(),
        ["dataTypeRaw"] = (uint)c.GetDataType(),
        // Observed on 2610.28 (NVIDIA RTX 5080): every counter reports 7, which is not a documented
        // PIX_FORMAT_SPECIFIER_TYPE combination (size bits 4/8/16/32/64, type bits 0x00FF0000).
        ["dataType"] = Enum.IsDefined(c.GetDataType()) ? c.GetDataType().ToString() : null,
    };
}
