using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Captures;

/// <summary>Capture container kinds, from the leading bytes (same tags PIX 2505.30 checks).</summary>
public enum CaptureKind
{
    GpuCapture,       // 'GFXA' tag, proprietary
    SqliteCapture,    // timing capture, instruction trace or GPU trace capture
    LegacyTimingCapture,
    Zip,
    Unknown,
}

/// <summary>Identity of one capture file: the CaptureKey every fact carries.</summary>
public sealed class CaptureFile
{
    private static readonly byte[] GpuCaptureTag = "GFXA"u8.ToArray();
    private static readonly byte[] SqliteHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");
    private const uint LegacyTimingTag = 0x14129209;
    private const uint ZipTag = 0x04034B50;

    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required string Sha256 { get; init; }
    public required CaptureKind Kind { get; init; }
    public required DateTime LastWriteUtc { get; init; }

    public JsonObject ToKey() => new()
    {
        ["path"] = Path,
        ["bytes"] = Bytes,
        ["sha256"] = Sha256,
        ["kind"] = KindName(Kind),
    };

    public static string KindName(CaptureKind kind) => kind switch
    {
        CaptureKind.GpuCapture => "gpu-capture",
        CaptureKind.SqliteCapture => "sqlite-capture",
        CaptureKind.LegacyTimingCapture => "legacy-timing-capture",
        CaptureKind.Zip => "zip",
        _ => "unknown",
    };

    public static CaptureFile Identify(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new PixCliException(ErrorCodes.CaptureNotFound, $"Capture file not found: {full}",
                PixCliException.RecoveryAction("fix_capture_path", "Pass an existing .wpix path with --capture."));
        }
        var info = new FileInfo(full);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[16];
        int read = stream.Read(head, 0, head.Length);
        stream.Position = 0;
        string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new CaptureFile
        {
            Path = full,
            Bytes = info.Length,
            Sha256 = sha,
            Kind = Classify(head.AsSpan(0, read)),
            LastWriteUtc = info.LastWriteTimeUtc,
        };
    }

    internal static CaptureKind Classify(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[..4].SequenceEqual(GpuCaptureTag)) return CaptureKind.GpuCapture;
        if (head.Length >= 16 && head[..16].SequenceEqual(SqliteHeader)) return CaptureKind.SqliteCapture;
        if (head.Length >= 4)
        {
            uint tag = BitConverter.ToUInt32(head[..4]);
            if (tag == LegacyTimingTag) return CaptureKind.LegacyTimingCapture;
            if (tag == ZipTag) return CaptureKind.Zip;
        }
        return CaptureKind.Unknown;
    }

    public void RequireKind(CaptureKind expected, string operation)
    {
        if (Kind == expected) return;
        throw new PixCliException(ErrorCodes.CaptureWrongKind,
            $"{operation} needs a {KindName(expected)}, but {Path} is a {KindName(Kind)}.",
            PixCliException.RecoveryAction("use_matching_operation", "Run `pix-cli capture.info --capture <path>` to see the kind, then use gpu.* or timing.* accordingly."));
    }

    /// <summary>
    /// Copies the capture into the run directory. PIX may treat an opened path as a temporary
    /// capture and delete or move it, so tools only ever see this copy. Verifies the copy's hash.
    /// </summary>
    public string CopyToRunDirectory(string runDirectory)
    {
        string dest = System.IO.Path.Combine(runDirectory, "capture" + System.IO.Path.GetExtension(Path));
        File.Copy(Path, dest, overwrite: false);
        string copyHash;
        using (var s = File.OpenRead(dest)) copyHash = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        if (copyHash != Sha256)
        {
            throw new PixCliException(ErrorCodes.Internal, "Run-local capture copy does not match the original hash.");
        }
        return dest;
    }

    /// <summary>Fails if the caller's capture changed while we worked.</summary>
    public void VerifyUnchanged()
    {
        var info = new FileInfo(Path);
        if (!info.Exists || info.Length != Bytes || info.LastWriteTimeUtc != LastWriteUtc)
        {
            throw new PixCliException(ErrorCodes.Internal, $"The caller's capture changed during the operation: {Path}");
        }
    }
}
