using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;

namespace PixCli.Captures;

/// <summary>
/// The CSV PIX's playback engine writes for perform-single-playback --time-cpu (observed 2610.28):
/// <c>MethodID,Time 0,...,Time N-1,Min,Max,Mean,Median</c>, one row per D3D12 method id
/// (e.g. ID3D12GraphicsCommandList_DrawInstanced, or RecreateD3D12Resources). Fails closed on any other shape.
/// </summary>
public static partial class MethodTimesCsv
{
    public sealed record Row(int Index, string Method, IReadOnlyList<double> Times, double Min, double Max, double Mean, double Median)
    {
        public JsonObject ToJson()
        {
            int sep = Method.IndexOf('_');
            return new JsonObject
            {
                ["index"] = Index,
                ["method"] = Method,
                ["interface"] = sep > 0 ? Method[..sep] : null,
                ["api"] = sep > 0 ? Method[(sep + 1)..] : null,
                ["times"] = new JsonArray(Times.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                ["min"] = Min,
                ["max"] = Max,
                ["mean"] = Mean,
                ["median"] = Median,
            };
        }
    }

    public sealed record Table(int Playbacks, IReadOnlyList<Row> Rows);

    public static bool IsPixName(string fileName, string stem) =>
        fileName.StartsWith(stem + "_", StringComparison.Ordinal) && PixName().IsMatch(fileName[(stem.Length + 1)..]);

    public static Table Parse(string csv)
    {
        var lines = csv.Replace("\r", "", StringComparison.Ordinal).Split('\n').Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) throw Unparseable("empty file");
        var header = lines[0].Split(',');
        int n = header.Length - 5;
        bool ok = n >= 1 && header[0] == "MethodID"
                  && Enumerable.Range(0, n).All(i => header[1 + i] == "Time " + i.ToString(CultureInfo.InvariantCulture))
                  && header[^4..].SequenceEqual(new[] { "Min", "Max", "Mean", "Median" });
        if (!ok) throw Unparseable("unexpected header: " + lines[0]);

        var rows = new List<Row>();
        for (int li = 1; li < lines.Count; li++)
        {
            var f = lines[li].Split(',');
            if (f.Length != header.Length || f[0].Length == 0) throw Unparseable($"line {li + 1} has {f.Length} fields");
            var values = new double[f.Length - 1];
            for (int i = 1; i < f.Length; i++)
            {
                if (!double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i - 1]))
                    throw Unparseable($"line {li + 1} field {i + 1} is not a number: '{f[i]}'");
            }
            rows.Add(new Row(rows.Count, f[0], values[..n], values[n], values[n + 1], values[n + 2], values[n + 3]));
        }
        return new Table(n, rows);
    }

    private static PixCliException Unparseable(string why) =>
        new(ErrorCodes.PixtoolUnparseableOutput, "Unexpected CPU timing CSV shape (" + why + ").");

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}_MethodTimes\.csv$")]
    private static partial Regex PixName();
}
