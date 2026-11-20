using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G0.2: the GPU counter catalog PIX offers for this capture on the analysis adapter: id, name,
/// description and data type per counter, and the counter groups. Starts an analysis (replay
/// setup) but collects nothing. Counter ids are per capture and adapter; never hardcode them.
/// </summary>
internal sealed class GpuCountersOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.counters",
        "GPU counter catalog for this capture on the analysis adapter: counter id, name, description, data type; counter groups with member counts. Starts an analysis; collects no values.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("name-contains", "string", false, "Only counters whose name contains this text (case-insensitive)."),
            new ParameterSpec("group-id", "int", false, "Only counters in this group (ids from the groups list)."),
            new ParameterSpec("descriptions", "bool", false, "Include counter descriptions.", "true"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G0.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? contains = context.Args.Get("name-contains");
        uint? groupId = null;
        if (context.Args.Get("group-id") is { } g)
            groupId = uint.TryParse(g, out uint v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--group-id must be a non-negative integer, got '{g}'.");
        bool descriptions = context.Args.Get("descriptions") is not { } d
            || (bool.TryParse(d, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--descriptions must be true or false."));
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = GpuApi.Request(context, run, "counter-catalog", GpuReplayCheckOperation.AnalysisRequest(context, "gpu.counter-catalog"));

        var groups = data["groups"]!.AsArray();
        HashSet<uint>? members = null;
        if (groupId != null)
        {
            var group = groups.FirstOrDefault(x => x!["id"]!.GetValue<uint>() == groupId)
                ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No counter group with id {groupId}.",
                    PixCliException.RecoveryAction("list_groups", "Run gpu.counters without --group-id and read groups."));
            members = group["counterIds"]!.AsArray().Select(x => x!.GetValue<uint>()).ToHashSet();
        }
        var counters = data["counters"]!.AsArray().Select(c => c!.AsObject())
            .Where(c => members == null || members.Contains(c["id"]!.GetValue<uint>()))
            .Where(c => contains == null || c["name"]!.GetValue<string>().Contains(contains, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return new JsonObject
        {
            ["counterTotal"] = data["counterCount"]!.DeepClone(),
            ["groups"] = new JsonArray(groups.Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x!["id"]!.DeepClone(),
                ["name"] = x["name"]!.DeepClone(),
                ["description"] = x["description"]!.DeepClone(),
                ["counterCount"] = x["counterIds"]!.AsArray().Count,
            }).ToArray()),
            ["filter"] = new JsonObject { ["nameContains"] = contains, ["groupId"] = groupId },
            ["counters"] = page.Apply(counters, c =>
            {
                var o = (JsonObject)c.DeepClone();
                if (!descriptions) o.Remove("description");
                return o;
            }, "items"),
            ["analysis"] = data["analysis"]?.DeepClone(),
            ["note"] = "Catalog only; values need counter collection (performance-logging permission). Counter ids are valid only within one analysis session: refer to counters by name. pixtool list-counters additionally lists the four timing columns (EOP/TOP start and duration), which the PIX API serves through CollectTiming (gpu.timing).",
        };
    }
}
