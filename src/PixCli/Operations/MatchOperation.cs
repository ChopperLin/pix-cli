using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// U4 / U14: pairs the events (markers and GPU work items), named resources and pipeline state
/// objects of two GPU captures of the same application, by exact names and tree position only, with
/// the evidence of each pair. Never guesses: where names repeat with different counts on the two
/// sides, every candidate is reported as ambiguous instead of being paired. Also a marker-tree diff
/// by marker path (both / only-a / only-b). Wrapper over the PIX API static document (event lists,
/// resources, the PSO bound at each shader work item). No replay.
/// </summary>
internal sealed class GpuMatchOperation : IOperation
{
    private static readonly string[] Views = { "summary", "events", "work-items", "resources", "psos", "marker-tree" };
    private static readonly string[] Statuses = { "paired", "only-a", "only-b", "ambiguous" };

    public OperationSpec Spec { get; } = new(
        "gpu.match",
        "Pair two GPU captures of the same app (e.g. a setting ON vs OFF): events (markers, passes, work items) by exact name and tree position (same name under paired parents, with ordinal only when both sides have the same count), named resources by exact debug name (+ description when names repeat), PSOs bound at paired work items (+ unique names); per pair the evidence; explicit only-a / only-b / ambiguous sets; marker-tree diff by marker path. Paged views. No replay.",
        "wrapper", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            new ParameterSpec("a", "path", true, "Capture A (.wpix). Never modified; read on a run-local copy."),
            new ParameterSpec("b", "path", true, "Capture B (.wpix)."),
            new ParameterSpec("view", "string", false, "summary, events (every matched marker / work item), work-items (events with a Global ID), resources, psos or marker-tree.", "summary"),
            new ParameterSpec("status", "string", false, "Only items with this status: paired, only-a, only-b, ambiguous."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on the name (events, work items, resources, PSOs) or marker path (marker-tree)."),
            new ParameterSpec("a-id", "int", false, "Only the item of side A with this id: event index (events), Global ID (work-items), API object id (resources, psos)."),
            new ParameterSpec("b-id", "int", false, "As --a-id for side B."),
            new ParameterSpec("psos", "bool", false, "Read the PSO bound at every shader work item of both captures (one static PIX API scan per capture, cached) for the psos view and work-item evidence.", "true for view psos / summary, else false"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.1", "G3.1", "G2.1" });

    // ----- event tree pairing -----------------------------------------------------------------

    internal sealed record EventPair(int? A, int? B, string Status, JsonObject Evidence);

    /// <summary>
    /// Top-down: the children of paired parents (roots pair with roots) that are markers or work items
    /// (have children or a Global ID) are grouped by exact name. A name present once on each side pairs
    /// (unique_name); n times on both sides pairs by ordinal (ordinal_equal_count); different non-zero
    /// counts leave every candidate ambiguous; a name on one side only is only-a / only-b. Descendants of
    /// an unpaired event inherit its status (reason parent_only_in_a / _b / parent_ambiguous).
    /// </summary>
    internal static List<EventPair> PairEvents(IReadOnlyList<GpuEvent> a, IReadOnlyList<GpuEvent> b)
    {
        var childrenA = Children(a);
        var childrenB = Children(b);
        var result = new List<EventPair>();
        var queue = new Queue<(int A, int B)>();
        queue.Enqueue((-1, -1));
        while (queue.Count > 0)
        {
            var (pa, pb) = queue.Dequeue();
            var la = childrenA[pa + 1];
            var lb = childrenB[pb + 1];
            var names = la.Select(i => a[i].Name).Concat(lb.Select(i => b[i].Name)).Distinct(StringComparer.Ordinal).ToList();
            // Anchors: siblings whose name occurs once on each side. A repeated name pairs by ordinal only
            // when each k-th pair sits after the same number of anchors on both sides.
            var anchors = names.Select(n => (A: la.Where(i => a[i].Name == n).ToList(), B: lb.Where(i => b[i].Name == n).ToList()))
                .Where(x => x.A.Count == 1 && x.B.Count == 1).Select(x => (A: x.A[0], B: x.B[0])).ToList();
            foreach (var name in names)
            {
                var xa = la.Where(i => a[i].Name == name).ToList();
                var xb = lb.Where(i => b[i].Name == name).ToList();
                if (xa.Count == xb.Count && xa.Count > 1
                    && Enumerable.Range(0, xa.Count).Any(k => anchors.Count(x => x.A < xa[k]) != anchors.Count(x => x.B < xb[k])))
                {
                    int bad = Enumerable.Range(0, xa.Count).First(k => anchors.Count(x => x.A < xa[k]) != anchors.Count(x => x.B < xb[k]));
                    string reason = $"'{name}' occurs {xa.Count} times on both sides, but occurrence {bad} follows {anchors.Count(x => x.A < xa[bad])} uniquely named siblings in A and {anchors.Count(x => x.B < xb[bad])} in B";
                    foreach (var i in xa) Inherit(result, a, childrenA, i, true, "ambiguous", reason, xb);
                    foreach (var i in xb) Inherit(result, b, childrenB, i, false, "ambiguous", reason, xa);
                    continue;
                }
                if (xa.Count == xb.Count)
                {
                    for (int k = 0; k < xa.Count; k++)
                    {
                        var ev = new JsonObject
                        {
                            ["rule"] = xa.Count == 1 ? "unique_name" : "ordinal_equal_count",
                            ["ordinal"] = k,
                            ["sameNameSiblings"] = xa.Count,
                            ["parentA"] = pa < 0 ? null : pa,
                            ["parentB"] = pb < 0 ? null : pb,
                        };
                        if ((a[xa[k]].GlobalId == null) != (b[xb[k]].GlobalId == null)) ev["note"] = "one side is a GPU work item, the other is not";
                        result.Add(new EventPair(xa[k], xb[k], "paired", ev));
                        queue.Enqueue((xa[k], xb[k]));
                    }
                }
                else if (xb.Count == 0)
                    foreach (var i in xa) Inherit(result, a, childrenA, i, true, "only-a", "name absent under the paired parent");
                else if (xa.Count == 0)
                    foreach (var i in xb) Inherit(result, b, childrenB, i, false, "only-b", "name absent under the paired parent");
                else
                {
                    string reason = $"'{name}' occurs {xa.Count} times in A and {xb.Count} times in B under the paired parent";
                    foreach (var i in xa) Inherit(result, a, childrenA, i, true, "ambiguous", reason, xb);
                    foreach (var i in xb) Inherit(result, b, childrenB, i, false, "ambiguous", reason, xa);
                }
            }
        }
        return result;
    }

    /// <summary>The event (and every matchable descendant) gets one status on one side.</summary>
    private static void Inherit(List<EventPair> result, IReadOnlyList<GpuEvent> events, List<int>[] children, int root, bool sideA, string status, string reason, List<int>? candidates = null)
    {
        var stack = new Stack<(int Index, bool Root)>();
        stack.Push((root, true));
        var order = new List<(int, bool)>();
        while (stack.Count > 0)
        {
            var (i, isRoot) = stack.Pop();
            order.Add((i, isRoot));
            var ch = children[i + 1];
            for (int k = ch.Count - 1; k >= 0; k--) stack.Push((ch[k], false));
        }
        foreach (var (i, isRoot) in order)
        {
            var ev = new JsonObject
            {
                ["rule"] = isRoot ? status switch { "ambiguous" => "unequal_same_name_counts", _ => "name_absent_on_other_side" } : status switch
                {
                    "ambiguous" => "parent_ambiguous",
                    _ => sideA ? "parent_only_in_a" : "parent_only_in_b",
                },
                ["reason"] = isRoot ? reason : $"descendant of event {root}",
            };
            if (isRoot && candidates != null)
                ev["candidatesOnOtherSide"] = new JsonArray(candidates.Take(20).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
            result.Add(sideA ? new EventPair(i, null, status, ev) : new EventPair(null, i, status, ev));
        }
    }

    /// <summary>Matchable children per parent (index + 1; slot 0 = roots): events with children or a Global ID.</summary>
    private static List<int>[] Children(IReadOnlyList<GpuEvent> events)
    {
        var c = new List<int>[events.Count + 1];
        for (int i = 0; i < c.Length; i++) c[i] = new List<int>();
        foreach (var e in events)
            if (e.ChildCount > 0 || e.GlobalId != null) c[e.Parent + 1].Add(e.Index);
        return c;
    }

    // ----- marker-tree diff --------------------------------------------------------------------

    internal sealed record PathRow(string Path, int CountA, int CountB, List<int> IndicesA, List<int> IndicesB)
    {
        public string Status => CountA > 0 && CountB > 0 ? "both" : CountA > 0 ? "only-a" : "only-b";
    }

    /// <summary>Markers (events with children) by full marker path; order: first appearance in A, then B's remainder.</summary>
    internal static List<PathRow> MarkerTreeDiff(IReadOnlyList<GpuEvent> a, IReadOnlyList<GpuEvent> b)
    {
        var rows = new Dictionary<string, PathRow>(StringComparer.Ordinal);
        var order = new List<string>();
        void Add(IReadOnlyList<GpuEvent> events, bool sideA)
        {
            foreach (var e in events.Where(e => e.ChildCount > 0))
            {
                string path = string.Join(" / ", e.Path.Append(e.Name));
                if (!rows.TryGetValue(path, out var r))
                {
                    rows[path] = r = new PathRow(path, 0, 0, new List<int>(), new List<int>());
                    order.Add(path);
                }
                (sideA ? r.IndicesA : r.IndicesB).Add(e.Index);
                rows[path] = r with { CountA = r.IndicesA.Count, CountB = r.IndicesB.Count };
            }
        }
        Add(a, true);
        Add(b, false);
        return order.Select(p => rows[p]).ToList();
    }

    // ----- resources ---------------------------------------------------------------------------

    internal sealed record ResourcePair(JsonObject? A, JsonObject? B, string Status, JsonObject Evidence);

    private static string DescKey(JsonObject r) => r["desc"]?.ToJsonString() ?? "";

    /// <summary>
    /// Named resources: a name on each side once pairs (unique_name); repeated names pair only where the
    /// description (D3D12_RESOURCE_DESC) is unique within the name on both sides (name_and_desc);
    /// the rest of a repeated name is ambiguous. Unnamed resources are not matched (counted).
    /// </summary>
    internal static List<ResourcePair> PairResources(IReadOnlyList<JsonObject> a, IReadOnlyList<JsonObject> b)
    {
        static string Name(JsonObject r) => r["name"]?.GetValue<string>() ?? "";
        var byA = a.Where(r => Name(r).Length > 0).GroupBy(Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var byB = b.Where(r => Name(r).Length > 0).GroupBy(Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var names = byA.Keys.Concat(byB.Keys.Where(k => !byA.ContainsKey(k))).ToList();
        var result = new List<ResourcePair>();
        foreach (var name in names)
        {
            var xa = byA.GetValueOrDefault(name) ?? new List<JsonObject>();
            var xb = byB.GetValueOrDefault(name) ?? new List<JsonObject>();
            if (xb.Count == 0) { foreach (var r in xa) result.Add(new ResourcePair(r, null, "only-a", new JsonObject { ["rule"] = "name_absent_on_other_side" })); continue; }
            if (xa.Count == 0) { foreach (var r in xb) result.Add(new ResourcePair(null, r, "only-b", new JsonObject { ["rule"] = "name_absent_on_other_side" })); continue; }
            if (xa.Count == 1 && xb.Count == 1)
            {
                result.Add(new ResourcePair(xa[0], xb[0], "paired", new JsonObject { ["rule"] = "unique_name", ["descEqual"] = DescKey(xa[0]) == DescKey(xb[0]), ["descDifferences"] = DescDiff(xa[0], xb[0]) }));
                continue;
            }
            var da = xa.GroupBy(DescKey).ToDictionary(g => g.Key, g => g.ToList());
            var db = xb.GroupBy(DescKey).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var r in xa)
            {
                var sameA = da[DescKey(r)];
                var sameB = db.GetValueOrDefault(DescKey(r));
                if (sameA.Count == 1 && sameB is { Count: 1 })
                    result.Add(new ResourcePair(r, sameB[0], "paired", new JsonObject { ["rule"] = "name_and_desc", ["sameNameA"] = xa.Count, ["sameNameB"] = xb.Count, ["descEqual"] = true }));
                else
                    result.Add(new ResourcePair(r, null, "ambiguous", new JsonObject
                    {
                        ["rule"] = "repeated_name",
                        ["sameNameA"] = xa.Count, ["sameNameB"] = xb.Count, ["sameNameAndDescA"] = sameA.Count, ["sameNameAndDescB"] = sameB?.Count ?? 0,
                    }));
            }
            foreach (var r in xb)
            {
                var sameB = db[DescKey(r)];
                var sameA = da.GetValueOrDefault(DescKey(r));
                if (sameB.Count == 1 && sameA is { Count: 1 }) continue; // paired above
                result.Add(new ResourcePair(null, r, "ambiguous", new JsonObject
                {
                    ["rule"] = "repeated_name",
                    ["sameNameA"] = xa.Count, ["sameNameB"] = xb.Count, ["sameNameAndDescA"] = sameA?.Count ?? 0, ["sameNameAndDescB"] = sameB.Count,
                }));
            }
        }
        return result;
    }

    private static JsonArray DescDiff(JsonObject a, JsonObject b)
    {
        var list = new JsonArray();
        if (a["desc"] is not JsonObject da || b["desc"] is not JsonObject db) return list;
        foreach (var key in da.Select(kv => kv.Key).Union(db.Select(kv => kv.Key)))
        {
            string? va = da[key]?.ToJsonString(), vb = db[key]?.ToJsonString();
            if (va != vb) list.Add(new JsonObject { ["field"] = key, ["a"] = da[key]?.DeepClone(), ["b"] = db[key]?.DeepClone() });
        }
        return list;
    }

    // ----- PSOs --------------------------------------------------------------------------------

    internal sealed record Pso(ulong Id, string Name, List<long> GlobalIds);

    internal sealed record PsoPair(Pso? A, Pso? B, string Status, JsonObject Evidence);

    /// <summary>
    /// PSOs bound at shader work items. Pairs where every paired work item binding psoA binds psoB on
    /// side B and vice versa and the names are equal (co_bound); co-bound with different names, or
    /// with more than one partner, is ambiguous. PSOs bound at no paired work item pair by a name
    /// unique on both sides among the remaining PSOs (unique_name).
    /// </summary>
    internal static List<PsoPair> PairPsos(IReadOnlyDictionary<ulong, Pso> a, IReadOnlyDictionary<ulong, Pso> b, IEnumerable<(long GidA, long GidB)> pairedWorkItems,
        IReadOnlyDictionary<long, ulong> psoAtA, IReadOnlyDictionary<long, ulong> psoAtB)
    {
        var partnersA = new Dictionary<ulong, Dictionary<ulong, int>>();
        var partnersB = new Dictionary<ulong, Dictionary<ulong, int>>();
        foreach (var (ga, gb) in pairedWorkItems)
        {
            if (!psoAtA.TryGetValue(ga, out ulong pa) || !psoAtB.TryGetValue(gb, out ulong pb)) continue;
            var da = partnersA.TryGetValue(pa, out var x) ? x : partnersA[pa] = new Dictionary<ulong, int>();
            da[pb] = da.GetValueOrDefault(pb) + 1;
            var db = partnersB.TryGetValue(pb, out var y) ? y : partnersB[pb] = new Dictionary<ulong, int>();
            db[pa] = db.GetValueOrDefault(pa) + 1;
        }
        var result = new List<PsoPair>();
        var doneA = new HashSet<ulong>();
        var doneB = new HashSet<ulong>();
        JsonArray Partners(Dictionary<ulong, int> p, IReadOnlyDictionary<ulong, Pso> other) =>
            new(p.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(20).Select(kv => (JsonNode)new JsonObject
            {
                ["apiObjectId"] = kv.Key, ["name"] = other.GetValueOrDefault(kv.Key)?.Name, ["pairedWorkItems"] = kv.Value,
            }).ToArray());
        foreach (var pa in a.Values.OrderBy(p => p.GlobalIds.Count == 0 ? long.MaxValue : p.GlobalIds.Min()))
        {
            if (!partnersA.TryGetValue(pa.Id, out var pas)) continue;
            doneA.Add(pa.Id);
            if (pas.Count == 1 && partnersB[pas.Keys.Single()].Count == 1 && b[pas.Keys.Single()].Name == pa.Name)
            {
                var pb = b[pas.Keys.Single()];
                doneB.Add(pb.Id);
                result.Add(new PsoPair(pa, pb, "paired", new JsonObject { ["rule"] = "co_bound", ["pairedWorkItems"] = pas.Values.Single(), ["nameEqual"] = true }));
                continue;
            }
            result.Add(new PsoPair(pa, null, "ambiguous", new JsonObject
            {
                ["rule"] = pas.Count == 1 && partnersB[pas.Keys.Single()].Count == 1 ? "co_bound_names_differ" : "co_bound_with_several",
                ["partnersOnB"] = Partners(pas, b),
            }));
        }
        foreach (var pb in b.Values.Where(p => partnersB.ContainsKey(p.Id) && !doneB.Contains(p.Id)).OrderBy(p => p.GlobalIds.Count == 0 ? long.MaxValue : p.GlobalIds.Min()))
        {
            doneB.Add(pb.Id);
            var pbs = partnersB[pb.Id];
            result.Add(new PsoPair(null, pb, "ambiguous", new JsonObject
            {
                ["rule"] = pbs.Count == 1 && partnersA[pbs.Keys.Single()].Count == 1 ? "co_bound_names_differ" : "co_bound_with_several",
                ["partnersOnA"] = Partners(pbs, a),
            }));
        }
        var restA = a.Values.Where(p => !doneA.Contains(p.Id)).ToList();
        var restB = b.Values.Where(p => !doneB.Contains(p.Id)).ToList();
        var nameA = restA.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var nameB = restB.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var p in restA)
        {
            var sa = nameA[p.Name];
            var sb = nameB.GetValueOrDefault(p.Name);
            if (p.Name.Length > 0 && sa.Count == 1 && sb is { Count: 1 })
                result.Add(new PsoPair(p, sb[0], "paired", new JsonObject { ["rule"] = "unique_name", ["note"] = "bound at no paired work item; name unique on both sides among the PSOs not paired by co-binding" }));
            else if (sb == null)
                result.Add(new PsoPair(p, null, "only-a", new JsonObject { ["rule"] = p.Name.Length == 0 ? "unnamed" : "name_absent_on_other_side" }));
            else
                result.Add(new PsoPair(p, null, "ambiguous", new JsonObject { ["rule"] = p.Name.Length == 0 ? "unnamed" : "repeated_name", ["sameNameA"] = sa.Count, ["sameNameB"] = sb.Count }));
        }
        foreach (var p in restB)
        {
            var sb = nameB[p.Name];
            var sa = nameA.GetValueOrDefault(p.Name);
            if (p.Name.Length > 0 && sb.Count == 1 && sa is { Count: 1 }) continue;
            result.Add(sa == null
                ? new PsoPair(null, p, "only-b", new JsonObject { ["rule"] = p.Name.Length == 0 ? "unnamed" : "name_absent_on_other_side" })
                : new PsoPair(null, p, "ambiguous", new JsonObject { ["rule"] = p.Name.Length == 0 ? "unnamed" : "repeated_name", ["sameNameA"] = sa.Count, ["sameNameB"] = sb.Count }));
        }
        return result;
    }

    // ----- execution ---------------------------------------------------------------------------

    private sealed class Side
    {
        public required GpuPixtool.Run Run { get; init; }
        public required JsonObject Queue { get; init; }
        public required IReadOnlyList<GpuEvent> Events { get; init; }
        public List<JsonObject>? Resources;
        public Dictionary<ulong, Pso>? Psos;
        public Dictionary<long, ulong>? PsoAt;
        public long PsoUnavailable;
    }

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        context.Provenance["source"] = "wrapper over pix-api (event lists, gpu.resources, PSO per shader work item; static document)";
        string view = context.Args.Get("view") ?? "summary";
        if (!Views.Contains(view)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--view must be one of {string.Join(", ", Views)}.");
        string? status = context.Args.Get("status");
        if (status != null && !Statuses.Contains(status) && !(view == "marker-tree" && status == "both"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--status must be one of {string.Join(", ", Statuses)}{(view == "marker-tree" ? " or both" : "")}.");
        if (view == "marker-tree" && status is "paired" or "ambiguous")
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "marker-tree statuses are both, only-a and only-b.");
        string? nc = context.Args.Get("name-contains");
        long? aId = OptionalId(context, "a-id"), bId = OptionalId(context, "b-id");
        bool psos = context.Args.Get("psos") is { } ps
            ? (bool.TryParse(ps, out bool pb) ? pb : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--psos must be true or false."))
            : view is "psos" or "summary";
        if (view == "psos" && !psos) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view psos needs --psos true.");
        var page = Page.From(context);
        string pathA = context.Args.Get("a") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--a is required.");
        string pathB = context.Args.Get("b") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--b is required.");

        using var runA = GpuPixtool.Prepare(context, Spec.Name, pathA, "captureA");
        using var runB = GpuPixtool.Prepare(context, Spec.Name, pathB, "captureB");
        var sideA = LoadSide(context, runA, view, psos);
        var sideB = LoadSide(context, runB, view, psos);

        var result = new JsonObject
        {
            ["view"] = view,
            ["a"] = new JsonObject { ["capture"] = runA.Capture.ToKey(), ["queue"] = sideA.Queue.DeepClone() },
            ["b"] = new JsonObject { ["capture"] = runB.Capture.ToKey(), ["queue"] = sideB.Queue.DeepClone() },
        };
        var eventPairs = PairEvents(sideA.Events, sideB.Events);
        switch (view)
        {
            case "summary":
            {
                var resources = PairResources(sideA.Resources!, sideB.Resources!);
                result["events"] = Counts(eventPairs.Select(p => p.Status));
                result["markers"] = Counts(eventPairs.Where(p => Of(p, sideA, sideB).ChildCount > 0 && Of(p, sideA, sideB).GlobalId == null).Select(p => p.Status));
                result["workItems"] = Counts(eventPairs.Where(p => Of(p, sideA, sideB).GlobalId != null).Select(p => p.Status));
                var tree = MarkerTreeDiff(sideA.Events, sideB.Events);
                result["markerTree"] = new JsonObject
                {
                    ["paths"] = tree.Count,
                    ["both"] = tree.Count(r => r.Status == "both"),
                    ["bothWithDifferentCounts"] = tree.Count(r => r.Status == "both" && r.CountA != r.CountB),
                    ["onlyA"] = tree.Count(r => r.Status == "only-a"),
                    ["onlyB"] = tree.Count(r => r.Status == "only-b"),
                    ["outermostOnlyA"] = Outermost(tree, "only-a", 20),
                    ["outermostOnlyB"] = Outermost(tree, "only-b", 20),
                };
                result["resources"] = Counts(resources.Select(r => r.Status));
                result["resources"]!["unnamedA"] = sideA.Resources!.Count(r => (r["name"]?.GetValue<string>() ?? "").Length == 0);
                result["resources"]!["unnamedB"] = sideB.Resources!.Count(r => (r["name"]?.GetValue<string>() ?? "").Length == 0);
                if (psos) result["psos"] = PsoSummary(eventPairs, sideA, sideB);
                result["next"] = "Use --view events / work-items / resources / psos / marker-tree with --status, --name-contains, --a-id or --b-id.";
                break;
            }
            case "events":
            case "work-items":
            {
                var list = eventPairs.Where(p => view == "events" || Of(p, sideA, sideB).GlobalId != null)
                    .Where(p => status == null || p.Status == status)
                    .Where(p => nc == null || Of(p, sideA, sideB).Name.Contains(nc, StringComparison.OrdinalIgnoreCase))
                    .Where(p => aId == null || (p.A is int ia && (view == "events" ? ia == aId : sideA.Events[ia].GlobalId == aId)))
                    .Where(p => bId == null || (p.B is int ib && (view == "events" ? ib == bId : sideB.Events[ib].GlobalId == bId)))
                    .OrderBy(p => p.A ?? int.MaxValue).ThenBy(p => p.B ?? int.MaxValue).ToList();
                Merge(result, page.Apply(list, p => EventPairJson(p, sideA, sideB), "items"));
                break;
            }
            case "resources":
            {
                var list = PairResources(sideA.Resources!, sideB.Resources!)
                    .Where(p => status == null || p.Status == status)
                    .Where(p => nc == null || ((p.A ?? p.B)!["name"]?.GetValue<string>() ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase))
                    .Where(p => aId == null || p.A?["apiObjectId"]?.GetValue<long>() == aId)
                    .Where(p => bId == null || p.B?["apiObjectId"]?.GetValue<long>() == bId)
                    .ToList();
                Merge(result, page.Apply(list, p => new JsonObject
                {
                    ["status"] = p.Status,
                    ["a"] = ResourceJson(p.A),
                    ["b"] = ResourceJson(p.B),
                    ["evidence"] = p.Evidence.DeepClone(),
                }, "items"));
                break;
            }
            case "psos":
            {
                var list = PsoPairs(eventPairs, sideA, sideB)
                    .Where(p => status == null || p.Status == status)
                    .Where(p => nc == null || (p.A ?? p.B)!.Name.Contains(nc, StringComparison.OrdinalIgnoreCase))
                    .Where(p => aId == null || (p.A != null && (long)p.A.Id == aId))
                    .Where(p => bId == null || (p.B != null && (long)p.B.Id == bId))
                    .ToList();
                Merge(result, page.Apply(list, p => new JsonObject
                {
                    ["status"] = p.Status,
                    ["a"] = PsoJson(p.A),
                    ["b"] = PsoJson(p.B),
                    ["evidence"] = p.Evidence.DeepClone(),
                }, "items"));
                result["psoScan"] = PsoScan(sideA, sideB);
                break;
            }
            default:
            {
                var list = MarkerTreeDiff(sideA.Events, sideB.Events)
                    .Where(r => status == null || r.Status == status)
                    .Where(r => nc == null || r.Path.Contains(nc, StringComparison.OrdinalIgnoreCase))
                    .Where(r => aId == null || r.IndicesA.Contains((int)aId))
                    .Where(r => bId == null || r.IndicesB.Contains((int)bId))
                    .ToList();
                Merge(result, page.Apply(list, r => new JsonObject
                {
                    ["status"] = r.Status,
                    ["path"] = r.Path,
                    ["countA"] = r.CountA,
                    ["countB"] = r.CountB,
                    ["indicesA"] = new JsonArray(r.IndicesA.Take(10).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                    ["indicesB"] = new JsonArray(r.IndicesB.Take(10).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                    ["indicesTruncated"] = r.IndicesA.Count > 10 || r.IndicesB.Count > 10,
                }, "items"));
                break;
            }
        }
        result["note"] = "Pairs are claims about identity by exact name and tree position only (rules in each item's evidence), never by content: "
            + "unique_name = the only event / resource / PSO with that name under paired parents (or in the capture); ordinal_equal_count = k-th of n same-named siblings when both sides have n; "
            + "name_and_desc = a repeated resource name made unique by its D3D12_RESOURCE_DESC; co_bound = PSO bound at the same paired work items. "
            + "ambiguous items have candidates but no proof; only-a / only-b have no candidate. Events are the default queue's markers and work items (events with children or a Global ID); state calls are not matched. "
            + "PSOs are those PIX binds at shader work items (the PIX API lists no PSO inventory).";
        return result;
    }

    private static long? OptionalId(OperationContext context, string name) =>
        context.Args.Get(name) is { } s
            ? (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a non-negative integer."))
            : null;

    private static Side LoadSide(OperationContext context, GpuPixtool.Run run, string view, bool psos)
    {
        var (queue, events) = GpuApi.LoadEvents(context, run, null);
        var side = new Side { Run = run, Queue = queue, Events = events };
        if (view is "summary" or "resources")
            side.Resources = GpuApiInventory.Load(context, run, "gpu.resources")["resources"]!.AsArray().Select(r => r!.AsObject()).ToList();
        if (psos)
        {
            var data = GpuApiInventory.Load(context, run, "gpu.work-item-pipelines");
            if (data["queue"]?["id"]?.GetValue<uint>() != queue["id"]!.GetValue<uint>())
                throw new PixCliException(ErrorCodes.Internal, "The PSO scan and the event list read different queues.");
            side.Psos = new Dictionary<ulong, Pso>();
            side.PsoAt = new Dictionary<long, ulong>();
            foreach (var w in data["workItems"]!.AsArray())
            {
                int index = w!["index"]!.GetValue<int>();
                long gid = w["globalId"]!.GetValue<long>();
                if (index >= events.Count || events[index].GlobalId != gid || events[index].Name != w["name"]?.GetValue<string>())
                    throw new PixCliException(ErrorCodes.Internal, $"PSO scan item {index} (Global ID {gid}) is not the event list's event {index}.");
                if (w["pipelineState"] is not JsonObject pso) { side.PsoUnavailable++; continue; }
                ulong id = pso["apiObjectId"]!.GetValue<ulong>();
                if (!side.Psos.TryGetValue(id, out var p)) side.Psos[id] = p = new Pso(id, pso["name"]?.GetValue<string>() ?? "", new List<long>());
                p.GlobalIds.Add(gid);
                side.PsoAt[gid] = id;
            }
        }
        return side;
    }

    private static GpuEvent Of(EventPair p, Side a, Side b) => p.A is int ia ? a.Events[ia] : b.Events[p.B!.Value];

    private static JsonObject Counts(IEnumerable<string> statuses)
    {
        var list = statuses.ToList();
        var o = new JsonObject { ["total"] = list.Count };
        foreach (var s in Statuses) o[s] = list.Count(x => x == s);
        return o;
    }

    private static JsonArray Outermost(List<PathRow> tree, string status, int max)
    {
        var paths = tree.Where(r => r.Status == status).Select(r => r.Path).ToList();
        var set = paths.ToHashSet(StringComparer.Ordinal);
        var outer = paths.Where(p => !set.Any(q => q.Length < p.Length && p.StartsWith(q + " / ", StringComparison.Ordinal))).ToList();
        var arr = new JsonArray(outer.Take(max).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
        return arr;
    }

    private static JsonObject? EventJson(Side side, int? index)
    {
        if (index is not int i) return null;
        var o = side.Events[i].ToJson(includePath: true);
        if (side.PsoAt != null && side.Events[i].GlobalId is long gid)
            o["pipelineState"] = side.PsoAt.TryGetValue(gid, out ulong id) ? new JsonObject { ["apiObjectId"] = id, ["name"] = side.Psos![id].Name } : null;
        return o;
    }

    private static JsonObject EventPairJson(EventPair p, Side a, Side b)
    {
        var o = new JsonObject
        {
            ["status"] = p.Status,
            ["a"] = EventJson(a, p.A),
            ["b"] = EventJson(b, p.B),
            ["evidence"] = p.Evidence.DeepClone(),
        };
        if (p.Status == "paired" && a.PsoAt != null && a.Events[p.A!.Value].GlobalId is long ga && b.Events[p.B!.Value].GlobalId is long gb
            && a.PsoAt.TryGetValue(ga, out ulong pa) && b.PsoAt!.TryGetValue(gb, out ulong pb))
            o["evidence"]!["psoNameEqual"] = a.Psos![pa].Name == b.Psos![pb].Name;
        return o;
    }

    private static JsonObject? ResourceJson(JsonObject? r) => r == null ? null : new JsonObject
    {
        ["apiObjectId"] = r["apiObjectId"]?.DeepClone(),
        ["name"] = r["name"]?.DeepClone(),
        ["dimension"] = r["desc"]?["Dimension"]?.DeepClone(),
        ["width"] = r["desc"]?["Width"]?.DeepClone(),
        ["height"] = r["desc"]?["Height"]?.DeepClone(),
        ["depthOrArraySize"] = r["desc"]?["DepthOrArraySize"]?.DeepClone(),
        ["format"] = r["desc"]?["Format"]?.DeepClone(),
    };

    private static JsonObject? PsoJson(Pso? p) => p == null ? null : new JsonObject
    {
        ["apiObjectId"] = p.Id,
        ["name"] = p.Name,
        ["workItems"] = p.GlobalIds.Count,
        ["firstGlobalIds"] = new JsonArray(p.GlobalIds.Take(10).Select(g => (JsonNode)JsonValue.Create(g)!).ToArray()),
    };

    private static List<PsoPair> PsoPairs(List<EventPair> eventPairs, Side a, Side b)
    {
        var paired = eventPairs.Where(p => p.Status == "paired" && a.Events[p.A!.Value].GlobalId != null && b.Events[p.B!.Value].GlobalId != null)
            .Select(p => (a.Events[p.A!.Value].GlobalId!.Value, b.Events[p.B!.Value].GlobalId!.Value));
        return PairPsos(a.Psos!, b.Psos!, paired, a.PsoAt!, b.PsoAt!);
    }

    private static JsonObject PsoScan(Side a, Side b) => new()
    {
        ["source"] = "pix-api GetProgramState per shader work item (static document), cached per capture",
        ["psosA"] = a.Psos!.Count,
        ["psosB"] = b.Psos!.Count,
        ["workItemsWithoutPsoA"] = a.PsoUnavailable,
        ["workItemsWithoutPsoB"] = b.PsoUnavailable,
    };

    private static JsonObject PsoSummary(List<EventPair> eventPairs, Side a, Side b)
    {
        var o = Counts(PsoPairs(eventPairs, a, b).Select(p => p.Status));
        foreach (var kv in PsoScan(a, b).ToList()) o[kv.Key] = kv.Value?.DeepClone();
        return o;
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
}
