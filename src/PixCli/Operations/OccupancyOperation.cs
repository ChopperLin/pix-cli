using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G5.2: PIX's Occupancy view: occupancy types (with max slots) and pipeline stages for this
/// capture on the analysis adapter, and, when collected, the occupancy points (time ns, slots) of
/// every (type, stage) series over the whole replay and optionally for one event. Points: exact
/// counts and first/last/max inline, a bounded prefix per series, all of them in a CSV artifact.
/// </summary>
internal sealed class GpuOccupancyOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.occupancy",
        "Occupancy of a GPU capture: occupancy types (max slots) and pipeline stages; with --collect, the (time ns, slots) points per type and stage, whole replay and optionally one event. Replays; collection needs the performance-logging permission. Paged over series.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            PerfArgs.Collect,
            PerfArgs.Source,
            PerfArgs.Index,
            PerfArgs.GlobalId,
            PerfArgs.ExpectName,
            GpuApi.QueueId,
            new ParameterSpec("max-points", "int", false, "Points listed inline per series (all points are in pointsCsv).", "100"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G5.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        bool collect = PerfArgs.Bool(context, "collect", true);
        string source = PerfArgs.SourceOf(context);
        int maxPoints = context.GetInt("max-points", 100, 0, 10_000);
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = PerfArgs.OptionalEvent(context, run);
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.occupancy");
        request["collect"] = collect;
        request["source"] = source;
        request["maxInlinePoints"] = maxPoints;
        request["artifactDirectory"] = Path.GetFullPath(run.RunDirectory);
        if (ev is { } e)
        {
            request["queueId"] = e.Queue["id"]!.GetValue<uint>();
            request["index"] = e.Event.Index;
            request["expectName"] = e.Event.Name;
        }
        var data = GpuApi.Request(context, run, "occupancy", request);

        var result = new JsonObject
        {
            ["catalog"] = new JsonObject
            {
                ["types"] = data["types"]!.DeepClone(),
                ["stages"] = data["stages"]!.DeepClone(),
                ["supportedInTimingPass"] = data["supportedInTimingPass"]!.DeepClone(),
            },
        };
        if (ev is { } scoped)
        {
            var eo = scoped.Event.ToJson(includePath: true);
            eo["queueId"] = scoped.Queue["id"]!.DeepClone();
            result["event"] = eo;
        }
        if (!collect) result["collection"] = PerfArgs.NotRequested();
        else
        {
            var series = data["series"]!.AsArray().Select(s => s!).ToList();
            var c = page.Apply(series, s => s.DeepClone(), "series");
            c["state"] = "collected";
            c["source"] = source;
            c["collectedTypes"] = data["collectedTypes"]?.DeepClone();
            c["collectedStages"] = data["collectedStages"]?.DeepClone();
            c["pointsCsv"] = data["pointsCsv"]?.DeepClone();
            c["seriesNote"] = "One series per (scope, type, stage). state: ok | empty (PIX returned zero points) | error (PIX call failed, see error). points: [timeNanoseconds, slots].";
            result["collection"] = c;
        }
        result["timings"] = PerfArgs.Timings(data, "catalogMs", "collectMs", "readMs");
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }
}
