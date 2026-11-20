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
    DxDump,           // 'mDpG' tag: D3D12 DirectX dump (.dxdmp), e.g. a WER D3DDeviceErrorDxDmp
    Unknown,
}

/// <summary>Identity of one capture file: the CaptureKey every fact carries.</summary>
public sealed class CaptureFile
{
    private static readonly byte[] GpuCaptureTag = "GFXA"u8.ToArray();
    // Empirical (2026-11-20): the WER/runtime DX dump fixture starts with "mDpG" + uint32 version 1.
    private static readonly byte[] DxDumpTag = "mDpG"u8.ToArray();
    private static readonly byte[] SqliteHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");
    private const uint LegacyTimingTag = 0x14129209;
    private const uint ZipTag = 0x04034B50;

    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required string Sha256 { get; init; }
    public required CaptureKind Kind { get; init; }
    public required DateTime LastWriteUtc { get; init; }

    /// <summary>GPU captures only: empirical header layout (not documented by PIX).</summary>
    public GpuContainer? Container { get; init; }

    public JsonObject ToKey() => new()
    {
        ["path"] = Path,
        ["bytes"] = Bytes,
        ["sha256"] = Sha256,
        ["sha256Source"] = Sha256Source,
        ["kind"] = KindName(Kind),
        ["gpuContainer"] = Container?.ToJson(),
    };

    public static string KindName(CaptureKind kind) => kind switch
    {
        CaptureKind.GpuCapture => "gpu-capture",
        CaptureKind.SqliteCapture => "sqlite-capture",
        CaptureKind.LegacyTimingCapture => "legacy-timing-capture",
        CaptureKind.Zip => "zip",
        CaptureKind.DxDump => "dx-dump",
        _ => "unknown",
    };

    /// <summary>How <see cref="Sha256"/> was obtained: "computed" or "cached (path, length, last-write time unchanged)".</summary>
    public string Sha256Source { get; init; } = "computed";

    public static CaptureFile Identify(string path) => Identify(path, null);

    /// <param name="workspaceRoot">When given, reuses a cached hash for an unchanged (path, length, timestamp).</param>
    public static CaptureFile Identify(string path, string? workspaceRoot)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new PixCliException(ErrorCodes.CaptureNotFound, $"Capture file not found: {full}",
                PixCliException.RecoveryAction("fix_capture_path", "Pass an existing .wpix path with --capture."));
        }
        var info = new FileInfo(full);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[GpuContainer.HeaderBytes];
        int read = stream.Read(head, 0, head.Length);
        stream.Position = 0;
        string? cached = workspaceRoot != null ? PixCli.Tools.CaptureCache.LookupHash(workspaceRoot, info) : null;
        string sha = cached ?? Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (cached == null && workspaceRoot != null) PixCli.Tools.CaptureCache.StoreHash(workspaceRoot, info, sha);
        var kind = Classify(head.AsSpan(0, read));
        return new CaptureFile
        {
            Path = full,
            Bytes = info.Length,
            Sha256 = sha,
            Sha256Source = cached != null ? "cached (path, length, last-write time unchanged)" : "computed",
            Kind = kind,
            LastWriteUtc = info.LastWriteTimeUtc,
            Container = kind == CaptureKind.GpuCapture ? GpuContainer.Read(head.AsSpan(0, read)) : null,
        };
    }

    internal static CaptureKind Classify(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[..4].SequenceEqual(GpuCaptureTag)) return CaptureKind.GpuCapture;
        if (head.Length >= 16 && head[..16].SequenceEqual(SqliteHeader)) return CaptureKind.SqliteCapture;
        if (head.Length >= 4 && head[..4].SequenceEqual(DxDumpTag)) return CaptureKind.DxDump;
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
            PixCliException.RecoveryAction("use_matching_operation", "Run `pix-cli capture.info --capture <path>` to see the kind, then use gpu.*, timing.* or dump.* accordingly."));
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

/// <summary>
/// Empirical GPU capture header layout. Observed (2026-11-19):
/// <list type="bullet">
/// <item><c>GFXA</c>@0, <c>GFXB</c>@8, uint32@68 = 2: written by PIX 2505.30.</item>
/// <item>Same layout, uint32@68 = 3: the user's game captures (written by a build between 2505.30 and 2610.28).</item>
/// <item><c>GFXA</c>@0, <c>GFXB</c>@8, <c>GFXC</c>@20: written by PIX 2610.28.</item>
/// </list>
/// PIX 2610.28 refuses both GFXB-only variants with E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE
/// and opens them after <c>pixtool upgrade-gpu-capture</c>; 2505.30 opens only the first.
/// </summary>
public sealed record GpuContainer(string Layout, uint? LegacyFormatField)
{
    public const int HeaderBytes = 72;

    /// <summary>What the admitted 2610.28 host was observed to do with this layout.</summary>
    public string ObservedOnPix2610_28 => Layout switch
    {
        "GFXA/GFXB/GFXC" => "opens",
        "GFXA/GFXB" => "needs_migration",
        _ => "unknown",
    };

    public JsonObject ToJson() => new()
    {
        ["layout"] = Layout,
        ["legacyFormatField"] = LegacyFormatField,
        ["observedOnPix2610_28"] = ObservedOnPix2610_28,
        ["basis"] = "empirical header layout; not a documented PIX format version",
    };

    public static GpuContainer Read(ReadOnlySpan<byte> head)
    {
        bool b = head.Length >= 12 && head[8..12].SequenceEqual("GFXB"u8);
        bool c = head.Length >= 24 && head[20..24].SequenceEqual("GFXC"u8);
        if (b && c) return new GpuContainer("GFXA/GFXB/GFXC", null);
        if (b) return new GpuContainer("GFXA/GFXB", head.Length >= 72 ? BitConverter.ToUInt32(head[68..72]) : null);
        return new GpuContainer("GFXA/unknown", null);
    }
}
