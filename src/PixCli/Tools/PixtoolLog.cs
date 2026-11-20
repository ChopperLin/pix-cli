using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PixCli.Tools;

/// <summary>
/// pixtool's log file as entries ("  1.4: text", continuation lines folded into the entry).
/// Notable entries are the replay-relevant ones an Agent needs to see verbatim: replay errors,
/// device removal (PIX also forces it itself around recapture), warnings and failures.
/// HRESULTs that pixtool prints as signed hex ("0x-7785fff9") are normalised to 0x887A0007.
/// </summary>
public static partial class PixtoolLog
{
    public sealed record Entry(int Index, double? Seconds, string Text)
    {
        public string? HResult
        {
            get
            {
                var m = SignedHex().Match(Text);
                if (!m.Success) return null;
                uint magnitude = uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                return "0x" + unchecked((uint)-(long)magnitude).ToString("X8", CultureInfo.InvariantCulture);
            }
        }

        public JsonObject ToJson() => new()
        {
            ["index"] = Index,
            ["seconds"] = Seconds,
            ["text"] = Text,
            ["hresult"] = HResult,
        };
    }

    public static IReadOnlyList<Entry> Parse(string log)
    {
        var entries = new List<Entry>();
        double? seconds = null;
        var text = new System.Text.StringBuilder();
        bool open = false;
        void Flush()
        {
            if (open) entries.Add(new Entry(entries.Count, seconds, text.ToString().TrimEnd()));
            text.Clear();
            open = false;
        }
        foreach (var raw in log.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var m = EntryStart().Match(raw);
            if (m.Success)
            {
                Flush();
                seconds = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                text.Append(m.Groups[2].Value.Trim());
                open = true;
            }
            else if (open && raw.Trim().Length > 0)
            {
                text.Append(' ').Append(raw.Trim());
            }
        }
        Flush();
        return entries;
    }

    public static IReadOnlyList<Entry> Read(string path)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllText(path)) : Array.Empty<Entry>(); }
        catch (IOException) { return Array.Empty<Entry>(); }
    }

    public static bool IsNotable(Entry e) => Notable().IsMatch(e.Text);

    /// <summary>Notable entries capped at <paramref name="max"/>, with total and truncation.</summary>
    public static JsonObject NotableSummary(IReadOnlyList<Entry> entries, int max = 20)
    {
        var notable = entries.Where(IsNotable).ToList();
        return new JsonObject
        {
            ["total"] = notable.Count,
            ["returned"] = Math.Min(max, notable.Count),
            ["truncated"] = notable.Count > max,
            ["entries"] = new JsonArray(notable.Take(max).Select(e => (JsonNode)e.ToJson()).ToArray()),
        };
    }

    [GeneratedRegex(@"^\s*(\d+\.\d+): (.*)$")]
    private static partial Regex EntryStart();

    [GeneratedRegex(@"0x-([0-9a-fA-F]{1,8})\b")]
    private static partial Regex SignedHex();

    // "warning" alone is not notable: pixtool's step lines say "Getting title warnings".
    [GeneratedRegex(@"(^Replay:|device has been removed|Forcing device removal|\berror\b|\bfailed\b|\bfailure\b|\bE_[A-Z_]+\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Notable();
}
