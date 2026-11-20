using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace PixApiHost;

/// <summary>
/// Performance-data collection (timing, GPU counters, occupancy, high-frequency counters, Dr. PIX)
/// fails with PIX's own HRESULTs. Each collecting call goes through <see cref="Collect{T}"/> so the
/// failure becomes a distinct host error with the raw HRESULT, PIX's name for it and the analysis
/// report, instead of a generic api.call_failed.
/// </summary>
internal static class PerfGate
{
    /// <summary>
    /// E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS. Evidence (2026-11-19, PIX 2610.28): PIX's own
    /// error enum (Microsoft.PIX.Engine.TypeDefs PixErrorCode) gives this name the value -1967390602 =
    /// 0x8ABC0076; the same enum names every other code observed in this repo consistently with its
    /// observed meaning (0x8ABC000F old format, 0x8ABC0024 analysis not running, 0x8ABC006F incompatible device).
    /// </summary>
    public const uint MissingPerformanceLoggingPermissions = 0x8ABC0076;

    /// <summary>E_PIX_GPU_PLUGINS_NOT_SUPPORTED (PixErrorCode -1967390711).</summary>
    public const uint GpuPluginsNotSupported = 0x8ABC0009;

    /// <summary>PIX error names for HRESULTs observed by pix-cli (from PIX's PixErrorCode enum, 2610.28).</summary>
    private static readonly Dictionary<uint, string> Names = new()
    {
        [0x8ABC0009] = "E_PIX_GPU_PLUGINS_NOT_SUPPORTED",
        [0x8ABC000B] = "E_PIX_INVALID_FILE",
        [0x8ABC000F] = "E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE",
        [0x8ABC0024] = "E_PIX_ANALYSIS_NOT_RUNNING",
        [0x8ABC0031] = "E_PIX_FAIL_TO_LOAD_THE_PDB_FILE",
        [0x8ABC006F] = "E_PIX_INCOMPATIBLE_DEVICE",
        [0x8ABC0076] = "E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS",
        [0x80004001] = "E_NOTIMPL",
        [0x80004005] = "E_FAIL",
        [0x80070057] = "E_INVALIDARG",
    };

    public static string Hex(int hr) => $"0x{(uint)hr:X8}";

    public static string? Name(int hr) => Names.TryGetValue((uint)hr, out var n) ? n : null;

    public static JsonObject Error(Exception ex) => ex is COMException c
        ? new JsonObject { ["hresult"] = Hex(c.HResult), ["pixError"] = Name(c.HResult), ["message"] = c.Message }
        : new JsonObject { ["exception"] = ex.GetType().Name, ["message"] = ex.Message };

    /// <summary>Runs one collecting call; maps a COM failure to perf.permission_missing / perf.collection_failed.</summary>
    public static T Collect<T>(string step, Func<T> call, AnalysisSession session)
    {
        try { return call(); }
        catch (COMException ex)
        {
            var report = (JsonObject)session.Report.DeepClone();
            report["notifications"] = session.Sink.ToJson();
            var details = new JsonObject
            {
                ["step"] = step,
                ["hresult"] = Hex(ex.HResult),
                ["pixError"] = Name(ex.HResult),
                ["analysis"] = report,
            };
            if ((uint)ex.HResult == MissingPerformanceLoggingPermissions)
                throw new HostException("perf.permission_missing",
                    $"{step} failed with 0x8ABC0076 (E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS): PIX reports that this user may not collect performance data.", details);
            // Observed 2026-11-19: occupancy and high-frequency counter catalogs on the AMD iGPU adapter
            // (and with PIX_ANALYSIS_FLAG_DISABLE_GPU_PLUGINS) fail with this code.
            if ((uint)ex.HResult == GpuPluginsNotSupported)
                throw new HostException("feature.unsupported_by_adapter",
                    $"{step} failed with 0x8ABC0009 (E_PIX_GPU_PLUGINS_NOT_SUPPORTED): this data comes from a GPU vendor plugin, which is not available in this analysis (adapter without a PIX GPU plugin, or plugins disabled).", details);
            throw new HostException("perf.collection_failed", $"{step} failed ({Hex(ex.HResult)}{(Name(ex.HResult) is { } n ? " " + n : "")}): {ex.Message}", details);
        }
    }

    /// <summary>Catalog reads that must not abort the whole request: value or an error object.</summary>
    public static JsonNode? Try(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            return new JsonObject { ["error"] = Error(ex) };
        }
    }

    /// <summary>
    /// PIX_VALUE (Dr. PIX metrics): numeric values carry a PIX_FORMAT_SPECIFIER_TYPE (type bits
    /// 0x00FF0000, size bits 0xFF); the raw bits are always reported next to the decoded value.
    /// </summary>
    public static JsonObject NumericValue(ulong bits, uint format)
    {
        uint type = format & 0x00FF0000, size = format & 0xFF;
        JsonNode? value = (type, size) switch
        {
            (0x10000, 32) => (double)BitConverter.Int32BitsToSingle(unchecked((int)(uint)bits)),
            (0x10000, 64) => BitConverter.Int64BitsToDouble(unchecked((long)bits)),
            (0x10000, 16) => (double)BitConverter.UInt16BitsToHalf((ushort)bits),
            (0x20000, 8) => (sbyte)(byte)bits,
            (0x20000, 16) => (short)(ushort)bits,
            (0x20000, 32) => (int)(uint)bits,
            (0x20000, 64) => unchecked((long)bits),
            (0x30000 or 0x100000 or 0x200000, _) => size is > 0 and < 64 ? bits & ((1UL << (int)size) - 1) : bits,
            (0x40000, _) => bits != 0,
            _ => null,
        };
        string kind = type switch
        {
            0x10000 => "float", 0x20000 => "int", 0x30000 => "uint", 0x40000 => "bool", 0x100000 => "hex", 0x200000 => "binary",
            0 => "default", _ => "unknown",
        };
        if (value is JsonValue v && v.TryGetValue(out double d) && (double.IsNaN(d) || double.IsInfinity(d))) value = d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["kind"] = kind,
            ["sizeBits"] = size == 0 ? null : size,
            ["formatRaw"] = $"0x{format:X8}",
            ["bits"] = bits,
            ["value"] = value,
        };
    }

    /// <summary>Writes a CSV artifact next to the request (the caller's run directory).</summary>
    public static string? ArtifactPath(JsonObject request, string fileName)
    {
        string? dir = request["artifactDirectory"]?.GetValue<string>();
        if (dir == null) return null;
        if (!Path.IsPathFullyQualified(dir) || !Directory.Exists(dir)) throw new HostException("host.usage", "request.artifactDirectory must be an existing absolute directory.");
        return Path.Combine(dir, fileName);
    }
}
