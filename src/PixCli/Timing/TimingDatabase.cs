using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Timing;

/// <summary>
/// Read-only access to a PIX timing capture (a SQLite database) with PIX's own PixStorage.dll
/// extension loaded (entry point sqlite3_batchexpand_init). The extension provides the virtual
/// tables PixCpuExecution, PixCpuExecutionTimes, PixCpuMarker, PixGpuExecution and PixCounters,
/// which expand compressed blobs. Microsoft describes this path but does not support it as an API.
/// </summary>
public sealed class TimingDatabase : IDisposable
{
    public const string ExtensionEntryPoint = "sqlite3_batchexpand_init";

    /// <summary>CaptureFacts ids documented in the PIX blog, plus the observed tick rate.</summary>
    public static readonly IReadOnlyDictionary<long, string> KnownFacts = new Dictionary<long, string>
    {
        [1] = "captureStartTime",
        [2] = "captureFirstReliableTime",
        [3] = "captureLastEventTime",
        [4] = "targetProcessId",          // observed: equals the captured app's PID
        [12] = "ticksPerSecond",          // observed: 1000000000, i.e. timestamps are ns
        [24] = "captureStopTime",
    };

    private readonly SqliteConnection connection;

    public CaptureFile Capture { get; }

    private TimingDatabase(CaptureFile capture, SqliteConnection connection)
    {
        Capture = capture;
        this.connection = connection;
    }

    public static TimingDatabase Open(CaptureFile capture, PixInstallation install)
    {
        capture.RequireKind(CaptureKind.SqliteCapture, "timing.*");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = capture.Path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ToString());
        try
        {
            conn.Open();
            conn.EnableExtensions(true);
            conn.LoadExtension(Path.Combine(install.InstallDir, "PixStorage.dll"), ExtensionEntryPoint);
        }
        catch (SqliteException ex)
        {
            conn.Dispose();
            throw new PixCliException(ErrorCodes.TimingQueryFailed, "Could not open the timing capture with PIX's SQLite extension: " + ex.Message);
        }

        var db = new TimingDatabase(capture, conn);
        foreach (var table in new[] { "CaptureFacts", "PixEventInfo", "Strings", "Threads", "ApiCommandQueue", "PixCounterInfo" })
        {
            if (db.Scalar<long>("select count(*) from sqlite_master where type='table' and name=$n", ("$n", table)) == 0)
            {
                db.Dispose();
                throw new PixCliException(ErrorCodes.CaptureWrongKind,
                    $"{capture.Path} is SQLite but not a timing capture (table {table} is missing).",
                    PixCliException.RecoveryAction("check_capture_kind", "Instruction-trace and GPU-trace captures are not supported yet."));
            }
        }
        return db;
    }

    public T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(sql, parameters);
        object? v = cmd.ExecuteScalar();
        return v is null or DBNull ? default! : (T)Convert.ChangeType(v, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    public List<Dictionary<string, object?>> Rows(string sql, params (string Name, object? Value)[] parameters)
    {
        try
        {
            using var cmd = Command(sql, parameters);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Dictionary<string, object?>>();
            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
        catch (SqliteException ex)
        {
            throw new PixCliException(ErrorCodes.TimingQueryFailed, "Timing capture query failed: " + ex.Message,
                PixCliException.RecoveryAction("report_bug", "The timing capture schema differs from the admitted 2505.30 profile."));
        }
    }

    public Dictionary<long, long> Facts()
    {
        var facts = new Dictionary<long, long>();
        foreach (var r in Rows("select Id, Value from CaptureFacts"))
            facts[Convert.ToInt64(r["Id"], System.Globalization.CultureInfo.InvariantCulture)] = Convert.ToInt64(r["Value"], System.Globalization.CultureInfo.InvariantCulture);
        return facts;
    }

    /// <summary>The reliable range the PIX blog recommends: [captureFirstReliableTime, captureStopTime].</summary>
    public (long Begin, long End) ReliableRange()
    {
        var f = Facts();
        if (!f.TryGetValue(2, out long begin) || !f.TryGetValue(24, out long end))
            throw new PixCliException(ErrorCodes.TimingQueryFailed, "CaptureFacts lacks the reliable range (ids 2 and 24).");
        return (begin, end);
    }

    private SqliteCommand Command(string sql, (string Name, object? Value)[] parameters)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public void Dispose()
    {
        connection.Dispose();
        Capture.VerifyUnchanged();
    }

    public static JsonNode? ToJson(object? v) => v switch
    {
        null => null,
        long l => l,
        int i => i,
        double d => d,
        string s => s,
        byte[] b => $"<{b.Length} bytes>",
        _ => v.ToString(),
    };
}
