using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

internal static class TimingSampleParams
{
    public static readonly ParameterSpec[] Scope =
    {
        TimingCommon.Capture,
        TimingTrack.ThreadParam, TimingTrack.TidParam, TimingTrack.PidParam,
        TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
    };

    public const string SymbolNote =
        "Symbols come only from the capture (FunctionInformation/SourceLine, written by symbol resolution); nothing is looked up outside it. " +
        "symbolStatus: resolved | no-function-at-address | symbols-not-in-capture (module has a PDB identity, capture holds no symbols for it) | " +
        "no-pdb-identity (no CodeView record captured for the image) | no-image (address in no loaded image).";
}

/// <summary>T1.5: CPU samples of a thread or process, each with its stack id and (optionally) its decoded, symbolised stack.</summary>
internal sealed class TimingSamplesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.samples",
        "CPU timer samples of a thread (--thread/--tid) or process (--pid, default title process): time, core, thread, stack id; --stacks true decodes each stack (leaf first) with per-frame symbol status. Paged.",
        "atom", "none", "timing-sqlite",
        TimingSampleParams.Scope.Concat(new[]
        {
            new ParameterSpec("stacks", "bool", false, "Decode and symbolise each sample's stack (frames leaf first, kernel then user).", "false"),
            Page.CursorParameter, Page.LimitParameter,
        }).ToArray(),
        new[] { "T1.5" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        bool decode = PixtoolAtoms.GetBool(context, "stacks", false);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuSample, PixThreadCallstack (virtual), Stacks, Images, Modules, FunctionInformation, SourceLine");
        var sw = Stopwatch.StartNew();
        var scope = CpuSamples.ResolveScope(context, db);
        if (TimingTrack.NotRecorded(CpuSamples.Recording(db), "samples", "CPU samples") is { } absent) return absent;
        var (begin, end, window) = TimingTrack.Window(context, db);
        var samples = CpuSamples.Query(db, scope, begin, end);
        var stacks = CpuSamples.StackIds(db, samples);
        var symbolizer = decode ? new TimingSymbolizer(db) : null;

        var result = TimingPaging.ApplyBatch(page, samples, slice =>
        {
            symbolizer?.Prefetch(slice.Select(s => stacks.TryGetValue((s.Tid, s.Timestamp), out long id) ? id : -1).Where(id => id >= 0));
            return slice.Select(s =>
            {
                long? stackId = stacks.TryGetValue((s.Tid, s.Timestamp), out long id) ? id : null;
                var o = new JsonObject
                {
                    ["timestampNs"] = s.Timestamp,
                    ["core"] = s.Core,
                    ["procThreadId"] = s.ProcThreadId,
                    ["pid"] = s.Pid,
                    ["tid"] = s.Tid,
                    ["stackId"] = stackId,
                };
                if (symbolizer != null)
                {
                    var frames = stackId is long sid ? symbolizer.Decode(s.Pid, sid, s.Timestamp) : null;
                    o["stack"] = frames == null ? null : new JsonArray(frames.Select(f => (JsonNode)f.ToJson()).ToArray());
                }
                return o;
            });
        }, "samples");
        result["state"] = "recorded";
        result["scope"] = scope.Json;
        result["window"] = window;
        result["withStack"] = samples.Count(s => stacks.ContainsKey((s.Tid, s.Timestamp)));
        if (scope.Thread == null) result["byThread"] = CpuSamples.ByThread(samples, stacks, TimingTrack.ThreadNames(db));
        result["sampling"] = CpuSamples.ProfileSources(db);
        result["recording"] = CpuSamples.Recording(db);
        result["symbols"] = (symbolizer ?? new TimingSymbolizer(db)).CaptureSymbolState();
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Samples with timestamp in the window, time-ordered. stackId null = no callstack recorded for that sample. " + TimingSampleParams.SymbolNote;
        return result;
    }
}

/// <summary>T1.5: the sample tree (top-down call tree), or flat per-function / per-module sample counts.</summary>
internal sealed class TimingSampleTreeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.sample-tree",
        "Sample tree of a thread or process: --view top-down (call tree, root first, DFS order), functions (self/inclusive samples per function) or modules. Frames group by module!function (module!<unresolved> without symbols). Paged.",
        "atom", "none", "timing-sqlite",
        TimingSampleParams.Scope.Concat(new[]
        {
            new ParameterSpec("view", "string", false, "top-down | functions | modules.", "top-down"),
            new ParameterSpec("frames", "string", false, "all (kernel + user) | user (drop kernel frames).", "all"),
            new ParameterSpec("max-depth", "int", false, "top-down: deepest level listed (deeper nodes are counted in their ancestor's inclusive count only).", "64"),
            new ParameterSpec("min-samples", "int", false, "Drop nodes/functions with fewer inclusive samples.", "1"),
            Page.CursorParameter, Page.LimitParameter,
        }).ToArray(),
        new[] { "T1.5" });

    private sealed class Node
    {
        public required string Key;
        public required TimingSymbolizer.Frame Frame;
        public long Inclusive, Exclusive;
        public readonly Dictionary<string, Node> Children = new(StringComparer.Ordinal);
    }

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "top-down";
        if (view is not ("top-down" or "functions" or "modules")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be top-down, functions or modules.");
        string framesMode = context.Args.Get("frames") ?? "all";
        if (framesMode is not ("all" or "user")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--frames must be all or user.");
        int maxDepth = context.GetInt("max-depth", 64, 1, 4096);
        int minSamples = context.GetInt("min-samples", 1, 1, int.MaxValue);

        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuSample, PixThreadCallstack (virtual), Stacks, Images, Modules, FunctionInformation, SourceLine");
        var sw = Stopwatch.StartNew();
        var scope = CpuSamples.ResolveScope(context, db);
        if (TimingTrack.NotRecorded(CpuSamples.Recording(db), view == "top-down" ? "nodes" : view, "CPU samples") is { } absent) return absent;
        var (begin, end, window) = TimingTrack.Window(context, db);
        var samples = CpuSamples.Query(db, scope, begin, end);
        var stacks = CpuSamples.StackIds(db, samples);
        var sym = new TimingSymbolizer(db);
        sym.Prefetch(stacks.Values);

        var cache = new Dictionary<(long, ulong), TimingSymbolizer.Frame>();
        var root = new Node { Key = "<root>", Frame = null! };
        long withStack = 0, emptyStacks = 0;
        var funcSelf = new Dictionary<string, long>(StringComparer.Ordinal);
        var funcIncl = new Dictionary<string, long>(StringComparer.Ordinal);
        var funcFrame = new Dictionary<string, TimingSymbolizer.Frame>(StringComparer.Ordinal);
        var statusFrames = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var s in samples)
        {
            if (!stacks.TryGetValue((s.Tid, s.Timestamp), out long sid) || sym.Addresses(sid) is not { } addrs) continue;
            var frames = new List<TimingSymbolizer.Frame>(addrs.Length);
            foreach (var a in addrs)
            {
                if (framesMode == "user" && TimingTrack.IsKernelAddress(a)) continue;
                if (!cache.TryGetValue((s.Pid, a), out var f)) cache[(s.Pid, a)] = f = sym.Resolve(s.Pid, a, s.Timestamp);
                frames.Add(f);
            }
            if (frames.Count == 0) { emptyStacks++; continue; }
            withStack++;
            foreach (var f in frames) statusFrames[f.Status] = statusFrames.GetValueOrDefault(f.Status) + 1;
            string KeyOf(TimingSymbolizer.Frame f) => view == "modules" ? (f.Module ?? "<no-image>") : f.Key;

            // Flat views: self = leaf frame, inclusive = once per sample.
            string leaf = KeyOf(frames[0]);
            funcSelf[leaf] = funcSelf.GetValueOrDefault(leaf) + 1;
            foreach (var k in frames.Select(KeyOf).Distinct())
            {
                funcIncl[k] = funcIncl.GetValueOrDefault(k) + 1;
                if (!funcFrame.ContainsKey(k)) funcFrame[k] = frames.First(f => KeyOf(f) == k);
            }

            // Top-down: root first.
            var node = root;
            root.Inclusive++;
            for (int i = frames.Count - 1; i >= 0; i--)
            {
                var f = frames[i];
                if (!node.Children.TryGetValue(f.Key, out var child)) node.Children[f.Key] = child = new Node { Key = f.Key, Frame = f };
                child.Inclusive++;
                if (i == 0) child.Exclusive++;
                node = child;
            }
        }

        JsonObject result;
        if (view == "top-down")
        {
            var flat = new List<JsonObject>();
            int ordinal = 0;
            void Walk(Node n, int depth, int? parent)
            {
                foreach (var c in n.Children.Values.Where(c => c.Inclusive >= minSamples).OrderByDescending(c => c.Inclusive).ThenBy(c => c.Key, StringComparer.Ordinal))
                {
                    int id = ordinal++;
                    bool cut = depth >= maxDepth && c.Children.Count > 0;
                    var o = new JsonObject
                    {
                        ["nodeId"] = id,
                        ["parentId"] = parent,
                        ["depth"] = depth,
                        ["key"] = c.Key,
                        ["module"] = c.Frame.Module,
                        ["function"] = c.Frame.Function,
                        ["symbolStatus"] = c.Frame.Status,
                        ["inclusive"] = c.Inclusive,
                        ["exclusive"] = c.Exclusive,
                        ["inclusivePercent"] = withStack == 0 ? null : Math.Round(100.0 * c.Inclusive / withStack, 3),
                        ["children"] = c.Children.Count,
                        ["childrenOmitted"] = cut,
                    };
                    flat.Add(o);
                    if (!cut) Walk(c, depth + 1, id);
                }
            }
            Walk(root, 1, null);
            result = page.Apply(flat, o => o, "nodes");
        }
        else
        {
            var list = funcIncl.Where(kv => kv.Value >= minSamples)
                .Select(kv => (Key: kv.Key, Self: funcSelf.GetValueOrDefault(kv.Key), Incl: kv.Value))
                .OrderByDescending(x => x.Self).ThenByDescending(x => x.Incl).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
            result = page.Apply(list, x =>
            {
                var f = funcFrame[x.Key];
                var o = new JsonObject
                {
                    ["key"] = x.Key,
                    ["module"] = f.Module,
                    ["exclusive"] = x.Self,
                    ["inclusive"] = x.Incl,
                    ["exclusivePercent"] = withStack == 0 ? null : Math.Round(100.0 * x.Self / withStack, 3),
                };
                if (view == "functions")
                {
                    o["function"] = f.Function;
                    o["symbolStatus"] = f.Status;
                }
                return o;
            }, view);
        }
        result["state"] = "recorded";
        result["scope"] = scope.Json;
        result["window"] = window;
        result["samples"] = new JsonObject
        {
            ["inWindow"] = samples.Count,
            ["withStack"] = withStack,
            ["withoutStack"] = samples.Count - withStack - emptyStacks,
            ["onlyKernelFramesDropped"] = framesMode == "user" ? emptyStacks : null,
        };
        result["frameSymbolStatus"] = new JsonObject(statusFrames.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value)));
        result["sampling"] = CpuSamples.ProfileSources(db);
        result["recording"] = CpuSamples.Recording(db);
        result["symbols"] = sym.CaptureSymbolState();
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Counts are timer samples with a recorded stack (sampling interval in 'sampling'); a sample is a point observation, not a duration. " +
                         "exclusive = samples whose leaf frame is this node/function; inclusive = samples whose stack contains it (once per sample). " + TimingSampleParams.SymbolNote;
        return result;
    }
}
