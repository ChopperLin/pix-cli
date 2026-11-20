using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// Identity sidecar next to a buffer .bin written by gpu.resource / gpu.resource-batch (same role
/// as the texture atoms' .texture.json): capture, event, resource, before/after, size, SHA-256.
/// </summary>
internal static class BufferArtifacts
{
    public const string SidecarSchema = "pix-cli-buffer/1";

    public static string SidecarPath(string bin) => Path.ChangeExtension(bin, null) + ".buffer.json";

    public static JsonObject WriteSidecar(string binPath, GpuPixtool.Run run, OperationContext context, JsonObject queue, GpuEvent ev, JsonObject data, bool before)
    {
        var meta = new JsonObject
        {
            ["schema"] = SidecarSchema,
            ["capture"] = run.Capture.ToKey(),
            ["pix"] = run.Install.ToProvenance(),
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["resource"] = data["resource"]?.DeepClone(),
            ["beforeEvent"] = before,
            ["analysisFlags"] = context.Args.Get("analysis-flags"),
            ["artifact"] = data["artifact"]?.DeepClone(),
        };
        File.WriteAllText(SidecarPath(binPath), meta.ToJsonString());
        return meta;
    }

    /// <summary>
    /// Bytes of one artifact plus what is known about where they came from. A .buffer.json or
    /// .texture.json sidecar is verified (size, SHA-256) and is the identity; without one the
    /// identity is explicitly unknown (only the file's own hash is a fact).
    /// </summary>
    public static (byte[] Bytes, JsonObject Source) Load(string path)
    {
        string bin = Path.GetFullPath(path);
        if (bin.EndsWith(".buffer.json", StringComparison.OrdinalIgnoreCase)) bin = bin[..^".buffer.json".Length] + ".bin";
        else if (bin.EndsWith(".texture.json", StringComparison.OrdinalIgnoreCase)) bin = bin[..^".texture.json".Length] + ".bin";
        if (!File.Exists(bin)) throw new PixCliException(ErrorCodes.CaptureNotFound, $"No artifact at {bin}.");
        byte[] bytes = File.ReadAllBytes(bin);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var file = new JsonObject { ["path"] = bin, ["bytes"] = bytes.LongLength, ["sha256"] = sha };
        foreach (var (sidecar, schema) in new[] { (SidecarPath(bin), SidecarSchema), (Path.ChangeExtension(bin, null) + ".texture.json", TextureInputs.SidecarSchema) })
        {
            if (!File.Exists(sidecar)) continue;
            var meta = JsonNode.Parse(File.ReadAllText(sidecar))!.AsObject();
            if (meta["schema"]?.GetValue<string>() != schema)
                throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{sidecar} is not a {schema} sidecar.");
            if (bytes.LongLength != meta["artifact"]?["bytes"]?.GetValue<long>() || sha != meta["artifact"]?["sha256"]?.GetValue<string>()?.ToLowerInvariant())
                throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{bin} changed since it was read: size or SHA-256 differ from {Path.GetFileName(sidecar)}.");
            var source = meta.DeepClone().AsObject();
            source["artifact"] = file;
            source["identity"] = "verified sidecar " + Path.GetFileName(sidecar);
            return (bytes, source);
        }
        return (bytes, new JsonObject
        {
            ["artifact"] = file,
            ["identity"] = "unknown",
            ["identityNote"] = "No .buffer.json / .texture.json sidecar next to the file (written by gpu.resource / gpu.resource-batch since batch V): capture, event and resource are not known to pix-cli, only the bytes.",
        });
    }
}

/// <summary>
/// U9: element-wise comparison of two buffer artifacts (bytes from gpu.resource / gpu.resource-batch,
/// or any .bin) read with one element format. Differences are exact (bitwise per component) unless
/// --abs-tolerance is given for float formats. No PIX process; reads only the two files.
/// </summary>
internal sealed class GpuBufferCompareOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.buffer-compare",
        "Compare two buffer artifacts (gpu.resource / gpu.resource-batch .bin files) element by element with one format (float|uint|int|half with 1-4 components, e.g. float4), stride and offset: element counts, differing / equal totals, per-component difference counts and max |a-b|, differing index ranges, differing elements with indices and both values (paged). Exact per-component bit compare unless --abs-tolerance. Starts no PIX process.",
        "wrapper", "none", "cli",
        new[]
        {
            new ParameterSpec("a-artifact", "path", true, "Side A: a .bin (its .buffer.json / .texture.json sidecar, if present, is verified and gives the identity)."),
            new ParameterSpec("b-artifact", "path", true, "Side B: a .bin, as side A."),
            new ParameterSpec("format", "string", true, "Element format: float, float2..float4, uint, uint2..uint4, int, int2..int4, half, half2..half4 (little-endian)."),
            new ParameterSpec("stride", "int", false, "Bytes per element (>= the format's size; bytes after the format are padding, compared separately). Default: the format's size."),
            new ParameterSpec("offset", "int", false, "Byte offset of element 0 in both artifacts.", "0"),
            new ParameterSpec("b-offset", "int", false, "Byte offset of element 0 in side B. Default: --offset."),
            new ParameterSpec("count", "int", false, "Elements compared at most. Default: every element both sides hold."),
            new ParameterSpec("abs-tolerance", "string", false, "Float formats only: components with finite |a-b| <= this count as equal (non-finite values must match bit for bit). Default: exact bit compare."),
            new ParameterSpec("max-ranges", "int", false, "Differing index ranges listed (totals are exact).", "50"),
            Page.CursorParameter,
            Page.LimitParameter,
        },
        new[] { "G3.4" });

    internal sealed record ElementFormat(string Name, char Kind, int Components, int ComponentBytes)
    {
        public int Bytes => Components * ComponentBytes;
        public bool IsFloat => Kind is 'f' or 'h';
    }

    internal static ElementFormat ParseFormat(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--format is required, e.g. float4 or uint.");
        string t = s.Trim().ToLowerInvariant();
        foreach (var (prefix, kind, size) in new[] { ("float", 'f', 4), ("uint", 'u', 4), ("int", 'i', 4), ("half", 'h', 2) })
        {
            if (!t.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rest = t[prefix.Length..];
            int n = rest.Length == 0 ? 1 : rest.Length == 1 && rest[0] is >= '1' and <= '4' ? rest[0] - '0' : 0;
            if (n == 0) break;
            return new ElementFormat(prefix + (n == 1 ? "" : n.ToString(CultureInfo.InvariantCulture)), kind, n, size);
        }
        throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--format must be float|uint|int|half with an optional component count 2..4 (e.g. float4), got '{s}'.");
    }

    private static readonly string[] ComponentNames = { "x", "y", "z", "w" };

    internal sealed record Options(ElementFormat Format, int Stride, int OffsetA, int OffsetB, long? Count, double? Tolerance, int MaxRanges);

    internal sealed record Difference(long Index, long ByteOffsetA, long ByteOffsetB, double[] A, double[] B, int[] Components);

    internal sealed class Result
    {
        public long ElementsA, ElementsB, Compared, Differing, PaddingDiffers;
        public long[] DifferingByComponent = Array.Empty<long>();
        public double?[] MaxAbsDiff = Array.Empty<double?>();
        public readonly List<Difference> Differences = new();
        public readonly List<(long First, long Last)> Ranges = new();
        public long TrailingBytesA, TrailingBytesB;
    }

    private static double Read(ReadOnlySpan<byte> b, ElementFormat f) => f.Kind switch
    {
        'f' => BinaryPrimitives.ReadSingleLittleEndian(b),
        'h' => (double)BinaryPrimitives.ReadHalfLittleEndian(b),
        'u' => BinaryPrimitives.ReadUInt32LittleEndian(b),
        _ => BinaryPrimitives.ReadInt32LittleEndian(b),
    };

    internal static Result Compare(byte[] a, byte[] b, Options o)
    {
        var f = o.Format;
        long Elements(long length, int offset) => length < offset + f.Bytes ? 0 : (length - offset - f.Bytes) / o.Stride + 1;
        var r = new Result
        {
            ElementsA = Elements(a.LongLength, o.OffsetA),
            ElementsB = Elements(b.LongLength, o.OffsetB),
            DifferingByComponent = new long[f.Components],
            MaxAbsDiff = new double?[f.Components],
        };
        r.TrailingBytesA = Math.Max(0, a.LongLength - o.OffsetA - (r.ElementsA == 0 ? 0 : (r.ElementsA - 1) * o.Stride + f.Bytes));
        r.TrailingBytesB = Math.Max(0, b.LongLength - o.OffsetB - (r.ElementsB == 0 ? 0 : (r.ElementsB - 1) * o.Stride + f.Bytes));
        long n = Math.Min(r.ElementsA, r.ElementsB);
        if (o.Count != null) n = Math.Min(n, o.Count.Value);
        r.Compared = n;
        int padding = o.Stride - f.Bytes;
        for (long i = 0; i < n; i++)
        {
            long pa = o.OffsetA + i * o.Stride, pb = o.OffsetB + i * o.Stride;
            List<int>? diff = null;
            for (int c = 0; c < f.Components; c++)
            {
                var sa = a.AsSpan((int)(pa + c * f.ComponentBytes), f.ComponentBytes);
                var sb = b.AsSpan((int)(pb + c * f.ComponentBytes), f.ComponentBytes);
                bool same = sa.SequenceEqual(sb);
                if (!same && f.IsFloat)
                {
                    double va = Read(sa, f), vb = Read(sb, f);
                    if (double.IsFinite(va) && double.IsFinite(vb))
                    {
                        double d = Math.Abs(va - vb);
                        if (r.MaxAbsDiff[c] == null || d > r.MaxAbsDiff[c]) r.MaxAbsDiff[c] = d;
                        if (o.Tolerance != null && d <= o.Tolerance.Value) same = true;
                    }
                }
                else if (!same)
                {
                    double d = Math.Abs(Read(sa, f) - Read(sb, f));
                    if (r.MaxAbsDiff[c] == null || d > r.MaxAbsDiff[c]) r.MaxAbsDiff[c] = d;
                }
                if (same) continue;
                (diff ??= new List<int>()).Add(c);
                r.DifferingByComponent[c]++;
            }
            if (padding > 0 && pa + o.Stride <= a.LongLength && pb + o.Stride <= b.LongLength
                && !a.AsSpan((int)(pa + f.Bytes), padding).SequenceEqual(b.AsSpan((int)(pb + f.Bytes), padding)))
                r.PaddingDiffers++;
            if (diff == null) continue;
            r.Differing++;
            if (r.Ranges.Count > 0 && r.Ranges[^1].Last == i - 1) r.Ranges[^1] = (r.Ranges[^1].First, i);
            else r.Ranges.Add((i, i));
            var va2 = new double[f.Components];
            var vb2 = new double[f.Components];
            for (int c = 0; c < f.Components; c++)
            {
                va2[c] = Read(a.AsSpan((int)(pa + c * f.ComponentBytes), f.ComponentBytes), f);
                vb2[c] = Read(b.AsSpan((int)(pb + c * f.ComponentBytes), f.ComponentBytes), f);
            }
            r.Differences.Add(new Difference(i, pa, pb, va2, vb2, diff.ToArray()));
        }
        return r;
    }

    private static JsonNode Value(double v, ElementFormat f) =>
        !f.IsFloat ? JsonValue.Create((long)v) : double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(double.IsNaN(v) ? "NaN" : v > 0 ? "+Inf" : "-Inf");

    private JsonArray Values(double[] v, ElementFormat f) => new(v.Select(x => Value(x, f)).ToArray());

    public JsonNode Execute(OperationContext context)
    {
        context.Provenance["source"] = "cli (bytes of two artifact files; no PIX process)";
        string aPath = context.Args.Get("a-artifact") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--a-artifact is required.");
        string bPath = context.Args.Get("b-artifact") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--b-artifact is required.");
        var format = ParseFormat(context.Args.Get("format"));
        int stride = context.GetInt("stride", format.Bytes, 1, int.MaxValue);
        if (stride < format.Bytes)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--stride {stride} is smaller than {format.Name}'s {format.Bytes} bytes.");
        int offset = context.GetInt("offset", 0, 0, int.MaxValue);
        int bOffset = context.GetInt("b-offset", offset, 0, int.MaxValue);
        long? count = context.Args.Get("count") != null ? context.GetInt("count", 0, 0, int.MaxValue) : null;
        double? tol = null;
        if (context.Args.Get("abs-tolerance") is { } ts)
        {
            if (!format.IsFloat) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--abs-tolerance applies to float and half formats only.");
            tol = double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) && t >= 0 && double.IsFinite(t) ? t
                : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--abs-tolerance must be a finite number >= 0, got '{ts}'.");
        }
        int maxRanges = context.GetInt("max-ranges", 50, 0, 100_000);
        var page = Page.From(context);

        var (a, sourceA) = BufferArtifacts.Load(aPath);
        var (b, sourceB) = BufferArtifacts.Load(bPath);
        var r = Compare(a, b, new Options(format, stride, offset, bOffset, count, tol, maxRanges));

        var components = new JsonArray();
        for (int c = 0; c < format.Components; c++)
            components.Add(new JsonObject
            {
                ["component"] = ComponentNames[c],
                ["byteOffsetInElement"] = c * format.ComponentBytes,
                ["differing"] = r.DifferingByComponent[c],
                ["maxAbsDifference"] = r.MaxAbsDiff[c],
            });
        var diffs = page.Apply(r.Differences, d => new JsonObject
        {
            ["index"] = d.Index,
            ["byteOffsetA"] = d.ByteOffsetA,
            ["byteOffsetB"] = d.ByteOffsetB,
            ["a"] = Values(d.A, format),
            ["b"] = Values(d.B, format),
            ["differingComponents"] = new JsonArray(d.Components.Select(c => (JsonNode)JsonValue.Create(ComponentNames[c])!).ToArray()),
        }, "items");
        return new JsonObject
        {
            ["a"] = sourceA,
            ["b"] = sourceB,
            ["layout"] = new JsonObject
            {
                ["format"] = format.Name,
                ["formatBytes"] = format.Bytes,
                ["stride"] = stride,
                ["paddingBytesPerElement"] = stride - format.Bytes,
                ["offsetA"] = offset,
                ["offsetB"] = bOffset,
                ["countLimit"] = count,
                ["comparison"] = tol == null ? "exact (bitwise per component)" : $"finite components equal within |a-b| <= {tol.Value.ToString("R", CultureInfo.InvariantCulture)}; non-finite bit for bit",
            },
            ["summary"] = new JsonObject
            {
                ["elementsA"] = r.ElementsA,
                ["elementsB"] = r.ElementsB,
                ["compared"] = r.Compared,
                ["differing"] = r.Differing,
                ["equal"] = r.Compared - r.Differing,
                ["onlyInA"] = Math.Max(0, r.ElementsA - r.Compared),
                ["onlyInB"] = Math.Max(0, r.ElementsB - r.Compared),
                ["trailingBytesA"] = r.TrailingBytesA,
                ["trailingBytesB"] = r.TrailingBytesB,
                ["elementsWithDifferingPadding"] = stride > format.Bytes ? r.PaddingDiffers : null,
                ["identicalFiles"] = a.AsSpan().SequenceEqual(b),
            },
            ["components"] = components,
            ["differingRanges"] = new JsonObject
            {
                ["total"] = r.Ranges.Count,
                ["returned"] = Math.Min(maxRanges, r.Ranges.Count),
                ["truncated"] = r.Ranges.Count > maxRanges,
                ["items"] = new JsonArray(r.Ranges.Take(maxRanges).Select(x => (JsonNode)new JsonObject { ["first"] = x.First, ["last"] = x.Last, ["count"] = x.Last - x.First + 1 }).ToArray()),
            },
            ["differences"] = diffs,
            ["note"] = "Element i starts at offset + i * stride. maxAbsDifference is over components whose bits differ (finite pairs for float formats). onlyInA / onlyInB are elements one side holds beyond the other. NaN / Inf are strings.",
        };
    }
}
