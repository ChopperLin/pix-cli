using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace PixCli.Captures;

/// <summary>Texel rectangle [X, X+W) × [Y, Y+H).</summary>
public readonly record struct TexelRegion(int X, int Y, int W, int H)
{
    public long Count => (long)W * H;
    public JsonObject ToJson() => new() { ["x"] = X, ["y"] = Y, ["width"] = W, ["height"] = H };
    public static TexelRegion Whole(TextureImage img) => new(0, 0, img.Width, img.Height);
}

/// <summary>A series reduced by the statistics: one channel, or a per-texel function of channels.</summary>
public sealed record TextureSeries(string Name, string Function, int[] Inputs)
{
    public static readonly string[] Functions = { "mean", "max", "min", "sum", "luma709" };

    public double Eval(TextureImage img, long texelBase)
    {
        if (Function == "channel") return img.Values[texelBase + Inputs[0]];
        double acc = Function switch { "max" => double.NegativeInfinity, "min" => double.PositiveInfinity, _ => 0 };
        for (int i = 0; i < Inputs.Length; i++)
        {
            double v = img.Values[texelBase + Inputs[i]];
            if (double.IsNaN(v)) return double.NaN;
            acc = Function switch
            {
                "max" => Math.Max(acc, v),
                "min" => Math.Min(acc, v),
                "luma709" => acc + LumaWeight(i) * v,
                _ => acc + v,
            };
        }
        return Function == "mean" ? acc / Inputs.Length : acc;
    }

    private static double LumaWeight(int i) => i switch { 0 => 0.2126, 1 => 0.7152, _ => 0.0722 };

    /// <summary>"mean(r,g,b)" style. luma709 needs exactly three inputs, taken as R, G, B.</summary>
    public static TextureSeries Parse(string spec, TextureImage img)
    {
        int open = spec.IndexOf('('), close = spec.LastIndexOf(')');
        if (open <= 0 || close != spec.Length - 1)
            throw new ArgumentException($"Derived series must look like mean(r,g,b); got '{spec}'.");
        string fn = spec[..open].Trim();
        if (!Functions.Contains(fn)) throw new ArgumentException($"Unknown function '{fn}' in '{spec}'; use one of {string.Join(", ", Functions)}.");
        var names = spec[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0) throw new ArgumentException($"'{spec}' names no channel.");
        if (fn == "luma709" && names.Length != 3) throw new ArgumentException("luma709 takes exactly three channels (R, G, B).");
        var inputs = names.Select(n => img.ChannelIndex(n) is int i and >= 0 ? i : throw new ArgumentException($"'{spec}': the texture has no channel '{n}' (channels: {string.Join(",", img.Channels.Select(c => c.Name))}).")).ToArray();
        return new TextureSeries($"{fn}({string.Join(",", names)})", fn, inputs);
    }

    public static TextureSeries Channel(TextureImage img, int c) => new(img.Channels[c].Name, "channel", new[] { c });
}

/// <summary>
/// Exact, deterministic reductions over a texel region. Every rule is fixed and documented here:
/// <list type="bullet">
/// <item>Texels are visited row-major (y, then x). Sums use Neumaier compensation in double.</item>
/// <item>min / max / mean / stddev (population) / percentiles cover finite values only; NaN, +Inf and
/// −Inf are counted separately and never become numbers.</item>
/// <item>Percentiles are nearest-rank: the value at rank ceil(p/100 · N) (at least 1) of the N finite
/// values sorted ascending.</item>
/// <item>zero: v == 0 (either sign). denormal: finite, non-zero, |v| below the source format's
/// smallest normal (float channels only; null otherwise).</item>
/// <item>above t: v &gt; t (+Inf counts, NaN never); below t: v &lt; t (−Inf counts).</item>
/// <item>Derived series (mean/max/min/sum/luma709 of channels) are NaN when any input is NaN.</item>
/// <item>Top-N: largest finite key first; ties by y, then x ascending.</item>
/// </list>
/// </summary>
public static class TextureStats
{
    public sealed record Options(
        double[] Percentiles,
        double[] Above,
        double[] Below,
        int Top,
        TextureSeries? TopBy,
        bool NonZeroTexelsOnly,
        int MaxNonFinite,
        double? ExcludeAtLeast = null);

    public static JsonObject Compute(TextureImage img, TexelRegion r, int[] channels, IReadOnlyList<TextureSeries> derived, Options o)
    {
        int n = img.ChannelCount;
        var series = channels.Select(c => TextureSeries.Channel(img, c)).Concat(derived).ToList();
        // Texel filter: "nonzero" keeps texels where at least one selected channel is not exactly zero (NaN counts as non-zero).
        // Value filter (--exclude-at-least t): drops texels where any selected channel is >= t (sentinels such as a
        // miss distance or a half-float clear of 65024); NaN never compares, so NaN texels stay.
        long texels = 0, allZero = 0, anyNan = 0, anyInf = 0, excluded = 0;
        var included = o.NonZeroTexelsOnly || o.ExcludeAtLeast != null ? new bool[r.Count] : null;
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                long b = ((long)y * img.Width + x) * n;
                bool zero = true, nan = false, inf = false, atLeast = false;
                foreach (int c in channels)
                {
                    double v = img.Values[b + c];
                    if (v != 0) zero = false;
                    if (double.IsNaN(v)) nan = true;
                    else if (double.IsInfinity(v)) inf = true;
                    if (o.ExcludeAtLeast is double t && v >= t) atLeast = true;
                }
                if (zero) allZero++;
                if (nan) anyNan++;
                if (inf) anyInf++;
                if (atLeast) excluded++;
                bool keep = (!o.NonZeroTexelsOnly || !zero) && !atLeast;
                if (included != null) included[(long)(y - r.Y) * r.W + (x - r.X)] = keep;
                if (keep) texels++;
            }

        var seriesJson = new JsonArray();
        foreach (var s in series) seriesJson.Add(Reduce(img, r, s, included, texels, o));

        var result = new JsonObject
        {
            ["region"] = r.ToJson(),
            ["texelsInRegion"] = r.Count,
            ["texelFilter"] = (o.NonZeroTexelsOnly ? "nonzero (at least one selected channel != 0)" : "all")
                + (o.ExcludeAtLeast is double ex ? $"; excluding texels with any selected channel >= {ex.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : ""),
            ["texels"] = texels,
            ["selectedChannels"] = new JsonArray(channels.Select(c => (JsonNode)JsonValue.Create(img.Channels[c].Name)!).ToArray()),
            ["texelCounts"] = new JsonObject
            {
                ["allSelectedChannelsZero"] = allZero,
                ["allSelectedChannelsZeroFraction"] = r.Count == 0 ? null : (double)allZero / r.Count,
                ["anyNaN"] = anyNan,
                ["anyInf"] = anyInf,
                ["excludedAtLeast"] = o.ExcludeAtLeast == null ? null : excluded,
                ["note"] = "Counted over the whole region, before the texel filter.",
            },
            ["series"] = seriesJson,
        };
        if (o.Top > 0)
        {
            var key = o.TopBy ?? series[0];
            result["top"] = Top(img, r, key, channels, included, o.Top);
        }
        if (o.MaxNonFinite > 0) result["nonFiniteTexels"] = NonFinite(img, r, channels, o.MaxNonFinite);
        return result;
    }

    private static JsonObject Reduce(TextureImage img, TexelRegion r, TextureSeries s, bool[]? included, long texels, Options o)
    {
        int n = img.ChannelCount;
        var finite = new double[texels];
        long nf = 0, nan = 0, pinf = 0, ninf = 0, zero = 0, denorm = 0;
        long[] above = new long[o.Above.Length], below = new long[o.Below.Length];
        double? minNormal = s.Function == "channel" ? TextureImage.MinNormal(img.Channels[s.Inputs[0]]) : null;
        bool denormApplies = minNormal != null;
        double sum = 0, comp = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
        (int X, int Y) minAt = (-1, -1), maxAt = (-1, -1);
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                if (included != null && !included[(long)(y - r.Y) * r.W + (x - r.X)]) continue;
                double v = s.Eval(img, ((long)y * img.Width + x) * n);
                for (int i = 0; i < above.Length; i++) if (v > o.Above[i]) above[i]++;
                for (int i = 0; i < below.Length; i++) if (v < o.Below[i]) below[i]++;
                if (double.IsNaN(v)) { nan++; continue; }
                if (double.IsPositiveInfinity(v)) { pinf++; continue; }
                if (double.IsNegativeInfinity(v)) { ninf++; continue; }
                if (v == 0) zero++;
                else if (denormApplies && Math.Abs(v) < minNormal!.Value) denorm++;
                finite[nf++] = v;
                double t = sum + v;
                comp += Math.Abs(sum) >= Math.Abs(v) ? (sum - t) + v : (v - t) + sum;
                sum = t;
                if (v < min) { min = v; minAt = (x, y); }
                if (v > max) { max = v; maxAt = (x, y); }
            }
        double total = sum + comp;
        double? mean = nf > 0 ? total / nf : null;
        double? std = null;
        if (nf > 0)
        {
            double ss = 0, c2 = 0;
            for (long i = 0; i < nf; i++)
            {
                double d = finite[i] - mean!.Value, sq = d * d, t = ss + sq;
                c2 += ss >= sq ? (ss - t) + sq : (sq - t) + ss;
                ss = t;
            }
            std = Math.Sqrt((ss + c2) / nf);
        }
        Array.Sort(finite, 0, (int)nf);
        var pct = new JsonArray();
        foreach (double p in o.Percentiles)
        {
            long rank = Math.Max(1, (long)Math.Ceiling(p / 100.0 * nf));
            pct.Add(new JsonObject { ["p"] = p, ["value"] = nf == 0 ? null : finite[Math.Min(rank, nf) - 1] });
        }
        return new JsonObject
        {
            ["name"] = s.Name,
            ["function"] = s.Function,
            ["count"] = texels,
            ["finite"] = nf,
            ["nan"] = nan,
            ["posInf"] = pinf,
            ["negInf"] = ninf,
            ["zero"] = zero,
            ["zeroFraction"] = texels == 0 ? null : (double)zero / texels,
            ["denormal"] = denormApplies ? denorm : null,
            ["min"] = nf > 0 ? min : null,
            ["minAt"] = nf > 0 ? new JsonObject { ["x"] = minAt.X, ["y"] = minAt.Y } : null,
            ["max"] = nf > 0 ? max : null,
            ["maxAt"] = nf > 0 ? new JsonObject { ["x"] = maxAt.X, ["y"] = maxAt.Y } : null,
            ["sum"] = nf > 0 ? total : null,
            ["mean"] = mean,
            ["stddev"] = std,
            ["percentiles"] = pct,
            ["above"] = new JsonArray(o.Above.Select((t, i) => (JsonNode)new JsonObject { ["threshold"] = t, ["count"] = above[i] }).ToArray()),
            ["below"] = new JsonArray(o.Below.Select((t, i) => (JsonNode)new JsonObject { ["threshold"] = t, ["count"] = below[i] }).ToArray()),
        };
    }

    private static JsonObject Top(TextureImage img, TexelRegion r, TextureSeries key, int[] channels, bool[]? included, int top)
    {
        int n = img.ChannelCount;
        // Bounded selection: keep the best `top` by (value desc, y asc, x asc); visiting order is row-major, so ties keep the earlier texel.
        var best = new List<(double V, int X, int Y)>(top + 1);
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                if (included != null && !included[(long)(y - r.Y) * r.W + (x - r.X)]) continue;
                double v = key.Eval(img, ((long)y * img.Width + x) * n);
                if (!double.IsFinite(v)) continue;
                if (best.Count == top && v <= best[^1].V) continue;
                int at = best.FindIndex(b => v > b.V);
                if (at < 0) at = best.Count;
                best.Insert(at, (v, x, y));
                if (best.Count > top) best.RemoveAt(best.Count - 1);
            }
        return new JsonObject
        {
            ["by"] = key.Name,
            ["order"] = "largest finite value first; ties by y, then x",
            ["texels"] = new JsonArray(best.Select(b => (JsonNode)Texel(img, b.X, b.Y, channels, key.Name, b.V)).ToArray()),
        };
    }

    private static JsonObject NonFinite(TextureImage img, TexelRegion r, int[] channels, int max)
    {
        int n = img.ChannelCount;
        var list = new JsonArray();
        long total = 0;
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                long b = ((long)y * img.Width + x) * n;
                if (channels.All(c => double.IsFinite(img.Values[b + c]))) continue;
                if (total++ < max) list.Add(Texel(img, x, y, channels, null, 0));
            }
        return new JsonObject { ["total"] = total, ["returned"] = list.Count, ["truncated"] = total > list.Count, ["order"] = "row-major", ["texels"] = list };
    }

    public static JsonObject Texel(TextureImage img, int x, int y, int[] channels, string? keyName, double key)
    {
        var o = new JsonObject { ["x"] = x, ["y"] = y };
        if (keyName != null) o["key"] = key;
        var values = new JsonObject();
        foreach (int c in channels) values[img.Channels[c].Name] = Num(img[x, y, c]);
        o["values"] = values;
        return o;
    }

    /// <summary>JSON has no NaN / Inf: those become the strings "NaN", "Infinity", "-Infinity".</summary>
    public static JsonNode? Num(double v) => double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture) switch
    {
        "∞" => "Infinity",
        "-∞" => "-Infinity",
        var s => s,
    });
}

/// <summary>
/// Display rendering of a texture region as an 8-bit RGB PNG with an explicit mapping, recorded in
/// the result and in the PNG's tEXt chunk. Never the raw values: those stay in the bytes artifact.
/// Pipeline per displayed channel: v · 2^exposure → transform (linear: (v − lo) / (hi − lo);
/// reinhard: max(v, 0) / (1 + max(v, 0))) → clamp [0, 1] → optional sRGB encode → round(· 255).
/// One channel uses a palette (turbo = Google Turbo, polynomial approximation; gray); two channels
/// show as (c0, c1, 0). Non-finite texels: NaN magenta (255,0,255), +Inf white, −Inf black; in RGB
/// modes a texel with any non-finite displayed channel takes that colour (NaN first).
/// </summary>
public static class TextureRender
{
    public sealed record Mapping(
        int[] Channels,
        string Transform,      // linear | reinhard
        double Lo,
        double Hi,
        string RangeSource,
        double Exposure,
        bool SrgbEncode,
        string Palette,        // turbo | gray (single channel only)
        int Scale);

    public static readonly byte[] NanColour = { 255, 0, 255 }, PosInfColour = { 255, 255, 255 }, NegInfColour = { 0, 0, 0 };

    /// <summary>Range over finite values of the displayed channels after exposure: auto = [min, max]; percentile = nearest-rank [p_lo, p_hi].</summary>
    public static (double Lo, double Hi) AutoRange(TextureImage img, TexelRegion r, int[] channels, double exposure, double? pLo, double? pHi)
    {
        double scale = Math.Pow(2, exposure);
        var vals = new List<double>();
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
                foreach (int c in channels)
                {
                    double v = img[x, y, c] * scale;
                    if (double.IsFinite(v)) vals.Add(v);
                }
        if (vals.Count == 0) return (0, 1);
        if (pLo == null) return (vals.Min(), vals.Max());
        vals.Sort();
        double At(double p) => vals[(int)Math.Min(vals.Count, Math.Max(1, (long)Math.Ceiling(p / 100.0 * vals.Count))) - 1];
        return (At(pLo.Value), At(pHi!.Value));
    }

    public static JsonObject Render(TextureImage img, TexelRegion r, Mapping m, string pngPath)
    {
        int ow = r.W * m.Scale, oh = r.H * m.Scale;
        var raw = new byte[(long)oh * (1 + ow * 3)];
        double scale = Math.Pow(2, m.Exposure), span = m.Hi - m.Lo;
        long nan = 0, pinf = 0, ninf = 0, clipLow = 0, clipHigh = 0;
        Span<byte> rgb = stackalloc byte[3];
        Span<double> t = stackalloc double[3];
        for (int y = 0; y < r.H; y++)
        {
            for (int x = 0; x < r.W; x++)
            {
                byte[]? special = null;
                int dc = m.Channels.Length;
                for (int i = 0; i < dc; i++)
                {
                    double v = img[r.X + x, r.Y + y, m.Channels[i]] * scale;
                    if (double.IsNaN(v)) { special = NanColour; break; }
                    if (double.IsPositiveInfinity(v)) { special ??= PosInfColour; continue; }
                    if (double.IsNegativeInfinity(v)) { special ??= NegInfColour; continue; }
                    double u = m.Transform == "reinhard" ? Math.Max(v, 0) / (1 + Math.Max(v, 0)) : span == 0 ? (v >= m.Hi ? 1 : 0) : (v - m.Lo) / span;
                    if (u < 0) { clipLow++; u = 0; }
                    else if (u > 1) { clipHigh++; u = 1; }
                    t[i] = u;
                }
                if (special != null)
                {
                    if (special == NanColour) nan++; else if (special == PosInfColour) pinf++; else ninf++;
                    special.CopyTo(rgb);
                }
                else if (dc == 1)
                {
                    if (m.Palette == "gray") rgb[0] = rgb[1] = rgb[2] = Byte(Encode(t[0], m.SrgbEncode));
                    else Turbo(t[0], rgb);
                }
                else
                {
                    for (int i = 0; i < 3; i++) rgb[i] = i < dc ? Byte(Encode(t[i], m.SrgbEncode)) : (byte)0;
                }
                for (int sy = 0; sy < m.Scale; sy++)
                {
                    long row = (long)(y * m.Scale + sy) * (1 + ow * 3) + 1;
                    for (int sx = 0; sx < m.Scale; sx++)
                    {
                        long d = row + (long)(x * m.Scale + sx) * 3;
                        raw[d] = rgb[0]; raw[d + 1] = rgb[1]; raw[d + 2] = rgb[2];
                    }
                }
            }
        }
        var description = Describe(img, r, m);
        WritePng(pngPath, ow, oh, raw, new Dictionary<string, string>
        {
            ["Software"] = "pix-cli",
            ["Description"] = description.ToJsonString(),
        });
        description["texelsShown"] = r.Count;
        description["nonFiniteTexels"] = new JsonObject { ["nan"] = nan, ["posInf"] = pinf, ["negInf"] = ninf };
        description["clippedChannelValues"] = new JsonObject { ["belowRange"] = clipLow, ["aboveRange"] = clipHigh };
        return description;
    }

    public static JsonObject Describe(TextureImage img, TexelRegion r, Mapping m) => new()
    {
        ["kind"] = "display rendering, not the raw values",
        ["sourceFormat"] = img.Format,
        ["domain"] = img.Domain,
        ["region"] = r.ToJson(),
        ["scale"] = m.Scale,
        ["channels"] = new JsonArray(m.Channels.Select(c => (JsonNode)JsonValue.Create(img.Channels[c].Name)!).ToArray()),
        ["output"] = m.Channels.Length == 1 ? $"palette {m.Palette}" : m.Channels.Length == 2 ? "rgb = (c0, c1, 0)" : "rgb = (c0, c1, c2)",
        ["exposure"] = m.Exposure,
        ["transform"] = m.Transform,
        ["range"] = m.Transform == "linear" ? new JsonObject { ["lo"] = m.Lo, ["hi"] = m.Hi, ["source"] = m.RangeSource } : null,
        ["formula"] = (m.Transform == "linear" ? "u = clamp((v * 2^exposure - lo) / (hi - lo), 0, 1)" : "u = clamp(max(v * 2^exposure, 0) / (1 + max(v * 2^exposure, 0)), 0, 1)")
            + (m.Channels.Length == 1 && m.Palette == "turbo" ? "; colour = turbo(u)" : m.SrgbEncode ? "; byte = round(255 * srgbEncode(u))" : "; byte = round(255 * u)"),
        ["srgbEncode"] = m.Channels.Length == 1 && m.Palette == "turbo" ? null : m.SrgbEncode,
        ["alpha"] = "not displayed (PNG is opaque RGB)",
        ["specialColours"] = new JsonObject { ["nan"] = "#FF00FF", ["posInf"] = "#FFFFFF", ["negInf"] = "#000000", ["note"] = "Distinct from the palette only in single-channel turbo mode." },
    };

    private static double Encode(double u, bool srgb) => !srgb ? u : u <= 0.0031308 ? 12.92 * u : 1.055 * Math.Pow(u, 1 / 2.4) - 0.055;

    private static byte Byte(double u) => (byte)Math.Round(Math.Clamp(u, 0, 1) * 255, MidpointRounding.AwayFromZero);

    /// <summary>Turbo colour map, polynomial approximation (Anton Mikhailov, Google, 2019; Apache-2.0).</summary>
    public static void Turbo(double x, Span<byte> rgb)
    {
        x = Math.Clamp(x, 0, 1);
        double x2 = x * x, x3 = x2 * x, x4 = x3 * x, x5 = x4 * x;
        double r = 0.13572138 + 4.61539260 * x - 42.66032258 * x2 + 132.13108234 * x3 - 152.94239396 * x4 + 59.28637943 * x5;
        double g = 0.09140261 + 2.19418839 * x + 4.84296658 * x2 - 14.18503333 * x3 + 4.27729857 * x4 + 2.82956604 * x5;
        double b = 0.10667330 + 12.64194608 * x - 60.58204836 * x2 + 110.36276771 * x3 - 89.90310912 * x4 + 27.34824973 * x5;
        rgb[0] = Byte(r); rgb[1] = Byte(g); rgb[2] = Byte(b);
    }

    /// <summary>8-bit RGB PNG (colour type 2, filter none) with tEXt chunks.</summary>
    public static void WritePng(string path, int width, int height, byte[] filteredRows, IReadOnlyDictionary<string, string> text)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; ihdr[9] = 2;
        Chunk(fs, "IHDR", ihdr);
        foreach (var (k, v) in text)
        {
            // tEXt is Latin-1; keep it ASCII.
            var body = Encoding.Latin1.GetBytes(k + "\0" + new string(v.Select(ch => ch < 128 ? ch : '?').ToArray()));
            Chunk(fs, "tEXt", body);
        }
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(filteredRows);
            Chunk(fs, "IDAT", ms.ToArray());
        }
        Chunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void Chunk(Stream s, string type, byte[] body)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(body);
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, Crc32(typeBytes, body));
        s.Write(c);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFF;
        foreach (var x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }
}

/// <summary>
/// Texel-by-texel comparison of two decoded subresources of identical size and format. Rules:
/// a channel differs when |a − b| &gt; max(tolerance, relTolerance · max(|a|, |b|)), or exactly one
/// side is NaN, or the two sides are unequal infinities / an infinity against a finite value.
/// NaN against NaN is equal (counted as bothNaN). Difference statistics (max / mean / RMSE /
/// nearest-rank percentiles of |a − b|; relative |a − b| / max(|a|, |b|), 0 when both are 0) cover
/// pairs where both values are finite. A texel differs when any compared channel differs. Regions
/// are 8-connected components of differing texels, labelled in row-major order; listed largest
/// first (ties by first texel, row-major).
/// </summary>
public static class TextureCompare
{
    public sealed record Options(double Tolerance, double RelTolerance, double[] Percentiles, int MaxRegions, int Top);

    public static JsonObject Compare(TextureImage a, TextureImage b, TexelRegion r, int[] channels, Options o, out bool[] differs, out double[] key)
    {
        int n = a.ChannelCount;
        differs = new bool[r.Count];
        key = new double[r.Count]; // max finite |a-b| over channels; +Inf when a channel differs non-finitely
        var perChannel = new JsonArray();
        var chDiffers = new long[channels.Length];
        for (int ci = 0; ci < channels.Length; ci++)
        {
            int c = channels[ci];
            long diff = 0, bothNan = 0, nanMismatch = 0, infMismatch = 0, pairs = 0;
            double sumAbs = 0, compAbs = 0, sumSq = 0, compSq = 0, maxAbs = 0, sumRel = 0, compRel = 0, maxRel = 0;
            (int X, int Y) maxAt = (-1, -1);
            var absList = new double[r.Count];
            for (int y = 0; y < r.H; y++)
                for (int x = 0; x < r.W; x++)
                {
                    long i = (long)y * r.W + x;
                    double va = a[r.X + x, r.Y + y, c], vb = b[r.X + x, r.Y + y, c];
                    bool d;
                    if (double.IsNaN(va) || double.IsNaN(vb))
                    {
                        d = !(double.IsNaN(va) && double.IsNaN(vb));
                        if (d) nanMismatch++; else bothNan++;
                        if (d) key[i] = double.PositiveInfinity;
                    }
                    else if (double.IsInfinity(va) || double.IsInfinity(vb))
                    {
                        d = va != vb;
                        if (d) { infMismatch++; key[i] = double.PositiveInfinity; }
                    }
                    else
                    {
                        double ad = Math.Abs(va - vb), m = Math.Max(Math.Abs(va), Math.Abs(vb));
                        double rel = m == 0 ? 0 : ad / m;
                        d = ad > Math.Max(o.Tolerance, o.RelTolerance * m);
                        absList[pairs++] = ad;
                        Add(ref sumAbs, ref compAbs, ad);
                        Add(ref sumSq, ref compSq, ad * ad);
                        Add(ref sumRel, ref compRel, rel);
                        if (ad > maxAbs) { maxAbs = ad; maxAt = (r.X + x, r.Y + y); }
                        if (rel > maxRel) maxRel = rel;
                        if (d && ad > key[i]) key[i] = ad;
                    }
                    if (d) { diff++; differs[i] = true; }
                }
            chDiffers[ci] = diff;
            Array.Sort(absList, 0, (int)pairs);
            perChannel.Add(new JsonObject
            {
                ["channel"] = a.Channels[c].Name,
                ["differing"] = diff,
                ["finitePairs"] = pairs,
                ["bothNaN"] = bothNan,
                ["nanMismatch"] = nanMismatch,
                ["infMismatch"] = infMismatch,
                ["maxAbsDiff"] = pairs > 0 ? maxAbs : null,
                ["maxAbsDiffAt"] = pairs > 0 && maxAt.X >= 0 ? new JsonObject { ["x"] = maxAt.X, ["y"] = maxAt.Y } : null,
                ["meanAbsDiff"] = pairs > 0 ? (sumAbs + compAbs) / pairs : null,
                ["rmse"] = pairs > 0 ? Math.Sqrt((sumSq + compSq) / pairs) : null,
                ["maxRelDiff"] = pairs > 0 ? maxRel : null,
                ["meanRelDiff"] = pairs > 0 ? (sumRel + compRel) / pairs : null,
                ["absDiffPercentiles"] = new JsonArray(o.Percentiles.Select(p => (JsonNode)new JsonObject
                {
                    ["p"] = p,
                    ["value"] = pairs == 0 ? null : absList[Math.Min(pairs, Math.Max(1, (long)Math.Ceiling(p / 100.0 * pairs))) - 1],
                }).ToArray()),
            });
        }

        long differing = differs.LongCount(v => v);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = 0; y < r.H; y++)
            for (int x = 0; x < r.W; x++)
                if (differs[(long)y * r.W + x])
                {
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
        var (regionCount, regions) = Regions(differs, key, r, o.MaxRegions);
        var dk = key;
        var dd = differs;
        var top = Enumerable.Range(0, (int)r.Count).Where(i => dd[i])
            .OrderByDescending(i => dk[i]).ThenBy(i => i).Take(o.Top)
            .Select(i =>
            {
                int x = r.X + (int)(i % r.W), y = r.Y + (int)(i / r.W);
                var t = new JsonObject { ["x"] = x, ["y"] = y, ["maxAbsDiff"] = TextureStats.Num(dk[i]) };
                var va = new JsonObject();
                var vb = new JsonObject();
                foreach (int c in channels) { va[a.Channels[c].Name] = TextureStats.Num(a[x, y, c]); vb[a.Channels[c].Name] = TextureStats.Num(b[x, y, c]); }
                t["a"] = va;
                t["b"] = vb;
                return (JsonNode)t;
            }).ToArray();
        return new JsonObject
        {
            ["region"] = r.ToJson(),
            ["texels"] = r.Count,
            ["channels"] = perChannel,
            ["differingTexels"] = differing,
            ["differingFraction"] = r.Count == 0 ? null : (double)differing / r.Count,
            ["identical"] = differing == 0,
            ["boundingBox"] = differing == 0 ? null : new JsonObject { ["x"] = r.X + minX, ["y"] = r.Y + minY, ["width"] = maxX - minX + 1, ["height"] = maxY - minY + 1 },
            ["regionCount"] = regionCount,
            ["regions"] = regions,
            ["topTexels"] = new JsonObject
            {
                ["order"] = "largest per-texel max |a-b| first (non-finite differences first); ties row-major",
                ["texels"] = new JsonArray(top),
            },
        };
    }

    private static void Add(ref double sum, ref double comp, double v)
    {
        double t = sum + v;
        comp += Math.Abs(sum) >= Math.Abs(v) ? (sum - t) + v : (v - t) + sum;
        sum = t;
    }

    private static (long Count, JsonObject List) Regions(bool[] differs, double[] key, TexelRegion r, int max)
    {
        int w = r.W, h = r.H;
        var label = new int[r.Count];
        var parent = new List<int> { 0 };
        int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                long i = (long)y * w + x;
                if (!differs[i]) continue;
                int best = 0;
                foreach (var (dx, dy) in new[] { (-1, 0), (-1, -1), (0, -1), (1, -1) })
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || nx >= w || ny < 0) continue;
                    int l = label[(long)ny * w + nx];
                    if (l == 0) continue;
                    if (best == 0) best = l;
                    else
                    {
                        int ra = Find(best), rb = Find(l);
                        if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
                    }
                }
                if (best == 0) { best = parent.Count; parent.Add(best); }
                label[i] = best;
            }
        var stats = new Dictionary<int, (long Count, int MinX, int MinY, int MaxX, int MaxY, long First, double MaxKey)>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                long i = (long)y * w + x;
                if (label[i] == 0) continue;
                int root = Find(label[i]);
                if (!stats.TryGetValue(root, out var s)) s = (0, x, y, x, y, i, 0);
                stats[root] = (s.Count + 1, Math.Min(s.MinX, x), Math.Min(s.MinY, y), Math.Max(s.MaxX, x), Math.Max(s.MaxY, y), Math.Min(s.First, i), Math.Max(s.MaxKey, key[i]));
            }
        var ordered = stats.Values.OrderByDescending(s => s.Count).ThenBy(s => s.First).ToList();
        return (ordered.Count, new JsonObject
        {
            ["connectivity"] = 8,
            ["total"] = ordered.Count,
            ["returned"] = Math.Min(max, ordered.Count),
            ["truncated"] = ordered.Count > max,
            ["order"] = "largest texel count first; ties by first texel (row-major)",
            ["items"] = new JsonArray(ordered.Take(max).Select(s => (JsonNode)new JsonObject
            {
                ["texels"] = s.Count,
                ["boundingBox"] = new JsonObject { ["x"] = r.X + s.MinX, ["y"] = r.Y + s.MinY, ["width"] = s.MaxX - s.MinX + 1, ["height"] = s.MaxY - s.MinY + 1 },
                ["firstTexel"] = new JsonObject { ["x"] = r.X + (int)(s.First % w), ["y"] = r.Y + (int)(s.First / w) },
                ["maxAbsDiff"] = TextureStats.Num(s.MaxKey),
            }).ToArray()),
        });
    }

    /// <summary>Diff PNG: identical texels black; differing texels turbo(maxAbsDiff / hi); non-finite differences magenta.</summary>
    public static JsonObject DiffPng(bool[] differs, double[] key, TexelRegion r, double? hiArg, string path)
    {
        double hi = hiArg ?? key.Where(double.IsFinite).DefaultIfEmpty(0).Max();
        var raw = new byte[(long)r.H * (1 + r.W * 3)];
        Span<byte> rgb = stackalloc byte[3];
        for (int y = 0; y < r.H; y++)
            for (int x = 0; x < r.W; x++)
            {
                long i = (long)y * r.W + x, d = (long)y * (1 + r.W * 3) + 1 + x * 3;
                if (!differs[i]) continue; // black
                if (!double.IsFinite(key[i])) { raw[d] = 255; raw[d + 1] = 0; raw[d + 2] = 255; continue; }
                TextureRender.Turbo(hi <= 0 ? 1 : key[i] / hi, rgb);
                raw[d] = rgb[0]; raw[d + 1] = rgb[1]; raw[d + 2] = rgb[2];
            }
        var mapping = new JsonObject
        {
            ["kind"] = "difference rendering, not the raw values",
            ["identical"] = "#000000",
            ["differing"] = "turbo(clamp(maxAbsDiff / hi, 0, 1)), maxAbsDiff = largest |a-b| over the compared channels",
            ["hi"] = hi,
            ["hiSource"] = hiArg != null ? "--diff-range" : "largest finite maxAbsDiff",
            ["nonFiniteDifference"] = "#FF00FF",
            ["region"] = r.ToJson(),
        };
        TextureRender.WritePng(path, r.W, r.H, raw, new Dictionary<string, string> { ["Software"] = "pix-cli", ["Description"] = mapping.ToJsonString() });
        return mapping;
    }
}
