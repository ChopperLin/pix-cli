using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.14 paired allocations (VirtualAlloc / HeapAlloc memory pivot tables, allocation lists,
/// Allocation Stack Tree): allocations made in the window, each with its free (if any), lifetime
/// class, alloc / free call stacks and PIX event stack.
/// </summary>
internal sealed class TimingAllocationsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.allocations",
        "Paired CPU allocations of one allocator (--allocator or --kind [--pid]) made in the window: free event, lifetime (unfreed / freed-inside / freed-outside the window), " +
        "outstandingSize, alloc and free stack ids (decoded with --stacks true), PIX event stack at the alloc, heap handle. --view allocations | summary | stack-tree (alloc call stacks, top-down). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "allocations | summary | stack-tree.", "allocations"),
            new ParameterSpec("allocator", "int", false, "procAllocatorId from timing.memory --view allocators."),
            new ParameterSpec("kind", "string", false, "VirtualAlloc | HeapAlloc | CustomAlloc n of --pid (default title process)."),
            TimingTrack.PidParam, TimingTrack.TidParam,
            new ParameterSpec("lifetime", "string", false, "all | unfreed | freed-inside | freed-outside.", "all"),
            new ParameterSpec("stacks", "bool", false, "allocations: decode alloc and free stacks (frames leaf first).", "false"),
            new ParameterSpec("pix-events", "bool", false, "allocations: PIX event stack of the allocating thread at the alloc.", "true"),
            CallGraphParams.Frames,
            new ParameterSpec("max-depth", "int", false, "stack-tree: deepest level listed.", "64"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.14" });

    private sealed record Row(AllocationPairing.Piece Piece, TimingMemoryOperation.Event Alloc, TimingMemoryOperation.Event? Free, string Lifetime, long Outstanding);

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "allocations";
        if (view is not ("allocations" or "summary" or "stack-tree")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be allocations, summary or stack-tree.");
        string lifetime = context.Args.Get("lifetime") ?? "all";
        if (lifetime is not ("all" or "unfreed" or "freed-inside" or "freed-outside")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--lifetime must be all, unfreed, freed-inside or freed-outside.");
        bool decode = PixtoolAtoms.GetBool(context, "stacks", false);
        bool pixEvents = PixtoolAtoms.GetBool(context, "pix-events", true);
        string framesMode = SampleStacks.FramesParam(context);
        int maxDepth = context.GetInt("max-depth", 64, 1, 4096);

        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CpuMemoryEvent (virtual), MemoryAllocatorInfo, PixThreadCallstack (virtual), Stacks, PixCpuExecution (virtual), HeapFacts");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureVirtualAllocEvents", "CaptureHeapAllocEvents");
        if (TimingTrack.NotRecorded(recording, view == "stack-tree" ? "nodes" : view, "CPU memory allocation events") is { } absent) return absent;
        var (pid, allocatorId) = TimingMemoryOperation.ResolveAllocator(context, db);
        var allocatorJson = new JsonObject
        {
            ["procAllocatorId"] = TimingTrack.Pack(pid, allocatorId),
            ["pid"] = pid,
            ["allocatorId"] = allocatorId,
            ["kind"] = TimingMemoryOperation.KindName(allocatorId),
        };
        if (!AllocationPairing.Supported(allocatorId))
            return new JsonObject
            {
                ["state"] = "unsupported-by-adapter",
                ["total"] = null,
                [view] = null,
                ["allocator"] = allocatorJson,
                ["note"] = "Pairing is implemented and verified for VirtualAlloc, HeapAlloc and custom allocators only (XMemAlloc / Kernel Pool are Xbox or kernel allocators no fixture holds).",
            };
        var (begin, end, window) = TimingTrack.Window(context, db);

        // Pair over the whole capture (a free may come after the window), then keep allocations made in the window.
        var events = TimingMemoryOperation.Events(db, pid, allocatorId, long.MinValue, long.MaxValue);
        var byId = events.ToDictionary(e => e.InstanceId);
        var pieces = AllocationPairing.Pair(events, allocatorId);
        var outstanding = pieces.Where(p => p.FreeId == null).GroupBy(p => p.AllocId).ToDictionary(g => g.Key, g => g.Sum(p => p.Size));
        long? tid = TimingTrack.GetLong(context, "tid");
        var rows = pieces
            .Select(p => (Piece: p, Alloc: byId[p.AllocId], Free: p.FreeId is long f ? byId[f] : null))
            .Where(x => x.Alloc.Timestamp >= begin && x.Alloc.Timestamp <= end && (tid == null || x.Alloc.Tid == tid))
            .Select(x => new Row(x.Piece, x.Alloc, x.Free,
                x.Free == null ? "unfreed" : x.Free.Timestamp <= end ? "freed-inside" : "freed-outside",
                outstanding.GetValueOrDefault(x.Piece.AllocId)))
            .OrderBy(r => r.Alloc.Timestamp).ThenBy(r => r.Alloc.InstanceId).ThenBy(r => r.Piece.Base).ToList();
        var summary = Summary(rows);
        if (lifetime != "all") rows = rows.Where(r => r.Lifetime == lifetime).ToList();

        JsonObject result;
        if (view == "summary")
        {
            result = new JsonObject { ["summary"] = summary };
        }
        else
        {
            var keys = new HashSet<(long, long)>();
            foreach (var r in rows)
            {
                keys.Add((r.Alloc.Tid, r.Alloc.Timestamp));
                if (r.Free != null) keys.Add((r.Free.Tid, r.Free.Timestamp));
            }
            var stackIds = ContextSwitches.Stacks(db, keys);
            long? StackOf(TimingMemoryOperation.Event? e) => e != null && stackIds.TryGetValue((e.Tid, e.Timestamp), out long s) ? s : null;

            if (view == "stack-tree")
            {
                var sym = new TimingSymbolizer(db);
                sym.Prefetch(rows.Select(r => StackOf(r.Alloc)).OfType<long>());
                var tree = new StackTree("count", "bytes", "unfreedBytes");
                long noStack = 0;
                foreach (var r in rows)
                {
                    if (StackOf(r.Alloc) is not long sid || sym.Decode(pid, sid, r.Alloc.Timestamp) is not { } frames) { noStack++; continue; }
                    var path = frames.Where(f => framesMode == "all" || !f.Kernel).Reverse().Select(f => (f.Key, (TimingSymbolizer.Frame?)f)).ToList();
                    tree.Add(path, new[] { 1L, r.Piece.Size, r.Lifetime == "unfreed" ? r.Piece.Size : 0 });
                }
                result = page.Apply(tree.Flatten(maxDepth, 1, rows.Count - noStack), o => o, "nodes");
                result["allocationsWithoutStack"] = noStack;
                result["symbols"] = sym.CaptureSymbolState();
            }
            else
            {
                var sym = decode ? new TimingSymbolizer(db) : null;
                var threads = rows.Select(r => TimingTrack.Pack(pid, r.Alloc.Tid)).Distinct().ToList();
                var pixStacks = pixEvents && rows.Count > 0 ? PixEventStacks.Load(db, threads, rows.Min(r => r.Alloc.Timestamp), rows.Max(r => r.Alloc.Timestamp)) : null;
                result = TimingPaging.ApplyBatch(page, rows, slice =>
                {
                    sym?.Prefetch(slice.SelectMany(r => new[] { StackOf(r.Alloc), StackOf(r.Free) }).OfType<long>());
                    return slice.Select(r =>
                    {
                        var o = new JsonObject
                        {
                            ["allocInstanceId"] = r.Alloc.InstanceId,
                            ["freeInstanceId"] = r.Free?.InstanceId,
                            ["baseAddress"] = TimingTrack.Hex(r.Piece.Base),
                            ["size"] = r.Piece.Size,
                            ["allocEventSize"] = r.Alloc.Size,
                            ["allocTimestampNs"] = r.Alloc.Timestamp,
                            ["freeTimestampNs"] = r.Free?.Timestamp,
                            ["lifetimeNs"] = r.Free == null ? null : r.Free.Timestamp - r.Alloc.Timestamp,
                            ["lifetime"] = r.Lifetime,
                            ["outstandingSize"] = r.Outstanding,
                            ["allocTid"] = r.Alloc.Tid,
                            ["freeTid"] = r.Free?.Tid,
                            ["heapHandle"] = allocatorId == 1 ? TimingTrack.Hex(r.Alloc.Flags) : null,
                            ["allocStackId"] = StackOf(r.Alloc),
                            ["freeStackId"] = StackOf(r.Free),
                        };
                        if (sym != null)
                        {
                            o["allocStack"] = StackOf(r.Alloc) is long a ? Frames(sym.Decode(pid, a, r.Alloc.Timestamp)) : null;
                            o["freeStack"] = StackOf(r.Free) is long f ? Frames(sym.Decode(pid, f, r.Free!.Timestamp)) : null;
                        }
                        if (pixStacks != null)
                        {
                            var st = pixStacks.At(TimingTrack.Pack(pid, r.Alloc.Tid), r.Alloc.Timestamp);
                            o["pixEventStack"] = PixEventStacks.ToJson(st);
                            o["pixEventPath"] = PixEventStacks.Path(st);
                        }
                        return o;
                    });
                }, "allocations");
                result["summary"] = summary;
            }
        }
        result["state"] = "recorded";
        result["allocator"] = allocatorJson;
        result["window"] = window;
        result["lifetimeFilter"] = lifetime;
        result["heapNames"] = HeapNames(db, allocatorId);
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Allocations made in the window (alloc timestamp), paired over the whole capture as PIX's memory pivot tables pair them (verified piece for piece against PIX's own pairing). " +
                         "VirtualAlloc pairs page ranges: a commit owns only bytes not yet owned, a free releases every piece it overlaps, so one alloc event can yield several pieces (size = piece, allocEventSize = event). " +
                         "lifetime: unfreed = no free in the capture, freed-inside = freed by the window end, freed-outside = freed after it (PIX's Unfreed / Freed inside / Freed outside sizes). " +
                         "outstandingSize = bytes of that alloc event never freed in the capture (PIX MCP's outstandingSize). Stacks: PixThreadCallstack of the allocating / freeing thread at the event time; null = none recorded. " +
                         "heapHandle: HeapAlloc events carry the heap handle in Flags (observed).";
        return result;
    }

    private static JsonArray? Frames(List<TimingSymbolizer.Frame>? f) => f == null ? null : new JsonArray(f.Select(x => (JsonNode)x.ToJson()).ToArray());

    private static JsonObject Summary(IReadOnlyList<Row> rows)
    {
        JsonObject Of(IEnumerable<Row> rs)
        {
            var l = rs.ToList();
            return new JsonObject { ["count"] = l.Count, ["bytes"] = l.Sum(r => r.Piece.Size) };
        }
        var freed = rows.Where(r => r.Free != null).Select(r => (double)(r.Free!.Timestamp - r.Alloc.Timestamp)).ToList();
        return new JsonObject
        {
            ["allocations"] = Of(rows),
            ["allocEvents"] = rows.Select(r => r.Alloc.InstanceId).Distinct().Count(),
            ["unfreed"] = Of(rows.Where(r => r.Lifetime == "unfreed")),
            ["freedInside"] = Of(rows.Where(r => r.Lifetime == "freed-inside")),
            ["freedOutside"] = Of(rows.Where(r => r.Lifetime == "freed-outside")),
            ["lifetimeNs"] = TimingStats.Summary(freed, 0),
        };
    }

    private static JsonObject HeapNames(TimingDatabase db, long allocatorId)
    {
        if (allocatorId != 1) return new JsonObject { ["state"] = "not-applicable" };
        long n = db.Scalar<long>("select count(*) from HeapFacts");
        return n == 0
            ? new JsonObject { ["state"] = "absent", ["note"] = "HeapFacts has no rows in this capture: PIX has no heap tags or descriptions to show (Heap Name / Heap Description columns stay empty)." }
            : new JsonObject
            {
                ["state"] = "recorded",
                ["facts"] = new JsonArray(db.Rows("select HeapHandle h, FactId f, FactValue v from HeapFacts order by HeapHandle, FactId").Select(r => (JsonNode)new JsonObject
                {
                    ["heapHandle"] = TimingTrack.Hex(TimingCommon.L(r["h"])),
                    ["factId"] = TimingCommon.L(r["f"]),
                    ["factValue"] = TimingCommon.L(r["v"]),
                }).ToArray()),
                ["note"] = "Raw HeapFacts rows (factId 1 HeapTags, 2 HeapMemState, 3 HeapXMemFlags: PIX's HeapFactId); undecoded, no fixture holds any.",
            };
    }
}
