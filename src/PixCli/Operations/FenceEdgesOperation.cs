using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G1.7: the Signal → Wait edges PIX draws on its timeline, across and within GPU queues. Wrapper:
/// every queue-level ID3D12CommandQueue::Signal / Wait on each GPU queue (PIX API event lists, G1.1)
/// with its fence object and value (PIX's API call data, G1.2), fence names from the object
/// inventory (G1.3). A Wait is satisfied by the Signal of the same fence with the smallest value
/// that is not below the waited value; the CPU timeline is not read (AGENTS.md rule 13), so
/// CPU-side ID3D12Fence::Signal and SetEventOnCompletion are not part of these edges.
/// </summary>
internal sealed partial class GpuFenceEdgesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.fence-edges",
        "Fence Signal → Wait edges across and within GPU queues (PIX's timeline arrows): each queue Signal/Wait with fence object, name and value; each Wait matched to the Signal that satisfies it; unmatched waits and signals listed. Wrapper over gpu.events, gpu.event and gpu.object-inventory. No replay.",
        "wrapper", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("fence-id", "int", false, "Only this fence (API object id)."),
            new ParameterSpec("names", "bool", false, "Resolve fence and queue names from the object inventory (L2, no replay).", "true"),
            Page.CursorParameter, Page.LimitParameter, GpuPixtool.Timeout,
        },
        new[] { "G1.7" });

    [GeneratedRegex(@"^obj#(\d+)$")]
    private static partial Regex ObjRef();

    internal sealed record FenceOp(uint QueueId, string QueueName, string QueueType, int Index, long? GlobalId, string Kind, ulong? FenceId, ulong? Value, ulong? QueueObjectId);

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        ulong? onlyFence = GpuShaderReferencesOperation.Optional(context, "fence-id");
        bool names = context.Args.Get("names") is not { } n || (bool.TryParse(n, out bool nb) ? nb
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--names must be true or false, got '{n}'."));
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var doc = GpuApi.Request(context, run, "document", new JsonObject { ["op"] = "gpu.document" });
        var ops = new List<FenceOp>();
        var queues = new JsonArray();
        foreach (var q in doc["queues"]!.AsArray())
        {
            string type = q!["type"]?.GetValue<string>() ?? "";
            if (type == "cpu") continue; // never read the CPU timeline's events (rule 13)
            uint qid = q["id"]!.GetValue<uint>();
            var (queue, events) = GpuApi.LoadEvents(context, run, qid);
            string qname = queue["name"]?.GetValue<string>() ?? "";
            var calls = events.Where(e => e.CommandListId is null or 0 && e.Name is "Signal" or "Wait").ToList();
            queues.Add(new JsonObject { ["id"] = qid, ["name"] = qname, ["type"] = type, ["signals"] = calls.Count(c => c.Name == "Signal"), ["waits"] = calls.Count(c => c.Name == "Wait") });
            if (calls.Count == 0) continue;
            var detail = GpuApi.Request(context, run, "fence-calls-" + qid, new JsonObject
            {
                ["op"] = "gpu.queue-events", ["queueId"] = qid, ["includeApiCallData"] = true,
                ["indices"] = new JsonArray(calls.Select(c => (JsonNode)JsonValue.Create(c.Index)!).ToArray()),
            })["events"]!.AsArray();
            foreach (var c in calls)
            {
                var d = detail.FirstOrDefault(x => x!["index"]!.GetValue<int>() == c.Index)
                    ?? throw new PixCliException(ErrorCodes.Internal, $"Queue {qid} event {c.Index} is missing from the call-data request.");
                if (d["name"]?.GetValue<string>() != c.Name || d["globalId"]?.GetValue<long>() != c.GlobalId)
                    throw new PixCliException(ErrorCodes.Internal, $"Queue {qid} event {c.Index} changed identity between host requests.");
                ops.Add(Parse(qid, qname, type, c, d["apiCallData"]?.GetValue<string>()));
            }
        }

        var inventory = names ? GpuObjectInventoryOperation.Load(context, run) : null;
        var objects = inventory?["objects"]!.AsArray().ToDictionary(o => o!["apiObjectId"]!.GetValue<ulong>(), o => o!.AsObject());
        if (names) context.Provenance["supportingSources"] = new JsonArray(JsonValue.Create("pix-l2: object inventory (PIX's object table, no replay), for fence names"));

        var (edges, unmatchedWaits, unmatchedSignals) = Match(ops);
        if (onlyFence != null)
        {
            edges = edges.Where(e => e.Signal.FenceId == onlyFence).ToList();
            unmatchedWaits = unmatchedWaits.Where(w => w.FenceId == onlyFence).ToList();
            unmatchedSignals = unmatchedSignals.Where(s => s.FenceId == onlyFence).ToList();
        }
        var fences = ops.Where(o => o.FenceId != null && (onlyFence == null || o.FenceId == onlyFence)).GroupBy(o => o.FenceId!.Value).OrderBy(g => g.Key)
            .Select(g => (JsonNode)new JsonObject
            {
                ["apiObjectId"] = g.Key,
                ["name"] = Name(objects, g.Key),
                ["inObjectInventory"] = objects == null ? null : objects.ContainsKey(g.Key),
                ["signals"] = g.Count(o => o.Kind == "Signal"),
                ["waits"] = g.Count(o => o.Kind == "Wait"),
                ["signalQueues"] = new JsonArray(g.Where(o => o.Kind == "Signal").Select(o => o.QueueId).Distinct().Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                ["waitQueues"] = new JsonArray(g.Where(o => o.Kind == "Wait").Select(o => o.QueueId).Distinct().Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            }).ToArray();
        return new JsonObject
        {
            ["queues"] = queues,
            ["fences"] = new JsonArray(fences),
            ["summary"] = new JsonObject
            {
                ["edges"] = edges.Count,
                ["crossQueueEdges"] = edges.Count(e => e.Signal.QueueId != e.Wait.QueueId),
                ["unmatchedWaits"] = unmatchedWaits.Count,
                ["unmatchedSignals"] = unmatchedSignals.Count,
            },
            ["edges"] = page.Apply(edges, e => new JsonObject
            {
                ["fence"] = new JsonObject { ["apiObjectId"] = e.Signal.FenceId, ["name"] = Name(objects, e.Signal.FenceId!.Value) },
                ["signalValue"] = e.Signal.Value,
                ["waitValue"] = e.Wait.Value,
                ["crossQueue"] = e.Signal.QueueId != e.Wait.QueueId,
                ["signal"] = Op(e.Signal),
                ["wait"] = Op(e.Wait),
            }, "items"),
            ["unmatchedWaits"] = new JsonArray(unmatchedWaits.Select(w => (JsonNode)Op(w, objects)).ToArray()),
            ["unmatchedSignals"] = new JsonArray(unmatchedSignals.Select(s => (JsonNode)Op(s, objects)).ToArray()),
            ["note"] = "Edges come from PIX's recorded queue calls only: a Wait is matched to the Signal of the same fence with the smallest value >= the waited value "
                + "(D3D12 semantics; several waits may share one signal). unmatchedWaits: no GPU-queue Signal in the capture satisfies the wait (it was signalled "
                + "before the capture or from the CPU); unmatchedSignals: no GPU-queue Wait uses the signal (typically a CPU wait, e.g. a frame fence). "
                + "A fence with inObjectInventory=false is not in PIX's object table (name null = unknown, not empty). "
                + "The CPU timeline is not read, so CPU-side fence signals and waits are absent, not zero. Execution order across queues is not implied.",
        };
    }

    internal static FenceOp Parse(uint queueId, string queueName, string queueType, GpuEvent e, string? apiCallData)
    {
        ulong? fence = null, value = null, queueObj = null;
        if (!string.IsNullOrEmpty(apiCallData))
        {
            var call = GpuEventOperation.ParseApiCall(apiCallData);
            foreach (var p in call["parameters"]?.AsArray() ?? new JsonArray())
            {
                string? v = p!["value"]?.GetValue<string>();
                switch (p["name"]?.GetValue<string>())
                {
                    case "pFence" when v != null && ObjRef().Match(v) is { Success: true } m: fence = ulong.Parse(m.Groups[1].Value); break;
                    case "Value" when ulong.TryParse(v, out ulong x): value = x; break;
                    case "this" when v != null && Regex.Match(v, @"obj#(\d+)") is { Success: true } t: queueObj = ulong.Parse(t.Groups[1].Value); break;
                }
            }
        }
        return new FenceOp(queueId, queueName, queueType, e.Index, e.GlobalId, e.Name, fence, value, queueObj);
    }

    /// <summary>Each Wait → the Signal of its fence with the smallest value >= the waited value (ties: lowest queue id, then index).</summary>
    internal static (List<(FenceOp Signal, FenceOp Wait)> Edges, List<FenceOp> UnmatchedWaits, List<FenceOp> UnmatchedSignals) Match(IReadOnlyList<FenceOp> ops)
    {
        var signals = ops.Where(o => o.Kind == "Signal" && o.FenceId != null && o.Value != null).ToList();
        var edges = new List<(FenceOp, FenceOp)>();
        var unmatchedWaits = new List<FenceOp>();
        var used = new HashSet<FenceOp>();
        foreach (var w in ops.Where(o => o.Kind == "Wait").OrderBy(o => o.QueueId).ThenBy(o => o.Index))
        {
            var s = w.FenceId == null || w.Value == null ? null : signals
                .Where(x => x.FenceId == w.FenceId && x.Value >= w.Value)
                .OrderBy(x => x.Value).ThenBy(x => x.QueueId).ThenBy(x => x.Index).FirstOrDefault();
            if (s == null) { unmatchedWaits.Add(w); continue; }
            edges.Add((s, w));
            used.Add(s);
        }
        var unmatchedSignals = signals.Where(s => !used.Contains(s)).OrderBy(s => s.QueueId).ThenBy(s => s.Index).ToList();
        return (edges, unmatchedWaits, unmatchedSignals);
    }

    private static JsonObject Op(FenceOp o, Dictionary<ulong, JsonObject>? objects = null)
    {
        var j = new JsonObject
        {
            ["queueId"] = o.QueueId,
            ["queueName"] = o.QueueName,
            ["queueType"] = o.QueueType,
            ["index"] = o.Index,
            ["globalId"] = o.GlobalId,
            ["call"] = o.Kind,
            ["value"] = o.Value,
        };
        if (objects != null || o.FenceId == null) j["fence"] = o.FenceId == null ? null : new JsonObject { ["apiObjectId"] = o.FenceId, ["name"] = Name(objects, o.FenceId.Value) };
        return j;
    }

    private static string? Name(Dictionary<ulong, JsonObject>? objects, ulong id) =>
        objects == null ? null : objects.TryGetValue(id, out var o) ? o["name"]?.GetValue<string>() : null;
}
