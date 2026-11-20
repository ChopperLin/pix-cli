using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G5.4: PIX's Dr. PIX: the experiments PIX and the GPU vendor plugin offer for this capture on the
/// analysis adapter, and the result of running named experiments over an event range of one queue
/// (status HRESULT, metrics with typed values, messages). Facts only; interpreting the metrics
/// stays with the caller.
/// </summary>
internal sealed class GpuDrPixOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.drpix",
        "Dr. PIX on a GPU capture: experiment list (GUID, name, category, help text, source pix|gpu-plugin); with --experiments, runs them over an event range and returns per-experiment status, metrics (group, name, label, typed value, depth) and messages. Replays.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("experiments", "list", false, "Exact experiment names or GUIDs to run. Omit to list experiments only."),
            new ParameterSpec("source-filter", "string", false, "List only experiments from pix or gpu-plugin."),
            new ParameterSpec("first-index", "int", false, "First event index of the range (default 0)."),
            new ParameterSpec("last-index", "int", false, "Last event index of the range (default: last event of the queue)."),
            new ParameterSpec("first-global-id", "int", false, "First event by Global ID (instead of --first-index)."),
            new ParameterSpec("last-global-id", "int", false, "Last event by Global ID (instead of --last-index)."),
            GpuApi.QueueId,
            new ParameterSpec("help-text", "bool", false, "Include experiment help text.", "true"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G5.4" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var experiments = GpuPixtool.SplitList(context.Args.Get("experiments")).ToList();
        string? sourceFilter = context.Args.Get("source-filter");
        if (sourceFilter is not (null or "pix" or "gpu-plugin"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--source-filter must be pix or gpu-plugin.");
        bool helpText = PerfArgs.Bool(context, "help-text", true);
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.drpix");
        JsonObject? range = null;
        if (experiments.Count > 0)
        {
            var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
            if (events.Count == 0) throw new PixCliException(ErrorCodes.EventNotFound, $"Queue {queue["id"]} has no events.");
            var first = Pick(context, events, "first-index", "first-global-id", events[0]);
            var last = Pick(context, events, "last-index", "last-global-id", events[^1]);
            if (first.Index > last.Index) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"The range starts at event {first.Index} after its end {last.Index}.");
            request["experiments"] = new JsonArray(experiments.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            request["queueId"] = queue["id"]!.GetValue<uint>();
            request["firstIndex"] = first.Index;
            request["expectFirstName"] = first.Name;
            request["lastIndex"] = last.Index;
            request["expectLastName"] = last.Name;
            range = new JsonObject { ["queue"] = queue.DeepClone(), ["first"] = first.ToJson(includePath: false), ["last"] = last.ToJson(includePath: false) };
        }
        var data = GpuApi.Request(context, run, "drpix", request);

        var list = data["experiments"]!.AsArray().Select(x => x!.AsObject())
            .Where(x => sourceFilter == null || x["source"]?.GetValue<string>() == sourceFilter).ToList();
        var result = new JsonObject
        {
            ["experimentTotal"] = data["experimentCount"]!.DeepClone(),
            ["bySource"] = new JsonObject
            {
                ["pix"] = data["experiments"]!.AsArray().Count(x => x!["source"]?.GetValue<string>() == "pix"),
                ["gpu-plugin"] = data["experiments"]!.AsArray().Count(x => x!["source"]?.GetValue<string>() == "gpu-plugin"),
            },
            ["experiments"] = page.Apply(list, x =>
            {
                var o = (JsonObject)x.DeepClone();
                if (!helpText) o.Remove("helpText");
                return o;
            }, "items"),
        };
        if (range == null) result["run"] = new JsonObject { ["state"] = "not_requested", ["note"] = "Pass --experiments to run experiments." };
        else
        {
            var results = data["results"]!.AsArray();
            var byState = new JsonObject();
            foreach (var g in results.GroupBy(r => r!["state"]?.GetValue<string>() ?? "unknown").OrderBy(g => g.Key, StringComparer.Ordinal))
                byState[g.Key] = g.Count();
            bool allBlocked = results.Count > 0 && results.All(r => r!["state"]?.GetValue<string>() == "permission_missing");
            result["run"] = new JsonObject
            {
                ["state"] = allBlocked ? "permission_missing" : "ran",
                ["resultsByState"] = byState,
                ["permissionEvidence"] = byState.ContainsKey("permission_missing") ? PixCli.Tools.PerfPermission.Evidence() : null,
                ["range"] = range,
                ["resultCount"] = results.Count,
                ["resultSource"] = data["resultSource"]?.DeepClone(),
                ["results"] = results.DeepClone(),
                ["progress"] = data["progress"]?.DeepClone(),
                ["note"] = "Per result: state ok | failed | permission_missing (status 0x8ABC0076 = E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS) | unknown; status is the experiment's HRESULT.",
            };
        }
        result["timings"] = PerfArgs.Timings(data, "catalogMs", "runMs");
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }

    private static Captures.GpuEvent Pick(OperationContext context, IReadOnlyList<Captures.GpuEvent> events, string indexName, string gidName, Captures.GpuEvent fallback)
    {
        string? ix = context.Args.Get(indexName), gid = context.Args.Get(gidName);
        if (ix != null && gid != null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Pass at most one of --{indexName} or --{gidName}.");
        if (ix != null)
            return int.TryParse(ix, out int i) && i >= 0 && i < events.Count ? events[i]
                : throw new PixCliException(ErrorCodes.EventNotFound, $"No event with index {ix}.");
        if (gid != null)
            return long.TryParse(gid, out long g) && events.FirstOrDefault(e => e.GlobalId == g) is { } ev ? ev
                : throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {gid}.");
        return fallback;
    }
}
