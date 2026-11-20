using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// Shared arguments of the performance atoms inside a GPU capture (G5.x, G0.1 counter values):
/// collect switch, collection source, optional event scope resolved through the PIX API event list.
/// </summary>
internal static class PerfArgs
{
    public static readonly ParameterSpec Collect = new("collect", "bool", false,
        "false: catalog only (needs a replay start, no performance-logging permission). true: also collect values (needs the permission).", "true");
    public static readonly ParameterSpec Source = new("source", "string", false,
        "standalone (dedicated replay) or timing-pass (collected alongside CollectTiming with additional data sources).", "standalone");
    public static readonly ParameterSpec Index = new("index", "int", false, "Event index on the queue (from gpu.events). One of --index / --global-id, optional.");
    public static readonly ParameterSpec GlobalId = new("global-id", "int", false, "Global ID of a GPU work item, optional.");
    public static readonly ParameterSpec ExpectName = new("expect-name", "string", false, "Fail with event.name_mismatch unless the event has exactly this name.");

    public static bool Bool(OperationContext context, string name, bool defaultValue)
    {
        if (context.Args.Get(name) is not { } s) return defaultValue;
        return bool.TryParse(s, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false, got '{s}'.");
    }

    public static string SourceOf(OperationContext context)
    {
        string s = context.Args.Get("source") ?? "standalone";
        return s is "standalone" or "timing-pass" ? s : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--source must be standalone or timing-pass, got '{s}'.");
    }

    /// <summary>One event by --index or --global-id on the (default) queue; null when neither is given.</summary>
    public static (JsonObject Queue, GpuEvent Event)? OptionalEvent(OperationContext context, GpuPixtool.Run run,
        string indexName = "index", string globalIdName = "global-id", string expectName = "expect-name")
    {
        string? indexArg = context.Args.Get(indexName), gidArg = context.Args.Get(globalIdName);
        if (indexArg == null && gidArg == null) return null;
        if (indexArg != null && gidArg != null)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Pass at most one of --{indexName} or --{globalIdName}.");
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events to list indices and Global IDs."));
        if (context.Args.Get(expectName) is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");
        return (queue, ev);
    }

    /// <summary>The not-requested state of a collection section (distinct from empty and from blocked).</summary>
    public static JsonObject NotRequested() => new() { ["state"] = "not_requested", ["note"] = "Pass --collect true to collect values." };

    public static JsonObject Timings(JsonObject data, params string[] keys)
    {
        var o = new JsonObject();
        foreach (var k in keys) if (data[k] != null) o[k] = data[k]!.DeepClone();
        if (data["timings"] is JsonObject t) foreach (var kv in t) o[kv.Key] = kv.Value?.DeepClone();
        if (data["analysis"]?["startAnalysisMs"] is { } s) o["startAnalysisMs"] = s.DeepClone();
        if (data["analysis"]?["analysisLockWaitMs"] is { } w) o["analysisLockWaitMs"] = w.DeepClone();
        return o;
    }
}
