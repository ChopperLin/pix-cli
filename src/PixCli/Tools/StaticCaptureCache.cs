using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixCli.Tools;

/// <summary>Publish complete static documents atomically. Truncated and obsolete entries are cache misses.</summary>
internal static class StaticCaptureCache
{
    public static bool TryLoad(string path, Func<JsonObject, bool> valid, out JsonObject? data)
    {
        data = null;
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject cached && valid(cached))
            {
                data = cached;
                return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        catch (FormatException) { }
        catch (OverflowException) { }
        return false;
    }

    public static JsonObject Load(string path, Func<JsonObject, bool> valid, Func<JsonObject> fetch, out bool hit)
    {
        if (TryLoad(path, valid, out var cached))
        {
            hit = true;
            return cached!;
        }
        hit = false;
        var data = fetch();
        if (!valid(data)) throw new Contracts.PixCliException(Contracts.ErrorCodes.Internal, "Incomplete static document from the PIX API host.");
        Publish(path, data, valid);
        return data;
    }

    public static void Publish(string path, JsonObject data, Func<JsonObject, bool>? valid = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, data.ToJsonString());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another read-only CLI invocation may be reading or publishing the same cache entry concurrently.
            if (TryReadValid(path, valid)) return;
            throw;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool TryReadValid(string path, Func<JsonObject, bool>? valid)
    {
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing && (valid == null || valid(existing));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }
}
