using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Tools;

/// <summary>
/// Pareto item 1 (roadmap "Performance"): avoid re-hashing and re-copying multi-GB captures on
/// every call.
///
/// <b>Hash cache</b>: SHA-256 of a caller's file keyed by (full path, length, last-write UTC
/// ticks). A changed length or timestamp recomputes. Provenance says whether the hash was computed.
///
/// <b>Copy cache</b>: one pix-cli-owned copy per capture hash under
/// &lt;workspace&gt;/cache/captures/&lt;sha&gt;/. A run takes the copy's mutex for its whole duration
/// (exclusive use), checks the copy's (length, timestamp) against the seal written when the copy was
/// verified, and re-checks after the run: if PIX changed the copy (it may write to files it opens),
/// the copy is discarded and the next run makes a fresh one. The caller's file is never given to
/// PIX (rule 12); the copy is still run-local in the sense of rule 13 — only pix-cli and PIX touch it.
/// At most <see cref="MaxCachedCaptures"/> copies are kept (least recently used evicted).
/// </summary>
public static class CaptureCache
{
    public const int MaxCachedCaptures = 3;
    public const string DisableEnvironmentVariable = "PIX_CLI_NO_CAPTURE_CACHE";

    public static bool Enabled => Environment.GetEnvironmentVariable(DisableEnvironmentVariable) is not { Length: > 0 };

    // ---- hash cache ----

    public static string? LookupHash(string workspaceRoot, FileInfo file)
    {
        if (!Enabled) return null;
        string entry = HashEntryPath(workspaceRoot, file.FullName);
        try
        {
            if (!File.Exists(entry)) return null;
            var o = JsonNode.Parse(File.ReadAllText(entry))!.AsObject();
            return o["path"]?.GetValue<string>() == file.FullName
                && o["bytes"]?.GetValue<long>() == file.Length
                && o["lastWriteTicks"]?.GetValue<long>() == file.LastWriteTimeUtc.Ticks
                ? o["sha256"]?.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    public static void StoreHash(string workspaceRoot, FileInfo file, string sha256)
    {
        if (!Enabled) return;
        string entry = HashEntryPath(workspaceRoot, file.FullName);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
            var o = new JsonObject { ["path"] = file.FullName, ["bytes"] = file.Length, ["lastWriteTicks"] = file.LastWriteTimeUtc.Ticks, ["sha256"] = sha256 };
            WriteAtomic(entry, o.ToJsonString());
        }
        catch (IOException) { }
    }

    private static string HashEntryPath(string root, string fullPath)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()))).ToLowerInvariant()[..32];
        return Path.Combine(root, "cache", "hashes", key + ".json");
    }

    // ---- copy cache ----

    /// <summary>A cached copy held exclusively by this run until disposed.</summary>
    public sealed class Lease : IDisposable
    {
        private Mutex? mutex;
        private readonly string sealPath;
        public string CopyPath { get; }
        public string Origin { get; }
        public long WaitMs { get; }
        public string? AfterRun { get; private set; }

        internal Lease(Mutex mutex, string copyPath, string sealPath, string origin, long waitMs)
        {
            this.mutex = mutex;
            CopyPath = copyPath;
            this.sealPath = sealPath;
            Origin = origin;
            WaitMs = waitMs;
        }

        public void Dispose()
        {
            if (mutex == null) return;
            try
            {
                var f = new FileInfo(CopyPath);
                if (!IsSealed(f, sealPath))
                {
                    AfterRun = "modified: discarded";
                    TryDelete(CopyPath);
                    TryDelete(sealPath);
                }
                else
                {
                    AfterRun = "unchanged";
                    Touch(sealPath);
                }
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
                mutex.Dispose();
                mutex = null;
            }
        }
    }

    /// <summary>Returns an exclusive lease on a verified copy of the capture, making the copy if needed.</summary>
    public static Lease Acquire(string workspaceRoot, string originalPath, string sha256, long bytes, TimeSpan timeout)
    {
        string dir = Path.Combine(workspaceRoot, "cache", "captures", sha256);
        string copy = Path.Combine(dir, "capture" + Path.GetExtension(originalPath));
        string seal = Path.Combine(dir, "seal.json");
        var m = OpenMutex(EntryMutexName(dir));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool owned;
        try { owned = m.WaitOne(timeout); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            m.Dispose();
            throw new PixCliException(ErrorCodes.ReplayBusy, $"Another pix-cli run held this capture's cached copy for {timeout.TotalSeconds:0}s.",
                PixCliException.RecoveryAction("retry_later", "Retry when the other run finishes, or set " + DisableEnvironmentVariable + "=1."));
        }
        long waitMs = sw.ElapsedMilliseconds;
        try
        {
            string origin;
            if (File.Exists(copy) && IsSealed(new FileInfo(copy), seal) && new FileInfo(copy).Length == bytes)
            {
                origin = "cache hit (sealed copy, unchanged since verification)";
                Touch(seal);
            }
            else
            {
                Directory.CreateDirectory(dir);
                TryDelete(copy);
                string partial = copy + ".partial";
                File.Copy(originalPath, partial, overwrite: true);
                string h;
                using (var s = File.OpenRead(partial)) h = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
                if (h != sha256)
                {
                    TryDelete(partial);
                    throw new PixCliException(ErrorCodes.Internal, "Cached capture copy does not match the original hash.");
                }
                File.Move(partial, copy);
                var f = new FileInfo(copy);
                WriteAtomic(seal, new JsonObject { ["sha256"] = sha256, ["bytes"] = f.Length, ["lastWriteTicks"] = f.LastWriteTimeUtc.Ticks }.ToJsonString());
                origin = "copied and verified (cache miss)";
                Evict(Path.Combine(workspaceRoot, "cache", "captures"), keep: sha256);
            }
            return new Lease(m, copy, seal, origin, waitMs);
        }
        catch
        {
            try { m.ReleaseMutex(); } catch (ApplicationException) { }
            m.Dispose();
            throw;
        }
    }

    private static bool IsSealed(FileInfo f, string sealPath)
    {
        try
        {
            if (!f.Exists || !File.Exists(sealPath)) return false;
            var o = JsonNode.Parse(File.ReadAllText(sealPath))!.AsObject();
            f.Refresh();
            return o["bytes"]?.GetValue<long>() == f.Length && o["lastWriteTicks"]?.GetValue<long>() == f.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>LRU by seal access time; entries held by another run (mutex taken) are skipped.</summary>
    private static void Evict(string capturesRoot, string keep)
    {
        if (!Directory.Exists(capturesRoot)) return;
        var entries = new DirectoryInfo(capturesRoot).GetDirectories()
            .Where(d => d.Name != keep)
            .OrderByDescending(d => File.Exists(Path.Combine(d.FullName, "seal.json")) ? File.GetLastWriteTimeUtc(Path.Combine(d.FullName, "seal.json")) : DateTime.MinValue)
            .Skip(MaxCachedCaptures - 1);
        foreach (var d in entries)
        {
            using var m = OpenMutex(EntryMutexName(d.FullName));
            bool owned;
            try { owned = m.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) continue;
            try { d.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            finally { try { m.ReleaseMutex(); } catch (ApplicationException) { } }
        }
    }

    /// <summary>One lock per cache entry (workspace + capture hash), so separate workspaces never contend.</summary>
    private static string EntryMutexName(string entryDir) =>
        "pix-cli-capture-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(entryDir).ToUpperInvariant()))).ToLowerInvariant()[..32];

    private static Mutex OpenMutex(string name)
    {
        try { return new Mutex(false, @"Global\" + name); }
        catch (UnauthorizedAccessException) { return new Mutex(false, @"Local\" + name); }
    }

    private static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}
