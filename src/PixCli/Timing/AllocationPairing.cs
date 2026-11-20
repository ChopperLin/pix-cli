using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// T1.14: pairs the raw alloc / free events of one CPU allocator (timing.memory's CpuMemoryEvent
/// rows) into allocations, the way PIX's memory pivot tables do (PixStorage
/// <c>P3SAnalyzeMemoryAllocations</c>, an internal export pix-cli does not call). Matched piece for
/// piece against that export (tools/probes/timing-p3s-oracle) on the 2610.28 fixtures:
/// <list type="bullet">
/// <item>HeapAlloc and custom allocators: a free pairs with the open allocation at the same base address
/// (the most recent one if several are open).</item>
/// <item>VirtualAlloc works on address ranges: only events with MEM_COMMIT allocate (a MEM_RESERVE-only
/// event is no allocation); a commit owns only the bytes no live allocation owns yet, and splits
/// a live allocation at its own boundaries; a free (MEM_DECOMMIT or MEM_RELEASE, over its reported
/// range) frees every live piece it overlaps, splitting pieces it covers partly. An allocation
/// therefore may come out as several pieces with one alloc event.</item>
/// </list>
/// PIX's <c>MemoryPairing</c> table is not the pairing: it holds a subset (57 rows in
/// fixture-timing-full.wpix against 31,068 pairs).
/// </summary>
internal static class AllocationPairing
{
    public const long MemCommit = 0x1000;

    public sealed record Piece(long AllocId, long Base, long Size, long? FreeId);

    public static bool Supported(long allocatorId) => allocatorId == 0 || allocatorId == 1 || allocatorId >= 32;

    /// <summary>Pairs the allocator's events (time-ordered, all of the capture); pieces in creation order.</summary>
    public static List<Piece> Pair(IReadOnlyList<TimingMemoryOperation.Event> events, long allocatorId) =>
        allocatorId == 0 ? PairVirtual(events) : PairByAddress(events);

    private static List<Piece> PairByAddress(IReadOnlyList<TimingMemoryOperation.Event> events)
    {
        var open = new Dictionary<long, List<int>>();
        var pieces = new List<(long Alloc, long Base, long Size, long? Free)>();
        foreach (var e in events)
        {
            if (!e.IsFree)
            {
                if (!open.TryGetValue(e.BaseAddress, out var list)) open[e.BaseAddress] = list = new List<int>();
                list.Add(pieces.Count);
                pieces.Add((e.InstanceId, e.BaseAddress, e.Size, null));
            }
            else if (open.TryGetValue(e.BaseAddress, out var list) && list.Count > 0)
            {
                int i = list[^1];
                list.RemoveAt(list.Count - 1);
                pieces[i] = pieces[i] with { Free = e.InstanceId };
            }
        }
        return pieces.Select(p => new Piece(p.Alloc, p.Base, p.Size, p.Free)).ToList();
    }

    private sealed class Live
    {
        public long Alloc, Lo, Hi;
        public long? Free;
    }

    private static List<Piece> PairVirtual(IReadOnlyList<TimingMemoryOperation.Event> events)
    {
        var all = new List<Live>();
        var live = new List<Live>();
        foreach (var e in events)
        {
            long lo = e.BaseAddress, hi = e.BaseAddress + e.Size;
            if (!e.IsFree)
            {
                if ((e.Flags & MemCommit) == 0) continue;   // reserve only
                var owned = live.Where(p => p.Lo < hi && p.Hi > lo).Select(p => (p.Lo, p.Hi)).OrderBy(x => x.Lo).ToList();
                long cur = lo;
                var created = new List<Live>();
                foreach (var (a, b) in owned)
                {
                    if (a > cur) created.Add(new Live { Alloc = e.InstanceId, Lo = cur, Hi = a });
                    cur = Math.Max(cur, b);
                }
                if (cur < hi) created.Add(new Live { Alloc = e.InstanceId, Lo = cur, Hi = hi });
                foreach (var p in live.ToList())
                {
                    var cuts = new[] { lo, hi }.Where(x => p.Lo < x && x < p.Hi).ToList();
                    if (cuts.Count == 0) continue;
                    var bounds = new List<long> { p.Lo };
                    bounds.AddRange(cuts);
                    bounds.Add(p.Hi);
                    p.Hi = bounds[1];
                    for (int i = 1; i + 1 < bounds.Count; i++)
                    {
                        var n = new Live { Alloc = p.Alloc, Lo = bounds[i], Hi = bounds[i + 1] };
                        all.Add(n);
                        live.Add(n);
                    }
                }
                foreach (var c in created) { all.Add(c); live.Add(c); }
            }
            else
            {
                foreach (var p in live.ToList())
                {
                    if (!(p.Lo < hi && p.Hi > lo)) continue;
                    if (p.Lo < lo)
                    {
                        var n = new Live { Alloc = p.Alloc, Lo = p.Lo, Hi = lo };
                        all.Add(n); live.Add(n);
                        p.Lo = lo;
                    }
                    if (p.Hi > hi)
                    {
                        var n = new Live { Alloc = p.Alloc, Lo = hi, Hi = p.Hi };
                        all.Add(n); live.Add(n);
                        p.Hi = hi;
                    }
                    p.Free = e.InstanceId;
                    live.Remove(p);
                }
            }
        }
        return all.Select(p => new Piece(p.Alloc, p.Lo, p.Hi - p.Lo, p.Free)).ToList();
    }
}
