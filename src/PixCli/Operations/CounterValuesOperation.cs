using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G0.1 counter columns through the PIX API (IPixGpuCaptureCounters::CollectCounters): per-event
/// values of named GPU counters on one queue, joined with event identity. Counters are named (ids
/// are per session). The pixtool path stays gpu.events --source pixtool --counters.
/// </summary>
internal sealed class GpuCounterValuesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.counter-values",
        "Per-event GPU counter values (PIX API CollectCounters) for named counters on one queue, joined with index, name and Global ID. Values are PIX's raw UINT64; events without a value are omitted, null marks a counter without a value at a listed event. Replays; needs the performance-logging permission. Paged.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("counters", "list", true, "Exact counter names (from gpu.counters), comma-separated."),
            GpuApi.QueueId,
            new ParameterSpec("has-global-id", "bool", false, "true: only GPU work items."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on event name."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G0.1 (counter columns)" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var counters = GpuPixtool.SplitList(context.Args.Get("counters")).ToList();
        if (counters.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--counters is required (exact names from gpu.counters).");
        var page = Page.From(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));

        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.counter-values");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["counters"] = new JsonArray(counters.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        var data = GpuApi.Request(context, run, "counter-values", request);
        if (data["queue"]!["eventCount"]!.GetValue<int>() != events.Count)
            throw new PixCliException(ErrorCodes.Internal, "Counter queue event count differs from the event list.");

        IEnumerable<(Captures.GpuEvent Ev, JsonNode V)> rows = data["events"]!.AsArray().Select(v => (events[v!["index"]!.GetValue<int>()], v!));
        if (context.Args.Get("has-global-id") is { } hg)
        {
            bool want = PerfArgs.Bool(context, "has-global-id", true);
            rows = rows.Where(r => r.Ev.GlobalId.HasValue == want);
        }
        if (context.Args.Get("name-contains") is { } nc)
            rows = rows.Where(r => r.Ev.Name.Contains(nc, StringComparison.OrdinalIgnoreCase));
        var list = rows.ToList();
        var result = page.Apply(list, r =>
        {
            var o = r.Ev.ToJson(includePath: context.Detail);
            o["counters"] = r.V["values"]!.DeepClone();
            return o;
        }, "events");
        result["queue"] = queue.DeepClone();
        result["collectedCounters"] = data["collectedCounters"]?.DeepClone();
        result["eventsWithValues"] = data["events"]!.AsArray().Count;
        result["valueNote"] = "Raw UINT64 per PIX; interpret with the counter's data type (dataTypeRaw; 7 on this adapter is not a documented PIX_FORMAT_SPECIFIER_TYPE).";
        result["timings"] = PerfArgs.Timings(data, "collectCountersMs");
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }
}
