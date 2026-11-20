using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G5.3: PIX's high-frequency (time-series) GPU counters: the catalog (counters with provider and
/// maximum, counter groups, PIX's curated counter sets for this GPU) and, when collected, the
/// samples (timestamp ns, value) per counter of the chosen sets. Counters and sets are named, not
/// numbered: ids are valid only inside one analysis session.
/// </summary>
internal sealed class GpuHighFrequencyCountersOperation : IOperation
{
    private static readonly string[] Sections = { "counters", "groups", "counter-sets" };

    public OperationSpec Spec { get; } = new(
        "gpu.high-frequency-counters",
        "High-frequency GPU counters of a capture: counter catalog, groups and curated counter sets; with --collect, time-series samples (timestamp ns, value) per counter for named sets/counters or the timing pass. Replays; collection needs the performance-logging permission. Paged.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("collect", "bool", false, "false: catalog only. true: collect samples (needs --counter-sets/--counters, or --source timing-pass; needs the performance-logging permission).", "false"),
            PerfArgs.Source,
            new ParameterSpec("counter-sets", "list", false, "Exact names of curated counter sets (from the catalog) to collect."),
            new ParameterSpec("counters", "list", false, "Exact counter names, collected as one user-defined set (CreateGpuCounterSet)."),
            new ParameterSpec("section", "string", false, "Catalog list to page: counters, groups or counter-sets.", "counters"),
            new ParameterSpec("name-contains", "string", false, "Catalog: case-insensitive substring filter on names."),
            new ParameterSpec("descriptions", "bool", false, "Include counter descriptions and algorithm descriptions.", "true"),
            new ParameterSpec("max-samples", "int", false, "Samples listed inline per series (all samples are in samplesCsv).", "50"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G5.3" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        bool collect = PerfArgs.Bool(context, "collect", false);
        string source = PerfArgs.SourceOf(context);
        var sets = GpuPixtool.SplitList(context.Args.Get("counter-sets")).ToList();
        var counters = GpuPixtool.SplitList(context.Args.Get("counters")).ToList();
        if (collect && source == "standalone" && sets.Count == 0 && counters.Count == 0)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--collect true with --source standalone needs --counter-sets and/or --counters.",
                PixCliException.RecoveryAction("list_counter_sets", "Run with --collect false --section counter-sets for PIX's curated sets."));
        string section = context.Args.Get("section") ?? "counters";
        if (!Sections.Contains(section)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--section must be one of {string.Join(", ", Sections)}.");
        string? contains = context.Args.Get("name-contains");
        bool descriptions = PerfArgs.Bool(context, "descriptions", true);
        int maxSamples = context.GetInt("max-samples", 50, 0, 10_000);
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.hf-counters");
        request["collect"] = collect;
        request["source"] = source;
        request["counterSets"] = new JsonArray(sets.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        request["counters"] = new JsonArray(counters.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        request["maxInlineSamples"] = maxSamples;
        request["artifactDirectory"] = Path.GetFullPath(run.RunDirectory);
        var data = GpuApi.Request(context, run, "hf-counters", request);

        string key = section == "counter-sets" ? "counterSets" : section;
        var catalogItems = data[key]!.AsArray().Select(x => x!.AsObject())
            .Where(x => contains == null || (x["name"]?.GetValue<string>() ?? "").Contains(contains, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var catalog = page.Apply(collect ? new List<JsonObject>() : catalogItems, x =>
        {
            var o = (JsonObject)x.DeepClone();
            if (!descriptions) { o.Remove("description"); o.Remove("algorithmDescription"); }
            return o;
        }, "items");
        catalog["section"] = section;
        catalog["counterTotal"] = data["counters"]!.AsArray().Count;
        catalog["groupTotal"] = data["groups"]!.AsArray().Count;
        catalog["counterSetTotal"] = data["counterSets"]!.AsArray().Count;
        catalog["filter"] = new JsonObject { ["nameContains"] = contains };
        if (collect) catalog["note"] = "Catalog items are not paged while collecting; the page applies to collection.series.";

        var result = new JsonObject { ["catalog"] = catalog };
        if (!collect) result["collection"] = PerfArgs.NotRequested();
        else
        {
            var series = data["series"]!.AsArray().Select(s => s!).ToList();
            var c = page.Apply(series, s => s.DeepClone(), "series");
            c["state"] = "collected";
            c["source"] = source;
            c["collectedInTimingPass"] = data["collectedInTimingPass"]?.DeepClone();
            c["samplesCsv"] = data["samplesCsv"]?.DeepClone();
            c["seriesNote"] = "One series per (counter set, counter). state: ok | empty | error. samples: [timestampNanoseconds, value]. Same batchId = same pass and timestamps.";
            result["collection"] = c;
        }
        result["timings"] = PerfArgs.Timings(data, "catalogMs", "collectMs", "readMs");
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }
}
