using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;

namespace PixCli.Timing;

/// <summary>
/// Decodes the packed DirectStorage operation blobs of a 2610.28 timing capture (T1.18):
/// <c>DS14QueueRange.Operations</c> (queue-side operations, 97 B per record) and
/// <c>DS14ProcessingRange.Operations</c> (processing-side operations, 59 B per record), little-endian.
/// Record i of range row r has instance id r * 5000 + i, as in the other packed ranges (batch J1).
/// Offsets were matched field for field against PIX's own QueryDS14QueueOpsInQueue /
/// QueryDS14ProcessingOpsInQueue (tools/probes/timing-p3s-oracle, section ds14) on the DirectStorage
/// fixture captures; the layout is a union keyed by the operation type (last byte). Only proven fields
/// are decoded; a record with non-zero bytes outside them is flagged <c>undecodedBytes</c>.
/// </summary>
public static class DirectStorageBlobs
{
    public const int QueueOpSize = 97;
    public const int ProcessingOpSize = 59;
    public const int MaxRange = 5000;

    /// <summary>PIX's DS14QueueOpMarkerType (value = index + 1).</summary>
    private static readonly string[] QueueOpTypes =
        { "EnqueueRequest", "EnqueueBatch", "EnqueueStatus", "EnqueueSignal", "EnqueueSetEvent", "Submit", "StatusCompleted", "SignalCompleted", "SetEventCompleted" };

    /// <summary>PIX's DS14ProcessingOpMarkerType (value = index + 1).</summary>
    private static readonly string[] ProcessingOpTypes =
        { "RequestStarted", "RequestCompleted", "FileIO", "CpuDecompress", "GpuUpload", "GpuDecompress", "GpuCopy", "WaitBeforeIO", "WaitAfterIO", "AddedToFence", "ChangedToRegular", "FenceRemoved", "ErrorRemoved" };

    public static string? QueueOpType(int v) => v >= 1 && v <= QueueOpTypes.Length ? QueueOpTypes[v - 1] : null;
    public static string? ProcessingOpType(int v) => v >= 1 && v <= ProcessingOpTypes.Length ? ProcessingOpTypes[v - 1] : null;

    /// <summary>DSTORAGE_REQUEST_SOURCE_TYPE (dstorage.h).</summary>
    public static string? SourceType(long v) => v switch { 0 => "File", 1 => "Memory", _ => null };

    /// <summary>DSTORAGE_REQUEST_DESTINATION_TYPE (dstorage.h).</summary>
    public static string? DestinationType(long v) => v switch
    {
        0 => "Memory", 1 => "Buffer", 2 => "TextureRegion", 3 => "MultipleSubresources", 4 => "Tiles", 5 => "MultipleSubresourcesRange", _ => null,
    };

    /// <summary>DSTORAGE_COMPRESSION_FORMAT (dstorage.h); values from 128 are custom formats.</summary>
    public static string? CompressionFormat(long v) => v switch { 0 => "None", 1 => "GDeflate", >= 128 and <= 255 => "Custom" + v.ToString(CultureInfo.InvariantCulture), _ => null };

    /// <summary>DSTORAGE_PRIORITY (dstorage.h).</summary>
    public static string? Priority(long v) => v switch { -1 => "Low", 0 => "Normal", 1 => "High", 2 => "Realtime", _ => null };

    public static string HResult(int v) => "0x" + ((uint)v).ToString("X8", CultureInfo.InvariantCulture);

    public static long InstanceId(long rangeRowId, int index) => rangeRowId * MaxRange + index;

    private static ulong U64(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadUInt64LittleEndian(r.Slice(o, 8));
    private static long I64(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadInt64LittleEndian(r.Slice(o, 8));
    private static uint U32(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(o, 4));
    private static int I32(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadInt32LittleEndian(r.Slice(o, 4));

    private static bool Undecoded(ReadOnlySpan<byte> r, IEnumerable<(int Offset, int Width)> known)
    {
        var mask = new bool[r.Length];
        foreach (var (o, w) in known) for (int i = o; i < o + w && i < mask.Length; i++) mask[i] = true;
        for (int i = 0; i < r.Length; i++) if (!mask[i] && r[i] != 0) return true;
        return false;
    }

    /// <summary>One queue-side operation. Returns its timestamp for windowing and the JSON record.</summary>
    public static (long Timestamp, JsonObject Json) QueueOp(ReadOnlySpan<byte> r, long instanceId, long queueId)
    {
        int type = r[96];
        long ptid = (long)U64(r, 8);
        long ts = I64(r, 16);
        var o = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["queueId"] = queueId,
            ["type"] = QueueOpType(type),
            ["typeValue"] = type,
            ["timestampNs"] = ts,
            ["procThreadId"] = ptid,
            ["pid"] = TimingTrack.Pid(ptid),
            ["tid"] = TimingTrack.Tid(ptid),
        };
        var known = new List<(int, int)> { (8, 8), (16, 8), (96, 1) };
        switch (type)
        {
            case 1: // EnqueueRequest
                o["requestId"] = (long)U64(r, 24);
                o["fileId"] = (long)U64(r, 32);
                o["offset"] = (long)U64(r, 40);
                o["sourceSize"] = U32(r, 80);
                o["uncompressedSize"] = U32(r, 84);
                o["sourceType"] = SourceType(r[92]);
                o["destinationType"] = DestinationType(r[93]);
                o["compressionFormat"] = CompressionFormat(r[94]);
                known.AddRange(new[] { (24, 8), (32, 8), (40, 8), (80, 4), (84, 4), (92, 1), (93, 1), (94, 1) });
                break;
            case 2: // EnqueueBatch
                o["fenceHandle"] = TimingTrack.Hex((long)U64(r, 24));
                o["fenceValue"] = (long)U64(r, 32);
                o["numRequests"] = (long)U64(r, 40);
                known.AddRange(new[] { (24, 8), (32, 8), (40, 8) });
                break;
            case 3: // EnqueueStatus
            case 7: // StatusCompleted
                o["statusArrayHandle"] = TimingTrack.Hex((long)U64(r, 24));
                o["statusIndex"] = U32(r, 32);
                known.AddRange(new[] { (24, 8), (32, 4) });
                if (type == 7)
                {
                    o["hresult"] = HResult(I32(r, 36));
                    known.Add((36, 4));
                }
                break;
            case 4: // EnqueueSignal
            case 8: // SignalCompleted
                o["fenceHandle"] = TimingTrack.Hex((long)U64(r, 24));
                o["fenceValue"] = (long)U64(r, 32);
                known.AddRange(new[] { (24, 8), (32, 8) });
                break;
            case 5: // EnqueueSetEvent
            case 9: // SetEventCompleted
                o["eventHandle"] = TimingTrack.Hex((long)U64(r, 24));
                known.Add((24, 8));
                break;
        }
        o["undecodedBytes"] = Undecoded(r, known);
        return (ts, o);
    }

    /// <summary>One processing-side operation (a request's stage on DirectStorage's worker thread).</summary>
    public static (long Begin, JsonObject Json) ProcessingOp(ReadOnlySpan<byte> r, long instanceId, long queueId)
    {
        int type = r[58];
        long ptid = (long)U64(r, 8);
        long b = I64(r, 16), e = I64(r, 24);
        var o = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["queueId"] = queueId,
            ["requestId"] = (long)U64(r, 0),
            ["type"] = ProcessingOpType(type),
            ["typeValue"] = type,
            ["beginNs"] = b,
            ["endNs"] = e,
            ["durationNs"] = e - b,
            ["procThreadId"] = ptid,
            ["pid"] = TimingTrack.Pid(ptid),
            ["tid"] = TimingTrack.Tid(ptid),
        };
        var known = new List<(int, int)> { (0, 8), (8, 8), (16, 8), (24, 8), (58, 1) };
        switch (type)
        {
            case 2: // RequestCompleted
                o["hresult"] = HResult(I32(r, 32));
                known.Add((32, 4));
                break;
            case 3: // FileIO
            case 4: // CpuDecompress
            case 5: // GpuUpload
            case 6: // GpuDecompress
            case 7: // GpuCopy
                if (type == 3)
                {
                    o["fileId"] = (long)U64(r, 32);
                    o["offset"] = (long)U64(r, 40);
                    known.AddRange(new[] { (32, 8), (40, 8) });
                }
                o["sourceSize"] = U32(r, 48);
                o["uncompressedSize"] = U32(r, 52);
                o["compressionFormat"] = CompressionFormat(r[56]);
                o["destinationType"] = DestinationType(r[57]);
                known.AddRange(new[] { (48, 4), (52, 4), (56, 1), (57, 1) });
                break;
        }
        o["undecodedBytes"] = Undecoded(r, known);
        return (b, o);
    }
}
