using System.Diagnostics.Eventing.Reader;
using System.Text.Json.Nodes;

namespace PixCli.Tools;

/// <summary>
/// GPU driver error events in the System event log during a replay window (read only). On the
/// RTX 5080 / driver 32.0.16.1742 machine, every replay that failed with DXGI_ERROR_DEVICE_HUNG or
/// lost its GPU plugin ("unsupported by Perfworks") overlapped a burst of nvlddmkm event 153
/// ("Error occurred on GPUID: 100"), with no other PIX process alive; one PIX API counter read that
/// overlapped a burst returned ok with wrong values (CS Invocations 0 at the fixture's Dispatch).
/// Bursts also occur during replays that complete correctly, so a burst is evidence attached to a
/// result, not a verdict. Providers: nvlddmkm (NVIDIA kernel driver), Display (4101: TDR
/// recovery), amdkmdag / igfx kernel drivers, and dxgkrnl.
/// </summary>
public static class GpuDriverEvents
{
    private static readonly string[] Providers = { "nvlddmkm", "Display", "amdkmdag", "amdkmdap", "igfx", "igfxn", "Microsoft-Windows-DxgKrnl" };

    /// <summary>Events in [from - slack, to + slack] (UTC); state "none_logged", "present" or "unavailable" (log not readable).</summary>
    public static JsonObject Query(DateTime fromUtc, DateTime toUtc, int max = 32)
    {
        var slack = TimeSpan.FromSeconds(2);
        string from = (fromUtc - slack).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), to = (toUtc + slack).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string providers = string.Join(" or ", Providers.Select(p => $"@Name='{p}'"));
        string xpath = $"*[System[Provider[{providers}] and (Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime>='{from}' and @SystemTime<='{to}']]]";
        var window = new JsonObject { ["fromUtc"] = from, ["toUtc"] = to };
        try
        {
            var list = new JsonArray();
            int total = 0;
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath));
            for (EventRecord? e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
            {
                using (e)
                {
                    total++;
                    if (list.Count >= max) continue;
                    list.Add(new JsonObject
                    {
                        ["timeUtc"] = e.TimeCreated?.ToUniversalTime().ToString("O"),
                        ["provider"] = e.ProviderName,
                        ["id"] = e.Id,
                        ["level"] = e.Level,
                        ["data"] = new JsonArray(e.Properties.Select(p => (JsonNode?)JsonValue.Create(p.Value?.ToString())).ToArray()),
                    });
                }
            }
            return new JsonObject { ["state"] = total == 0 ? "none_logged" : "present", ["window"] = window, ["total"] = total, ["events"] = list, ["truncated"] = total > list.Count };
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return new JsonObject { ["state"] = "unavailable", ["window"] = window, ["error"] = ex.GetType().Name + ": " + ex.Message };
        }
    }

    public static bool Any(JsonObject evidence) => evidence["state"]?.GetValue<string>() == "present";

    /// <summary>The device-removal reason PIX logged ("device has been removed. (0x-7785fffa: ...)", signed hex), as DXGI name + HRESULT.</summary>
    public static JsonObject? RemovalReason(string log)
    {
        foreach (var line in log.Split('\n'))
        {
            int i = line.IndexOf("device has been removed", StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"\(0x(-?)([0-9a-fA-F]+)");
            uint? hr = null;
            if (m.Success && uint.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out uint raw))
                hr = m.Groups[1].Value == "-" ? unchecked((uint)-(int)raw) : raw;
            return new JsonObject
            {
                ["hresult"] = hr is uint h ? $"0x{h:X8}" : null,
                ["name"] = hr switch
                {
                    0x887A0005 => "DXGI_ERROR_DEVICE_REMOVED",
                    0x887A0006 => "DXGI_ERROR_DEVICE_HUNG",
                    0x887A0007 => "DXGI_ERROR_DEVICE_RESET",
                    0x887A0020 => "DXGI_ERROR_DRIVER_INTERNAL_ERROR",
                    _ => null,
                },
                ["logLine"] = line.Trim(),
            };
        }
        return null;
    }

    /// <summary>pixtool log lines saying PIX disabled its GPU plugin (its counters then vanish from the event list).</summary>
    public static List<string> PluginFailures(string log) => log.Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Contains("GPU Plugin initialization failed", StringComparison.OrdinalIgnoreCase) || l.Contains("GPU plugin disabled", StringComparison.OrdinalIgnoreCase))
        .Take(10).ToList();
}
