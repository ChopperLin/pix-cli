using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G3.9: PIX's Resource History view for one resource (PIX_OP_GET_RESOURCE_HISTORY): per work
/// item that touches it, the queue and Global ID (resolved to its event), read / write, binding
/// slot, the resource state or enhanced-barrier layout PIX tracked there, the barrier decoded the
/// way PIX's view decodes it, PIX's own "state incompatible with the binding" verdict, memcopy /
/// destroy captions, and whether PIX's history is full or partial. L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuResourceStatesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.resource-states",
        "Per work item that touches one resource (PIX's Resource History view): queue, Global ID and event, read/write, binding, resource state or barrier layout, decoded barrier, PIX's state-incompatible verdict, full/partial status. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("api-object-id", "int", false, "Resource id (gpu.resources / gpu.bindings). One of --api-object-id / --resource-name."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new ParameterSpec("from-global-id", "int", false, "Only records with Global ID >= this."),
            new ParameterSpec("to-global-id", "int", false, "Only records with Global ID <= this."),
            Page.CursorParameter,
            Page.LimitParameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G3.9" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_RESOURCE_HISTORY (GpuResourceHistoryRequest)");
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --resource-name.");
        ulong? from = GpuShaderReferencesOperation.Optional(context, "from-global-id");
        ulong? to = GpuShaderReferencesOperation.Optional(context, "to-global-id");
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "resource-states", new JsonObject
        {
            ["op"] = "gpu.resource-states", ["apiObjectId"] = resourceId, ["ignoreIncompatibilities"] = ignore,
        });

        var engine = data["engineResources"]!.AsArray().Select(e => e!.AsObject()).ToList();
        var primary = engine[0];
        var records = primary["records"]!.AsArray().Select(r => r!.AsObject())
            .Where(r => from == null || r["globalId"]!.GetValue<ulong>() >= from)
            .Where(r => to == null || r["globalId"]!.GetValue<ulong>() <= to)
            .ToList();
        string Key(JsonNode r) => string.Join("|", r["globalId"], r["access"], r["binding"], r["state"]!["value"], r["state"]!["kind"]);
        var primaryKeys = primary["records"]!.AsArray().Select(r => Key(r!)).ToList();
        return new JsonObject
        {
            ["resource"] = new JsonObject
            {
                ["apiObjectId"] = resourceId,
                ["name"] = primary["records"]!.AsArray().Select(r => r!["apiName"]!.GetValue<string>()).FirstOrDefault(n => n.Length > 0),
                ["type"] = primary["type"]!.DeepClone(),
                ["sizeBytes"] = primary["sizeBytes"]!.DeepClone(),
            },
            ["status"] = primary["status"]!.DeepClone(),
            ["engineResources"] = new JsonArray(engine.Select(e => (JsonNode)new JsonObject
            {
                ["engineResourceId"] = e["engineResourceId"]!.DeepClone(),
                ["status"] = e["status"]!.DeepClone(),
                ["recordCount"] = e["recordCount"]!.DeepClone(),
                ["sameRecordsAsFirst"] = e["records"]!.AsArray().Select(r => Key(r!)).SequenceEqual(primaryKeys),
            }).ToArray()),
            ["filter"] = new JsonObject { ["fromGlobalId"] = from, ["toGlobalId"] = to },
            ["summary"] = new JsonObject
            {
                ["records"] = records.Count,
                ["reads"] = records.Count(r => r["access"]!.GetValue<string>() is "read" or "read_write"),
                ["writes"] = records.Count(r => r["access"]!.GetValue<string>() is "write" or "read_write"),
                ["barriers"] = records.Count(r => r["barrier"] is JsonObject),
                ["stateIncompatible"] = records.Count(r => r["stateCompatibleWithBinding"]?.GetValue<bool>() == false),
                ["stateInferred"] = records.Count(r => r["state"]!["kind"]!.GetValue<string>() == "unknown"),
            },
            ["records"] = page.Apply(records, r =>
            {
                var o = r.DeepClone().AsObject();
                GlobalIdEvents.Attach(o, r["globalId"]!.GetValue<long>(), index);
                return o;
            }, "items"),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's Resource History, verbatim. state is the state (or layout) PIX tracked at the record; kind 'unknown' is PIX's 'no matching barrier found, state inferred from binding'. "
                + "stateCompatibleWithBinding is PIX's own check (false = the GUI's 'Resource State Incompatible'). Barrier details are decoded only for the binding kinds PIX's view decodes "
                + "(transition, aliasing, UAV, global, texture, buffer barriers); legacy ResourceBarrier records report kind transition_or_uav and the state after the barrier. "
                + "PIX may list one API resource under several engine resource ids; records come from the first (sameRecordsAsFirst says whether the others agree).",
        };
    }
}
