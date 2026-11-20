using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// T2.5 critical path ("Calculate hot path" on a PIX event in the timing timeline). A re-implementation,
/// over timing.context-switches facts (PixStorage's ContextSwitch virtual table and ReadyThread), of the
/// algorithm PIX 2610.28 runs in managed code for that command (<c>Microsoft.PIX.HotPath.TryCalculatePath</c>,
/// called by the GUI with the selected event's thread, start and end). Proven equal block for block against
/// that PIX code run on a run-local copy (tools/probes/timing-p3s-oracle, section hotpath). The port keeps
/// PIX's control flow, its 30 µs epsilon and its failure cases; the native queries it calls are replaced by
/// these equivalents (each matched against the native query on the fixture):
/// <list type="bullet">
/// <item>QueryContextSwitchesInCore(core, start, stop): switches on the core with start ≤ timestamp ≤ stop,
/// ordered by (timestamp, instance id).</item>
/// <item>QueryContextSwitchReadyInfo(switch): the switch's ReadyThread row (timestamp, core, readying thread);
/// none when the switch has no ready row or no readying thread.</item>
/// <item>QueryCoreForThreadAtTime(thread, t): <see cref="ContextSwitches.CoreForThreadAt"/>.</item>
/// </list>
/// The one deliberate deviation: PIX sorts a thread's run blocks with an unstable sort by start time; the
/// port sorts stably. The two differ only for blocks of one thread that start at the same time, which only
/// the idle thread has (it never enters a path).
/// </summary>
public static class HotPath
{
    public const long TimeEpsilonNs = 30000;

    public enum StartReason { None, SwitchIn, Contention, FirstBlock }

    public enum EndReason { None, SwitchOut, Readies, LastBlock }

    /// <summary>The fields of PIX's ContextSwitchInfo the algorithm reads. InstanceId 0 = synthetic (window edge) or none.</summary>
    public sealed record Cs(long InstanceId, long Core, long Timestamp, long From, long To, long FromPriority, long ToPriority, long WaitReason, long ReadyId)
    {
        public static readonly Cs Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

        public static Cs Of(ContextSwitches.Switch s) => new(s.InstanceId, s.Core, s.Timestamp, s.From, s.To, s.FromPriority, s.ToPriority, s.WaitReason, s.ReadyId);
    }

    public sealed record Readying(long Timestamp, long ProcThreadId);

    public sealed class BlockStart
    {
        public long Time { get; private set; }
        public Cs SwitchIn { get; }
        public Cs? ContendingReadiedSwitch { get; private set; }
        public StartReason Reason { get; private set; }
        public bool IsClipped { get; private set; }
        public Readying? ReadyingEvent { get; }

        public BlockStart(long time, Cs switchIn, Readying? readying)
        {
            Time = time;
            SwitchIn = switchIn;
            Reason = switchIn.InstanceId != 0 ? StartReason.SwitchIn : StartReason.FirstBlock;
            ReadyingEvent = readying;
        }

        public void ClipStart(long time) { Time = time; IsClipped = true; }

        public void SetContention(Cs? readiedSwitch) { ContendingReadiedSwitch = readiedSwitch; Reason = StartReason.Contention; }
    }

    public sealed class BlockEnd
    {
        public long Time { get; private set; }
        public Cs SwitchOut { get; }
        public Cs? ReadiedSwitch { get; private set; }
        public EndReason Reason { get; private set; }
        public bool IsClipped { get; private set; }

        public BlockEnd(long time, Cs switchOut)
        {
            Time = time;
            SwitchOut = switchOut;
            Reason = switchOut.InstanceId != 0 ? EndReason.SwitchOut : EndReason.LastBlock;
        }

        public void ClipEnd(long time) { Time = time; IsClipped = true; }

        public void SetReadying(long time, Cs readiedSwitch) { Time = time; ReadiedSwitch = readiedSwitch; Reason = EndReason.Readies; }
    }

    /// <summary>One block of the path (PIX HotPathBlock). Core is 0 for the single-block result of a thread without switches, as in PIX.</summary>
    public sealed record Block(long ProcThreadId, long Core, BlockStart Start, BlockEnd End)
    {
        public long StartTime => Start.Time;
        public long EndTime => End.Time;
    }

    /// <summary>The path, or PIX's failure (e.g. E_NOTIMPL when the thread does not run at both window edges).</summary>
    public sealed record Result(List<Block>? Blocks, string? Failure, string? FailureDetail);

    private sealed class RunBlock
    {
        public Cs SwitchIn { get; }
        public Cs SwitchOut { get; }
        public long Timestamp => SwitchIn.Timestamp;
        public long ProcessorId => SwitchIn.Core;
        public long StartTimestamp => Timestamp;
        public long StopTimestamp => SwitchOut.Timestamp;
        public long ProcThreadId => SwitchIn.To;
        public long ProcessId => TimingTrack.Pid(ProcThreadId);
        public long ThreadPriority => SwitchIn.ToPriority;

        public RunBlock(Cs switchIn, Cs switchOut) { SwitchIn = switchIn; SwitchOut = switchOut; }

        public static RunBlock First(long startTime, Cs switchOut) =>
            new(new Cs(0, switchOut.Core, startTime, 0, switchOut.From, 0, switchOut.FromPriority, 0, 0), switchOut);

        public static RunBlock Last(long stopTime, Cs switchIn) =>
            new(switchIn, new Cs(0, switchIn.Core, stopTime, switchIn.To, 0, switchIn.ToPriority, 0, 0, 0));
    }

    private enum State { Unprocessed, ReadySwitch, Finished }

    private sealed class PathBlock
    {
        public RunBlock Block { get; }
        public State State { get; set; }
        public BlockStart Start { get; }
        public BlockEnd End { get; }
        public Readying? ReadyThreadEvent => Start.ReadyingEvent;
        public RunBlock? ReadyThreadBlock { get; }

        public PathBlock(RunBlock block, Readying? readying, RunBlock? readyThreadBlock)
        {
            Block = block;
            Start = new BlockStart(block.Timestamp, block.SwitchIn, readying);
            End = new BlockEnd(block.StopTimestamp, block.SwitchOut);
            ReadyThreadBlock = readyThreadBlock;
        }
    }

    /// <summary>Ready info of one switch: (ready timestamp, readying procThreadId), the ReadyThread row PIX's QueryContextSwitchReadyInfo returns.</summary>
    public delegate Readying? ReadyLookup(Cs switchIn);

    /// <summary>Loads the switches of [start, stop] and runs the path search for the thread.</summary>
    public static Result Calculate(TimingDatabase db, long procThreadId, long start, long stop)
    {
        long processors = db.Scalar<long>("select Value from CaptureFacts where Id = 5"); // CaptureFacts.ProcessorCount
        var all = ContextSwitches.Query(db, "1 = 1", start, stop);
        var ready = ContextSwitches.ReadyInfo(db, all.Select(s => s.ReadyId));
        Readying? Lookup(Cs s) =>
            s.ReadyId > 0 && ready.TryGetValue(s.ReadyId, out var r) && r.ReadyingProcThreadId is long rp ? new Readying(r.Timestamp, rp) : null;
        return Calculate(all.Select(Cs.Of).ToList(), processors, procThreadId, start, stop, Lookup, (t, at) => ContextSwitches.CoreForThreadAt(db, t, at));
    }

    /// <summary>
    /// PIX's HotPathData.LoadFromDatabase + TryCalculatePath. <paramref name="switches"/> holds every switch
    /// with start ≤ timestamp ≤ stop in (timestamp, instance id) order; <paramref name="coreAt"/> answers
    /// QueryCoreForThreadAtTime (null = not running).
    /// </summary>
    public static Result Calculate(IReadOnlyList<Cs> switches, long processorCount, long procThreadId, long start, long stop, ReadyLookup ready, Func<long, long, long?> coreAt)
    {
        var processorBlocks = new Dictionary<long, List<RunBlock>>();
        var threadBlocks = new Dictionary<long, List<RunBlock>>();
        var byCore = switches.GroupBy(s => s.Core).ToDictionary(g => g.Key, g => g.ToList());
        for (long core = 0; core < processorCount; core++)
        {
            var list = new List<RunBlock>();
            processorBlocks[core] = list;
            var a = byCore.GetValueOrDefault(core) ?? new List<Cs>();
            void Add(RunBlock b)
            {
                if (!threadBlocks.TryGetValue(b.ProcThreadId, out var tl)) threadBlocks[b.ProcThreadId] = tl = new List<RunBlock>();
                list.Add(b);
                tl.Add(b);
            }
            if (a.Count != 0 && a[0].Timestamp > start) Add(RunBlock.First(start, a[0]));
            for (int i = 0; i < a.Count; i++) Add(i != a.Count - 1 ? new RunBlock(a[i], a[i + 1]) : RunBlock.Last(stop, a[i]));
        }
        foreach (var k in threadBlocks.Keys.ToList()) threadBlocks[k] = threadBlocks[k].OrderBy(b => b.Timestamp).ToList(); // PIX: List.Sort by Timestamp (unstable)

        var parsed = new Dictionary<long, HashSet<long>>();
        bool HasTreeBeenParsed(long t, long s) => parsed.TryGetValue(t, out var v) && v.Contains(s);
        void MarkTreeAsParsed(long t, long s)
        {
            if (!parsed.TryGetValue(t, out var v)) parsed[t] = v = new HashSet<long>();
            v.Add(s);
        }
        RunBlock? FindPreviousBlock(long t, long ts) => threadBlocks.TryGetValue(t, out var l) ? Previous(l, ts) : null;
        RunBlock? FindMatchingBlock(long t, long ts) => threadBlocks.TryGetValue(t, out var l) ? Matching(l, ts) : null;
        RunBlock? FindPreviousBlockOnProcessor(long p, long ts) => processorBlocks.TryGetValue(p, out var l) ? Previous(l, ts) : null;
        PathBlock Create(RunBlock block)
        {
            Readying? readying = null;
            RunBlock? readyBlock = null;
            if (block.SwitchIn.InstanceId != 0 && ready(block.SwitchIn) is { } r && r.ProcThreadId != 0)
            {
                readying = r;
                readyBlock = FindMatchingBlock(r.ProcThreadId, r.Timestamp);
            }
            return new PathBlock(block, readying, readyBlock);
        }
        Result Fail(string text) => new(null, "E_FAIL", text);

        var results = new List<Block>();
        if (!threadBlocks.TryGetValue(procThreadId, out var value) || value.Count == 0)
        {
            if (coreAt(procThreadId, start) == null) return new Result(null, "E_NOTIMPL", "The thread has no context switch in the window and is not running at its start.");
            results.Add(new Block(procThreadId, 0, new BlockStart(start, Cs.Empty, null), new BlockEnd(stop, Cs.Empty)));
            return new Result(results, null, null);
        }
        RunBlock firstRun = value[0], lastRun = value[^1];
        if (firstRun.StartTimestamp > start || lastRun.StopTimestamp < stop)
            return new Result(null, "E_NOTIMPL", "The thread is not running at the window start or end (its first block starts later or its last block ends earlier).");
        var pathFirst = Create(firstRun);
        var pathLast = Create(lastRun);
        var stack = new Stack<PathBlock>();
        stack.Push(pathLast);
        while (stack.Count != 0)
        {
            var cur = stack.Pop();
            var block = cur.Block;
            if (cur.Block == firstRun && cur.Start.Time == pathFirst.Start.Time)
            {
                cur.State = State.Finished;
                stack.Push(cur);
                break;
            }
            MarkTreeAsParsed(cur.Block.ProcThreadId, cur.Start.Time);
            switch (cur.State)
            {
                case State.Unprocessed:
                    cur.State = State.ReadySwitch;
                    if (cur.ReadyThreadBlock != null && cur.Start.Time == block.StartTimestamp)
                    {
                        if (cur.ReadyThreadEvent == null) return Fail("Unexpected invalid critical path data");
                        if (cur.ReadyThreadEvent.Timestamp > pathFirst.Start.Time)
                        {
                            var readier = Create(cur.ReadyThreadBlock);
                            long num = cur.ReadyThreadEvent.Timestamp;
                            if (num > block.StartTimestamp)
                            {
                                stack.Push(cur);
                                break;
                            }
                            if (cur.ReadyThreadBlock.StopTimestamp - num < TimeEpsilonNs) num = cur.ReadyThreadBlock.StopTimestamp;
                            if (cur.Start.Time < num) num = cur.Start.Time;
                            readier.End.SetReadying(num, block.SwitchIn);
                            stack.Push(cur);
                            if (!HasTreeBeenParsed(readier.Block.ProcThreadId, readier.Start.Time)) stack.Push(readier);
                            break;
                        }
                    }
                    stack.Push(cur);
                    break;
                case State.ReadySwitch:
                {
                    cur.State = State.Finished;
                    if (cur.Start.Time != block.StartTimestamp) return Fail("Invalid critical path analysis data");
                    stack.Push(cur);
                    var onCore = FindPreviousBlockOnProcessor(cur.Block.ProcessorId, cur.Start.Time);
                    while (onCore != null && onCore.ProcThreadId == 0) onCore = FindPreviousBlockOnProcessor(onCore.ProcessorId, onCore.StartTimestamp);
                    if (onCore != null && onCore.ProcessId != TimingTrack.Pid(procThreadId)) onCore = null;
                    var onThread = FindPreviousBlock(cur.Block.ProcThreadId, cur.Start.Time);
                    if (onThread != null && onCore != null && onThread.ProcessorId == onCore.ProcessorId) onThread = null;
                    if (onThread != null && HasTreeBeenParsed(onThread.ProcThreadId, onThread.StartTimestamp)) onThread = null;
                    if (onCore != null && HasTreeBeenParsed(onCore.ProcThreadId, onCore.StartTimestamp)) onCore = null;
                    if (onThread != null && onCore != null)
                    {
                        var pc = Create(onCore);
                        var pt = Create(onThread);
                        if (onThread.StopTimestamp < onCore.StopTimestamp) { stack.Push(pt); stack.Push(pc); }
                        else { stack.Push(pc); stack.Push(pt); }
                    }
                    else if (onThread != null) stack.Push(Create(onThread));
                    else if (onCore != null) stack.Push(Create(onCore));
                    break;
                }
            }
        }

        var stack2 = new Stack<PathBlock>();
        while (stack.Count != 0)
        {
            var p = stack.Pop();
            if (p.State != State.Unprocessed) stack2.Push(p);
        }
        if (stack2.Count == 0) return Fail("Unexpected empty critical path search stack");
        var later = stack2.Peek();
        while (stack2.Count != 0)
        {
            long processorId = later.Block.ProcessorId;
            var earlier = stack2.Pop();
            double gap = later.Start.Time - earlier.End.Time;
            bool more = gap >= TimeEpsilonNs;
            while (more)
            {
                bool addedContention = false, addedReadier = false;
                if (processorId != earlier.Block.ProcessorId)
                {
                    long priority = later.Block.ThreadPriority;
                    bool again = true;
                    while (again && gap >= TimeEpsilonNs)
                    {
                        again = false;
                        var prev = FindPreviousBlockOnProcessor(later.Block.ProcessorId, later.Start.Time);
                        while (prev != null && prev.ProcThreadId == 0) prev = FindPreviousBlockOnProcessor(prev.ProcessorId, prev.StartTimestamp);
                        if (prev != null && prev.ThreadPriority >= priority && earlier.End.Time < prev.StopTimestamp)
                        {
                            var pb = Create(prev);
                            if (earlier.End.Time > pb.Start.Time) pb.Start.ClipStart(earlier.End.Time);
                            pb.Start.SetContention(earlier.End.ReadiedSwitch);
                            pb.State = State.Finished;
                            stack.Push(pb);
                            later = pb;
                            gap = later.Start.Time - earlier.End.Time;
                            again = true;
                            addedContention = true;
                        }
                    }
                }
                if (gap > TimeEpsilonNs && later.ReadyThreadBlock != null)
                {
                    var rb = later.ReadyThreadBlock;
                    if (rb != earlier.Block)
                    {
                        var pb = Create(rb);
                        if (earlier.End.Time > pb.Start.Time) pb.Start.ClipStart(earlier.End.Time);
                        if (later.ReadyThreadEvent!.Timestamp < pb.End.Time) pb.End.ClipEnd(later.ReadyThreadEvent.Timestamp);
                        if (pb.End.Time - pb.Start.Time > TimeEpsilonNs)
                        {
                            pb.Start.SetContention(earlier.End.ReadiedSwitch);
                            pb.State = State.Finished;
                            stack.Push(pb);
                            later = pb;
                            processorId = later.Block.ProcessorId;
                            gap = later.Start.Time - earlier.End.Time;
                            addedReadier = true;
                        }
                    }
                }
                more = gap >= TimeEpsilonNs;
                if (!addedContention && !addedReadier) more = false;
            }
            stack.Push(earlier);
            later = earlier;
        }

        PathBlock? previous = null;
        while (stack.Count != 0)
        {
            var p = stack.Pop();
            if (p.State == State.Unprocessed) continue;
            if (previous != null && p.Start.Time < previous.End.Time) return Fail("Unexpected overlapping critical path blocks");
            var hb = new Block(p.Block.ProcThreadId, p.Block.ProcessorId, p.Start, p.End);
            if (hb.StartTime > hb.EndTime) return Fail("Unexpected invalid block time range");
            results.Add(hb);
            previous = p;
        }
        return new Result(results, null, null);
    }

    /// <summary>PIX Utils.BinarySearchLessThan with HotPath's comparer: an index whose start equals ts, else the last index with start &lt; ts (-1 if none).</summary>
    private static int Search(List<RunBlock> list, long ts)
    {
        int lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            long y = list[mid].Timestamp;
            int c = ts == y ? 0 : ts >= y ? 1 : -1;
            if (c == 0) return mid;
            if (c < 0) hi = mid - 1;
            else lo = mid + 1;
        }
        return hi;
    }

    private static RunBlock? Matching(List<RunBlock> list, long ts)
    {
        bool Test(RunBlock b) => b.StartTimestamp <= ts && b.StopTimestamp >= ts;
        int i = Search(list, ts);
        while (i > 0 && Test(list[i - 1])) i--;
        return i >= 0 && i < list.Count && Test(list[i]) ? list[i] : null;
    }

    private static RunBlock? Previous(List<RunBlock> list, long ts)
    {
        int i = Search(list, ts);
        if (i < 0) return null;
        while (i >= 0 && list[i].StartTimestamp >= ts) i--;
        if (i >= 0)
            for (; i < list.Count - 1 && list[i + 1].StartTimestamp == list[i].StartTimestamp; i++) { }
        return i >= 0 && i < list.Count ? list[i] : null;
    }
}
