using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace PixCli.Captures;

/// <summary>
/// Decodes one texel of common DXGI formats from a subresource read back by the PIX API.
/// Block-compressed BC1–BC7 go through <see cref="BcDecoder"/>; for those, rowPitch is the byte
/// pitch of one row of 4×4 blocks (as in the D3D12 placed footprint). _SRGB formats return the
/// stored values (no linearisation), for uncompressed and BC formats alike.
/// Unsupported formats are an explicit state, never a guess.
/// </summary>
public static class TexelDecoder
{
    private delegate JsonArray TexelDecode(byte[] texel);

    private sealed record Layout(int Bytes, TexelDecode Decode, string[] Channels);

    private static JsonArray Unorm8(byte[] b, int n) => new(Enumerable.Range(0, n).Select(i => (JsonNode)JsonValue.Create(b[i])!).ToArray());
    private static JsonArray Floats(IEnumerable<double> v) => new(v.Select(d => (JsonNode?)(double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString("R")))).ToArray());

    private static readonly Dictionary<string, Layout> Layouts = new(StringComparer.Ordinal)
    {
        ["R8G8B8A8"] = new(4, b => Unorm8(b, 4), new[] { "r", "g", "b", "a" }),
        ["B8G8R8A8"] = new(4, b => new JsonArray(b[2], b[1], b[0], b[3]), new[] { "r", "g", "b", "a" }),
        ["B8G8R8X8"] = new(4, b => new JsonArray(b[2], b[1], b[0]), new[] { "r", "g", "b" }),
        ["R8"] = new(1, b => Unorm8(b, 1), new[] { "r" }),
        ["R8G8"] = new(2, b => Unorm8(b, 2), new[] { "r", "g" }),
        ["R16G16B16A16_FLOAT"] = new(8, b => Floats(Enumerable.Range(0, 4).Select(i => (double)BinaryPrimitives.ReadHalfLittleEndian(b[(i * 2)..]))), new[] { "r", "g", "b", "a" }),
        ["R16G16_FLOAT"] = new(4, b => Floats(Enumerable.Range(0, 2).Select(i => (double)BinaryPrimitives.ReadHalfLittleEndian(b[(i * 2)..]))), new[] { "r", "g" }),
        ["R16_FLOAT"] = new(2, b => Floats(new[] { (double)BinaryPrimitives.ReadHalfLittleEndian(b) }), new[] { "r" }),
        ["R32G32B32A32_FLOAT"] = new(16, b => Floats(Enumerable.Range(0, 4).Select(i => (double)BinaryPrimitives.ReadSingleLittleEndian(b[(i * 4)..]))), new[] { "r", "g", "b", "a" }),
        ["R32G32_FLOAT"] = new(8, b => Floats(Enumerable.Range(0, 2).Select(i => (double)BinaryPrimitives.ReadSingleLittleEndian(b[(i * 4)..]))), new[] { "r", "g" }),
        ["R32_FLOAT"] = new(4, b => Floats(new[] { (double)BinaryPrimitives.ReadSingleLittleEndian(b) }), new[] { "r" }),
        ["D32_FLOAT"] = new(4, b => Floats(new[] { (double)BinaryPrimitives.ReadSingleLittleEndian(b) }), new[] { "depth" }),
        ["R32_UINT"] = new(4, b => new JsonArray(BinaryPrimitives.ReadUInt32LittleEndian(b)), new[] { "r" }),
        ["R16_UNORM"] = new(2, b => new JsonArray(BinaryPrimitives.ReadUInt16LittleEndian(b)), new[] { "r" }),
        ["D16_UNORM"] = new(2, b => new JsonArray(BinaryPrimitives.ReadUInt16LittleEndian(b)), new[] { "depth" }),
        ["R16G16B16A16_UNORM"] = new(8, b => new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)JsonValue.Create(BinaryPrimitives.ReadUInt16LittleEndian(b[(i * 2)..]))!).ToArray()), new[] { "r", "g", "b", "a" }),
        ["R10G10B10A2_UNORM"] = new(4, b =>
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(b);
            return new JsonArray(v & 0x3FF, (v >> 10) & 0x3FF, (v >> 20) & 0x3FF, v >> 30);
        }, new[] { "r", "g", "b", "a" }),
    };

    /// <summary>Normalises a DXGI format name to its layout key ("DXGI_FORMAT_R8G8B8A8_UNORM_SRGB" → "R8G8B8A8").</summary>
    private static Layout? Find(string format, out string key)
    {
        string f = format.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal) ? format["DXGI_FORMAT_".Length..] : format;
        foreach (var k in Layouts.Keys.OrderByDescending(k => k.Length))
        {
            if (f == k || f.StartsWith(k + "_", StringComparison.Ordinal) && (k.Contains("FLOAT") || k.Contains("UNORM") || k.Contains("UINT")
                || f.EndsWith("_UNORM", StringComparison.Ordinal) || f.EndsWith("_UNORM_SRGB", StringComparison.Ordinal) || f.EndsWith("_TYPELESS", StringComparison.Ordinal)))
            {
                key = k;
                return Layouts[k];
            }
        }
        key = f;
        return null;
    }

    /// <summary>Bytes per texel: this decoder's own layouts first, then every uncompressed format <see cref="TextureImage"/> decodes.</summary>
    public static int? BytesPerTexel(string format) => Find(format, out _)?.Bytes
        ?? (BcDecoder.IsBlockCompressed(format) ? null : TextureImage.BytesPerTexel(format));

    public static JsonObject Decode(ReadOnlySpan<byte> data, string format, int rowPitch, int x, int y)
    {
        if (BcDecoder.IsBlockCompressed(format))
            return DecodeBlockTexel(data, format, rowPitch, x, y);
        var layout = Find(format, out string key);
        if (layout == null)
            return DecodeGeneral(data, format, rowPitch, x, y);
        int offset = y * rowPitch + x * layout.Bytes;
        if (offset < 0 || offset + layout.Bytes > data.Length)
            return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "pixel.out_of_range" };
        var texel = data.Slice(offset, layout.Bytes);
        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["layout"] = key,
            ["channels"] = new JsonArray(layout.Channels.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["value"] = layout.Decode(texel.ToArray()),
            ["rawHex"] = Convert.ToHexString(texel),
        };
    }

    /// <summary>
    /// Formats outside this decoder's own layouts (R11G11B10_FLOAT, R9G9B9E5_SHAREDEXP, R10G10B10A2_UINT,
    /// 16/32-bit SNORM/SINT/UINT, packed 16-bit, depth-stencil, ...) through <see cref="TextureImage"/>'s
    /// full decoder in the stored domain: UNORM/SNORM as integer codes, floats as values.
    /// </summary>
    private static JsonObject DecodeGeneral(ReadOnlySpan<byte> data, string format, int rowPitch, int x, int y)
    {
        if (TextureImage.BytesPerTexel(format) is not { } bpt)
            return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "decode.unsupported_format", ["format"] = format };
        long offset = (long)y * rowPitch + (long)x * bpt;
        if (offset < 0 || offset + bpt > data.Length)
            return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "pixel.out_of_range" };
        var texel = data.Slice((int)offset, bpt);
        TextureImage img;
        try { img = TextureImage.Decode(texel, format, 1, 1, bpt, normalize: false); }
        catch (TextureDecodeException ex) { return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = ex.Code, ["format"] = format }; }
        bool integral = img.Channels.All(c => c.Kind is ChannelKind.Unorm or ChannelKind.Snorm or ChannelKind.Uint or ChannelKind.Sint);
        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["layout"] = img.Layout,
            ["channels"] = new JsonArray(img.Channels.Select(c => (JsonNode)JsonValue.Create(c.Name)!).ToArray()),
            ["value"] = integral
                ? new JsonArray(img.Values.Select(v => (JsonNode)JsonValue.Create((long)v)!).ToArray())
                : Floats(img.Values),
            ["rawHex"] = Convert.ToHexString(texel),
        };
    }

    /// <summary>The value domain of BC texels in <see cref="Decode"/> output.</summary>
    private static string Domain(BcKind k) => k switch
    {
        BcKind.BC4Snorm or BcKind.BC5Snorm => "snorm-float", // normalised floats in [-1, 1]
        BcKind.BC6HUf16 or BcKind.BC6HSf16 => "float16",     // half-precision values as numbers
        _ => "unorm8",                                       // 0..255
    };

    private static JsonObject DecodeBlockTexel(ReadOnlySpan<byte> data, string format, int rowPitch, int x, int y)
    {
        if (BcDecoder.Parse(format) is not { } kind)
            return new JsonObject
            {
                ["x"] = x, ["y"] = y, ["error"] = "decode.unsupported_format", ["format"] = format,
                ["note"] = "Typeless BC4/BC5/BC6H: signedness is unknown without a view format.",
            };
        int bb = BcDecoder.BlockBytes(kind);
        long offset = (long)(y / 4) * rowPitch + (long)(x / 4) * bb;
        if (offset < 0 || offset + bb > data.Length)
            return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "pixel.out_of_range" };
        var block = data.Slice((int)offset, bb);
        int t = (y % 4) * 4 + x % 4, n = BcDecoder.Channels(kind);
        string[] channels = n switch { 1 => new[] { "r" }, 2 => new[] { "r", "g" }, 3 => new[] { "r", "g", "b" }, _ => new[] { "r", "g", "b", "a" } };
        JsonArray value;
        switch (kind)
        {
            case BcKind.BC4Snorm or BcKind.BC5Snorm:
            {
                Span<float> v = stackalloc float[32];
                BcDecoder.DecodeSnorm(kind, block, v);
                var vals = new double[n];
                for (int c = 0; c < n; c++) vals[c] = v[t * n + c];
                value = Floats(vals);
                break;
            }
            case BcKind.BC6HUf16 or BcKind.BC6HSf16:
            {
                Span<ushort> h = stackalloc ushort[48];
                BcDecoder.DecodeBc6h(block, kind == BcKind.BC6HSf16, h);
                var vals = new double[3];
                for (int c = 0; c < 3; c++) vals[c] = (double)BitConverter.UInt16BitsToHalf(h[t * 3 + c]);
                value = Floats(vals);
                break;
            }
            default:
            {
                Span<byte> rgba = stackalloc byte[64];
                BcDecoder.DecodeUnorm8(kind, block, rgba);
                var vals = new JsonNode[n];
                for (int c = 0; c < n; c++) vals[c] = JsonValue.Create(rgba[t * 4 + c]);
                value = new JsonArray(vals);
                break;
            }
        }
        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["layout"] = BcDecoder.Name(kind),
            ["channels"] = new JsonArray(channels.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["value"] = value,
            ["domain"] = Domain(kind),
            ["block"] = new JsonObject { ["x"] = x / 4, ["y"] = y / 4, ["byteOffset"] = offset, ["texel"] = t },
            ["rawHex"] = Convert.ToHexString(block),
        };
    }

    /// <summary>
    /// Decodes a whole BC texture to 8-bit RGBA (cropped to width × height), or returns null for
    /// formats without an 8-bit mapping (BC6H is HDR; ambiguous TYPELESS) or too little data.
    /// BC4 → gray (r, r, r, 255); BC5 → (r, g, 0, 255); SNORM channels map [-1, 1] to round((v + 1) · 127.5).
    /// </summary>
    public static byte[]? DecodeBcToRgba8(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, out string? encoding)
    {
        encoding = null;
        if (BcDecoder.Parse(format) is not { } kind || kind is BcKind.BC6HUf16 or BcKind.BC6HSf16) return null;
        int bb = BcDecoder.BlockBytes(kind), bw = (width + 3) / 4, bh = (height + 3) / 4;
        if (width <= 0 || height <= 0 || rowPitch < bw * bb || (long)(bh - 1) * rowPitch + (long)bw * bb > data.Length) return null;
        var outp = new byte[width * height * 4];
        Span<byte> rgba = stackalloc byte[64];
        Span<float> sn = stackalloc float[32];
        bool snorm = kind is BcKind.BC4Snorm or BcKind.BC5Snorm;
        int n = BcDecoder.Channels(kind);
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                var block = data.Slice(by * rowPitch + bx * bb, bb);
                if (snorm)
                {
                    BcDecoder.DecodeSnorm(kind, block, sn);
                    for (int i = 0; i < 16; i++)
                    {
                        rgba[i * 4] = 0; rgba[i * 4 + 1] = 0; rgba[i * 4 + 2] = 0; rgba[i * 4 + 3] = 255;
                        for (int c = 0; c < n; c++) rgba[i * 4 + c] = (byte)Math.Round((sn[i * n + c] + 1f) * 127.5f);
                    }
                }
                else BcDecoder.DecodeUnorm8(kind, block, rgba);
                for (int i = 0; i < 16; i++)
                {
                    int px = bx * 4 + i % 4, py = by * 4 + i / 4;
                    if (px >= width || py >= height) continue; // crop partial edge blocks
                    int d = (py * width + px) * 4;
                    if (n == 1) { outp[d] = outp[d + 1] = outp[d + 2] = rgba[i * 4]; outp[d + 3] = 255; }
                    else for (int c = 0; c < 4; c++) outp[d + c] = rgba[i * 4 + c];
                }
            }
        string name = BcDecoder.Name(kind);
        encoding = n switch
        {
            1 => $"{name} r -> gray",
            2 => $"{name} r,g -> rgb (b = 0)",
            _ => $"{name} -> rgba8",
        } + (snorm ? ", snorm [-1,1] -> round((v+1)*127.5)" : "");
        return outp;
    }

    /// <summary>Writes an 8-bit RGBA PNG for RGBA8/BGRA8 and BC1–BC5/BC7 formats; returns false for anything else.</summary>
    public static bool TryWritePng(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, string path) =>
        TryWritePng(data, format, width, height, rowPitch, path, out _);

    /// <summary>As above; <paramref name="encoding"/> names how texels became 8-bit RGBA.</summary>
    public static bool TryWritePng(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, string path, out string? encoding)
    {
        byte[] raw;
        if (BcDecoder.IsBlockCompressed(format))
        {
            var rgba = DecodeBcToRgba8(data, format, width, height, rowPitch, out encoding);
            if (rgba == null) return false;
            raw = new byte[height * (1 + width * 4)]; // filter byte 0 (none) per row
            for (int y = 0; y < height; y++)
                rgba.AsSpan(y * width * 4, width * 4).CopyTo(raw.AsSpan(y * (1 + width * 4) + 1));
        }
        else
        {
            var layout = Find(format, out string key);
            encoding = null;
            if (layout == null || key is not ("R8G8B8A8" or "B8G8R8A8")) return false;
            encoding = key == "B8G8R8A8" ? "bgra8 -> rgba8" : "rgba8";
            raw = new byte[height * (1 + width * 4)];
            for (int y = 0; y < height; y++)
            {
                int dst = y * (1 + width * 4);
                raw[dst++] = 0; // filter: none
                for (int x = 0; x < width; x++)
                {
                    var t = data.Slice(y * rowPitch + x * 4, 4);
                    if (key == "B8G8R8A8") { raw[dst++] = t[2]; raw[dst++] = t[1]; raw[dst++] = t[0]; raw[dst++] = t[3]; }
                    else { raw[dst++] = t[0]; raw[dst++] = t[1]; raw[dst++] = t[2]; raw[dst++] = t[3]; }
                }
            }
        }
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
        Chunk(fs, "IHDR", ihdr);
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
            Chunk(fs, "IDAT", ms.ToArray());
        }
        Chunk(fs, "IEND", Array.Empty<byte>());
        return true;
    }

    private static void Chunk(Stream s, string type, byte[] body)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        s.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(body);
        uint crc = Crc32(typeBytes, body);
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, crc);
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
