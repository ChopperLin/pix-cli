using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.11: PIX's custom data lanes (VSync / monitor lane, Scheduler, other custom lanes) and the GPU frame
/// lane. Types (CustomDataTypeInfo: name, sub-name, type definition such as "MonitorLane"), markers
/// (CustomMarkerInfo / CustomMarker, e.g. "VSync"), executions (CustomExecutionInfo / CustomExecution),
/// counters (CustomCounter → PixCounterInfo) and GPU frames (GpuFrame). Oracle: P3S
/// QueryCustomDataTypes, QueryCustomMarkersInDataType, QueryCustomExecutionsInDataType,
/// QueryGpuFramesStored / QueryGpuFrames (tools/probes/timing-p3s-oracle).
/// </summary>
internal sealed class TimingCustomDataOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.custom-data",
        "Custom data lanes and frame pacing: --view types (lanes such as 'Monitor #1' / MonitorLane with marker, execution and counter names) | markers (instances, e.g. VSync timestamps per monitor) | executions (custom executions) | frames (GPU frame records; PC captures store none). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "types | markers | executions | frames.", "types"),
            new ParameterSpec("type-id", "int", false, "markers / executions: only this custom data type (typeId from --view types)."),
            new ParameterSpec("name-contains", "string", false, "markers / executions: name filter (case-insensitive), e.g. VSync."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.11" });

    public JsonNode Execute(OperationContext context)
    {
        string view = context.Args.Get("view") ?? "types";
        if (view is not ("types" or "markers" or "executions" or "frames")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be types, markers, executions or frames.");
        var page = Page.From(context);
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "CustomDataTypeInfo, CustomMarkerInfo, CustomMarker, CustomExecutionInfo, CustomExecution, CustomCounter, PixCounterInfo, GpuFrame, ApiQueueExecution");
        var sw = Stopwatch.StartNew();
        var types = db.Rows(@"select t.Id, n.Value name, sn.Value subName, d.Value typeDefinition, t.EventCount, t.MarkerCount
                              from CustomDataTypeInfo t left join Strings n on n.Id = t.NameId left join Strings sn on sn.Id = t.SubNameId
                              left join Strings d on d.Id = t.TypeDefinitionId order by t.Id").ToDictionary(r => TimingCommon.L(r["Id"]));
        long? typeId = TimingTrack.GetLong(context, "type-id");
        if (typeId != null && !types.ContainsKey(typeId.Value))
            throw new PixCliException(ErrorCodes.EventNotFound, $"No custom data type {typeId} in this capture.",
                PixCliException.RecoveryAction("list_types", "Run timing.custom-data --view types."));

        JsonObject result = view switch
        {
            "markers" => Instances(context, db, page, types, typeId, markers: true),
            "executions" => Instances(context, db, page, types, typeId, markers: false),
            "frames" => Frames(db, page),
            _ => Types(db, page, types),
        };
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private static JsonObject TypeRef(Dictionary<string, object?> t) => new()
    {
        ["typeId"] = TimingCommon.L(t["Id"]),
        ["name"] = t["name"] as string,
        ["displayName"] = (t["name"] as string)?.Replace("{}", "", StringComparison.Ordinal),
        ["subName"] = t["subName"] as string,
        ["typeDefinition"] = t["typeDefinition"] as string,
    };

    private static JsonObject Types(TimingDatabase db, Page page, Dictionary<long, Dictionary<string, object?>> types)
    {
        var mi = db.Rows("select i.Id, i.DataTypeId, s.Value name, i.Count from CustomMarkerInfo i left join Strings s on s.Id = i.NameId order by i.Id")
            .GroupBy(r => TimingCommon.L(r["DataTypeId"])).ToDictionary(g => g.Key, g => g.ToList());
        var ei = db.Rows("select i.Id, i.DataTypeId, s.Value name, i.Count from CustomExecutionInfo i left join Strings s on s.Id = i.NameId order by i.Id")
            .GroupBy(r => TimingCommon.L(r["DataTypeId"])).ToDictionary(g => g.Key, g => g.ToList());
        var cc = db.Rows(@"select c.DataTypeId, c.CounterId, s.Value name from CustomCounter c left join PixCounterInfo p on p.Id = c.CounterId
                           left join Strings s on s.Id = p.NameId order by c.DataTypeId, c.CounterId")
            .GroupBy(r => TimingCommon.L(r["DataTypeId"])).ToDictionary(g => g.Key, g => g.ToList());
        static JsonArray Names(List<Dictionary<string, object?>>? rows, string idName) => new((rows ?? new()).Select(r => (JsonNode)new JsonObject
        {
            [idName] = TimingCommon.L(r["Id"]),
            ["name"] = r["name"] as string,
            ["count"] = TimingCommon.L(r["Count"]),
        }).ToArray());
        var result = page.Apply(types.Values.ToList(), t =>
        {
            long id = TimingCommon.L(t["Id"]);
            var o = TypeRef(t);
            o["markerCount"] = TimingCommon.L(t["MarkerCount"]);
            o["executionCount"] = TimingCommon.L(t["EventCount"]);
            o["markers"] = Names(mi.GetValueOrDefault(id), "markerInfoId");
            o["executions"] = Names(ei.GetValueOrDefault(id), "executionInfoId");
            o["counters"] = new JsonArray((cc.GetValueOrDefault(id) ?? new()).Select(r => (JsonNode)new JsonObject
            {
                ["counterId"] = TimingCommon.L(r["CounterId"]),
                ["name"] = r["name"] as string,
            }).ToArray());
            return o;
        }, "types");
        result["note"] = "PIX's custom data lanes. typeDefinition names the lane kind (MonitorLane = the VSync / monitor lane; Scheduler = scheduler lane); subName is the monitor's adapter for MonitorLane. displayName drops PIX's '{}' placeholder. Counters are read with timing.counters --counter-id.";
        return result;
    }

    private static JsonObject Instances(OperationContext context, TimingDatabase db, Page page, Dictionary<long, Dictionary<string, object?>> types, long? typeId, bool markers)
    {
        var (b, e, window) = TimingTrack.Window(context, db);
        var rows = markers
            ? db.Rows(@"select m.Id, i.DataTypeId, s.Value name, m.Color, m.Timestamp b, m.Timestamp e from CustomMarker m join CustomMarkerInfo i on i.Id = m.MarkerInfoId
                        left join Strings s on s.Id = i.NameId where m.Timestamp >= $b and m.Timestamp <= $e order by m.Timestamp, m.Id", ("$b", b), ("$e", e))
            : db.Rows(@"select x.Id, i.DataTypeId, s.Value name, x.Color, x.BeginTimestamp b, x.EndTimestamp e from CustomExecution x join CustomExecutionInfo i on i.Id = x.ExecutionInfoId
                        left join Strings s on s.Id = i.NameId where x.BeginTimestamp >= $b and x.BeginTimestamp <= $e order by x.BeginTimestamp, x.Id", ("$b", b), ("$e", e));
        var list = rows.Where(r => typeId == null || TimingCommon.L(r["DataTypeId"]) == typeId)
            .Where(r => context.Args.Get("name-contains") is not { } nc || (r["name"] as string ?? "").Contains(nc, StringComparison.OrdinalIgnoreCase)).ToList();
        var result = page.Apply(list, r =>
        {
            var o = new JsonObject
            {
                ["instanceId"] = TimingCommon.L(r["Id"]),
                ["typeId"] = TimingCommon.L(r["DataTypeId"]),
                ["lane"] = (types.GetValueOrDefault(TimingCommon.L(r["DataTypeId"]))?["name"] as string)?.Replace("{}", "", StringComparison.Ordinal),
                ["name"] = r["name"] as string,
                ["color"] = TimingBlobs.Color(TimingCommon.L(r["Color"])),
            };
            if (markers) o["timestampNs"] = TimingCommon.L(r["b"]);
            else
            {
                o["beginNs"] = TimingCommon.L(r["b"]);
                o["endNs"] = TimingCommon.L(r["e"]);
                o["durationNs"] = TimingCommon.L(r["e"]) - TimingCommon.L(r["b"]);
            }
            return o;
        }, markers ? "markers" : "executions");
        if (list.Count > 0)
        {
            long first = TimingCommon.L(list[0]["b"]), last = TimingCommon.L(list[^1]["b"]);
            result["span"] = new JsonObject { ["firstNs"] = first, ["lastNs"] = last };
        }
        result["window"] = window;
        result["note"] = markers
            ? "Custom markers in time order (MonitorLane 'VSync' = one marker per vertical blank of that monitor)."
            : "Custom executions whose begin lies in the window, in time order.";
        return result;
    }

    private static JsonObject Frames(TimingDatabase db, Page page)
    {
        // P3S QueryGpuFramesStored is false and QueryGpuFrames returns nothing on PC fixtures; the table
        // then holds only the placeholder row Id 0 (all fields null) that ApiQueueExecution.FrameToken 0 references.
        var rows = db.Rows("select * from GpuFrame where Id <> 0 and StartTimestamp is not null order by StartTimestamp, Id");
        long placeholders = db.Scalar<long>("select count(*) from GpuFrame where Id = 0 or StartTimestamp is null");
        long tokens = db.Scalar<long>("select count(*) from ApiQueueExecution where FrameToken <> 0");
        if (rows.Count == 0)
            return new JsonObject
            {
                ["state"] = "not-stored",
                ["total"] = null,
                ["frames"] = null,
                ["placeholderRows"] = placeholders,
                ["executionsWithFrameToken"] = tokens,
                ["note"] = "This capture stores no GPU frame records (PIX's QueryGpuFramesStored is false; GpuFrame holds only an all-null placeholder row and no ExecuteCommandLists execution carries a frame token). PIX shows the Frame lane only when frames are stored; on 2610.28 PC captures they never were in pix-cli's fixtures (the GUI's frame fields, e.g. VSync / flip / plane, are Xbox presentation data). For PC frame pacing use --view markers (VSync) and timing.gpu-work --view executions.",
            };
        var result = page.Apply(rows, r =>
        {
            var o = new JsonObject();
            foreach (var (k, v) in r) o[char.ToLowerInvariant(k[0]) + k[1..]] = TimingDatabase.ToJson(v);
            return o;
        }, "frames");
        result["state"] = "stored";
        result["placeholderRows"] = placeholders;
        result["executionsWithFrameToken"] = tokens;
        result["note"] = "GpuFrame rows as stored (times in ns). Not verified on a capture that stores frames (no fixture).";
        return result;
    }
}
