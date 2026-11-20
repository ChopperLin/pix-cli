using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// CPU samples of a scope with their decoded, symbolised stacks (leaf first), exactly as
/// timing.samples / timing.sample-tree read them (CpuSample + PixThreadCallstack + Stacks +
/// symbols in the capture). Shared by the T2.6 / T2.7 analysis views.
/// </summary>
public sealed class SampleStacks
{
    public sealed record Item(CpuSamples.Sample Sample, long StackId, IReadOnlyList<TimingSymbolizer.Frame> Frames);

    public required CpuSamples.Scope Scope { get; init; }
    public required JsonObject Window { get; init; }
    public required long Begin { get; init; }
    public required long End { get; init; }
    public required List<CpuSamples.Sample> Samples { get; init; }
    public required List<Item> WithStack { get; init; }
    public required long OnlyKernelDropped { get; init; }
    public required TimingSymbolizer Symbolizer { get; init; }
    public required string FramesMode { get; init; }
    public required string AmbiguousMode { get; init; }
    public required long Ambiguous { get; init; }

    public static readonly ParameterSpec AmbiguousParam = new("ambiguous-stacks", "string", false,
        "Samples whose (thread, time) carries two recorded stacks: none (no stack, as PIX's GUI aggregation files them) | first (the first stack, as timing.samples and PIX's MCP report it).", "none");

    public static string AmbiguousParamValue(OperationContext context)
    {
        string v = context.Args.Get("ambiguous-stacks") ?? "none";
        if (v is not ("none" or "first")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--ambiguous-stacks must be none or first.");
        return v;
    }

    public static string FramesParam(OperationContext context)
    {
        string f = context.Args.Get("frames") ?? "all";
        if (f is not ("all" or "user")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--frames must be all or user.");
        return f;
    }

    public static SampleStacks Load(OperationContext context, TimingDatabase db, string framesMode)
    {
        string ambiguousMode = AmbiguousParamValue(context);
        var scope = CpuSamples.ResolveScope(context, db);
        var (begin, end, window) = TimingTrack.Window(context, db);
        var samples = CpuSamples.Query(db, scope, begin, end);
        var stacks = CpuSamples.StackIds(db, samples);
        var ambiguous = ContextSwitches.AmbiguousStacks(db, stacks.Keys.ToList());
        var sym = new TimingSymbolizer(db);
        sym.Prefetch(stacks.Values);
        var cache = new Dictionary<(long, ulong), TimingSymbolizer.Frame>();
        var items = new List<Item>();
        long kernelOnly = 0;
        foreach (var s in samples)
        {
            if (!stacks.TryGetValue((s.Tid, s.Timestamp), out long sid) || sym.Addresses(sid) is not { } addrs) continue;
            if (ambiguousMode == "none" && ambiguous.Contains((s.Tid, s.Timestamp))) continue;
            var frames = new List<TimingSymbolizer.Frame>(addrs.Length);
            foreach (var a in addrs)
            {
                if (framesMode == "user" && TimingTrack.IsKernelAddress(a)) continue;
                if (!cache.TryGetValue((s.Pid, a), out var f)) cache[(s.Pid, a)] = f = sym.Resolve(s.Pid, a, s.Timestamp);
                frames.Add(f);
            }
            if (frames.Count == 0) { kernelOnly++; continue; }
            items.Add(new Item(s, sid, frames));
        }
        return new SampleStacks
        {
            Scope = scope, Window = window, Begin = begin, End = end, Samples = samples, WithStack = items,
            OnlyKernelDropped = kernelOnly, Symbolizer = sym, FramesMode = framesMode,
            AmbiguousMode = ambiguousMode, Ambiguous = ambiguous.Count,
        };
    }

    public JsonObject Counts() => new()
    {
        ["inWindow"] = Samples.Count,
        ["withStack"] = WithStack.Count,
        ["withoutStack"] = Samples.Count - WithStack.Count - OnlyKernelDropped - (AmbiguousMode == "none" ? Ambiguous : 0),
        ["onlyKernelFramesDropped"] = FramesMode == "user" ? OnlyKernelDropped : null,
        ["ambiguousStack"] = Ambiguous,
        ["ambiguousStacks"] = AmbiguousMode,
    };

    /// <summary>Common result fields of the sample analysis views.</summary>
    public void Decorate(JsonObject result, TimingDatabase db)
    {
        result["state"] = "recorded";
        result["scope"] = Scope.Json;
        result["window"] = Window;
        result["samples"] = Counts();
        result["sampling"] = CpuSamples.ProfileSources(db);
        result["recording"] = CpuSamples.Recording(db);
        result["symbols"] = Symbolizer.CaptureSymbolState();
    }

    /// <summary>Thread or core group key for --group-by.</summary>
    public static string? GroupKey(Item i, string groupBy, Dictionary<long, string?> threadNames) => groupBy switch
    {
        "thread" => "thread " + i.Sample.ProcThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    (threadNames.GetValueOrDefault(i.Sample.ProcThreadId) is { } n ? " (" + n + ")" : ""),
        "core" => "core " + i.Sample.Core.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };
}
