using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.16: D3D API objects of a timing capture (the D3D API Object Memory pivot / API Objects list):
/// ApiObjects (type, owner thread, create / allocate / free time, size, GPU VA, resource description,
/// heap properties, descriptor heap and command allocator fields), ApiObjectNames (SetName history),
/// ApiObjectDevices and the per-thread API object events (ThreadApiObjectEvent). Lifetime semantics
/// follow PIX's ApiObject (end = free time, else the capture stop time with hasEndTime false). Oracle:
/// MCP tc_query_api_objects (record for record).
/// </summary>
internal sealed class TimingApiObjectsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.api-objects",
        "D3D12 API objects in a timing capture: type, names, owner thread, create / allocate / free time, size, GPU virtual address, resource desc (dimension, size, format, flags, heap), descriptor heap and command allocator fields; objects whose lifetime intersects the window. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("type", "string", false, "Resource | Heap | PipelineState | StateObject | CommandAllocator | DescriptorHeap | MetaCommand."),
            new ParameterSpec("name-contains", "string", false, "Object-name filter (case-insensitive)."),
            new ParameterSpec("object-id", "int", false, "Only this apiObjectId."),
            new ParameterSpec("sort", "string", false, "id | size (largest first, as PIX's 'Largest API objects allocated').", "id"),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.16" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "ApiObjects, ApiObjectNames, ApiObjectDevices, ThreadApiObjectEvent, Strings");
        var sw = Stopwatch.StartNew();
        var (b, e, window) = TimingTrack.Window(context, db);
        var facts = db.Facts();
        long stop = facts.GetValueOrDefault(24);
        string? type = context.Args.Get("type");
        if (type != null && Enumerable.Range(0, 7).All(i => D3D12Names.ObjectType(i) != type))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--type must be Resource, Heap, PipelineState, StateObject, CommandAllocator, DescriptorHeap or MetaCommand.");
        long? objectId = TimingTrack.GetLong(context, "object-id");
        string sort = context.Args.Get("sort") ?? "id";
        if (sort is not ("id" or "size")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--sort must be id or size.");

        var names = db.Rows("select n.Id, n.Timestamp, s.Value name from ApiObjectNames n left join Strings s on s.Id = n.NameId order by n.Id, n.Timestamp")
            .GroupBy(r => TimingCommon.L(r["Id"])).ToDictionary(g => g.Key, g => g.ToList());
        var rows = db.Rows("select * from ApiObjects order by Id");
        var list = rows.Where(r =>
            {
                long start = TimingCommon.L(r["CreateTimestamp"]);
                long end = r["FreeTimestamp"] == null ? long.MaxValue : TimingCommon.L(r["FreeTimestamp"]);
                return start <= e && end >= b;
            })
            .Where(r => type == null || D3D12Names.ObjectType(TimingCommon.L(r["ObjectType"])) == type)
            .Where(r => objectId == null || TimingCommon.L(r["Id"]) == objectId)
            .Where(r => context.Args.Get("name-contains") is not { } nc || (names.GetValueOrDefault(TimingCommon.L(r["Id"])) ?? new()).Any(n => (n["name"] as string ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (sort == "size") list = list.OrderByDescending(r => r["AllocationSize"] == null ? -1 : TimingCommon.L(r["AllocationSize"])).ThenBy(r => TimingCommon.L(r["Id"])).ToList();

        var result = page.Apply(list, r => Project(r, names.GetValueOrDefault(TimingCommon.L(r["Id"])), stop), "objects");
        result["devices"] = new JsonArray(db.Rows("select * from ApiObjectDevices order by Id").Select(d => (JsonNode)new JsonObject
        {
            ["deviceId"] = TimingCommon.L(d["Id"]),
            ["createNs"] = N(d["CreateTimestamp"]),
            ["freeNs"] = N(d["FreeTimestamp"]),
            ["featureLevel"] = d["FeatureLevel"] == null ? null : TimingTrack.Hex(TimingCommon.L(d["FeatureLevel"])),
        }).ToArray());
        long events = db.Scalar<long>("select count(*) from ThreadApiObjectEvent");
        result["threadApiObjectEvents"] = new JsonObject
        {
            ["state"] = events == 0 ? "empty" : "present",
            ["count"] = events,
            ["note"] = "Per-thread API object event intervals (the thread lane's 'D3D API object events' sublane); table present but empty in pix-cli's fixtures.",
        };
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Lifetimes as PIX's ApiObject: endNs = free time, else the capture stop time with hasEndTime false. displayName follows PIX ('<name> (<Type> <uniqueIdWithinType>)'). Raw D3D12 values are kept next to their public enum names.";
        return result;
    }

    private static long? N(object? v) => v == null ? null : TimingCommon.L(v);

    private static JsonObject Project(Dictionary<string, object?> r, List<Dictionary<string, object?>>? nameRows, long stop)
    {
        long id = TimingCommon.L(r["Id"]), kind = TimingCommon.L(r["ObjectType"]), unique = TimingCommon.L(r["UniqueIdWithinType"]);
        var names = (nameRows ?? new()).Select(n => n["name"] as string).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
        string joined = string.Join(";", names);
        string typeText = D3D12Names.ObjectTypeText(kind) ?? "";
        bool hasEnd = r["FreeTimestamp"] != null;
        long? resKind = N(r["ResourceType"]);
        var o = new JsonObject
        {
            ["apiObjectId"] = id,
            ["uniqueIdWithinType"] = unique,
            ["type"] = D3D12Names.ObjectType(kind),
            ["typeValue"] = kind,
            ["names"] = new JsonArray(names.Select(n => (JsonNode)n!).ToArray()),
            ["nameHistory"] = new JsonArray((nameRows ?? new()).Select(n => (JsonNode)new JsonObject { ["timestampNs"] = TimingCommon.L(n["Timestamp"]), ["name"] = n["name"] as string }).ToArray()),
            ["displayName"] = joined.Length == 0 ? $"{typeText} {unique}" : $"{joined} ({typeText} {unique})",
            ["deviceId"] = N(r["DeviceId"]),
            ["pid"] = N(r["OSProcessId"]),
            ["tid"] = N(r["OSThreadId"]),
            ["createNs"] = TimingCommon.L(r["CreateTimestamp"]),
            ["endNs"] = hasEnd ? TimingCommon.L(r["FreeTimestamp"]) : stop,
            ["hasEndTime"] = hasEnd,
            ["allocateNs"] = N(r["AllocateTimestamp"]),
            ["hasAllocation"] = r["AllocateTimestamp"] != null,
            ["isAllocationOwner"] = !(kind == 0 && resKind is 1 or 2),
            ["sizeBytes"] = N(r["AllocationSize"]),
            ["gpuVirtualAddress"] = r["BaseAddress"] == null ? null : TimingTrack.Hex(TimingCommon.L(r["BaseAddress"])),
            ["alignment"] = N(r["Alignment"]),
            ["flagsValue"] = N(r["Flags"]),
        };
        if (kind == 0)
        {
            long? fmt = N(r["Format"]), heapType = N(r["HeapType"]), heapFlags = N(r["HeapFlags"]), flags = N(r["Flags"]);
            o["resource"] = new JsonObject
            {
                ["resourceType"] = resKind == null ? null : D3D12Names.ResourceKind(resKind.Value),
                ["dimension"] = N(r["Dimension"]),
                ["dimensionName"] = N(r["Dimension"]) is long d ? D3D12Names.Dimension(d) : null,
                ["width"] = N(r["Width"]),
                ["height"] = N(r["Height"]),
                ["depthOrArraySize"] = N(r["DepthOrArraySize"]),
                ["mipLevels"] = N(r["MipLevels"]),
                ["format"] = fmt is long f ? D3D12Names.Format(f) : null,
                ["formatValue"] = fmt,
                ["sampleCount"] = N(r["SampleDescCount"]),
                ["sampleQuality"] = N(r["SampleDescQuality"]),
                ["layout"] = N(r["Layout"]),
                ["layoutName"] = N(r["Layout"]) is long l ? D3D12Names.Layout(l) : null,
                ["flags"] = flags is long fl ? new JsonArray(D3D12Names.ResourceFlags(fl).Select(x => (JsonNode)x).ToArray()) : null,
                ["heap"] = new JsonObject
                {
                    ["type"] = heapType is long ht ? D3D12Names.HeapType(ht) : null,
                    ["typeValue"] = heapType,
                    ["flags"] = heapFlags is long hf ? new JsonArray(D3D12Names.HeapFlags(hf).Select(x => (JsonNode)x).ToArray()) : null,
                    ["flagsValue"] = heapFlags,
                    ["cpuPageProperty"] = N(r["CpuPageProperty"]),
                    ["memoryPoolPreference"] = N(r["MemoryPoolPreference"]),
                    ["creationNodeMask"] = N(r["CreationNodeMask"]),
                    ["visibleNodeMask"] = N(r["VisibleNodeMask"]),
                },
                ["reserved"] = resKind == 2 ? new JsonObject
                {
                    ["numTilesForResource"] = N(r["NumTilesForResource"]),
                    ["numPackedMips"] = N(r["NumPackedMips"]),
                    ["numTilesForPackedMips"] = N(r["NumTilesForPackedMips"]),
                } : null,
            };
        }
        else if (kind == 1)
            o["heap"] = new JsonObject
            {
                ["type"] = N(r["HeapType"]) is long ht ? D3D12Names.HeapType(ht) : null,
                ["typeValue"] = N(r["HeapType"]),
                ["flagsValue"] = N(r["HeapFlags"]),
                ["flags"] = N(r["HeapFlags"]) is long hf ? new JsonArray(D3D12Names.HeapFlags(hf).Select(x => (JsonNode)x).ToArray()) : null,
                ["cpuPageProperty"] = N(r["CpuPageProperty"]),
                ["memoryPoolPreference"] = N(r["MemoryPoolPreference"]),
            };
        else if (kind == 4)
            o["commandAllocator"] = new JsonObject
            {
                ["commandListType"] = N(r["Type"]) is long t ? D3D12Names.CommandListType(t) : null,
                ["commandListTypeValue"] = N(r["Type"]),
            };
        else if (kind == 5)
            o["descriptorHeap"] = new JsonObject
            {
                ["descriptorHeapType"] = N(r["Type"]) is long t ? D3D12Names.DescriptorHeapType(t) : null,
                ["descriptorHeapTypeValue"] = N(r["Type"]),
                ["descriptorCount"] = N(r["DescriptorCount"]),
                ["shaderVisible"] = N(r["Flags"]) is long f ? (f & 1) != 0 : null,
                ["nodeMask"] = N(r["NodeMask"]),
            };
        return o;
    }
}
