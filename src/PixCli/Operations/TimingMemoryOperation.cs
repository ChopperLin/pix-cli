using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.7 memory view (CPU allocations): allocators (MemoryAllocatorInfo) and raw alloc/free events
/// (PixStorage's CpuMemoryEvent virtual table, rowid = PIX MCP instanceId). Allocator kinds follow
/// PIX's numbering (0 VirtualAlloc, 1 HeapAlloc, 2 XMemAlloc, 3 Kernel Pool, 32+n CustomAlloc n).
/// procAllocatorId = (pid &lt;&lt; 32) | allocatorId, as PIX's MCP server reports it.
/// Leak pairing (PIX's outstandingSize) is not reproduced here: the events are raw.
/// </summary>
internal sealed class TimingMemoryOperation : IOperation
{
    // Public Win32 VirtualAlloc/VirtualFree flag values (winnt.h).
    private static readonly (long Bit, string Name)[] VirtualFlags =
    {
        (0x00001000, "MEM_COMMIT"), (0x00002000, "MEM_RESERVE"), (0x00004000, "MEM_DECOMMIT"), (0x00008000, "MEM_RELEASE"),
        (0x00080000, "MEM_RESET"), (0x00100000, "MEM_TOP_DOWN"), (0x00200000, "MEM_WRITE_WATCH"), (0x00400000, "MEM_PHYSICAL"),
        (0x01000000, "MEM_RESET_UNDO"), (0x20000000, "MEM_LARGE_PAGES"),
    };

    public OperationSpec Spec { get; } = new(
        "timing.memory",
        "Memory view (CPU allocations): --view allocators (per process and allocator kind: commit/decommit counts) or events (raw alloc/free events of one allocator: time, base address, size, thread, flags). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "allocators | events.", "allocators"),
            new ParameterSpec("allocator", "int", false, "events: procAllocatorId from --view allocators."),
            new ParameterSpec("kind", "string", false, "events without --allocator: VirtualAlloc | HeapAlloc | ... of --pid (default title process)."),
            TimingTrack.PidParam, TimingTrack.TidParam,
            new ParameterSpec("size", "int", false, "events: only this size in bytes."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.7" });

    public static string KindName(long allocatorId) => allocatorId switch
    {
        0 => "VirtualAlloc",
        1 => "HeapAlloc",
        2 => "XMemAlloc",
        3 => "Kernel Pool",
        >= 32 => "CustomAlloc " + (allocatorId - 32).ToString(CultureInfo.InvariantCulture),
        _ => "allocator " + allocatorId.ToString(CultureInfo.InvariantCulture),
    };

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "allocators";
        if (view is not ("allocators" or "events")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be allocators or events.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "MemoryAllocatorInfo, CpuMemoryEvent (virtual), MemoryUsageSamples");
        var sw = Stopwatch.StartNew();
        var recording = CustomAwareRecording(db);
        if (TimingTrack.NotRecorded(recording, view, "CPU memory allocation events") is { } absent) return absent;

        JsonObject result;
        if (view == "allocators")
        {
            var rows = db.Rows("select OSProcessId, AllocatorId, CommitCount, DecommitCount, MaxLeakSize from MemoryAllocatorInfo order by OSProcessId, AllocatorId");
            result = page.Apply(rows, r => new JsonObject
            {
                ["procAllocatorId"] = TimingTrack.Pack(TimingCommon.L(r["OSProcessId"]), TimingCommon.L(r["AllocatorId"])),
                ["pid"] = TimingCommon.L(r["OSProcessId"]),
                ["allocatorId"] = TimingCommon.L(r["AllocatorId"]),
                ["kind"] = KindName(TimingCommon.L(r["AllocatorId"])),
                ["displayName"] = DisplayName(TimingCommon.L(r["AllocatorId"])),
                ["commitCount"] = TimingCommon.L(r["CommitCount"]),
                ["decommitCount"] = TimingCommon.L(r["DecommitCount"]),
                ["maxLeakSize"] = TimingCommon.L(r["MaxLeakSize"]),
            }, "allocators");
            result["memoryUsageSamples"] = db.Scalar<long>("select count(*) from MemoryUsageSamples");
        }
        else
        {
            var (pid, allocatorId) = ResolveAllocator(context, db);
            var (begin, end, window) = TimingTrack.Window(context, db);
            var events = Events(db, pid, allocatorId, begin, end, TimingTrack.GetLong(context, "tid"), TimingTrack.GetLong(context, "size"));
            result = page.Apply(events, e => e.ToJson(allocatorId), "events");
            result["allocator"] = new JsonObject
            {
                ["procAllocatorId"] = TimingTrack.Pack(pid, allocatorId),
                ["pid"] = pid,
                ["allocatorId"] = allocatorId,
                ["kind"] = KindName(allocatorId),
                ["displayName"] = DisplayName(allocatorId),
            };
            result["summary"] = Summary(events);
            result["window"] = window;
        }
        result["state"] = "recorded";
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Raw events (not leak-paired), time-ordered by (timestamp, instanceId). flagsValue is raw: for VirtualAlloc it is the MEM_* bitfield (decoded in flags); " +
                         "for HeapAlloc it was observed to hold the heap handle (allocations lie just above it), so it is not decoded; for CustomAlloc n it is the " +
                         "metadata argument of PIXRecordMemoryAllocationEvent / PIXRecordMemoryFreeEvent, and n is their allocatorId.";
        return result;
    }

    /// <summary>PIX's GUI name for an allocator: "Title Allocator n" for CustomAlloc n (CustomAllocPivotTableName), else the kind.</summary>
    public static string DisplayName(long allocatorId) =>
        allocatorId >= 32 ? "Title Allocator " + (allocatorId - 32).ToString(CultureInfo.InvariantCulture) : KindName(allocatorId);

    /// <summary>
    /// Whether CPU memory events were recorded. VirtualAlloc / HeapAlloc follow PIX's Capture Options; PIX
    /// custom-allocator events (--pix-alloc-events) leave no Capture Options entry (observed on 2610.28), so their
    /// presence is shown by CustomAlloc allocators in MemoryAllocatorInfo, and their absence stays unknown.
    /// </summary>
    internal static JsonObject CustomAwareRecording(TimingDatabase db)
    {
        var recording = TimingTrack.Recording(db, "CaptureVirtualAllocEvents", "CaptureHeapAllocEvents");
        long custom = db.Scalar<long>("select count(*) from MemoryAllocatorInfo where AllocatorId >= 32");
        if (custom > 0 && recording["state"]!.GetValue<string>() == "not-recorded") recording["state"] = "recorded";
        recording["customAllocators"] = custom > 0
            ? new JsonObject { ["state"] = "recorded", ["allocators"] = custom, ["basis"] = "CustomAlloc allocators present in MemoryAllocatorInfo" }
            : new JsonObject { ["state"] = "unknown", ["allocators"] = null, ["basis"] = "no CustomAlloc allocator; PIX records no Capture Options entry for --pix-alloc-events, so 'not recorded' and 'no events' cannot be told apart" };
        return recording;
    }

    internal sealed record Event(long InstanceId, long Timestamp, long BaseAddress, long Size, long Flags, long Tid, bool IsFree)
    {
        public JsonObject ToJson(long allocatorId) => new()
        {
            ["instanceId"] = InstanceId,
            ["timestampNs"] = Timestamp,
            ["isFree"] = IsFree,
            ["baseAddress"] = TimingTrack.Hex(BaseAddress),
            ["size"] = Size,
            ["tid"] = Tid,
            ["flagsValue"] = Flags,
            ["flags"] = allocatorId == 0 ? new JsonArray(VirtualFlags.Where(f => (Flags & f.Bit) != 0).Select(f => (JsonNode)f.Name).ToArray()) : null,
        };
    }

    internal static List<Event> Events(TimingDatabase db, long pid, long allocatorId, long begin, long end, long? tid = null, long? size = null)
    {
        var where = new List<string> { "+OSProcessId = $p", "+AllocatorId = $a", "+Timestamp >= $b", "+Timestamp <= $e" };
        var p = new List<(string, object?)> { ("$p", pid), ("$a", allocatorId), ("$b", begin), ("$e", end) };
        if (tid != null) { where.Add("+OSThreadId = $t"); p.Add(("$t", tid)); }
        if (size != null) { where.Add("+Size = $n"); p.Add(("$n", size)); }
        return db.Rows($"select rowid id, Timestamp, BaseAddress, Size, Flags, OSThreadId, IsFree from CpuMemoryEvent where {string.Join(" and ", where)} order by Timestamp, id", p.ToArray())
            .Select(r => new Event(TimingCommon.L(r["id"]), TimingCommon.L(r["Timestamp"]), TimingCommon.L(r["BaseAddress"]), TimingCommon.L(r["Size"]),
                TimingCommon.L(r["Flags"]), TimingCommon.L(r["OSThreadId"]), TimingCommon.L(r["IsFree"]) != 0)).ToList();
    }

    internal static JsonObject Summary(IReadOnlyCollection<Event> events) => new()
    {
        ["allocations"] = events.Count(e => !e.IsFree),
        ["allocatedBytes"] = events.Where(e => !e.IsFree).Sum(e => e.Size),
        ["frees"] = events.Count(e => e.IsFree),
        ["freedBytes"] = events.Where(e => e.IsFree).Sum(e => e.Size),
    };

    internal static (long Pid, long AllocatorId) ResolveAllocator(OperationContext context, TimingDatabase db)
    {
        long pid, allocatorId;
        if (TimingTrack.GetLong(context, "allocator") is long packed)
        {
            pid = TimingTrack.Pid(packed);
            allocatorId = TimingTrack.Tid(packed);
        }
        else if (context.Args.Get("kind") is { } kind)
        {
            pid = TimingTrack.GetLong(context, "pid") ?? TimingTrack.TitlePid(db);
            var ids = db.Rows("select AllocatorId from MemoryAllocatorInfo where OSProcessId = $p", ("$p", pid)).Select(r => TimingCommon.L(r["AllocatorId"])).ToList();
            var hit = ids.Where(i => string.Equals(KindName(i), kind, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hit.Count != 1)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Process {pid} has no allocator of kind '{kind}'.",
                    PixCliException.RecoveryAction("list_allocators", "Run timing.memory --view allocators."));
            allocatorId = hit[0];
        }
        else throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view events needs --allocator <procAllocatorId> or --kind <VirtualAlloc|HeapAlloc|...>.");

        if (db.Scalar<long>("select count(*) from MemoryAllocatorInfo where OSProcessId = $p and AllocatorId = $a", ("$p", pid), ("$a", allocatorId)) == 0)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"No allocator {allocatorId} for pid {pid} in this capture.",
                PixCliException.RecoveryAction("list_allocators", "Run timing.memory --view allocators."));
        return (pid, allocatorId);
    }
}
