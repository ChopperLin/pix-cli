using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// Wrapper: from one texel, walk upstream through the frame in ONE analysis session (pix-l2-host
/// gpu.pixel-trace): pixel history of the texel, the modifications that passed and changed its bytes
/// after the last full-texel record (frame start, clear, copy, resolve), each one's shader resource
/// inputs (PIX's Pipeline view), and the same-size referenced SRV textures as child texels read before
/// that modification. Joins exact facts of gpu.pixel-history and gpu.bindings; draws no conclusion.
/// </summary>
internal sealed class GpuPixelTraceOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.pixel-trace",
        "Walk one texel upstream in one replay session: per node the texel's pixel history (cut to before the reading work item), "
        + "its contributors (modifications after the last frame-start / clear / copy / resolve record that passed and changed the bytes) with event and PSO, "
        + "each contributor's SRV / UAV inputs, and same-size referenced SRV textures followed as child nodes at the same texel. Breadth first, bounded. "
        + "Wrapper over gpu.pixel-history + gpu.bindings (L2, build-pinned). Replays once.",
        "wrapper", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("api-object-id", "int", false, "Texture to start from (gpu.resources). One of --api-object-id / --resource-name."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new ParameterSpec("pixel", "string", true, "Start texel x,y."),
            new ParameterSpec("mip", "int", false, "Mip level of the start texel.", "0"),
            new ParameterSpec("slice", "int", false, "Array slice of the start texel.", "0"),
            new ParameterSpec("before-global-id", "int", false, "Start from the texel as read by this work item (records with Global ID < this). Default: the end of the frame."),
            new ParameterSpec("max-nodes", "int", false, "Most texel nodes in the trace, 1..96.", "32"),
            new ParameterSpec("max-depth", "int", false, "Most hops from the start texel, 0..32.", "12"),
            new ParameterSpec("follow-scaled", "bool", false, "Also follow SRV textures of another size, at floor((x + 0.5) * inputWidth / width) (an assumption, labelled per input). Default: list them, do not follow.", "false"),
            new ParameterSpec("skip-name-contains", "list", false, "Comma-separated substrings (case-insensitive): inputs whose debug name contains one are listed with notFollowed skipped_by_name, not followed (e.g. history, motion-vector or depth inputs)."),
            TextureOrigin.Parameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G3.7", "G2.9" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_PIXEL_HISTORY + PIX_OP_GET_ACTIVE_RESOURCES_LIST");
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --resource-name.");
        var pixels = GpuResourceOperation.ParsePixels(context.Args.Get("pixel"));
        if (pixels.Count != 1) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--pixel takes exactly one texel x,y.");
        int mip = context.GetInt("mip", 0, 0, 64), slice = context.GetInt("slice", 0, 0, int.MaxValue);
        int maxNodes = context.GetInt("max-nodes", 32, 1, 96), maxDepth = context.GetInt("max-depth", 12, 0, 32);
        bool followScaled = PixtoolAtoms.GetBool(context, "follow-scaled", false);
        long? before = context.Args.Get("before-global-id") is { } b
            ? (long.TryParse(b, out long bv) && bv >= 0 && bv <= uint.MaxValue ? bv : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--before-global-id must be a Global ID, got '{b}'."))
            : null;
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        bool screen = TextureOrigin.Screen(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);
        int? rows = screen ? GpuPixelHistoryOperation.MipRows(context, run, resourceId, mip) : null;
        var start = TextureOrigin.Pixels(pixels, screen, rows ?? 0, "--pixel")[0];

        var events = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var inventory = GpuApiInventory.Load(context, run, "gpu.resources")["resources"]!.AsArray()
            .ToDictionary(r => r!["apiObjectId"]!.GetValue<ulong>(), r => r!);
        var request = new JsonObject
        {
            ["op"] = "gpu.pixel-trace",
            ["apiObjectId"] = resourceId,
            ["x"] = start.X, ["y"] = start.Y, ["mip"] = mip, ["slice"] = slice,
            ["beforeGlobalId"] = before,
            ["maxNodes"] = maxNodes, ["maxDepth"] = maxDepth, ["followScaled"] = followScaled,
            ["ignoreIncompatibilities"] = ignore,
            ["skipNameContains"] = new JsonArray(GpuPixtool.SplitList(context.Args.Get("skip-name-contains")).Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
        };
        var data = GpuL2.Request(context, run, "pixel-trace", request);
        var result = Shape(data, events, inventory);
        result["origin"] = TextureOrigin.Describe(screen, rows);
        if (screen) result["startScreenTexel"] = new JsonObject { ["x"] = pixels[0].X, ["y"] = pixels[0].Y };
        result["budget"] = data["budget"]?.DeepClone();
        result["timings"] = data["timings"]?.DeepClone();
        result["session"] = data["session"]?.DeepClone();
        result["note"] = Note;
        return result;
    }

    internal const string Note =
        "Each node is one texel of one texture as read by the work item that consumes it (beforeGlobalId; null = end of frame): its pixel history records before that "
        + "work item, decoded as in gpu.pixel-history. base is the last record that sets the whole texel (recreation = frame start, clear, copy, resolve). contributors are the "
        + "later modifications that passed (kill reason none) and changed the texel's bytes, latest first; no blend state is read, so a contributor may be fully covered by a later one. "
        + "inputs are the contributor's SRV / UAV bind points from PIX's Pipeline view; a referenced SRV texture whose mip-0 size equals the node's size is followed at the same texel "
        + "(node), others say why not (size_differs, not_referenced, not_a_texture, uav_not_followed, skipped_by_name, max_nodes). A node whose texel and records equal an earlier node's is not expanded again (sameAsNode, terminal same_as_node). Bindless (descriptor-heap indexed) reads PIX did not resolve are absent. "
        + "Records are cut by Global ID, PIX's global submission order; work on other queues is ordered by that number too. terminal says why a node has no contributor.";

    internal static JsonObject Shape(JsonObject data, Dictionary<long, List<JsonObject>> events, Dictionary<ulong, JsonNode> inventory)
    {
        var nodes = new JsonArray();
        var edges = new JsonArray();
        foreach (var n in data["nodes"]!.AsArray())
        {
            var node = n!.AsObject();
            ulong id = node["resource"]!["apiObjectId"]!.GetValue<ulong>();
            var o = new JsonObject
            {
                ["id"] = node["id"]!.DeepClone(),
                ["depth"] = node["depth"]!.DeepClone(),
                ["from"] = node["from"]?.DeepClone(),
                ["resource"] = Resource(id, inventory, node["resource"]!.AsObject()),
                ["texel"] = node["texel"]!.DeepClone(),
                ["beforeGlobalId"] = node["beforeGlobalId"]?.DeepClone(),
                ["beforeEvent"] = node["beforeGlobalId"] is JsonValue bg ? Event(bg.GetValue<long>(), events) : null,
            };
            if (node["error"] is { } err)
            {
                o["error"] = err.DeepClone();
                nodes.Add(o);
                continue;
            }
            var texel = node["texel"]!;
            var shaped = GpuPixelHistoryOperation.Shape(new JsonObject
            {
                ["resource"] = new JsonObject(),
                ["subresource"] = new JsonObject(),
                ["pixels"] = new JsonArray(new JsonObject
                {
                    ["x"] = texel["x"]!.DeepClone(), ["y"] = texel["y"]!.DeepClone(),
                    ["status"] = node["historyStatus"]!.DeepClone(),
                    ["records"] = node["records"]!.DeepClone(),
                }),
            }, events, null);
            var records = shaped["pixels"]![0]!["records"]!.AsArray();
            o["historyStatus"] = node["historyStatus"]!.DeepClone();
            o["recordsBeforeReader"] = records.Count;
            o["recordsInFrame"] = node["recordsTotal"]!.DeepClone();
            o["value"] = records.Count > 0 ? Value(records[^1]!["after"]!, records[^1]!) : null;
            if (node["base"] is JsonObject bs)
            {
                var rec = records[bs["recordIndex"]!.GetValue<int>()]!;
                o["base"] = new JsonObject
                {
                    ["modType"] = bs["modType"]!.DeepClone(),
                    ["globalId"] = bs["globalId"]?.DeepClone(),
                    ["event"] = rec["event"]?.DeepClone(),
                    ["value"] = Value(rec["after"]!, rec),
                };
            }
            else o["base"] = null;
            var contributors = new JsonArray();
            foreach (var c in node["contributors"]!.AsArray())
            {
                var rec = records[c!["recordIndex"]!.GetValue<int>()]!;
                var co = new JsonObject
                {
                    ["globalId"] = c["globalId"]!.DeepClone(),
                    ["event"] = rec["event"]?.DeepClone(),
                    ["eventResolution"] = rec["eventResolution"]?.DeepClone(),
                    ["modType"] = c["modType"]!.DeepClone(),
                    ["stage"] = c["stage"]!.DeepClone(),
                    ["pipelineState"] = c["pipelineState"]?.DeepClone(),
                    ["before"] = Value(rec["before"]!, rec),
                    ["after"] = Value(rec["after"]!, rec),
                };
                if (c["inputsNotRead"] is { } nr) co["inputsNotRead"] = nr.DeepClone();
                if (c["inputsError"] is { } ie) co["inputsError"] = ie.DeepClone();
                if (c["inputs"] is JsonArray ins)
                {
                    var outIns = new JsonArray();
                    foreach (var i in ins)
                    {
                        var io = i!.DeepClone().AsObject();
                        ulong iid = io["apiObjectId"]!.GetValue<ulong>();
                        if (inventory.TryGetValue(iid, out var r))
                        {
                            io["name"] = r["name"]?.DeepClone();
                            io["format"] = r["desc"]?["Format"]?.DeepClone();
                        }
                        outIns.Add(io);
                        if (io["node"] is JsonValue child)
                            edges.Add(new JsonObject
                            {
                                ["to"] = o["id"]!.DeepClone(),
                                ["from"] = child.DeepClone(),
                                ["viaGlobalId"] = c["globalId"]!.DeepClone(),
                                ["viaPipelineState"] = c["pipelineState"]?["name"]?.DeepClone(),
                                ["slot"] = io["slotLabel"]?.DeepClone(),
                            });
                    }
                    co["inputs"] = outIns;
                }
                contributors.Add(co);
            }
            o["contributors"] = contributors;
            o["terminal"] = node["terminal"]?.DeepClone();
            if (node["sameAsNode"] is { } sa) o["sameAsNode"] = sa.DeepClone();
            o["records"] = records.DeepClone();
            nodes.Add(o);
        }
        return new JsonObject
        {
            ["start"] = nodes.Count > 0 ? new JsonObject { ["resource"] = nodes[0]!["resource"]!.DeepClone(), ["texel"] = nodes[0]!["texel"]!.DeepClone() } : null,
            ["nodeCount"] = nodes.Count,
            ["edges"] = edges,
            ["nodes"] = nodes,
        };
    }

    private static JsonObject Resource(ulong id, Dictionary<ulong, JsonNode> inventory, JsonObject engine)
    {
        var o = new JsonObject { ["apiObjectId"] = id };
        if (inventory.TryGetValue(id, out var r))
        {
            o["name"] = r["name"]?.DeepClone();
            o["format"] = r["desc"]?["Format"]?.DeepClone();
        }
        o["width"] = engine["width"]!.DeepClone();
        o["height"] = engine["height"]!.DeepClone();
        o["mipLevels"] = engine["mipLevels"]!.DeepClone();
        if (engine["engineIdCount"]?.GetValue<int>() > 1)
            o["engineIds"] = $"{engine["engineIdCount"]} engine resources share this API object; the trace queried engine id {engine["queriedEngineId"]} (gpu.pixel-history compares them)";
        return o;
    }

    /// <summary>A decoded value of a shaped record, with the format it was decoded as.</summary>
    private static JsonObject Value(JsonNode value, JsonNode record)
    {
        var o = value.DeepClone().AsObject();
        o["format"] = record["decodedAs"]?["format"]?.DeepClone() ?? record["format"]?.DeepClone();
        return o;
    }

    private static JsonObject? Event(long gid, Dictionary<long, List<JsonObject>> events) =>
        events.TryGetValue(gid, out var list) && list.Count == 1 ? (JsonObject)list[0].DeepClone() : null;
}
