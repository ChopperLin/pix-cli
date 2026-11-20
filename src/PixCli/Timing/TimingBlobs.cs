using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Decoders for the packed range blobs of a PIX 2610.28 timing capture that PixStorage.dll exposes no
/// virtual table for (or exposes without every field). Layouts were matched record for record against
/// PIX's own P3S queries (tools/probes/timing-p3s-oracle) and PixTimingCapturesMcp.exe
/// (tools/probes/timing-mcp-oracle); see docs/survey.md, batch J1.
///
/// Instance ids: every range table stores at most <see cref="RangeStride"/> records per row, and PIX's
/// instance id of record i of range row r is r * RangeStride + i (observed for CPU markers, GPU
/// executions, GPU work items, API markers and command lists; equals the rowid of the PixCpuMarker and
/// PixGpuExecution virtual tables and the MCP ids). The stride equals CaptureFacts' MaxRange* values
/// (5000 for every family in every 2610.28 fixture); a row with more records fails closed.
///
/// Every decoder checks the blob length against the record size and the row's Count and fails closed
/// (timing.blob_unsupported) on any mismatch instead of guessing.
/// </summary>
public static class TimingBlobs
{
    public const long RangeStride = 5000;

    public const int CpuMarkerSize = 21;      // InfoId u64, Timestamp i64, Color u32, SubType u8
    public const int ApiMarkerSize = 16;      // NameId u64, Timestamp i64
    public const int GpuWorkSize = 36;        // ExecutionId u64, CommandListIndex u32, ApiMarkerId u64, Begin i64, End i64
    public const int CommandListSize = 32;    // Begin i64, End i64, Index u32, ParallelLevel u32, NameId u64

    /// <summary>CPU marker sub-types (PIX's CpuMarkerSubType): 0 Standard (PIXSetMarker), 1 GpuBegin, 2 GpuEnd.</summary>
    public static string SubTypeName(int v) => v switch { 0 => "Standard", 1 => "GpuBegin", 2 => "GpuEnd", _ => "unknown-" + v.ToString(CultureInfo.InvariantCulture) };

    /// <summary>PIX formats colours as #AARRGGBB of the raw 32-bit value (MCP FormatColor).</summary>
    public static string Color(long v) => "#" + ((uint)v).ToString("X8", CultureInfo.InvariantCulture);

    public static long InstanceId(long rangeId, int index) => rangeId * RangeStride + index;

    /// <summary>Provenance for atoms that decode packed records (AGENTS.md rule 2).</summary>
    public static void Label(OperationContext context) =>
        context.Provenance["packedRecords"] = "pix-cli decoder of PIX 2610.28 range blobs (layouts and instance ids verified record for record against PIX's P3S queries and PixTimingCapturesMcp); unsupported, version-pinned";

    public sealed record CpuMarker(long InstanceId, long ThreadRowId, long InfoId, long Timestamp, long Color, int SubType);
    public sealed record ApiMarker(long InstanceId, long ThreadRowId, long NameId, long Timestamp);
    public sealed record GpuWork(long InstanceId, long ApiQueueId, long HardwareQueueId, long ParallelLevel, long ExecutionId, long CommandListIndex, long ApiMarkerId, long Begin, long End);
    public sealed record CommandList(long InstanceId, long ExecutionId, long Index, long Begin, long End, long ParallelLevel, long NameId);

    public static List<CpuMarker> CpuMarkers(TimingDatabase db, string? where = null, params (string, object?)[] p)
    {
        var list = new List<CpuMarker>();
        foreach (var r in db.Rows("select Id, ThreadId, Count, Markers from PixCpuMarkerRange" + (where == null ? "" : " where " + where) + " order by Id", p))
        {
            long id = TimingCommon.L(r["Id"]), count = TimingCommon.L(r["Count"]);
            var b = Blob(r["Markers"], count, CpuMarkerSize, "PixCpuMarkerRange", id);
            for (int i = 0; i < count; i++)
            {
                var s = b.AsSpan(i * CpuMarkerSize, CpuMarkerSize);
                list.Add(new CpuMarker(InstanceId(id, i), TimingCommon.L(r["ThreadId"]), (long)BinaryPrimitives.ReadUInt64LittleEndian(s),
                    BinaryPrimitives.ReadInt64LittleEndian(s[8..]), BinaryPrimitives.ReadUInt32LittleEndian(s[16..]), s[20]));
            }
        }
        return list;
    }

    public static List<ApiMarker> ApiMarkers(TimingDatabase db, string? where = null, params (string, object?)[] p)
    {
        var list = new List<ApiMarker>();
        foreach (var r in db.Rows("select Id, ThreadId, Count, ApiMarkers from GpuApiMarkerRange" + (where == null ? "" : " where " + where) + " order by Id", p))
        {
            long id = TimingCommon.L(r["Id"]), count = TimingCommon.L(r["Count"]);
            var b = Blob(r["ApiMarkers"], count, ApiMarkerSize, "GpuApiMarkerRange", id);
            for (int i = 0; i < count; i++)
            {
                var s = b.AsSpan(i * ApiMarkerSize, ApiMarkerSize);
                list.Add(new ApiMarker(InstanceId(id, i), TimingCommon.L(r["ThreadId"]), (long)BinaryPrimitives.ReadUInt64LittleEndian(s), BinaryPrimitives.ReadInt64LittleEndian(s[8..])));
            }
        }
        return list;
    }

    /// <summary>GpuWorkRange has no Count column: the record count is the blob length / record size.</summary>
    public static List<GpuWork> GpuWorkItems(TimingDatabase db, string? where = null, params (string, object?)[] p)
    {
        var list = new List<GpuWork>();
        foreach (var r in db.Rows("select Id, HardwareQueueId, ApiCommandQueueId, BeginTimestamp, EndTimestamp, OverlapLevel, Work from GpuWorkRange" + (where == null ? "" : " where " + where) + " order by Id", p))
        {
            long id = TimingCommon.L(r["Id"]);
            if (r["Work"] is not byte[] b || b.Length % GpuWorkSize != 0)
                throw Unsupported("GpuWorkRange", id, $"blob length {(r["Work"] as byte[])?.Length.ToString(CultureInfo.InvariantCulture) ?? "null"} is not a multiple of {GpuWorkSize}");
            int count = b.Length / GpuWorkSize;
            if (count > RangeStride) throw Unsupported("GpuWorkRange", id, $"{count} records exceed the instance-id stride {RangeStride}");
            long rb = TimingCommon.L(r["BeginTimestamp"]), re = TimingCommon.L(r["EndTimestamp"]);
            for (int i = 0; i < count; i++)
            {
                var s = b.AsSpan(i * GpuWorkSize, GpuWorkSize);
                var w = new GpuWork(InstanceId(id, i), TimingCommon.L(r["ApiCommandQueueId"]), TimingCommon.L(r["HardwareQueueId"]), TimingCommon.L(r["OverlapLevel"]),
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(s), BinaryPrimitives.ReadUInt32LittleEndian(s[8..]), (long)BinaryPrimitives.ReadUInt64LittleEndian(s[12..]),
                    BinaryPrimitives.ReadInt64LittleEndian(s[20..]), BinaryPrimitives.ReadInt64LittleEndian(s[28..]));
                if (w.Begin < rb || w.End > re || w.End < w.Begin)
                    throw Unsupported("GpuWorkRange", id, $"record {i} [{w.Begin}, {w.End}] lies outside the row range [{rb}, {re}]");
                list.Add(w);
            }
        }
        return list;
    }

    public static List<CommandList> CommandLists(TimingDatabase db, string? where = null, params (string, object?)[] p)
    {
        var list = new List<CommandList>();
        foreach (var r in db.Rows("select Id, ApiQueueExecutionId, Count, CommandLists from ApiQueueExecutionCommandList" + (where == null ? "" : " where " + where) + " order by Id", p))
        {
            long id = TimingCommon.L(r["Id"]), count = TimingCommon.L(r["Count"]);
            var b = Blob(r["CommandLists"], count, CommandListSize, "ApiQueueExecutionCommandList", id);
            for (int i = 0; i < count; i++)
            {
                var s = b.AsSpan(i * CommandListSize, CommandListSize);
                list.Add(new CommandList(InstanceId(id, i), TimingCommon.L(r["ApiQueueExecutionId"]), BinaryPrimitives.ReadUInt32LittleEndian(s[16..]),
                    BinaryPrimitives.ReadInt64LittleEndian(s), BinaryPrimitives.ReadInt64LittleEndian(s[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[20..]), (long)BinaryPrimitives.ReadUInt64LittleEndian(s[24..])));
            }
        }
        return list;
    }

    private static byte[] Blob(object? value, long count, int size, string table, long rowId)
    {
        if (value is not byte[] b) throw Unsupported(table, rowId, "blob is null");
        if (count > RangeStride) throw Unsupported(table, rowId, $"{count} records exceed the instance-id stride {RangeStride}");
        if (b.Length != count * size) throw Unsupported(table, rowId, $"blob length {b.Length} != Count {count} x {size}");
        return b;
    }

    private static PixCliException Unsupported(string table, long rowId, string why) =>
        new(ErrorCodes.TimingBlobUnsupported, $"{table} row {rowId}: {why}. The packed layout differs from the PIX 2610.28 profile pix-cli decodes; nothing was guessed.",
            PixCliException.RecoveryAction("report_bug", "Re-verify the blob layout against tools/probes/timing-p3s-oracle for this PIX build."),
            new JsonObject { ["table"] = table, ["rowId"] = rowId });

    /// <summary>Strings table lookup for a set of ids (null for 0 / missing).</summary>
    public static Dictionary<long, string?> Strings(TimingDatabase db, IEnumerable<long> ids)
    {
        var set = ids.Where(i => i != 0).Distinct().ToList();
        var d = new Dictionary<long, string?>();
        foreach (var chunk in set.Chunk(500))
            foreach (var r in db.Rows($"select Id, Value from Strings where Id in ({TimingTrack.InList(chunk)})"))
                d[TimingCommon.L(r["Id"])] = r["Value"] as string;
        return d;
    }

    /// <summary>Threads.Id → ProcThreadId.</summary>
    public static Dictionary<long, long> ThreadRows(TimingDatabase db) =>
        db.Rows("select Id, ProcThreadId from Threads").ToDictionary(r => TimingCommon.L(r["Id"]), r => TimingCommon.L(r["ProcThreadId"]));
}
