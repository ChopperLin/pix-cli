using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Captures;

/// <summary>
/// One event of a GPU queue, from pixtool's save-event-list CSV or the PIX API
/// (PIX_EVENT_INFO). Both were matched row for row on 2610.28 (fixture and game captures).
/// <see cref="CommandListId"/> exists only on the PIX API path.
/// </summary>
public sealed record GpuEvent(
    int Index,
    int Parent,
    string Name,
    long? GlobalId,
    int Depth,
    int ChildCount,
    IReadOnlyList<string> Path,
    IReadOnlyList<KeyValuePair<string, string>> Counters,
    long? CommandListId = null)
{
    public sealed record Raw(int Index, int Parent, string Name, long? GlobalId, List<KeyValuePair<string, string>> Counters, long? CommandListId = null);

    /// <summary>Derives depth, child count and marker path from (index, parent). Parents must precede children.</summary>
    public static IReadOnlyList<GpuEvent> BuildTree(IReadOnlyList<Raw> raw)
    {
        var depth = new int[raw.Count];
        var children = new int[raw.Count];
        var paths = new List<string>[raw.Count];
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].Index != i) throw new PixCliException(ErrorCodes.PixtoolUnparseableOutput, $"event {i} has index {raw[i].Index}; indices must be sequential.");
            int p = raw[i].Parent;
            if (p < -1 || p >= i) throw new PixCliException(ErrorCodes.PixtoolUnparseableOutput, $"event {i} parent {p} is not an earlier event.");
            depth[i] = p < 0 ? 0 : depth[p] + 1;
            paths[i] = p < 0 ? new List<string>() : new List<string>(paths[p]) { raw[p].Name };
            if (p >= 0) children[p]++;
        }
        return raw.Select((e, i) => new GpuEvent(e.Index, e.Parent, e.Name, e.GlobalId, depth[i], children[i], paths[i], e.Counters, e.CommandListId)).ToList();
    }

    public JsonObject ToJson(bool includePath = true)
    {
        var o = new JsonObject
        {
            ["index"] = Index,
            ["parent"] = Parent < 0 ? null : Parent,
            ["name"] = Name,
            ["globalId"] = GlobalId,
            ["depth"] = Depth,
            ["childCount"] = ChildCount,
        };
        if (CommandListId is long cl) o["commandListId"] = cl;
        if (includePath) o["path"] = string.Join(" / ", Path);
        if (Counters.Count > 0)
        {
            var c = new JsonObject();
            foreach (var kv in Counters) c[kv.Key] = CounterValue(kv.Value);
            o["counters"] = c;
        }
        return o;
    }

    /// <summary>Numbers stay numbers; empty means "no value for this event", never zero.</summary>
    private static JsonNode? CounterValue(string raw)
    {
        if (raw.Length == 0) return null;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        return raw;
    }
}

/// <summary>
/// Parser for pixtool's event list CSV (PIX 2505.30). Observed header:
/// "Queue ID, Parent, Name, Global ID[, counters...]". The first column is labelled "Queue ID"
/// but holds the zero-based event index that "Parent" refers to (-1 for roots). "Global ID" is
/// present only for GPU work items (dispatch, draw, clear, copy, barrier, signal, present).
/// </summary>
public static class EventListCsv
{
    private static readonly string[] FixedColumns = { "Queue ID", "Parent", "Name", "Global ID" };

    public static IReadOnlyList<GpuEvent> Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) throw Unparseable("event list CSV is empty");

        var header = SplitRow(lines[0]);
        for (int i = 0; i < FixedColumns.Length; i++)
        {
            if (i >= header.Count || header[i] != FixedColumns[i])
                throw Unparseable($"unexpected header column {i}: expected '{FixedColumns[i]}', got '{(i < header.Count ? header[i] : "<missing>")}'");
        }
        var counterNames = header.Skip(FixedColumns.Length).ToList();

        var raw = new List<GpuEvent.Raw>();
        for (int r = 1; r < lines.Count; r++)
        {
            var f = SplitRow(lines[r]);
            if (f.Count != header.Count) throw Unparseable($"row {r} has {f.Count} fields, header has {header.Count}");
            int index = ParseInt(f[0], r, "index");
            int parent = ParseInt(f[1], r, "parent");
            if (index != r - 1) throw Unparseable($"row {r} index {index} is not sequential");
            if (parent < -1 || parent >= index) throw Unparseable($"row {r} parent {parent} is not an earlier row");
            long? gid = f[3].Length == 0 ? null : long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out long g) ? g : throw Unparseable($"row {r} global id '{f[3]}'");
            var counters = counterNames.Select((n, i) => new KeyValuePair<string, string>(n, f[FixedColumns.Length + i])).ToList();
            raw.Add(new GpuEvent.Raw(index, parent, f[2], gid, counters));
        }
        return GpuEvent.BuildTree(raw);
    }

    private static int ParseInt(string s, int row, string what) =>
        int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : throw Unparseable($"row {row} {what} '{s}'");

    /// <summary>Splits one CSV row; fields are separated by commas, optionally quoted, trimmed.</summary>
    internal static List<string> SplitRow(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false, wasQuoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"' && sb.ToString().Trim().Length == 0) { sb.Clear(); quoted = true; wasQuoted = true; }
            else if (c == ',') { fields.Add(wasQuoted ? sb.ToString() : sb.ToString().Trim()); sb.Clear(); wasQuoted = false; }
            else sb.Append(c);
        }
        if (quoted) throw Unparseable("unterminated quoted field");
        fields.Add(wasQuoted ? sb.ToString() : sb.ToString().Trim());
        return fields;
    }

    private static PixCliException Unparseable(string why) =>
        new(ErrorCodes.PixtoolUnparseableOutput, "pixtool event list CSV could not be parsed: " + why,
            PixCliException.RecoveryAction("report_bug", "The pixtool output format differs from the admitted 2505.30 profile."));
}

/// <summary>Minimal PNG header validation for exported artifacts.</summary>
public static class PngInfo
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static JsonObject Validate(string path)
    {
        if (!File.Exists(path))
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Expected artifact was not written: {path}");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 45 || !bytes.AsSpan(0, 8).SequenceEqual(Signature) || Encoding.ASCII.GetString(bytes, 12, 4) != "IHDR"
            || !bytes.AsSpan(bytes.Length - 12).SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Artifact is not a valid PNG: {path}");
        int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        int height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        byte bitDepth = bytes[24];
        byte colorType = bytes[25];
        return new JsonObject
        {
            ["path"] = path,
            ["bytes"] = bytes.Length,
            ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
            ["width"] = width,
            ["height"] = height,
            ["bitDepth"] = bitDepth,
            ["colorType"] = colorType switch { 0 => "gray", 2 => "rgb", 3 => "palette", 4 => "gray-alpha", 6 => "rgba", _ => colorType.ToString(CultureInfo.InvariantCulture) },
        };
    }
}
