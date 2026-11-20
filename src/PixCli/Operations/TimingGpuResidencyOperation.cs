using System.Diagnostics;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.17: the residence-operation lane and the GPU memory tables of a timing capture:
/// ResidenceOperations (MakeResident / Evict / PageIn / PageOut per API object), DemotedAllocations,
/// AllocationMigrations, MemoryUsageSamples and MemorySnapshots. A family PIX did not store is
/// reported as <c>not-stored</c> (PIX's Query*Stored flags were false exactly when the table was empty on
/// every fixture), never as an empty list. Oracle: P3S QueryResidenceOperations / *Stored and MCP
/// tc_query_residence_operations (tools/probes/timing-p3s-oracle, section residency).
/// Observed on PC (PIX 2610.28, fixtures/timing-memory-fixture): the D3D12 runtime's first MakeResident
/// of each command allocator is stored; explicit Evict / MakeResident / EnqueueMakeResident /
/// SetResidencyPriority calls and running 2 GiB over the local budget stored nothing, and demotions,
/// migrations, memory-usage samples and snapshots were never stored.
/// </summary>
internal sealed class TimingGpuResidencyOperation : IOperation
{
    private static readonly string[] OperationTypes = { "MakeResident", "Evict", "PageIn", "PageOut" };
    private static readonly string[] OperationTexts = { "Make Resident", "Evict", "Page In", "Page Out" };

    public OperationSpec Spec { get; } = new(
        "timing.gpu-residency",
        "GPU residency and memory tables: --view operations (residence operations: time, object, object type, operation, residency count, process) | demotions | migrations | usage-samples | snapshots. A family the capture did not store is state not-stored. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "operations | demotions | migrations | usage-samples | snapshots.", "operations"),
            new ParameterSpec("object-id", "int", false, "operations: only this API object (objectId, as timing.api-objects reports)."),
            new ParameterSpec("operation", "string", false, "operations: MakeResident | Evict | PageIn | PageOut."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.17" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "operations";
        string? table = view switch
        {
            "operations" => "ResidenceOperations",
            "demotions" => "DemotedAllocations",
            "migrations" => "AllocationMigrations",
            "usage-samples" => "MemoryUsageSamples",
            "snapshots" => "MemorySnapshots",
            _ => null,
        };
        if (table == null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be operations, demotions, migrations, usage-samples or snapshots.");
        long? opType = null;
        if (context.Args.Get("operation") is { } os)
        {
            int i = Array.FindIndex(OperationTypes, n => string.Equals(n, os, StringComparison.OrdinalIgnoreCase));
            if (i < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--operation must be MakeResident, Evict, PageIn or PageOut.");
            opType = i;
        }
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, table + ", ApiObjects, ApiObjectNames, Strings");
        var sw = Stopwatch.StartNew();
        var stored = new JsonObject();
        foreach (var t in new[] { "ResidenceOperations", "DemotedAllocations", "AllocationMigrations", "MemoryUsageSamples", "MemorySnapshots" })
            stored[t] = db.Scalar<long>($"select count(*) from {t}");
        string itemsName = view switch { "operations" => "operations", "demotions" => "demotions", "migrations" => "migrations", "usage-samples" => "samples", _ => "snapshots" };
        if (stored[table]!.GetValue<long>() == 0)
            return new JsonObject
            {
                ["state"] = "not-stored",
                ["total"] = null,
                [itemsName] = null,
                ["rowsPerTable"] = stored,
                ["note"] = $"This capture stores no {table} rows (PIX's own *Stored query is false for an empty table); this is not an empty result. On PC 2610.28 fixtures only the D3D12 runtime's command-allocator MakeResident operations were ever stored.",
            };

        var (begin, end, window) = TimingTrack.Window(context, db);
        var objects = ApiObjectInfo(db);
        JsonObject result;
        switch (view)
        {
            case "operations":
            {
                var rows = db.Rows("select Id, ObjectId, Timestamp, ResidencyCount, OperationType, ObjectType from ResidenceOperations where Timestamp >= $b and Timestamp <= $e order by Timestamp, Id", ("$b", begin), ("$e", end))
                    .Where(r => TimingTrack.GetLong(context, "object-id") is not long oid || TimingCommon.L(r["ObjectId"]) == oid)
                    .Where(r => opType == null || TimingCommon.L(r["OperationType"]) == opType).ToList();
                result = page.Apply(rows, r =>
                {
                    long op = TimingCommon.L(r["OperationType"]);
                    var o = new JsonObject
                    {
                        ["id"] = TimingCommon.L(r["Id"]),
                        ["timestampNs"] = TimingCommon.L(r["Timestamp"]),
                        ["operation"] = op >= 0 && op < OperationTypes.Length ? OperationTypes[op] : null,
                        ["operationValue"] = op,
                        ["operationText"] = op >= 0 && op < OperationTexts.Length ? OperationTexts[op] : null,
                        ["residencyCount"] = TimingCommon.L(r["ResidencyCount"]),
                        ["objectType"] = D3D12Names.ObjectType(TimingCommon.L(r["ObjectType"])),
                        ["objectTypeValue"] = TimingCommon.L(r["ObjectType"]),
                    };
                    AddObject(o, objects, TimingCommon.L(r["ObjectId"]));
                    return o;
                }, itemsName);
                result["note"] = "Residence operations in time order. objectId = ApiObjects.Id (timing.api-objects); uniqueIdWithinType and pid come from the object's ApiObjects row, as PIX reports them.";
                break;
            }
            case "demotions":
            {
                var rows = db.Rows("select Id, AllocationId, ObjectId, Timestamp from DemotedAllocations where Timestamp >= $b and Timestamp <= $e order by Timestamp, Id", ("$b", begin), ("$e", end));
                result = page.Apply(rows, r =>
                {
                    var o = new JsonObject { ["id"] = TimingCommon.L(r["Id"]), ["allocationId"] = TimingDatabase.ToJson(r["AllocationId"]), ["timestampNs"] = TimingCommon.L(r["Timestamp"]) };
                    AddObject(o, objects, TimingCommon.L(r["ObjectId"]));
                    return o;
                }, itemsName);
                result["note"] = "Not verified: no fixture stores demoted allocations (columns as stored; object fields from ApiObjects).";
                break;
            }
            case "migrations":
            {
                var rows = db.Rows("select Id, AllocationId, ObjectId, StartTime, EndTime, Direction, Success from AllocationMigrations where StartTime >= $b and StartTime <= $e order by StartTime, Id", ("$b", begin), ("$e", end));
                result = page.Apply(rows, r =>
                {
                    var o = new JsonObject
                    {
                        ["id"] = TimingCommon.L(r["Id"]),
                        ["allocationId"] = TimingDatabase.ToJson(r["AllocationId"]),
                        ["startNs"] = TimingDatabase.ToJson(r["StartTime"]),
                        ["endNs"] = TimingDatabase.ToJson(r["EndTime"]),
                        ["directionValue"] = TimingDatabase.ToJson(r["Direction"]),
                        ["successValue"] = TimingDatabase.ToJson(r["Success"]),
                    };
                    AddObject(o, objects, TimingCommon.L(r["ObjectId"]));
                    return o;
                }, itemsName);
                result["note"] = "Not verified: no fixture stores migrations. PIX names direction 0 Promotion / 1 Demotion and result 0 Failed / 1 Succeeded; the stored values are reported raw.";
                break;
            }
            default:
            {
                var rows = db.Rows($"select * from {table} where Timestamp >= $b and Timestamp <= $e order by Timestamp, Id", ("$b", begin), ("$e", end));
                result = page.Apply(rows, r =>
                {
                    var o = new JsonObject();
                    foreach (var (k, v) in r) o[char.ToLowerInvariant(k[0]) + k[1..]] = TimingDatabase.ToJson(v);
                    return o;
                }, itemsName);
                result["note"] = "Not verified: no fixture stores " + table + " (PC captures never did); rows as stored.";
                break;
            }
        }
        result["state"] = "stored";
        result["rowsPerTable"] = stored;
        result["window"] = window;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        return result;
    }

    private sealed record ObjectRow(long UniqueId, long ObjectType, long? Pid, string? Name);

    private static Dictionary<long, ObjectRow> ApiObjectInfo(TimingDatabase db)
    {
        var names = db.Rows("select n.Id, s.Value name from ApiObjectNames n left join Strings s on s.Id = n.NameId order by n.Id, n.Timestamp")
            .GroupBy(r => TimingCommon.L(r["Id"])).ToDictionary(g => g.Key, g => g.Last()["name"] as string);
        return db.Rows("select Id, UniqueIdWithinType, ObjectType, OSProcessId from ApiObjects").ToDictionary(r => TimingCommon.L(r["Id"]),
            r => new ObjectRow(TimingCommon.L(r["UniqueIdWithinType"]), TimingCommon.L(r["ObjectType"]), r["OSProcessId"] == null ? null : TimingCommon.L(r["OSProcessId"]), names.GetValueOrDefault(TimingCommon.L(r["Id"]))));
    }

    private static void AddObject(JsonObject o, Dictionary<long, ObjectRow> objects, long objectId)
    {
        o["objectId"] = objectId;
        if (objects.TryGetValue(objectId, out var obj))
        {
            o["uniqueIdWithinType"] = obj.UniqueId;
            o["apiObjectType"] = D3D12Names.ObjectType(obj.ObjectType);
            o["objectName"] = obj.Name;
            o["pid"] = obj.Pid;
        }
        else
        {
            o["uniqueIdWithinType"] = null;
            o["apiObjectType"] = null;
            o["objectName"] = null;
            o["pid"] = null;
            o["objectMissing"] = true;
        }
    }
}
