using System.Buffers.Binary;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PixCli.Captures;

/// <summary>Numeric kind of one decoded channel.</summary>
public enum ChannelKind
{
    Float,      // IEEE half / single, or the unsigned small floats of R11G11B10
    SharedExp,  // R9G9B9E5 (no denormals in the format's own sense)
    Unorm,
    Snorm,
    Uint,
    Sint,
    SnormFloat, // BC4 / BC5 SNORM: the decoder yields normalised floats in [-1, 1], not codes
}

public sealed record TextureChannel(string Name, ChannelKind Kind, int Bits);

/// <summary>A decode failure with a stable code (format unsupported, typeless, too little data).</summary>
public sealed class TextureDecodeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// One texture subresource decoded in full to doubles (row-major, channels interleaved) for exact
/// reductions, rendering and comparison. Two value domains:
/// <list type="bullet">
/// <item><c>normalized</c>: UNORM codes / (2^bits − 1), SNORM codes / (2^(bits−1) − 1) clamped at −1
/// (the D3D conversion rules); _SRGB values are not linearised; integers and floats unchanged.</item>
/// <item><c>stored</c>: UNORM / SNORM as integer codes; integers and floats unchanged.</item>
/// </list>
/// BC1–BC3/BC7 and BC4/BC5 UNORM decode to 8-bit codes; BC4/BC5 SNORM to normalised floats (both
/// domains); BC6H to half floats. TYPELESS formats are refused: the caller names the view format.
/// </summary>
public sealed class TextureImage
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Format { get; init; }
    public required string Layout { get; init; }
    public required TextureChannel[] Channels { get; init; }
    public required double[] Values { get; init; }
    public required string Domain { get; init; }
    public bool Srgb { get; init; }

    public int ChannelCount => Channels.Length;

    public double this[int x, int y, int c] => Values[((long)y * Width + x) * Channels.Length + c];

    /// <summary>Smallest positive normal value of a float channel's source format; null where denormals do not apply.</summary>
    public static double? MinNormal(TextureChannel ch) => ch.Kind != ChannelKind.Float ? null
        : ch.Bits == 32 ? Math.Pow(2, -126)
        : Math.Pow(2, -14); // half, and the 11/10-bit floats of R11G11B10 (5-bit exponent, bias 15)

    public int ChannelIndex(string name)
    {
        for (int i = 0; i < Channels.Length; i++) if (Channels[i].Name == name) return i;
        return -1;
    }

    public JsonObject Describe() => new()
    {
        ["format"] = Format,
        ["layout"] = Layout,
        ["width"] = Width,
        ["height"] = Height,
        ["domain"] = Domain,
        ["srgbStoredNotLinearised"] = Srgb ? true : null,
        ["channels"] = new JsonArray(Channels.Select(c => (JsonNode)new JsonObject
        {
            ["name"] = c.Name,
            ["kind"] = c.Kind.ToString().ToLowerInvariant(),
            ["bits"] = c.Bits,
        }).ToArray()),
    };

    private delegate void TexelDecode(ReadOnlySpan<byte> texel, Span<double> values);

    private sealed record PackedLayout(int Bytes, TextureChannel[] Channels, TexelDecode Decode);

    private static readonly Regex Generic = new(@"^((?:[RGBAX]\d+)+)_(UNORM_SRGB|UNORM|SNORM|UINT|SINT|FLOAT|TYPELESS)$", RegexOptions.CultureInvariant);
    private static readonly Regex Component = new(@"([RGBAX])(\d+)", RegexOptions.CultureInvariant);

    private static TextureChannel Ch(string n, ChannelKind k, int b) => new(n, k, b);

    private static uint U32(ReadOnlySpan<byte> t) => BinaryPrimitives.ReadUInt32LittleEndian(t);
    private static uint U16(ReadOnlySpan<byte> t) => BinaryPrimitives.ReadUInt16LittleEndian(t);

    /// <summary>Unsigned float with a 5-bit exponent (bias 15) and an n-bit mantissa (R11G11B10).</summary>
    internal static double SmallFloat(uint bits, int mantissaBits)
    {
        uint e = (bits >> mantissaBits) & 0x1F, m = bits & ((1u << mantissaBits) - 1);
        if (e == 31) return m == 0 ? double.PositiveInfinity : double.NaN;
        if (e == 0) return m * Math.Pow(2, -14 - mantissaBits);
        return (1 + m / (double)(1u << mantissaBits)) * Math.Pow(2, (int)e - 15);
    }

    private static readonly Dictionary<string, PackedLayout> Packed = new(StringComparer.Ordinal)
    {
        ["R10G10B10A2_UNORM"] = new(4, new[] { Ch("r", ChannelKind.Unorm, 10), Ch("g", ChannelKind.Unorm, 10), Ch("b", ChannelKind.Unorm, 10), Ch("a", ChannelKind.Unorm, 2) },
            (t, v) => { uint x = U32(t); v[0] = x & 0x3FF; v[1] = (x >> 10) & 0x3FF; v[2] = (x >> 20) & 0x3FF; v[3] = x >> 30; }),
        ["R10G10B10A2_UINT"] = new(4, new[] { Ch("r", ChannelKind.Uint, 10), Ch("g", ChannelKind.Uint, 10), Ch("b", ChannelKind.Uint, 10), Ch("a", ChannelKind.Uint, 2) },
            (t, v) => { uint x = U32(t); v[0] = x & 0x3FF; v[1] = (x >> 10) & 0x3FF; v[2] = (x >> 20) & 0x3FF; v[3] = x >> 30; }),
        ["R11G11B10_FLOAT"] = new(4, new[] { Ch("r", ChannelKind.Float, 11), Ch("g", ChannelKind.Float, 11), Ch("b", ChannelKind.Float, 10) },
            (t, v) => { uint x = U32(t); v[0] = SmallFloat(x & 0x7FF, 6); v[1] = SmallFloat((x >> 11) & 0x7FF, 6); v[2] = SmallFloat(x >> 22, 5); }),
        ["R9G9B9E5_SHAREDEXP"] = new(4, new[] { Ch("r", ChannelKind.SharedExp, 9), Ch("g", ChannelKind.SharedExp, 9), Ch("b", ChannelKind.SharedExp, 9) },
            (t, v) =>
            {
                uint x = U32(t);
                double scale = Math.Pow(2, (int)(x >> 27) - 15 - 9);
                v[0] = (x & 0x1FF) * scale; v[1] = ((x >> 9) & 0x1FF) * scale; v[2] = ((x >> 18) & 0x1FF) * scale;
            }),
        ["B5G6R5_UNORM"] = new(2, new[] { Ch("r", ChannelKind.Unorm, 5), Ch("g", ChannelKind.Unorm, 6), Ch("b", ChannelKind.Unorm, 5) },
            (t, v) => { uint x = U16(t); v[0] = (x >> 11) & 0x1F; v[1] = (x >> 5) & 0x3F; v[2] = x & 0x1F; }),
        ["B5G5R5A1_UNORM"] = new(2, new[] { Ch("r", ChannelKind.Unorm, 5), Ch("g", ChannelKind.Unorm, 5), Ch("b", ChannelKind.Unorm, 5), Ch("a", ChannelKind.Unorm, 1) },
            (t, v) => { uint x = U16(t); v[0] = (x >> 10) & 0x1F; v[1] = (x >> 5) & 0x1F; v[2] = x & 0x1F; v[3] = x >> 15; }),
        ["B4G4R4A4_UNORM"] = new(2, new[] { Ch("r", ChannelKind.Unorm, 4), Ch("g", ChannelKind.Unorm, 4), Ch("b", ChannelKind.Unorm, 4), Ch("a", ChannelKind.Unorm, 4) },
            (t, v) => { uint x = U16(t); v[0] = (x >> 8) & 0xF; v[1] = (x >> 4) & 0xF; v[2] = x & 0xF; v[3] = x >> 12; }),
        ["D32_FLOAT"] = new(4, new[] { Ch("depth", ChannelKind.Float, 32) }, (t, v) => v[0] = BinaryPrimitives.ReadSingleLittleEndian(t)),
        ["D16_UNORM"] = new(2, new[] { Ch("depth", ChannelKind.Unorm, 16) }, (t, v) => v[0] = U16(t)),
        ["D24_UNORM_S8_UINT"] = new(4, new[] { Ch("depth", ChannelKind.Unorm, 24), Ch("stencil", ChannelKind.Uint, 8) },
            (t, v) => { uint x = U32(t); v[0] = x & 0xFFFFFF; v[1] = x >> 24; }),
        ["R24_UNORM_X8_TYPELESS"] = new(4, new[] { Ch("depth", ChannelKind.Unorm, 24) }, (t, v) => v[0] = U32(t) & 0xFFFFFF),
        ["X24_TYPELESS_G8_UINT"] = new(4, new[] { Ch("stencil", ChannelKind.Uint, 8) }, (t, v) => v[0] = U32(t) >> 24),
        ["D32_FLOAT_S8X24_UINT"] = new(8, new[] { Ch("depth", ChannelKind.Float, 32), Ch("stencil", ChannelKind.Uint, 8) },
            (t, v) => { v[0] = BinaryPrimitives.ReadSingleLittleEndian(t); v[1] = t[4]; }),
        ["R32_FLOAT_X8X24_TYPELESS"] = new(8, new[] { Ch("depth", ChannelKind.Float, 32) }, (t, v) => v[0] = BinaryPrimitives.ReadSingleLittleEndian(t)),
        ["X32_TYPELESS_G8X24_UINT"] = new(8, new[] { Ch("stencil", ChannelKind.Uint, 8) }, (t, v) => v[0] = t[4]),
    };

    public static string Strip(string format) => format.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal) ? format["DXGI_FORMAT_".Length..] : format;

    /// <summary>Bytes per texel of an uncompressed format this decoder supports; null for BC, typeless or unknown formats.</summary>
    public static int? BytesPerTexel(string format)
    {
        string f = Strip(format);
        if (Packed.TryGetValue(f, out var p)) return p.Bytes;
        var m = Generic.Match(f);
        if (!m.Success || m.Groups[2].Value == "TYPELESS") return null;
        int bits = Component.Matches(m.Groups[1].Value).Sum(c => int.Parse(c.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
        return bits % 8 == 0 ? bits / 8 : null;
    }

    public static bool IsTypeless(string format)
    {
        string f = Strip(format);
        return !Packed.ContainsKey(f) && f.EndsWith("_TYPELESS", StringComparison.Ordinal);
    }

    public static TextureImage Decode(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, bool normalize)
    {
        if (width <= 0 || height <= 0) throw new TextureDecodeException("decode.invalid_footprint", $"Footprint {width}x{height} is empty.");
        string f = Strip(format);
        if (BcDecoder.IsBlockCompressed(format)) return DecodeBc(data, format, width, height, rowPitch, normalize);
        TextureChannel[] channels;
        int bytes;
        TexelDecode decode;
        bool srgb = f.EndsWith("_SRGB", StringComparison.Ordinal);
        if (Packed.TryGetValue(f, out var packed))
        {
            channels = packed.Channels;
            bytes = packed.Bytes;
            decode = packed.Decode;
        }
        else
        {
            var m = Generic.Match(f);
            if (!m.Success) throw new TextureDecodeException("decode.unsupported_format", $"{format} is not a format this decoder supports.");
            string suffix = m.Groups[2].Value;
            if (suffix == "TYPELESS")
                throw new TextureDecodeException("decode.typeless_format", $"{format} is typeless: the bytes have no numeric meaning without a view format. Pass --interpret-as with the view's format (e.g. the UAV / SRV / RTV format from gpu.state).");
            var comps = Component.Matches(m.Groups[1].Value).Select(c => (Letter: c.Groups[1].Value[0], Bits: int.Parse(c.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
            int bitsEach = comps[0].Bits;
            if (comps.Any(c => c.Bits != bitsEach) || bitsEach is not (8 or 16 or 32) || comps.Select(c => c.Letter).Distinct().Count() != comps.Count)
                throw new TextureDecodeException("decode.unsupported_format", $"{format} is not a format this decoder supports.");
            ChannelKind kind = suffix switch
            {
                "FLOAT" => ChannelKind.Float,
                "UNORM" or "UNORM_SRGB" => ChannelKind.Unorm,
                "SNORM" => ChannelKind.Snorm,
                "UINT" => ChannelKind.Uint,
                _ => ChannelKind.Sint,
            };
            if (kind == ChannelKind.Float && bitsEach == 8 || kind is ChannelKind.Unorm or ChannelKind.Snorm && bitsEach == 32)
                throw new TextureDecodeException("decode.unsupported_format", $"{format} is not a valid DXGI format.");
            int bpc = bitsEach / 8;
            bytes = bpc * comps.Count;
            // Output channels in r, g, b, a order; X components are padding.
            var order = comps.Select((c, i) => (c.Letter, Offset: i * bpc)).Where(c => c.Letter != 'X').OrderBy(c => "RGBA".IndexOf(c.Letter)).ToArray();
            channels = order.Select(c => Ch(char.ToLowerInvariant(c.Letter).ToString(), kind, bitsEach)).ToArray();
            int[] offsets = order.Select(c => c.Offset).ToArray();
            decode = (kind, bitsEach) switch
            {
                (ChannelKind.Float, 16) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = (double)BinaryPrimitives.ReadHalfLittleEndian(t[offsets[i]..]); },
                (ChannelKind.Float, _) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = BinaryPrimitives.ReadSingleLittleEndian(t[offsets[i]..]); },
                (ChannelKind.Unorm or ChannelKind.Uint, 8) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = t[offsets[i]]; },
                (ChannelKind.Unorm or ChannelKind.Uint, 16) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = BinaryPrimitives.ReadUInt16LittleEndian(t[offsets[i]..]); },
                (ChannelKind.Uint, _) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = BinaryPrimitives.ReadUInt32LittleEndian(t[offsets[i]..]); },
                (_, 8) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = (sbyte)t[offsets[i]]; },
                (_, 16) => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = BinaryPrimitives.ReadInt16LittleEndian(t[offsets[i]..]); },
                _ => (t, v) => { for (int i = 0; i < offsets.Length; i++) v[i] = BinaryPrimitives.ReadInt32LittleEndian(t[offsets[i]..]); },
            };
        }
        if (rowPitch < width * bytes || (long)(height - 1) * rowPitch + (long)width * bytes > data.Length)
            throw new TextureDecodeException("decode.too_little_data", $"{data.Length} bytes do not hold {width}x{height} texels of {bytes} bytes at row pitch {rowPitch}.");

        int n = channels.Length;
        var values = new double[(long)width * height * n];
        Span<double> texel = stackalloc double[4];
        for (int y = 0; y < height; y++)
        {
            var row = data.Slice(y * rowPitch, width * bytes);
            long dst = (long)y * width * n;
            for (int x = 0; x < width; x++)
            {
                decode(row.Slice(x * bytes, bytes), texel);
                for (int c = 0; c < n; c++) values[dst + x * n + c] = texel[c];
            }
        }
        if (normalize) Normalize(values, channels);
        return new TextureImage
        {
            Width = width, Height = height, Format = format, Layout = f, Channels = channels, Values = values,
            Domain = normalize ? "normalized" : "stored", Srgb = srgb,
        };
    }

    private static void Normalize(double[] values, TextureChannel[] channels)
    {
        int n = channels.Length;
        for (int c = 0; c < n; c++)
        {
            var ch = channels[c];
            if (ch.Kind == ChannelKind.Unorm)
            {
                double s = Math.Pow(2, ch.Bits) - 1;
                for (long i = c; i < values.LongLength; i += n) values[i] /= s;
            }
            else if (ch.Kind == ChannelKind.Snorm)
            {
                double s = Math.Pow(2, ch.Bits - 1) - 1;
                for (long i = c; i < values.LongLength; i += n) values[i] = Math.Max(values[i] / s, -1.0);
            }
        }
    }

    private static TextureImage DecodeBc(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, bool normalize)
    {
        if (BcDecoder.Parse(format) is not { } kind)
            throw new TextureDecodeException("decode.typeless_format", $"{format} is typeless: BC4/BC5/BC6H signedness is unknown without a view format. Pass --interpret-as.");
        int bb = BcDecoder.BlockBytes(kind), bw = (width + 3) / 4, bh = (height + 3) / 4;
        if (rowPitch < bw * bb || (long)(bh - 1) * rowPitch + (long)bw * bb > data.Length)
            throw new TextureDecodeException("decode.too_little_data", $"{data.Length} bytes do not hold {bw}x{bh} blocks of {bb} bytes at row pitch {rowPitch}.");
        bool bc6 = kind is BcKind.BC6HUf16 or BcKind.BC6HSf16, snorm = kind is BcKind.BC4Snorm or BcKind.BC5Snorm;
        int n = bc6 ? 3 : BcDecoder.Channels(kind);
        string[] names = n switch { 1 => new[] { "r" }, 2 => new[] { "r", "g" }, 3 => new[] { "r", "g", "b" }, _ => new[] { "r", "g", "b", "a" } };
        var chKind = bc6 ? ChannelKind.Float : snorm ? ChannelKind.SnormFloat : ChannelKind.Unorm;
        var channels = names.Select(s => Ch(s, chKind, bc6 ? 16 : 8)).ToArray();
        var values = new double[(long)width * height * n];
        Span<byte> rgba = stackalloc byte[64];
        Span<float> sn = stackalloc float[32];
        Span<ushort> h = stackalloc ushort[48];
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                var block = data.Slice(by * rowPitch + bx * bb, bb);
                if (bc6) BcDecoder.DecodeBc6h(block, kind == BcKind.BC6HSf16, h);
                else if (snorm) BcDecoder.DecodeSnorm(kind, block, sn);
                else BcDecoder.DecodeUnorm8(kind, block, rgba);
                for (int i = 0; i < 16; i++)
                {
                    int px = bx * 4 + i % 4, py = by * 4 + i / 4;
                    if (px >= width || py >= height) continue;
                    long d = ((long)py * width + px) * n;
                    for (int c = 0; c < n; c++)
                        values[d + c] = bc6 ? (double)BitConverter.UInt16BitsToHalf(h[i * 3 + c]) : snorm ? sn[i * n + c] : rgba[i * 4 + c];
                }
            }
        if (normalize) Normalize(values, channels);
        string f = Strip(format);
        return new TextureImage
        {
            Width = width, Height = height, Format = format, Layout = BcDecoder.Name(kind), Channels = channels, Values = values,
            Domain = normalize ? "normalized" : "stored", Srgb = f.EndsWith("_SRGB", StringComparison.Ordinal),
        };
    }
}
