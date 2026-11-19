using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace PixCli.Captures;

/// <summary>
/// Decodes one texel of common DXGI formats from a subresource read back by the PIX API.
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

    public static int? BytesPerTexel(string format) => Find(format, out _)?.Bytes;

    public static JsonObject Decode(ReadOnlySpan<byte> data, string format, int rowPitch, int x, int y)
    {
        var layout = Find(format, out string key);
        if (layout == null)
            return new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "decode.unsupported_format", ["format"] = format };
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

    /// <summary>Writes an 8-bit RGBA PNG for RGBA8/BGRA8 formats; returns false for anything else.</summary>
    public static bool TryWritePng(ReadOnlySpan<byte> data, string format, int width, int height, int rowPitch, string path)
    {
        var layout = Find(format, out string key);
        if (layout == null || key is not ("R8G8B8A8" or "B8G8R8A8")) return false;
        var raw = new byte[height * (1 + width * 4)];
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
