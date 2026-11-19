namespace PixCli.Captures;

/// <summary>The block-compressed DXGI families <see cref="BcDecoder"/> decodes.</summary>
public enum BcKind
{
    BC1, BC2, BC3, BC4Unorm, BC4Snorm, BC5Unorm, BC5Snorm, BC6HUf16, BC6HSf16, BC7,
}

/// <summary>
/// Decodes one 4×4 block of a BC1–BC7 texture, following the D3D11 functional specification.
/// BC6H and BC7 are bit-exact by specification. BC1–BC5 interpolate with integer truncation
/// ((2·c0 + c1) / 3 etc. on bit-replicated 8-bit endpoints), which is what Pillow does; the
/// D3D specification lets hardware differ from this by a small tolerance, so values from a GPU
/// sampler can differ by ±1. SRGB variants are not linearised: the stored values are returned.
/// Verified against Pillow 12.1.1 (see docs/capability-matrix.md G3.6).
/// </summary>
public static class BcDecoder
{
    /// <summary>
    /// Maps a DXGI format name (with or without the DXGI_FORMAT_ prefix) to a block kind. TYPELESS
    /// is accepted only where the signedness is fixed (BC1/2/3/7); BC4/BC5/BC6H TYPELESS are ambiguous
    /// and return null.
    /// </summary>
    public static BcKind? Parse(string format)
    {
        string f = format.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal) ? format["DXGI_FORMAT_".Length..] : format;
        return f switch
        {
            "BC1_UNORM" or "BC1_UNORM_SRGB" or "BC1_TYPELESS" => BcKind.BC1,
            "BC2_UNORM" or "BC2_UNORM_SRGB" or "BC2_TYPELESS" => BcKind.BC2,
            "BC3_UNORM" or "BC3_UNORM_SRGB" or "BC3_TYPELESS" => BcKind.BC3,
            "BC4_UNORM" => BcKind.BC4Unorm,
            "BC4_SNORM" => BcKind.BC4Snorm,
            "BC5_UNORM" => BcKind.BC5Unorm,
            "BC5_SNORM" => BcKind.BC5Snorm,
            "BC6H_UF16" => BcKind.BC6HUf16,
            "BC6H_SF16" => BcKind.BC6HSf16,
            "BC7_UNORM" or "BC7_UNORM_SRGB" or "BC7_TYPELESS" => BcKind.BC7,
            _ => null,
        };
    }

    /// <summary>True for "BCn_..." names, including the ambiguous TYPELESS ones <see cref="Parse"/> rejects.</summary>
    public static bool IsBlockCompressed(string format)
    {
        string f = format.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal) ? format["DXGI_FORMAT_".Length..] : format;
        return f.Length > 3 && f.StartsWith("BC", StringComparison.Ordinal) && f[2] is >= '1' and <= '7';
    }

    public static int BlockBytes(BcKind k) => k is BcKind.BC1 or BcKind.BC4Unorm or BcKind.BC4Snorm ? 8 : 16;

    public static string Name(BcKind k) => k switch
    {
        BcKind.BC4Unorm or BcKind.BC4Snorm => "BC4",
        BcKind.BC5Unorm or BcKind.BC5Snorm => "BC5",
        BcKind.BC6HUf16 or BcKind.BC6HSf16 => "BC6H",
        _ => k.ToString(),
    };

    /// <summary>Channel count of the decoded texel: BC4 r; BC5 r,g; BC6H r,g,b; others r,g,b,a.</summary>
    public static int Channels(BcKind k) => k switch
    {
        BcKind.BC4Unorm or BcKind.BC4Snorm => 1,
        BcKind.BC5Unorm or BcKind.BC5Snorm => 2,
        BcKind.BC6HUf16 or BcKind.BC6HSf16 => 3,
        _ => 4,
    };

    /// <summary>
    /// BC1/2/3/7 and BC4/BC5 UNORM: writes 16 texels × 4 bytes (row-major within the block).
    /// BC4 fills r only (g = b = 0, a = 255); BC5 fills r, g (b = 0, a = 255).
    /// </summary>
    public static void DecodeUnorm8(BcKind k, ReadOnlySpan<byte> block, Span<byte> rgba)
    {
        switch (k)
        {
            case BcKind.BC1: Bc1Color(block, rgba, punchThrough: true); break;
            case BcKind.BC2:
                Bc1Color(block[8..], rgba, punchThrough: false);
                for (int i = 0; i < 16; i++)
                {
                    int a = (block[i / 2] >> (4 * (i & 1))) & 0xF;
                    rgba[i * 4 + 3] = (byte)(a << 4 | a);
                }
                break;
            case BcKind.BC3:
                Bc1Color(block[8..], rgba, punchThrough: false);
                Bc4Unorm(block, rgba, 3);
                break;
            case BcKind.BC4Unorm:
                Fill(rgba);
                Bc4Unorm(block, rgba, 0);
                break;
            case BcKind.BC5Unorm:
                Fill(rgba);
                Bc4Unorm(block, rgba, 0);
                Bc4Unorm(block[8..], rgba, 1);
                break;
            case BcKind.BC7: Bc7(block, rgba); break;
            default: throw new ArgumentException($"{k} does not decode to 8-bit UNORM.", nameof(k));
        }
    }

    /// <summary>BC4/BC5 SNORM: 16 texels × channels floats in [-1, 1] (spec: endpoint/127, -128 clamps to -1).</summary>
    public static void DecodeSnorm(BcKind k, ReadOnlySpan<byte> block, Span<float> values)
    {
        if (k == BcKind.BC4Snorm) Bc4Snorm(block, values, 0, 1);
        else if (k == BcKind.BC5Snorm) { Bc4Snorm(block, values, 0, 2); Bc4Snorm(block[8..], values, 1, 2); }
        else throw new ArgumentException($"{k} is not a BC4/BC5 SNORM format.", nameof(k));
    }

    /// <summary>BC6H: 16 texels × r,g,b as IEEE half-precision bit patterns (bit-exact by specification).</summary>
    public static void DecodeBc6h(ReadOnlySpan<byte> block, bool signed, Span<ushort> rgb) => Bc6h(block, signed, rgb);

    private static void Fill(Span<byte> rgba)
    {
        for (int i = 0; i < 16; i++) { rgba[i * 4] = 0; rgba[i * 4 + 1] = 0; rgba[i * 4 + 2] = 0; rgba[i * 4 + 3] = 255; }
    }

    // ---- BC1–BC5 ----

    private static void Bc1Color(ReadOnlySpan<byte> b, Span<byte> rgba, bool punchThrough)
    {
        int c0 = b[0] | b[1] << 8, c1 = b[2] | b[3] << 8;
        uint lut = (uint)(b[4] | b[5] << 8 | b[6] << 16 | b[7] << 24);
        Span<int> p = stackalloc int[16];
        Expand565(c0, p[..4]);
        Expand565(c1, p[4..8]);
        // BC2/BC3 colour blocks always use the four-colour mode.
        if (c0 > c1 || !punchThrough)
        {
            for (int c = 0; c < 3; c++)
            {
                p[8 + c] = (2 * p[c] + p[4 + c]) / 3;
                p[12 + c] = (p[c] + 2 * p[4 + c]) / 3;
            }
            p[11] = 255; p[15] = 255;
        }
        else
        {
            for (int c = 0; c < 3; c++) { p[8 + c] = (p[c] + p[4 + c]) / 2; p[12 + c] = 0; }
            p[11] = 255; p[15] = 0; // index 3: transparent black
        }
        for (int i = 0; i < 16; i++)
        {
            int s = (int)(lut >> (2 * i) & 3) * 4;
            for (int c = 0; c < 4; c++) rgba[i * 4 + c] = (byte)p[s + c];
        }
    }

    private static void Expand565(int v, Span<int> c)
    {
        int r = v >> 11 & 31, g = v >> 5 & 63, bl = v & 31;
        c[0] = r << 3 | r >> 2;
        c[1] = g << 2 | g >> 4;
        c[2] = bl << 3 | bl >> 2;
        c[3] = 255;
    }

    private static ulong Bc4Indices(ReadOnlySpan<byte> b)
    {
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)b[2 + i] << (8 * i);
        return bits;
    }

    private static void Bc4Unorm(ReadOnlySpan<byte> b, Span<byte> rgba, int channel)
    {
        int a0 = b[0], a1 = b[1];
        Span<int> a = stackalloc int[8];
        a[0] = a0; a[1] = a1;
        if (a0 > a1)
            for (int i = 1; i < 7; i++) a[1 + i] = ((7 - i) * a0 + i * a1) / 7;
        else
        {
            for (int i = 1; i < 5; i++) a[1 + i] = ((5 - i) * a0 + i * a1) / 5;
            a[6] = 0; a[7] = 255;
        }
        ulong bits = Bc4Indices(b);
        for (int i = 0; i < 16; i++) rgba[i * 4 + channel] = (byte)a[(int)(bits >> (3 * i) & 7)];
    }

    private static void Bc4Snorm(ReadOnlySpan<byte> b, Span<float> values, int channel, int stride)
    {
        float e0 = Math.Max((sbyte)b[0], (sbyte)-127) / 127f, e1 = Math.Max((sbyte)b[1], (sbyte)-127) / 127f;
        Span<float> a = stackalloc float[8];
        a[0] = e0; a[1] = e1;
        // The mode test compares the stored signed bytes (spec: red_0 > red_1).
        if ((sbyte)b[0] > (sbyte)b[1])
            for (int i = 1; i < 7; i++) a[1 + i] = ((7 - i) * e0 + i * e1) / 7f;
        else
        {
            for (int i = 1; i < 5; i++) a[1 + i] = ((5 - i) * e0 + i * e1) / 5f;
            a[6] = -1f; a[7] = 1f;
        }
        ulong bits = Bc4Indices(b);
        for (int i = 0; i < 16; i++) values[i * stride + channel] = a[(int)(bits >> (3 * i) & 7)];
    }

    // ---- shared BC6H/BC7 ----

    private ref struct Bits
    {
        private readonly ulong lo, hi;
        public int Pos;

        public Bits(ReadOnlySpan<byte> b)
        {
            lo = BitConverter.ToUInt64(b[..8]);
            hi = BitConverter.ToUInt64(b[8..16]);
            Pos = 0;
        }

        public int Bit(int at) => (int)((at < 64 ? lo >> at : hi >> (at - 64)) & 1);

        public int Read(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) v |= Bit(Pos++) << i;
            return v;
        }
    }

    private static readonly int[] Weights2 = { 0, 21, 43, 64 };
    private static readonly int[] Weights3 = { 0, 9, 18, 27, 37, 46, 55, 64 };
    private static readonly int[] Weights4 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    private static int[] WeightsFor(int bits) => bits switch { 2 => Weights2, 3 => Weights3, _ => Weights4 };

    private static int Interp(int e0, int e1, int w) => ((64 - w) * e0 + w * e1 + 32) >> 6;

    // Partition tables (D3D11 BC6H/BC7): 64 two-subset and 64 three-subset maps, texel 0..15 row-major.
    private static readonly string[] Partitions2 =
    {
        "0011001100110011", "0001000100010001", "0111011101110111", "0001001100110111",
        "0000000100010011", "0011011101111111", "0001001101111111", "0000000100110111",
        "0000000000010011", "0011011111111111", "0000000101111111", "0000000000010111",
        "0001011111111111", "0000000011111111", "0000111111111111", "0000000000001111",
        "0000100011101111", "0111000100000000", "0000000010001110", "0111001100010000",
        "0011000100000000", "0000100011001110", "0000000010001100", "0111001100110001",
        "0011000100010000", "0000100010001100", "0110011001100110", "0011011001101100",
        "0001011111101000", "0000111111110000", "0111000110001110", "0011100110011100",
        "0101010101010101", "0000111100001111", "0101101001011010", "0011001111001100",
        "0011110000111100", "0101010110101010", "0110100101101001", "0101101010100101",
        "0111001111001110", "0001001111001000", "0011001001001100", "0011101111011100",
        "0110100110010110", "0011110011000011", "0110011010011001", "0000011001100000",
        "0100111001000000", "0010011100100000", "0000001001110010", "0000010011100100",
        "0110110010010011", "0011011011001001", "0110001110011100", "0011100111000110",
        "0110110011001001", "0110001100111001", "0111111010000001", "0001100011100111",
        "0000111100110011", "0011001111110000", "0010001011101110", "0100010001110111",
    };

    private static readonly string[] Partitions3 =
    {
        "0011001102212222", "0001001122112221", "0000200122112211", "0222002200110111",
        "0000000011221122", "0011001100220022", "0022002211111111", "0011001122112211",
        "0000000011112222", "0000111111112222", "0000111122222222", "0012001200120012",
        "0112011201120112", "0122012201220122", "0011011211221222", "0011200122002220",
        "0001001101121122", "0111001120012200", "0000112211221122", "0022002200221111",
        "0111011102220222", "0001000122212221", "0000001101220122", "0000110022102210",
        "0122012200110000", "0012001211222222", "0110122112210110", "0000011012211221",
        "0022110211020022", "0110011020022222", "0011012201220011", "0000200022112221",
        "0000000211221222", "0222002200120011", "0011001200220222", "0120012001200120",
        "0000111122220000", "0120120120120120", "0120201212010120", "0011220011220011",
        "0011112222000011", "0101010122222222", "0000000021212121", "0022112200221122",
        "0022001100220011", "0220122102201221", "0101222222220101", "0000212121212121",
        "0101010101012222", "0222011102220111", "0002111200021112", "0000211221122112",
        "0222011101110222", "0002111211120002", "0110011001102222", "0000000021122112",
        "0110011022222222", "0022001100110022", "0022112211220022", "0000000000002112",
        "0002000100020001", "0222122202221222", "0101222222222222", "0111201122012220",
    };

    private static readonly byte[] Anchor2 =
    {
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
        15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6,
        6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
    };

    private static readonly byte[] Anchor3Second =
    {
        3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3,
        3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
        8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15,
        3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
    };

    private static readonly byte[] Anchor3Third =
    {
        15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8,
        15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
        15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8,
        15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
    };

    private static int Subset(int subsets, int partition, int texel) => subsets switch
    {
        1 => 0,
        2 => Partitions2[partition][texel] - '0',
        _ => Partitions3[partition][texel] - '0',
    };

    private static bool IsAnchor(int subsets, int partition, int texel) => texel == 0 || subsets switch
    {
        2 => texel == Anchor2[partition],
        3 => texel == Anchor3Second[partition] || texel == Anchor3Third[partition],
        _ => false,
    };

    // ---- BC7 ----

    private sealed record Bc7Mode(int Subsets, int PartitionBits, int RotationBits, int IndexSelectionBits,
        int ColorBits, int AlphaBits, bool EndpointPBits, bool SharedPBits, int IndexBits, int IndexBits2);

    private static readonly Bc7Mode[] Bc7Modes =
    {
        new(3, 4, 0, 0, 4, 0, true, false, 3, 0),
        new(2, 6, 0, 0, 6, 0, false, true, 3, 0),
        new(3, 6, 0, 0, 5, 0, false, false, 2, 0),
        new(2, 6, 0, 0, 7, 0, true, false, 2, 0),
        new(1, 0, 2, 1, 5, 6, false, false, 2, 3),
        new(1, 0, 2, 0, 7, 8, false, false, 2, 2),
        new(1, 0, 0, 0, 7, 7, true, false, 4, 0),
        new(2, 6, 0, 0, 5, 5, true, false, 2, 0),
    };

    private static void Bc7(ReadOnlySpan<byte> block, Span<byte> rgba)
    {
        int mode = 0;
        while (mode < 8 && (block[0] >> mode & 1) == 0) mode++;
        if (mode == 8)
        {
            rgba[..64].Clear(); // reserved mode: transparent black per specification
            return;
        }
        var m = Bc7Modes[mode];
        var bits = new Bits(block) { Pos = mode + 1 };
        int partition = bits.Read(m.PartitionBits);
        int rotation = bits.Read(m.RotationBits);
        int indexSelection = bits.Read(m.IndexSelectionBits);
        int ns = m.Subsets, endpoints = ns * 2;

        Span<int> ep = stackalloc int[6 * 4]; // endpoint e: ep[e*4 + c]
        for (int c = 0; c < 3; c++)
            for (int e = 0; e < endpoints; e++) ep[e * 4 + c] = bits.Read(m.ColorBits);
        if (m.AlphaBits > 0)
            for (int e = 0; e < endpoints; e++) ep[e * 4 + 3] = bits.Read(m.AlphaBits);

        int cb = m.ColorBits, ab = m.AlphaBits;
        if (m.EndpointPBits || m.SharedPBits)
        {
            Span<int> pb = stackalloc int[6];
            if (m.EndpointPBits) for (int e = 0; e < endpoints; e++) pb[e] = bits.Read(1);
            else for (int s = 0; s < ns; s++) { int p = bits.Read(1); pb[s * 2] = p; pb[s * 2 + 1] = p; }
            for (int e = 0; e < endpoints; e++)
            {
                for (int c = 0; c < 3; c++) ep[e * 4 + c] = ep[e * 4 + c] << 1 | pb[e];
                if (ab > 0) ep[e * 4 + 3] = ep[e * 4 + 3] << 1 | pb[e];
            }
            cb++;
            if (ab > 0) ab++;
        }
        for (int e = 0; e < endpoints; e++)
        {
            for (int c = 0; c < 3; c++) ep[e * 4 + c] = Expand(ep[e * 4 + c], cb);
            ep[e * 4 + 3] = ab > 0 ? Expand(ep[e * 4 + 3], ab) : 255;
        }

        Span<int> idx = stackalloc int[16], idx2 = stackalloc int[16];
        for (int i = 0; i < 16; i++)
            idx[i] = bits.Read(IsAnchor(ns, partition, i) ? m.IndexBits - 1 : m.IndexBits);
        if (m.IndexBits2 > 0)
            for (int i = 0; i < 16; i++) idx2[i] = bits.Read(i == 0 ? m.IndexBits2 - 1 : m.IndexBits2);

        for (int i = 0; i < 16; i++)
        {
            int s = Subset(ns, partition, i);
            int e0 = s * 2 * 4, e1 = (s * 2 + 1) * 4;
            int wc, wa;
            if (m.IndexBits2 == 0) wc = wa = WeightsFor(m.IndexBits)[idx[i]];
            else if (indexSelection == 0) { wc = WeightsFor(m.IndexBits)[idx[i]]; wa = WeightsFor(m.IndexBits2)[idx2[i]]; }
            else { wc = WeightsFor(m.IndexBits2)[idx2[i]]; wa = WeightsFor(m.IndexBits)[idx[i]]; }
            int r = Interp(ep[e0], ep[e1], wc), g = Interp(ep[e0 + 1], ep[e1 + 1], wc), b = Interp(ep[e0 + 2], ep[e1 + 2], wc);
            int a = Interp(ep[e0 + 3], ep[e1 + 3], wa);
            switch (rotation)
            {
                case 1: (r, a) = (a, r); break;
                case 2: (g, a) = (a, g); break;
                case 3: (b, a) = (a, b); break;
            }
            rgba[i * 4] = (byte)r; rgba[i * 4 + 1] = (byte)g; rgba[i * 4 + 2] = (byte)b; rgba[i * 4 + 3] = (byte)a;
        }
    }

    private static int Expand(int v, int bits) => (v << (8 - bits)) | (v >> (2 * bits - 8));

    // ---- BC6H ----

    // Fields: 0 rw, 1 gw, 2 bw, 3 rx, 4 gx, 5 bx, 6 ry, 7 gy, 8 by, 9 rz, 10 gz, 11 bz.
    private static readonly string[] FieldNames = { "rw", "gw", "bw", "rx", "gx", "bx", "ry", "gy", "by", "rz", "gz", "bz" };

    private sealed record Bc6Mode(int ModeBits, bool TwoRegions, bool Transformed, int EndpointBits, int DeltaR, int DeltaG, int DeltaB, (byte Field, byte Bit)[] Layout);

    /// <summary>
    /// Parses a header layout in D3D notation: "rw[9:0]" stores bit 0 first; "rw[10:15]" (first index lower)
    /// stores bit 15 first, as the specification lists for modes 13 and 14.
    /// </summary>
    private static (byte, byte)[] L(string spec)
    {
        var list = new List<(byte, byte)>();
        foreach (var tok in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int field = Array.IndexOf(FieldNames, tok[..2]);
            if (field < 0) throw new InvalidOperationException(tok);
            var range = tok[3..^1].Split(':');
            int first = int.Parse(range[0], System.Globalization.CultureInfo.InvariantCulture);
            int second = range.Length > 1 ? int.Parse(range[1], System.Globalization.CultureInfo.InvariantCulture) : first;
            int step = first >= second ? 1 : -1;
            for (int b = second; ; b += step)
            {
                list.Add(((byte)field, (byte)b));
                if (b == first) break;
            }
        }
        return list.ToArray();
    }

    private static readonly Dictionary<int, Bc6Mode> Bc6Modes = new()
    {
        [0b00] = new(2, true, true, 10, 5, 5, 5, L("gy[4] by[4] bz[4] rw[9:0] gw[9:0] bw[9:0] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3]")),
        [0b01] = new(2, true, true, 7, 6, 6, 6, L("gy[5] gz[4] gz[5] rw[6:0] bz[0] bz[1] by[4] gw[6:0] by[5] bz[2] gy[4] bw[6:0] bz[3] bz[5] bz[4] rx[5:0] gy[3:0] gx[5:0] gz[3:0] bx[5:0] by[3:0] ry[5:0] rz[5:0]")),
        [0b00010] = new(5, true, true, 11, 5, 4, 4, L("rw[9:0] gw[9:0] bw[9:0] rx[4:0] rw[10] gy[3:0] gx[3:0] gw[10] bz[0] gz[3:0] bx[3:0] bw[10] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3]")),
        [0b00110] = new(5, true, true, 11, 4, 5, 4, L("rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10] gz[4] gy[3:0] gx[4:0] gw[10] gz[3:0] bx[3:0] bw[10] bz[1] by[3:0] ry[3:0] bz[0] bz[2] rz[3:0] gy[4] bz[3]")),
        [0b01010] = new(5, true, true, 11, 4, 4, 5, L("rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10] by[4] gy[3:0] gx[3:0] gw[10] bz[0] gz[3:0] bx[4:0] bw[10] by[3:0] ry[3:0] bz[1] bz[2] rz[3:0] bz[4] bz[3]")),
        [0b01110] = new(5, true, true, 9, 5, 5, 5, L("rw[8:0] by[4] gw[8:0] gy[4] bw[8:0] bz[4] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3]")),
        [0b10010] = new(5, true, true, 8, 6, 5, 5, L("rw[7:0] gz[4] by[4] gw[7:0] bz[2] gy[4] bw[7:0] bz[3] bz[4] rx[5:0] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[5:0] rz[5:0]")),
        [0b10110] = new(5, true, true, 8, 5, 6, 5, L("rw[7:0] bz[0] by[4] gw[7:0] gy[5] gy[4] bw[7:0] gz[5] bz[4] rx[4:0] gz[4] gy[3:0] gx[5:0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3]")),
        [0b11010] = new(5, true, true, 8, 5, 5, 6, L("rw[7:0] bz[1] by[4] gw[7:0] by[5] gy[4] bw[7:0] bz[5] bz[4] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[5:0] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3]")),
        [0b11110] = new(5, true, false, 6, 6, 6, 6, L("rw[5:0] gz[4] bz[0] bz[1] by[4] gw[5:0] gy[5] by[5] bz[2] gy[4] bw[5:0] gz[5] bz[3] bz[5] bz[4] rx[5:0] gy[3:0] gx[5:0] gz[3:0] bx[5:0] by[3:0] ry[5:0] rz[5:0]")),
        [0b00011] = new(5, false, false, 10, 10, 10, 10, L("rw[9:0] gw[9:0] bw[9:0] rx[9:0] gx[9:0] bx[9:0]")),
        [0b00111] = new(5, false, true, 11, 9, 9, 9, L("rw[9:0] gw[9:0] bw[9:0] rx[8:0] rw[10] gx[8:0] gw[10] bx[8:0] bw[10]")),
        [0b01011] = new(5, false, true, 12, 8, 8, 8, L("rw[9:0] gw[9:0] bw[9:0] rx[7:0] rw[10:11] gx[7:0] gw[10:11] bx[7:0] bw[10:11]")),
        [0b01111] = new(5, false, true, 16, 4, 4, 4, L("rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10:15] gx[3:0] gw[10:15] bx[3:0] bw[10:15]")),
    };

    private static int SignExtend(int v, int bits) => (v << (32 - bits)) >> (32 - bits);

    private static int Unquantize(int v, int bits, bool signed)
    {
        if (!signed)
        {
            if (bits >= 15) return v;
            if (v == 0) return 0;
            if (v == (1 << bits) - 1) return 0xFFFF;
            return ((v << 16) + 0x8000) >> bits;
        }
        if (bits >= 16) return v;
        bool neg = v < 0;
        int x = neg ? -v : v;
        int q;
        if (x == 0) q = 0;
        else if (x >= (1 << (bits - 1)) - 1) q = 0x7FFF;
        else q = ((x << 15) + 0x4000) >> (bits - 1);
        return neg ? -q : q;
    }

    private static ushort FinishUnquantize(int v, bool signed)
    {
        if (!signed) return (ushort)((v * 31) >> 6);
        return v < 0 ? (ushort)(0x8000 | ((-v * 31) >> 5)) : (ushort)((v * 31) >> 5);
    }

    private static void Bc6h(ReadOnlySpan<byte> block, bool signed, Span<ushort> rgb)
    {
        var bits = new Bits(block);
        int modeKey = bits.Read(2);
        if (modeKey > 1) modeKey |= bits.Read(3) << 2;
        if (!Bc6Modes.TryGetValue(modeKey, out var m))
        {
            rgb[..48].Clear(); // reserved mode: zero per specification
            return;
        }
        Span<int> f = stackalloc int[12];
        foreach (var (field, bit) in m.Layout) f[field] |= bits.Read(1) << bit;
        int partition = m.TwoRegions ? bits.Read(5) : 0;
        int ns = m.TwoRegions ? 2 : 1, endpoints = ns * 2;

        // Endpoint e, channel c: f[e * 3 + c] (w, x, y, z).
        Span<int> deltaBits = stackalloc int[] { m.DeltaR, m.DeltaG, m.DeltaB };
        int eb = m.EndpointBits;
        for (int c = 0; c < 3; c++)
        {
            if (signed) f[c] = SignExtend(f[c], eb);
            for (int e = 1; e < endpoints; e++)
            {
                int i = e * 3 + c;
                if (m.Transformed)
                {
                    int d = SignExtend(f[i], deltaBits[c]);
                    f[i] = (f[c] + d) & ((1 << eb) - 1);
                    if (signed) f[i] = SignExtend(f[i], eb);
                }
                else if (signed)
                    f[i] = SignExtend(f[i], eb);
            }
        }
        for (int i = 0; i < endpoints * 3; i++) f[i] = Unquantize(f[i], eb, signed);

        int ib = m.TwoRegions ? 3 : 4;
        var weights = WeightsFor(ib);
        for (int t = 0; t < 16; t++)
        {
            int idx = bits.Read(IsAnchor(ns, partition, t) ? ib - 1 : ib);
            int s = Subset(ns, partition, t);
            for (int c = 0; c < 3; c++)
                rgb[t * 3 + c] = FinishUnquantize(Interp(f[s * 6 + c], f[s * 6 + 3 + c], weights[idx]), signed);
        }
    }
}
