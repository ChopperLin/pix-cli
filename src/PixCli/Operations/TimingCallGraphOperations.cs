using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

internal static class CallGraphParams
{
    public static readonly ParameterSpec Function = new("function", "string", false,
        "Focus function as module!function, exactly as timing.sample-tree prints it (module!<unresolved> without symbols).");
    public static readonly ParameterSpec Frames = new("frames", "string", false, "all (kernel + user) | user (drop kernel frames).", "all");

    public const string Derivation =
        "pix-cli derivation: counts are CPU timer samples with a recorded stack (PIX facts: CpuSample, PixThreadCallstack, Stacks, symbols in the capture), aggregated by pix-cli; " +
        "a sample is a point observation, not a duration. Samples whose (thread, time) carries two recorded stacks are left out by default (--ambiguous-stacks none, as PIX's GUI aggregation files them under no stack); samples.ambiguousStack counts them. ";

    /// <summary>Index of the outermost (root-most) occurrence of <paramref name="key"/> in a leaf-first stack, or -1.</summary>
    public static int Outermost(IReadOnlyList<TimingSymbolizer.Frame> frames, string key)
    {
        for (int i = frames.Count - 1; i >= 0; i--) if (frames[i].Key == key) return i;
        return -1;
    }

    public static string RequireFunction(OperationContext context, SampleStacks s)
    {
        string key = context.Args.Get("function") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--function is required (module!function).",
            PixCliException.RecoveryAction("list_functions", "Run timing.sample-tree --view functions for the keys."));
        if (!s.WithStack.Any(i => Outermost(i.Frames, key) >= 0))
            throw new PixCliException(ErrorCodes.EventNotFound, $"No sample in this scope and window has '{key}' on its stack.",
                PixCliException.RecoveryAction("list_functions", "Run timing.sample-tree --view functions with the same scope for the keys."));
        return key;
    }
}

/// <summary>T2.6: bottom-up (callee on top) tree, butterfly halves around a focus function, top-down grouped by thread or core.</summary>
internal sealed class TimingCallTreeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.call-tree",
        "Call graph over CPU sample stacks of a thread or process: --view bottom-up (callee on top: leaf functions first, then their callers), callers / callees (butterfly halves rooted at --function), " +
        "or top-down; --group-by thread|core puts one root per thread or core. onHotPath marks the dominant path. Paged nodes in DFS order.",
        "atom", "none", "timing-sqlite",
        TimingSampleParams.Scope.Concat(new[]
        {
            new ParameterSpec("view", "string", false, "bottom-up | callers | callees | top-down.", "bottom-up"),
            CallGraphParams.Function,
            SampleStacks.AmbiguousParam,
            new ParameterSpec("group-by", "string", false, "none | thread | core.", "none"),
            CallGraphParams.Frames,
            new ParameterSpec("max-depth", "int", false, "Deepest level listed.", "64"),
            new ParameterSpec("min-samples", "int", false, "Drop nodes with fewer inclusive samples.", "1"),
            Page.CursorParameter, Page.LimitParameter,
        }).ToArray(),
        new[] { "T2.6" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "bottom-up";
        if (view is not ("bottom-up" or "callers" or "callees" or "top-down")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be bottom-up, callers, callees or top-down.");
        string groupBy = context.Args.Get("group-by") ?? "none";
        if (groupBy is not ("none" or "thread" or "core")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--group-by must be none, thread or core.");
        string framesMode = SampleStacks.FramesParam(context);
        int maxDepth = context.GetInt("max-depth", 64, 1, 4096);
        int minSamples = context.GetInt("min-samples", 1, 1, int.MaxValue);

        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuSample, PixThreadCallstack (virtual), Stacks, Images, Modules, FunctionInformation, SourceLine");
        var sw = Stopwatch.StartNew();
        if (TimingTrack.NotRecorded(CpuSamples.Recording(db), "nodes", "CPU samples") is { } absent) return absent;
        var s = SampleStacks.Load(context, db, framesMode);
        string? focus = view is "callers" or "callees" ? CallGraphParams.RequireFunction(context, s) : null;
        var names = TimingTrack.ThreadNames(db);

        var tree = new StackTree("samples");
        long contributing = 0;
        foreach (var item in s.WithStack)
        {
            var f = item.Frames;   // leaf first
            IEnumerable<TimingSymbolizer.Frame> path;
            switch (view)
            {
                case "top-down": path = f.Reverse(); break;
                case "bottom-up": path = f; break;
                default:
                    int at = CallGraphParams.Outermost(f, focus!);
                    if (at < 0) continue;
                    path = view == "callers" ? f.Skip(at) : f.Take(at + 1).Reverse();
                    break;
            }
            contributing++;
            tree.Add(path.Select(x => (x.Key, (TimingSymbolizer.Frame?)x)).ToList(), new long[] { 1 }, SampleStacks.GroupKey(item, groupBy, names));
        }

        var nodes = tree.Flatten(maxDepth, minSamples, s.WithStack.Count);
        var result = page.Apply(nodes, o => o, "nodes");
        s.Decorate(result, db);
        result["view"] = view;
        result["groupBy"] = groupBy;
        result["focus"] = focus == null ? null : new JsonObject { ["key"] = focus, ["samples"] = contributing };
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = CallGraphParams.Derivation +
            "bottom-up: each path starts at the sampled (leaf) function and walks to its callers, so a root node's inclusive count = samples whose leaf it is (exclusive within the tree). " +
            "callers / callees are rooted at the outermost occurrence of --function on each stack (a recursive function is counted once per sample). " +
            "inclusivePercent is relative to all samples with a stack in the scope. onHotPath: the heaviest child from the root at every level (ties by key). " + TimingSampleParams.SymbolNote;
        return result;
    }
}

/// <summary>T2.7: function details ("Function Sampling"): counts, callers, callees, threads, recursion, per-address and per-source-line samples.</summary>
internal sealed class TimingFunctionOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.function",
        "Function details over CPU sample stacks of a thread or process for one --function (module!function): inclusive/exclusive samples and %, recursion, top callers and callees with %, " +
        "per-thread counts, per-address and (with symbols) per-source-line sample counts.",
        "atom", "none", "timing-sqlite",
        TimingSampleParams.Scope.Concat(new[]
        {
            CallGraphParams.Function,
            SampleStacks.AmbiguousParam,
            CallGraphParams.Frames,
            new ParameterSpec("top", "int", false, "Entries per list (callers, callees, threads, addresses, lines); each list reports total and truncated.", "20"),
        }).ToArray(),
        new[] { "T2.7" });

    public JsonNode Execute(OperationContext context)
    {
        string framesMode = SampleStacks.FramesParam(context);
        int top = context.GetInt("top", 20, 1, 500);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuSample, PixThreadCallstack (virtual), Stacks, Images, Modules, FunctionInformation, SourceLine");
        var sw = Stopwatch.StartNew();
        if (TimingTrack.NotRecorded(CpuSamples.Recording(db), "function", "CPU samples") is { } absent) return absent;
        var s = SampleStacks.Load(context, db, framesMode);
        string key = CallGraphParams.RequireFunction(context, s);
        var names = TimingTrack.ThreadNames(db);

        long inclusive = 0, exclusive = 0, recursive = 0;
        TimingSymbolizer.Frame? sample = null;
        var callers = new Dictionary<string, long>(StringComparer.Ordinal);
        var callees = new Dictionary<string, long>(StringComparer.Ordinal);
        var threads = new Dictionary<long, (long Incl, long Excl)>();
        var addrIncl = new Dictionary<ulong, (TimingSymbolizer.Frame F, long N)>();
        var addrExcl = new Dictionary<ulong, long>();
        var lineIncl = new Dictionary<(string?, long?), long>();
        var lineExcl = new Dictionary<(string?, long?), long>();
        foreach (var item in s.WithStack)
        {
            var f = item.Frames;
            int at = CallGraphParams.Outermost(f, key);
            if (at < 0) continue;
            inclusive++;
            sample ??= f[at];
            bool isLeaf = f[0].Key == key;
            if (isLeaf) exclusive++;
            if (f.Count(x => x.Key == key) > 1) recursive++;
            string caller = at + 1 < f.Count ? f[at + 1].Key : "<root>";
            callers[caller] = callers.GetValueOrDefault(caller) + 1;
            string callee = at > 0 ? f[at - 1].Key : "<self>";
            callees[callee] = callees.GetValueOrDefault(callee) + 1;
            var t = threads.GetValueOrDefault(item.Sample.ProcThreadId);
            threads[item.Sample.ProcThreadId] = (t.Incl + 1, t.Excl + (isLeaf ? 1 : 0));
            var occ = f[at];
            addrIncl[occ.Address] = (occ, addrIncl.TryGetValue(occ.Address, out var a) ? a.N + 1 : 1);
            lineIncl[(occ.SourceFile, occ.SourceLine)] = lineIncl.GetValueOrDefault((occ.SourceFile, occ.SourceLine)) + 1;
            if (isLeaf)
            {
                addrExcl[f[0].Address] = addrExcl.GetValueOrDefault(f[0].Address) + 1;
                lineExcl[(f[0].SourceFile, f[0].SourceLine)] = lineExcl.GetValueOrDefault((f[0].SourceFile, f[0].SourceLine)) + 1;
            }
        }

        double? Pct(long n, long of) => of == 0 ? null : Math.Round(100.0 * n / of, 3);
        JsonObject List<T>(IEnumerable<T> all, Func<T, JsonObject> project)
        {
            var l = all.ToList();
            return new JsonObject { ["total"] = l.Count, ["truncated"] = l.Count > top, ["items"] = new JsonArray(l.Take(top).Select(x => (JsonNode)project(x)).ToArray()) };
        }
        JsonObject KeyList(Dictionary<string, long> d) => List(d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal),
            kv => new JsonObject { ["key"] = kv.Key, ["samples"] = kv.Value, ["percentOfInclusive"] = Pct(kv.Value, inclusive) });

        bool resolved = sample!.Status == "resolved";
        var result = new JsonObject
        {
            ["function"] = new JsonObject { ["key"] = key, ["module"] = sample.Module, ["function"] = sample.Function, ["symbolStatus"] = sample.Status },
            ["inclusive"] = inclusive,
            ["exclusive"] = exclusive,
            ["inclusivePercent"] = Pct(inclusive, s.WithStack.Count),
            ["exclusivePercent"] = Pct(exclusive, s.WithStack.Count),
            ["recursive"] = new JsonObject { ["isRecursive"] = recursive > 0, ["samples"] = recursive },
            ["callers"] = KeyList(callers),
            ["callees"] = KeyList(callees),
            ["threads"] = List(threads.OrderByDescending(kv => kv.Value.Incl).ThenBy(kv => kv.Key), kv => new JsonObject
            {
                ["procThreadId"] = kv.Key,
                ["tid"] = TimingTrack.Tid(kv.Key),
                ["name"] = names.GetValueOrDefault(kv.Key),
                ["inclusive"] = kv.Value.Incl,
                ["exclusive"] = kv.Value.Excl,
            }),
            ["addresses"] = List(addrIncl.OrderByDescending(kv => addrExcl.GetValueOrDefault(kv.Key)).ThenByDescending(kv => kv.Value.N).ThenBy(kv => kv.Key), kv => new JsonObject
            {
                ["address"] = "0x" + kv.Key.ToString("x", CultureInfo.InvariantCulture),
                ["rva"] = kv.Value.F.Rva is long r ? "0x" + r.ToString("x", CultureInfo.InvariantCulture) : null,
                ["exclusive"] = addrExcl.GetValueOrDefault(kv.Key),
                ["inclusive"] = kv.Value.N,
                ["sourceLine"] = kv.Value.F.SourceLine,
            }),
            ["sourceLines"] = resolved
                ? List(lineIncl.OrderByDescending(kv => lineExcl.GetValueOrDefault(kv.Key)).ThenByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Item1, StringComparer.Ordinal).ThenBy(kv => kv.Key.Item2),
                    kv => new JsonObject { ["sourceFile"] = kv.Key.Item1, ["line"] = kv.Key.Item2, ["exclusive"] = lineExcl.GetValueOrDefault(kv.Key), ["inclusive"] = kv.Value })
                : null,
            ["sourceLinesState"] = resolved ? "resolved" : "unavailable: function not symbolised in this capture (" + sample.Status + "); run timing.resolve-symbols and query the copy",
            ["notImplemented"] = new JsonArray("inclusivePerformancePercent", "efficiencyPercent"),
        };
        s.Decorate(result, db);
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = CallGraphParams.Derivation +
            "inclusive = samples whose stack contains the function (once per sample), exclusive = samples whose leaf frame is it; percentages of all samples with a stack in the scope. " +
            "Callers / callees / addresses / lines are taken at the outermost occurrence on each stack: <root> = the function is the root frame, <self> = it is the leaf. " +
            "exclusive address / line counts use the leaf frame. Performance / efficiency % (PIX's normalisation, T2.10) are not implemented. " + TimingSampleParams.SymbolNote;
        return result;
    }
}
