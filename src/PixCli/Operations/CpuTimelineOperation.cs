using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G1.8: the CPU side of a GPU capture as PIX's GUI builds it on open (no replay): engine contexts,
/// the CPU context's event list (ExecuteCommandLists and every other recorded CPU call, in capture
/// order), the submission order across contexts (CPU ExecuteCommandLists and the GPU queues'
/// queue-level calls such as Signal, Wait and Present, ordered by PIX's Moment column) and the
/// scheduler timeline (the GUI's "CPU Updates" lane: kickoffs, swaps, CPU memory updates), which
/// exists only when PIX reports a scheduler context. L2, build-pinned; the PIX API's CPU queue
/// GetEvent is never used (it crashed; AGENTS rule 13). The host answer is immutable per capture
/// and build and is cached in the workspace.
/// </summary>
internal sealed class GpuCpuTimelineOperation : IOperation
{
    private static readonly string[] Views = { "summary", "cpu-events", "submissions", "scheduler" };
    private static readonly string[] Tokens = { "kickoff", "swap", "cpu_memory_update" };

    /// <summary>CPU-context calls that submit or synchronise queues (exact API names).</summary>
    private static readonly HashSet<string> CpuQueueCalls = new(StringComparer.Ordinal)
    {
        "ExecuteCommandLists", "Signal", "Wait", "Present", "Present1", "UpdateTileMappings", "CopyTileMappings", "SetMarker", "BeginEvent", "EndEvent",
    };

    public OperationSpec Spec { get; } = new(
        "gpu.cpu-timeline",
        "CPU side of a GPU capture (PIX's CPU timeline and scheduler contexts): engine contexts; CPU context events (ExecuteCommandLists and every recorded CPU call, capture order, paged); submissions = CPU ExecuteCommandLists plus each GPU queue's queue-level calls (Signal, Wait, Present, ...) ordered by PIX's Moment, with parsed parameters; scheduler timeline (kickoffs, swaps) where PIX has a scheduler context. L2 (PIX internal request, build-pinned). No replay.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("view", "string", false, "summary, cpu-events, submissions or scheduler.", "summary"),
            new ParameterSpec("name-contains", "string", false, "cpu-events / submissions: case-insensitive substring filter on the call name."),
            new ParameterSpec("token", "string", false, "scheduler: only kickoff, swap or cpu_memory_update entries."),
            new ParameterSpec("max-names", "int", false, "summary: CPU event names listed by count (totals are exact).", "50"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.8" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_AVAILABLE_ENGINE_CONTEXTS + PIX_OP_GET_EVENT_LIST (per context and column) + PIX_OP_GET_COMMAND_BUFFER_TIMELINE (CBTimelineRequest)");
        string view = context.Args.Get("view") ?? "summary";
        if (!Views.Contains(view)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--view must be one of {string.Join(", ", Views)}.");
        string? token = context.Args.Get("token");
        if (token != null && !Tokens.Contains(token)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--token must be one of {string.Join(", ", Tokens)}.");
        string? nc = context.Args.Get("name-contains");
        var page = Page.From(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var data = Load(context, run);
        var contexts = data["contexts"]!.AsArray();
        var eventContexts = data["eventContexts"]!.AsArray().Select(c => c!.AsObject()).ToList();
        var cpuRows = eventContexts.Where(c => c["type"]!.GetValue<string>() == "cpu").SelectMany(Rows).ToList();
        var scheduler = data["scheduler"]!["entries"]!.AsArray().Select(e => e!.AsObject()).ToList();
        bool hasSchedulerContext = contexts.Any(c => c!["type"]!.GetValue<string>() == "scheduler");

        var result = new JsonObject { ["view"] = view, ["contexts"] = contexts.DeepClone() };
        switch (view)
        {
            case "summary":
            {
                int maxNames = context.GetInt("max-names", 50, 0, 10_000);
                var byName = cpuRows.GroupBy(r => r["name"]?.GetValue<string>() ?? "").Select(g => (Name: g.Key, Count: g.LongCount()))
                    .OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
                result["cpuEvents"] = new JsonObject
                {
                    ["total"] = cpuRows.Count,
                    ["distinctNames"] = byName.Count,
                    ["byName"] = new JsonArray(byName.Take(maxNames).Select(g => (JsonNode)new JsonObject { ["name"] = g.Name, ["count"] = g.Count }).ToArray()),
                    ["byNameTruncated"] = byName.Count > maxNames,
                    ["columns"] = data["staticColumns"]!.DeepClone(),
                    ["columnErrors"] = new JsonArray(eventContexts.SelectMany(c => c["columnErrors"]!.AsArray()).Select(e => e!.DeepClone()).ToArray()),
                };
                var subs = Submissions(eventContexts);
                result["submissions"] = new JsonObject
                {
                    ["total"] = subs.Count,
                    ["byContextAndName"] = new JsonArray(subs.GroupBy(s => (Ctx: s["context"]!.GetValue<string>(), Name: s["name"]?.GetValue<string>() ?? ""))
                        .OrderBy(g => g.Key.Ctx, StringComparer.Ordinal).ThenBy(g => g.Key.Name, StringComparer.Ordinal)
                        .Select(g => (JsonNode)new JsonObject { ["context"] = g.Key.Ctx, ["name"] = g.Key.Name, ["count"] = g.Count() }).ToArray()),
                    ["momentOrder"] = MomentCheck(eventContexts),
                };
                result["scheduler"] = SchedulerSummary(data, scheduler, hasSchedulerContext);
                break;
            }
            case "cpu-events":
            {
                var list = cpuRows.Where(r => nc == null || (r["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)).ToList();
                Merge(result, page.Apply(list, WithApiCall, "events"));
                break;
            }
            case "submissions":
            {
                var subs = Submissions(eventContexts).Where(r => nc == null || (r["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)).ToList();
                var slice = subs.Skip(page.Offset).Take(page.Limit).Select(r => r.DeepClone().AsObject()).ToList();
                AttachGpuCalls(context, run, slice, contexts);
                var p = page.Apply(subs, r => r, "submissions");
                p["submissions"] = new JsonArray(slice.Select(r => (JsonNode)WithApiCall(r)).ToArray());
                Merge(result, p);
                result["momentOrder"] = MomentCheck(eventContexts);
                break;
            }
            default:
            {
                var list = scheduler.Where(e => token == null || e["token"]!.GetValue<string>() == token).ToList();
                var slice = list.Skip(page.Offset).Take(page.Limit).Select(e => e.DeepClone().AsObject()).ToList();
                if (slice.Any(e => e["token"]!.GetValue<string>() == "kickoff" && e["globalIdCount"]!.GetValue<long>() > 0))
                {
                    var index = GpuL2.GlobalIdIndex(context, run);
                    GpuL2.LabelEventSource(context);
                    foreach (var e in slice.Where(e => e["token"]!.GetValue<string>() == "kickoff" && e["globalIdCount"]!.GetValue<long>() > 0))
                    {
                        long first = e["globalIdStart"]!.GetValue<long>(), last = first + e["globalIdCount"]!.GetValue<long>() - 1;
                        var f = new JsonObject { ["globalId"] = first };
                        GlobalIdEvents.Attach(f, first, index);
                        var l = new JsonObject { ["globalId"] = last };
                        GlobalIdEvents.Attach(l, last, index);
                        e["firstWorkItem"] = f;
                        e["lastWorkItem"] = l;
                    }
                }
                var p = page.Apply(list, e => e, "entries");
                p["entries"] = new JsonArray(slice.Select(e => (JsonNode)e).ToArray());
                Merge(result, p);
                result["schedulerContext"] = hasSchedulerContext ? "present" : "absent";
                result["filter"] = new JsonObject { ["token"] = token };
                break;
            }
        }
        result["note"] = "CPU events: PIX's CPU context event list in capture order (index = PIX's index in that context). Submissions: CPU-context queue calls (ExecuteCommandLists, ...) and each GPU queue's "
            + "queue-level calls (command list id 0: Signal, Wait, Present, ...) ordered by PIX's Moment column (one capture-order sequence over all contexts); GPU rows carry the PIX API event (same index, name re-verified) and its parameters. "
            + "Scheduler: PIX's command-buffer timeline (the GUI's 'CPU Updates' lane), present only when PIX reports a scheduler context; PIX drops memory updates flagged AlwaysSkip / CopyFirstTimeOnly from that list.";
        return result;
    }

    private static void Merge(JsonObject target, JsonObject page)
    {
        foreach (var key in page.Select(kv => kv.Key).ToList())
        {
            var v = page[key];
            page.Remove(key);
            target[key] = v;
        }
    }

    private static JsonObject SchedulerSummary(JsonObject data, List<JsonObject> scheduler, bool hasContext)
    {
        var kickoffs = scheduler.Where(e => e["token"]!.GetValue<string>() == "kickoff").ToList();
        return new JsonObject
        {
            ["schedulerContext"] = hasContext ? "present" : "absent",
            ["entries"] = scheduler.Count,
            ["byToken"] = new JsonObject(Tokens.Select(t => KeyValuePair.Create(t, (JsonNode?)JsonValue.Create(scheduler.LongCount(e => e["token"]!.GetValue<string>() == t))))),
            ["kickoffsByContext"] = new JsonArray(kickoffs.GroupBy(k => k["engineContextName"]?.GetValue<string>() ?? "?")
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => (JsonNode)new JsonObject
                {
                    ["context"] = g.Key,
                    ["kickoffs"] = g.Count(),
                    ["globalIds"] = g.Sum(k => k["globalIdCount"]!.GetValue<long>()),
                    ["emptyKickoffs"] = g.Count(k => k["globalIdCount"]!.GetValue<long>() == 0),
                }).ToArray()),
            ["allocatedMemoryRanges"] = data["scheduler"]!["allocatedMemoryRanges"]!.DeepClone(),
            ["note"] = hasContext ? null : "PIX reports no scheduler context for this capture, so it has no 'CPU Updates' lane (absent, not empty); queue Signal / Wait / Present order is in the submissions view.",
        };
    }

    /// <summary>CPU-context queue calls plus GPU-context queue-level calls (command list id 0), ordered by Moment, then context id, then index.</summary>
    private static List<JsonObject> Submissions(List<JsonObject> eventContexts)
    {
        var list = new List<JsonObject>();
        foreach (var c in eventContexts)
        {
            bool cpu = c["type"]!.GetValue<string>() == "cpu";
            foreach (var r in Rows(c))
            {
                string name = r["name"]?.GetValue<string>() ?? "";
                bool keep = cpu ? CpuQueueCalls.Contains(name) : r["pixColumns"]?["Command List ID"] is JsonValue cl && cl.TryGetValue(out long cid) && cid == 0;
                if (keep) list.Add(r);
            }
        }
        return list.OrderBy(r => Moment(r) ?? long.MaxValue).ThenBy(r => r["engineContextId"]!.GetValue<long>()).ThenBy(r => r["index"]!.GetValue<long>()).ToList();
    }

    private static long? Moment(JsonObject r) => r["pixColumns"]?["Moment"] is JsonValue v && v.TryGetValue(out long m) ? m : null;

    /// <summary>Within each context Moment must not decrease with the index, else the cross-context order is unproven.</summary>
    private static JsonObject MomentCheck(List<JsonObject> eventContexts)
    {
        var per = new JsonArray();
        bool all = true;
        foreach (var c in eventContexts)
        {
            long prev = long.MinValue, missing = 0, decreases = 0;
            foreach (var r in Rows(c))
            {
                if (Moment(r) is not long m) { missing++; continue; }
                if (m < prev) decreases++;
                prev = m;
            }
            all &= missing == 0 && decreases == 0;
            per.Add(new JsonObject { ["context"] = c["name"]!.DeepClone(), ["missing"] = missing, ["decreases"] = decreases });
        }
        return new JsonObject { ["monotonicInEveryContext"] = all, ["perContext"] = per };
    }

    /// <summary>GPU-context rows get the PIX API's event (same index; name and Global ID re-verified) with its parameters.</summary>
    private static void AttachGpuCalls(OperationContext context, GpuPixtool.Run run, List<JsonObject> rows, JsonArray contexts)
    {
        foreach (var group in rows.Where(r => r["type"]!.GetValue<string>() != "cpu").GroupBy(r => r["engineContextId"]!.GetValue<uint>()))
        {
            var data = GpuApi.Request(context, run, "submission-calls", new JsonObject
            {
                ["op"] = "gpu.queue-events",
                ["queueId"] = group.Key,
                ["includeApiCallData"] = true,
                ["indices"] = new JsonArray(group.Select(r => (JsonNode)JsonValue.Create((uint)r["index"]!.GetValue<long>())!).ToArray()),
            });
            var byIndex = data["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<long>(), e => e!.AsObject());
            foreach (var r in group)
            {
                long ix = r["index"]!.GetValue<long>();
                if (!byIndex.TryGetValue(ix, out var api) || api["name"]?.GetValue<string>()?.TrimEnd() != r["name"]?.GetValue<string>()
                    || api["globalId"]?.GetValue<long>() != r["globalId"]?.GetValue<long>())
                    throw new PixCliException(ErrorCodes.L2UnexpectedShape,
                        $"PIX API event {ix} on queue {group.Key} is not the L2 row '{r["name"]}' (Global ID {r["globalId"]}); engine context ids and API queue ids disagree.");
                r["pixColumns"]!["Api Call Data"] = api["apiCallData"]?.DeepClone();
                r["identity"] = "verified against the PIX API event list (queue id = engine context id, index, name, Global ID)";
            }
        }
    }

    private static JsonObject WithApiCall(JsonObject r)
    {
        var o = r.DeepClone().AsObject();
        if (o["pixColumns"]?["Api Call Data"] is JsonValue v && v.TryGetValue(out string? xml) && !string.IsNullOrEmpty(xml))
            o["apiCall"] = GpuEventOperation.ParseApiCall(xml);
        return o;
    }

    /// <summary>Host answer cached per capture hash, code fingerprint and PIX profile (static data, no replay).</summary>
    private static string CachePath(OperationContext context, GpuPixtool.Run run) =>
        Path.Combine(context.Workspace.Root, "cache", "gpu-l2-cpu-timeline", run.Capture.Sha256, PixCli.Tools.CacheFingerprint.Current,
            run.Install.Admission!.Profile, "cpu-timeline.json");

    /// <summary>The cached host answer, or null when this workspace has none (starts no PIX process).</summary>
    internal static JsonObject? TryLoadCached(OperationContext context, GpuPixtool.Run run)
    {
        string cachePath = CachePath(context, run);
        return File.Exists(cachePath) ? JsonNode.Parse(File.ReadAllText(cachePath))!.AsObject() : null;
    }

    internal static JsonObject Load(OperationContext context, GpuPixtool.Run run)
    {
        string cachePath = CachePath(context, run);
        if (File.Exists(cachePath))
        {
            context.Provenance["cache"] = "hit";
            return JsonNode.Parse(File.ReadAllText(cachePath))!.AsObject();
        }
        var data = GpuL2.Request(context, run, "cpu-timeline", new JsonObject { ["op"] = "gpu.cpu-timeline", ["startAnalysis"] = false });
        data.Remove("session");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.WriteAllText(cachePath, data.ToJsonString());
        context.Provenance["cache"] = "miss";
        return data;
    }

    /// <summary>Column arrays → rows: context, index, name, parent, Global ID and the other columns under PIX's column names.</summary>
    internal static IEnumerable<JsonObject> Rows(JsonObject eventContext)
    {
        var cols = eventContext["columns"]!.AsObject();
        long n = eventContext["eventCount"]!.GetValue<long>();
        JsonArray? Col(string id) => cols[id]?["values"] as JsonArray;
        var name = Col("1");
        var parent = Col("3");
        var gid = Col("4");
        var others = cols.Where(kv => kv.Key is not ("1" or "3" or "4")).Select(kv => (Name: kv.Value!["name"]!.GetValue<string>(), Values: kv.Value!["values"]!.AsArray())).ToList();
        for (int i = 0; i < n; i++)
        {
            var row = new JsonObject
            {
                ["context"] = eventContext["name"]!.DeepClone(),
                ["engineContextId"] = eventContext["engineContextId"]!.DeepClone(),
                ["type"] = eventContext["type"]!.DeepClone(),
                ["index"] = (long)i,
                ["name"] = name != null && i < name.Count ? name[i]?.DeepClone() : null,
                ["parent"] = parent != null && i < parent.Count ? Id(parent[i]) : null,
                ["globalId"] = gid != null && i < gid.Count ? Id(gid[i]) : null,
            };
            var extra = new JsonObject();
            foreach (var (cn, values) in others) extra[cn] = i < values.Count ? values[i]?.DeepClone() : null;
            row["pixColumns"] = extra;
            yield return row;
        }
    }

    /// <summary>PIX's "none" is -1 / 0xFFFFFFFF.</summary>
    private static JsonNode? Id(JsonNode? v) => v is JsonValue jv && jv.TryGetValue(out long l) && l >= 0 && l != uint.MaxValue ? l : null;
}
