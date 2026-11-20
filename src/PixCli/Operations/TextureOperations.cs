using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>One texture subresource's bytes plus the identity of where they came from.</summary>
internal sealed record TextureInput(JsonObject Source, byte[] Bytes, string StoredFormat, int Width, int Height, int RowPitch)
{
    /// <summary>Decodes with the stored format, or the caller's --interpret-as (same bytes per texel required).</summary>
    public (TextureImage Image, JsonObject Decode) Decode(string? interpretAs, bool normalize)
    {
        string format = StoredFormat;
        var info = new JsonObject { ["storedFormat"] = StoredFormat };
        if (interpretAs != null)
        {
            string want = interpretAs.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal) ? interpretAs : "DXGI_FORMAT_" + interpretAs;
            bool bcStored = BcDecoder.IsBlockCompressed(StoredFormat), bcWant = BcDecoder.IsBlockCompressed(want);
            if (bcStored != bcWant)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--interpret-as {interpretAs} does not match the stored layout {StoredFormat} (block-compressed vs not).");
            if (!bcWant)
            {
                int? want1 = TextureImage.BytesPerTexel(want);
                int? stored1 = TextureImage.BytesPerTexel(StoredFormat) ?? TypelessBytes(StoredFormat);
                if (want1 == null)
                    throw new PixCliException(ErrorCodes.ResourceFormatUnsupported, $"--interpret-as {interpretAs} is not a format the texture decoder supports.");
                if (stored1 != null && stored1 != want1)
                    throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--interpret-as {interpretAs} has {want1} bytes per texel; the stored format {StoredFormat} has {stored1}.");
            }
            format = want;
            info["interpretedAs"] = want;
        }
        try
        {
            var img = TextureImage.Decode(Bytes, format, Width, Height, RowPitch, normalize);
            info["decoded"] = img.Describe();
            return (img, info);
        }
        catch (TextureDecodeException ex)
        {
            throw new PixCliException(ex.Code == "decode.typeless_format" || ex.Code == "decode.unsupported_format" ? ErrorCodes.ResourceFormatUnsupported : ErrorCodes.ArtifactInvalid,
                ex.Message, ex.Code == "decode.typeless_format" ? PixCliException.RecoveryAction("interpret_as", "Pass --interpret-as <view format>, e.g. R16G16B16A16_FLOAT for an R16G16B16A16_TYPELESS resource; gpu.state / gpu.bindings show the view formats.") : null,
                new JsonObject { ["decodeError"] = ex.Code, ["format"] = format });
        }
    }

    private static int? TypelessBytes(string format)
    {
        string f = TextureImage.Strip(format);
        if (!f.EndsWith("_TYPELESS", StringComparison.Ordinal)) return null;
        return TextureImage.BytesPerTexel(f[..^"_TYPELESS".Length] + "_UINT") ?? TextureImage.BytesPerTexel(f[..^"_TYPELESS".Length] + "_FLOAT");
    }
}

/// <summary>
/// Where texture atoms get bytes: a replay read through the PIX API (same scope as gpu.resource),
/// or an artifact a previous call wrote (its sidecar <c>.texture.json</c> carries the identity and
/// SHA-256; read once, reduce many times). Side B of a comparison inherits every scope group it
/// does not set itself from side A.
/// </summary>
internal static class TextureInputs
{
    public const string SidecarSchema = "pix-cli-texture/1";

    private static readonly string[][] Groups =
    {
        new[] { "capture" }, new[] { "index", "global-id", "expect-name" }, new[] { "api-object-id", "resource-name" },
        new[] { "subresource" }, new[] { "before" }, new[] { "queue-id" },
    };

    public static ParameterSpec[] Scope(string prefix, string side) => new[]
    {
        new ParameterSpec(prefix + "artifact", "path", false, $"{side}: a texture .bin written by gpu.resource or a texture atom (its .texture.json sidecar is required and verified). Instead of the replay scope."),
        new ParameterSpec(prefix + "capture", "path", false, $"{side}: GPU capture (.wpix). Never modified; read on a run-local copy."),
        new ParameterSpec(prefix + "index", "int", false, $"{side}: event index of the GPU work item. One of --{prefix}index / --{prefix}global-id."),
        new ParameterSpec(prefix + "global-id", "int", false, $"{side}: Global ID of the GPU work item."),
        new ParameterSpec(prefix + "expect-name", "string", false, $"{side}: fail with event.name_mismatch unless the event has exactly this name."),
        new ParameterSpec(prefix + "api-object-id", "int", false, $"{side}: resource id (gpu.resources). One of --{prefix}api-object-id / --{prefix}resource-name."),
        new ParameterSpec(prefix + "resource-name", "string", false, $"{side}: exact debug name; must identify exactly one resource."),
        new ParameterSpec(prefix + "subresource", "int", false, $"{side}: texture subresource index.", prefix == "" ? "0" : "side A's"),
        new ParameterSpec(prefix + "before", "bool", false, $"{side}: true reads the contents immediately before the event.", prefix == "" ? "false" : "side A's"),
        new ParameterSpec(prefix + "queue-id", "int", false, $"{side}: PIX API queue id. Default: the first non-CPU queue."),
    };

    private static string? Get(OperationContext context, string prefix, string name)
    {
        if (prefix == "") return context.Args.Get(name);
        var group = Groups.First(g => g.Contains(name));
        bool own = group.Any(g => context.Args.Get(prefix + g) != null);
        return own ? context.Args.Get(prefix + name) : context.Args.Get(name);
    }

    public static TextureInput Load(OperationContext context, string operation, string prefix)
    {
        string? artifact = context.Args.Get(prefix + "artifact");
        if (artifact != null)
        {
            if (Groups.SelectMany(g => g).Any(n => context.Args.Get(prefix + n) != null))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{prefix}artifact excludes the replay scope options of the same side.");
            return FromArtifact(artifact);
        }
        return FromReplay(context, operation, prefix);
    }

    public static TextureInput FromArtifact(string path)
    {
        string full = Path.GetFullPath(path);
        string bin = full.EndsWith(".texture.json", StringComparison.OrdinalIgnoreCase) ? full[..^".texture.json".Length] + ".bin" : full;
        string sidecar = Path.ChangeExtension(bin, null) + ".texture.json";
        if (!File.Exists(bin)) throw new PixCliException(ErrorCodes.CaptureNotFound, $"No texture artifact at {bin}.");
        if (!File.Exists(sidecar))
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{bin} has no {Path.GetFileName(sidecar)} sidecar: its identity (capture, event, resource, footprint) is unknown.",
                PixCliException.RecoveryAction("reread", "Read the texture again with gpu.resource or a texture atom; both write the sidecar."));
        var meta = JsonNode.Parse(File.ReadAllText(sidecar))!.AsObject();
        if (meta["schema"]?.GetValue<string>() != SidecarSchema)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{sidecar} is not a {SidecarSchema} sidecar.");
        byte[] bytes = File.ReadAllBytes(bin);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        if (bytes.LongLength != meta["artifact"]!["bytes"]!.GetValue<long>() || sha != meta["artifact"]!["sha256"]!.GetValue<string>())
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"{bin} changed since it was read: size or SHA-256 differ from its sidecar.");
        var fp = meta["footprint"]!.AsObject();
        var source = meta.DeepClone().AsObject();
        source["from"] = "artifact";
        source["artifact"]!["path"] = bin;
        return new TextureInput(source, bytes, fp["format"]!.GetValue<string>(), fp["width"]!.GetValue<int>(), fp["height"]!.GetValue<int>(), fp["rowPitch"]!.GetValue<int>());
    }

    private static TextureInput FromReplay(OperationContext context, string operation, string prefix)
    {
        string capture = Get(context, prefix, "capture")
            ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Side {(prefix == "" ? "A" : "B")} needs --{prefix}artifact or --{prefix}capture.");
        string? indexArg = Get(context, prefix, "index"), gidArg = Get(context, prefix, "global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Pass exactly one of --{prefix}index or --{prefix}global-id.");
        string? idArg = Get(context, prefix, "api-object-id"), nameArg = Get(context, prefix, "resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Pass exactly one of --{prefix}api-object-id or --{prefix}resource-name.");
        string? sub = Get(context, prefix, "subresource");
        uint subresource = sub == null ? 0 : uint.TryParse(sub, NumberStyles.None, CultureInfo.InvariantCulture, out uint s) ? s
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{prefix}subresource must be a non-negative integer.");
        bool before = Get(context, prefix, "before") is { } b && (bool.TryParse(b, out bool bv) ? bv : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{prefix}before must be true or false."));
        string? q = Get(context, prefix, "queue-id");
        uint? queueId = q == null ? null : uint.TryParse(q, out uint qv) ? qv : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{prefix}queue-id must be a non-negative integer.");

        GpuApi.Label(context);
        using var run = GpuPixtool.Prepare(context, operation, capture, prefix == "" ? "capture" : "captureB");
        var (queue, events) = GpuApi.LoadEvents(context, run, queueId);
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.");
        if (Get(context, prefix, "expect-name") is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{prefix}api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);

        string label = $"gid{ev.GlobalId}-res{resourceId}-sub{subresource}-{(before ? "before" : "after")}";
        string binPath = run.Artifact(label + ".bin");
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.resource-bytes");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["index"] = ev.Index;
        request["expectName"] = ev.Name;
        request["apiObjectId"] = resourceId;
        request["subresource"] = subresource;
        request["beforeEvent"] = before;
        request["outPath"] = Path.GetFullPath(binPath);
        var data = GpuApi.Request(context, run, "resource-bytes", request);
        if (data["kind"]?.GetValue<string>() != "texture")
            throw new PixCliException(ErrorCodes.ResourceNotTexture, $"Resource {resourceId} is a {data["kind"]}, not a texture; use gpu.resource for its bytes.");
        byte[] bytes = File.ReadAllBytes(binPath);
        if (bytes.LongLength != data["artifact"]!["bytes"]!.GetValue<long>())
            throw new PixCliException(ErrorCodes.ArtifactInvalid, "Resource bytes file size differs from the host's report.");
        var meta = WriteSidecar(binPath, run, context, queue, ev, data);
        var source = meta.DeepClone().AsObject();
        source["from"] = "replay";
        source["apiHost"] = context.Provenance["apiHost"]?.DeepClone();
        var fp = data["footprint"]!.AsObject();
        return new TextureInput(source, bytes, fp["format"]!.GetValue<string>(), fp["width"]!.GetValue<int>(), fp["height"]!.GetValue<int>(), fp["rowPitch"]!.GetValue<int>());
    }

    /// <summary>Identity sidecar next to a texture .bin, so later calls can reduce it without another replay.</summary>
    public static JsonObject WriteSidecar(string binPath, GpuPixtool.Run run, OperationContext context, JsonObject queue, GpuEvent ev, JsonObject data)
    {
        var meta = new JsonObject
        {
            ["schema"] = SidecarSchema,
            ["capture"] = run.Capture.ToKey(),
            ["pix"] = run.Install.ToProvenance(),
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["resource"] = data["resource"]?.DeepClone(),
            ["subresource"] = data["subresource"]?.DeepClone(),
            ["beforeEvent"] = data["beforeEvent"]?.DeepClone(),
            ["textureFormat"] = data["textureFormat"]?.DeepClone(),
            ["footprint"] = data["footprint"]?.DeepClone(),
            ["analysisFlags"] = context.Args.Get("analysis-flags"),
            ["artifact"] = data["artifact"]?.DeepClone(),
        };
        File.WriteAllText(Path.ChangeExtension(binPath, null) + ".texture.json", meta.ToJsonString());
        return meta;
    }

    public static readonly ParameterSpec InterpretAs = new("interpret-as", "string", false,
        "Decode the bytes as this DXGI format (required for TYPELESS resources, e.g. R16G16B16A16_FLOAT); must have the stored format's bytes per texel.");
    public static readonly ParameterSpec Domain = new("domain", "string", false,
        "normalized: UNORM/SNORM codes as [0,1] / [-1,1] (D3D rules, _SRGB not linearised); stored: integer codes. Floats and integers are unchanged.", "normalized");
    public static readonly ParameterSpec Region = new("region", "string", false, "Texel rectangle x,y,w,h. Default: the whole subresource.");

    public static bool Normalize(OperationContext context) => (context.Args.Get("domain") ?? "normalized") switch
    {
        "normalized" => true,
        "stored" => false,
        var d => throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--domain must be normalized or stored, got '{d}'."),
    };

    public static List<TexelRegion> Regions(string? spec, TextureImage img, int max)
    {
        if (string.IsNullOrWhiteSpace(spec)) return new List<TexelRegion> { TexelRegion.Whole(img) };
        var list = new List<TexelRegion>();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var v = part.Split(',', StringSplitOptions.TrimEntries);
            if (v.Length != 4 || !v.All(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--region entries are x,y,w,h (non-negative integers), separated by ';'; got '{part}'.");
            var n = v.Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (n[2] == 0 || n[3] == 0 || (long)n[0] + n[2] > img.Width || (long)n[1] + n[3] > img.Height)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--region {part} is empty or outside the {img.Width}x{img.Height} subresource.");
            list.Add(new TexelRegion(n[0], n[1], n[2], n[3]));
        }
        if (list.Count > max) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {max} regions per call.");
        return list;
    }

    public static int[] Channels(string? spec, TextureImage img, int? maxCount = null)
    {
        if (string.IsNullOrWhiteSpace(spec)) return Enumerable.Range(0, img.ChannelCount).ToArray();
        var names = GpuPixtool.SplitList(spec).ToList();
        if (maxCount != null && names.Count > maxCount)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {maxCount} channels here, got {names.Count}.");
        return names.Select(n => img.ChannelIndex(n) is int i and >= 0 ? i
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"The texture has no channel '{n}' (channels: {string.Join(",", img.Channels.Select(c => c.Name))}).")).ToArray();
    }

    public static double[] Doubles(OperationContext context, string name, string? fallback)
    {
        string? s = context.Args.Get(name) ?? fallback;
        if (string.IsNullOrWhiteSpace(s)) return Array.Empty<double>();
        return GpuPixtool.SplitList(s).Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && !double.IsNaN(d) ? d
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} entries must be numbers, got '{p}'.")).ToArray();
    }

    public static double? Double(OperationContext context, string name)
    {
        if (context.Args.Get(name) is not { } s) return null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be a finite number, got '{s}'.");
    }

    public static bool Bool(OperationContext context, string name, bool fallback)
    {
        if (context.Args.Get(name) is not { } s) return fallback;
        return bool.TryParse(s, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false.");
    }

    /// <summary>Called after the inputs are loaded (a replay read labels provenance as pix-api on the way).</summary>
    public static void Label(OperationContext context, params TextureInput[] inputs)
    {
        bool replay = inputs.Any(i => i.Source["from"]?.GetValue<string>() == "replay"), artifact = inputs.Any(i => i.Source["from"]?.GetValue<string>() == "artifact");
        context.Provenance["source"] = "wrapper over " + string.Join(" + ", new[] { replay ? "pix-api (texture bytes read by replay, as gpu.resource)" : null, artifact ? "saved texture artifact (sidecar identity, SHA-256 verified)" : null }.Where(x => x != null));
        context.Provenance["sourceSupport"] = "decoding and reductions are pix-cli's own, over bytes read through the official PIX API (GetTextureBytesFromResource)";
    }
}

/// <summary>
/// G3.11: exact statistics over a texture subresource region: per channel (and derived series such
/// as mean(r,g,b)) count, NaN / ±Inf / zero / denormal counts, min / max with coordinates, mean,
/// stddev, nearest-rank percentiles, counts above / below thresholds, top-N texels with coordinates.
/// Bytes from one replay read or a previous artifact; several regions per call.
/// </summary>
internal sealed class GpuTextureStatsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.texture-stats",
        "Exact statistics of a texture subresource (whole or regions): per channel and derived series (mean/max/min/sum/luma709 of channels): NaN/Inf/zero/denormal counts, min/max with coordinates, mean, stddev, nearest-rank percentiles, counts above/below thresholds, top-N texels. Bytes from a replay read (as gpu.resource) or a previous texture artifact.",
        "wrapper", "launchesProcesses", "pix-api | artifact",
        TextureInputs.Scope("", "Texture").Concat(new[]
        {
            TextureInputs.InterpretAs,
            TextureInputs.Domain,
            new ParameterSpec("region", "string", false, "Texel rectangles x,y,w,h separated by ';' (max 16). Default: the whole subresource."),
            new ParameterSpec("channels", "list", false, "Channels to reduce, e.g. r,g,b. Default: all."),
            new ParameterSpec("derive", "string", false, "Derived per-texel series separated by ';', e.g. mean(r,g,b);luma709(r,g,b);max(r,g,b)."),
            new ParameterSpec("texels", "string", false, "all, or nonzero: only texels where at least one selected channel != 0.", "all"),
            new ParameterSpec("percentiles", "list", false, "Nearest-rank percentiles.", "0,1,5,25,50,75,95,99,100"),
            new ParameterSpec("above", "list", false, "Thresholds: count texels with value > t per series."),
            new ParameterSpec("below", "list", false, "Thresholds: count texels with value < t per series."),
            new ParameterSpec("top", "int", false, "Top-N texels by --top-by (0..100).", "10"),
            new ParameterSpec("top-by", "string", false, "Series that ranks --top (a channel or a --derive name). Default: the first derived series, else the first channel."),
            new ParameterSpec("max-non-finite", "int", false, "NaN/Inf texels listed with coordinates (row-major; totals are exact).", "20"),
            new ParameterSpec("exclude-at-least", "string", false, "Drop texels where any selected channel is >= this value (sentinels such as a miss distance 10000 or a half-float 65024 fill); the excluded count is reported."),
            new ParameterSpec("pixel", "list", false, "Also return the decoded values of these texels x,y[;x,y...] (max 64), independent of regions and filters."),
            TextureOrigin.Parameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        }).ToArray(),
        new[] { "G3.11", "G3.6" });

    public JsonNode Execute(OperationContext context)
    {
        bool normalize = TextureInputs.Normalize(context);
        string texelsMode = context.Args.Get("texels") ?? "all";
        if (texelsMode is not ("all" or "nonzero")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--texels must be all or nonzero.");
        int top = context.GetInt("top", 10, 0, 100), maxNonFinite = context.GetInt("max-non-finite", 20, 0, 1000);
        var pct = TextureInputs.Doubles(context, "percentiles", "0,1,5,25,50,75,95,99,100");
        if (pct.Any(p => p < 0 || p > 100)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--percentiles must lie in [0, 100].");

        bool screen = TextureOrigin.Screen(context);
        var input = TextureInputs.Load(context, Spec.Name, "");
        TextureInputs.Label(context, input);
        var (img, decode) = input.Decode(context.Args.Get("interpret-as"), normalize);
        var regions = TextureInputs.Regions(TextureOrigin.Regions(context.Args.Get("region"), screen, img.Height), img, 16);
        var channels = TextureInputs.Channels(context.Args.Get("channels"), img);
        List<TextureSeries> derived;
        try
        {
            derived = (context.Args.Get("derive") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => TextureSeries.Parse(s, img)).ToList();
            if (derived.Count > 8) throw new ArgumentException("At most 8 derived series per call.");
        }
        catch (ArgumentException ex) { throw new PixCliException(ErrorCodes.UsageInvalidArgument, ex.Message); }
        TextureSeries? topBy = null;
        if (context.Args.Get("top-by") is { } tb)
        {
            topBy = derived.FirstOrDefault(d => d.Name == tb.Replace(" ", ""))
                ?? (img.ChannelIndex(tb) is int ci and >= 0 ? TextureSeries.Channel(img, ci)
                : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--top-by '{tb}' is neither a channel nor a --derive series."));
        }
        else if (derived.Count > 0) topBy = derived[0];
        var options = new TextureStats.Options(pct, TextureInputs.Doubles(context, "above", null), TextureInputs.Doubles(context, "below", null),
            top, topBy, texelsMode == "nonzero", maxNonFinite, TextureInputs.Double(context, "exclude-at-least"));
        var screenPixels = GpuResourceOperation.ParsePixels(context.Args.Get("pixel"));
        var pixels = TextureOrigin.Pixels(screenPixels, screen, img.Height, "--pixel");

        var result = new JsonObject
        {
            ["source"] = input.Source,
            ["decode"] = decode,
            ["origin"] = TextureOrigin.Describe(screen, img.Height),
            ["regions"] = new JsonArray(regions.Select(r => (JsonNode)TextureStats.Compute(img, r, channels, derived, options)).ToArray()),
            ["rules"] = "Row-major visit, Neumaier sums in double; min/max/mean/stddev(population)/percentiles over finite values only; NaN/+Inf/-Inf counted apart; "
                + "percentile = nearest rank ceil(p/100*N); zero: v == 0; denormal: finite non-zero |v| below the source format's smallest normal (float channels only, else null); "
                + "above: v > t (+Inf counts), below: v < t (-Inf counts); derived series are NaN if any input is NaN; top-N: largest finite first, ties by y then x.",
        };
        if (pixels.Count > 0)
        {
            var values = GpuResourceBatchOperation.PixelValues(img, pixels);
            result["pixels"] = screen ? TextureOrigin.Annotate(values, screenPixels) : values;
        }
        return result;
    }
}

/// <summary>
/// G3.12: a display PNG of any decodable texture format (float / HDR, UNORM16, R32, depth, integer,
/// BC) with an explicit mapping (channels, exposure, linear range or Reinhard, sRGB encode, palette
/// for one channel, special colours) recorded in the result and in the PNG's tEXt chunk.
/// </summary>
internal sealed class GpuTextureRenderOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.texture-render",
        "Display PNG of a texture subresource in any decodable format (float/HDR, UNORM16, R32, depth, integer, BC) with an explicit recorded mapping: channel selection, exposure, linear range (fixed, auto, percentile) or Reinhard, sRGB encode, false colour (turbo) or gray for one channel, NaN/Inf colours. Never the raw values (those stay in the bytes artifact).",
        "wrapper", "launchesProcesses", "pix-api | artifact",
        TextureInputs.Scope("", "Texture").Concat(new[]
        {
            TextureInputs.InterpretAs,
            TextureInputs.Domain,
            TextureInputs.Region,
            new ParameterSpec("channels", "list", false, "1-3 channels to display (1: palette; 2: (c0,c1,0); 3: rgb). Default: up to the first three channels."),
            new ParameterSpec("transform", "string", false, "linear (uses --range) or reinhard (v/(1+v) of max(v,0)). Default: reinhard for 2-3 float channels, else linear."),
            new ParameterSpec("range", "string", false, "linear range: lo,hi | auto (finite min..max of the shown channels) | percentile:lo,hi (nearest rank). Default: UNORM [0,1], SNORM [-1,1], else auto."),
            new ParameterSpec("exposure", "string", false, "Multiply values by 2^exposure before the transform.", "0"),
            new ParameterSpec("srgb-encode", "bool", false, "Apply the sRGB transfer curve before quantising (multi-channel or gray). Default: true for reinhard, else false."),
            new ParameterSpec("palette", "string", false, "Single channel: turbo (false colour) or gray.", "turbo"),
            new ParameterSpec("scale", "int", false, "Integer nearest-neighbour upscale (1..16).", "1"),
            TextureOrigin.Parameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        }).ToArray(),
        new[] { "G3.12" });

    public JsonNode Execute(OperationContext context)
    {
        bool normalize = TextureInputs.Normalize(context);
        int scale = context.GetInt("scale", 1, 1, 16);
        bool screen = TextureOrigin.Screen(context);
        var input = TextureInputs.Load(context, Spec.Name, "");
        TextureInputs.Label(context, input);
        var (img, decode) = input.Decode(context.Args.Get("interpret-as"), normalize);
        var region = TextureInputs.Regions(TextureOrigin.Regions(context.Args.Get("region"), screen, img.Height), img, 1)[0];
        if ((long)region.W * scale * region.H * scale > 64L * 1024 * 1024)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "The rendered image would exceed 64 Mpixel; reduce --region or --scale.");
        var mapping = Mapping(context, img, region, scale);
        string outPath = OutputPath(context, input, "render.png");
        var description = TextureRender.Render(img, region, mapping, outPath);
        var png = PngInfo.Validate(outPath);
        return new JsonObject
        {
            ["source"] = input.Source,
            ["decode"] = decode,
            ["origin"] = TextureOrigin.Describe(screen, img.Height),
            ["region"] = new JsonObject { ["x"] = region.X, ["y"] = region.Y, ["w"] = region.W, ["h"] = region.H, ["coordinates"] = "texture" },
            ["png"] = png,
            ["mapping"] = description,
            ["warning"] = "The PNG is a display rendering through the recorded mapping, not the texture's values; use gpu.texture-stats, gpu.resource --pixel or the bytes artifact for values.",
        };
    }

    internal static TextureRender.Mapping Mapping(OperationContext context, TextureImage img, TexelRegion region, int scale)
    {
        var channels = context.Args.Get("channels") != null
            ? TextureInputs.Channels(context.Args.Get("channels"), img, 3)
            : Enumerable.Range(0, Math.Min(3, img.ChannelCount)).Where(c => img.ChannelCount < 4 || img.Channels[c].Name != "a").ToArray();
        var kinds = channels.Select(c => img.Channels[c].Kind).Distinct().ToList();
        bool floaty = kinds.All(k => k is ChannelKind.Float or ChannelKind.SharedExp or ChannelKind.SnormFloat);
        string transform = context.Args.Get("transform") ?? (channels.Length >= 2 && floaty && !kinds.Contains(ChannelKind.SnormFloat) ? "reinhard" : "linear");
        if (transform is not ("linear" or "reinhard")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--transform must be linear or reinhard.");
        double exposure = TextureInputs.Double(context, "exposure") ?? 0;
        string palette = context.Args.Get("palette") ?? "turbo";
        if (palette is not ("turbo" or "gray")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--palette must be turbo or gray.");
        bool srgb = TextureInputs.Bool(context, "srgb-encode", transform == "reinhard");
        double lo = 0, hi = 1;
        string rangeSource = "n/a (reinhard)";
        if (transform == "linear")
        {
            string range = context.Args.Get("range") ?? (img.Domain == "normalized" && kinds.All(k => k == ChannelKind.Unorm) ? "0,1"
                : img.Domain == "normalized" && kinds.All(k => k is ChannelKind.Snorm or ChannelKind.SnormFloat) ? "-1,1" : "auto");
            if (range == "auto")
            {
                (lo, hi) = TextureRender.AutoRange(img, region, channels, exposure, null, null);
                rangeSource = "auto: finite min..max of the shown channels in the region (after exposure)";
            }
            else if (range.StartsWith("percentile:", StringComparison.Ordinal))
            {
                var p = range["percentile:".Length..].Split(',');
                if (p.Length != 2 || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double pl) || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double ph)
                    || pl < 0 || ph > 100 || pl > ph)
                    throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--range percentile:lo,hi needs 0 <= lo <= hi <= 100.");
                (lo, hi) = TextureRender.AutoRange(img, region, channels, exposure, pl, ph);
                rangeSource = $"percentile {pl}..{ph} (nearest rank) of finite values of the shown channels in the region (after exposure)";
            }
            else
            {
                var p = range.Split(',');
                if (p.Length != 2 || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lo) || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out hi)
                    || !double.IsFinite(lo) || !double.IsFinite(hi) || lo > hi)
                    throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--range must be lo,hi (lo <= hi), auto or percentile:lo,hi.");
                rangeSource = context.Args.Get("range") != null ? "--range" : "default for the channel kind";
            }
        }
        return new TextureRender.Mapping(channels, transform, lo, hi, rangeSource, exposure, srgb, palette, scale);
    }

    /// <summary>Renders go into this call's own run directory.</summary>
    internal static string OutputPath(OperationContext context, TextureInput input, string name)
    {
        string dir = context.Provenance["runDirectory"]?.GetValue<string>() ?? context.Workspace.CreateRunDirectory("gpu.texture");
        context.Provenance["runDirectory"] ??= dir;
        string stem = input.Source["artifact"]?["path"]?.GetValue<string>() is { } p ? Path.GetFileNameWithoutExtension(p) + "-" : "";
        return Path.Combine(dir, stem + name);
    }
}

/// <summary>
/// G3.13: two texture subresources (one capture at two events, or two captures) compared texel by
/// texel: per-channel absolute / relative difference statistics, differing texels, bounding box,
/// 8-connected regions, top texels, optional diff PNG. Different sizes or formats are refused.
/// </summary>
internal sealed class GpuTextureCompareOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.texture-compare",
        "Compare two texture subresources (same capture at two events, two resources, or two captures): per-channel |a-b| and relative statistics, differing texel count, bounding box and 8-connected regions, top texels, optional diff PNG. Mismatched size or format is refused (texture.mismatch). Side B inherits every scope option it does not set (--b-*).",
        "wrapper", "launchesProcesses", "pix-api | artifact",
        TextureInputs.Scope("", "Side A").Concat(TextureInputs.Scope("b-", "Side B")).Concat(new[]
        {
            TextureInputs.InterpretAs,
            new ParameterSpec("b-interpret-as", "string", false, "Side B's --interpret-as. Default: side A's."),
            TextureInputs.Domain,
            TextureInputs.Region,
            new ParameterSpec("channels", "list", false, "Channels to compare. Default: all."),
            new ParameterSpec("tolerance", "string", false, "Absolute tolerance: a channel differs when |a-b| > max(tolerance, relative-tolerance * max(|a|,|b|)).", "0"),
            new ParameterSpec("relative-tolerance", "string", false, "Relative tolerance (see --tolerance).", "0"),
            new ParameterSpec("percentiles", "list", false, "Nearest-rank percentiles of |a-b| over finite pairs.", "50,95,99,100"),
            new ParameterSpec("max-regions", "int", false, "Differing regions listed (largest first; the total is exact).", "20"),
            new ParameterSpec("top", "int", false, "Texels with the largest difference listed with both values (0..100).", "10"),
            new ParameterSpec("diff-png", "bool", false, "Write a difference PNG (identical black, differing turbo by max |a-b|).", "false"),
            new ParameterSpec("diff-range", "string", false, "Diff PNG: |a-b| shown at the top of the palette. Default: the largest finite difference."),
            TextureOrigin.Parameter,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        }).ToArray(),
        new[] { "G3.13" });

    public JsonNode Execute(OperationContext context)
    {
        bool normalize = TextureInputs.Normalize(context);
        double tol = TextureInputs.Double(context, "tolerance") ?? 0, rtol = TextureInputs.Double(context, "relative-tolerance") ?? 0;
        if (tol < 0 || rtol < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Tolerances must be >= 0.");
        var pct = TextureInputs.Doubles(context, "percentiles", "50,95,99,100");
        int maxRegions = context.GetInt("max-regions", 20, 0, 1000), top = context.GetInt("top", 10, 0, 100);
        bool diffPng = TextureInputs.Bool(context, "diff-png", false);
        double? diffRange = TextureInputs.Double(context, "diff-range");
        bool screen = TextureOrigin.Screen(context);

        var a = TextureInputs.Load(context, Spec.Name, "");
        var b = TextureInputs.Load(context, Spec.Name, "b-");
        TextureInputs.Label(context, a, b);
        string? ia = context.Args.Get("interpret-as"), ib = context.Args.Get("b-interpret-as") ?? ia;
        if (a.Width != b.Width || a.Height != b.Height || a.StoredFormat != b.StoredFormat || ia != ib)
            throw new PixCliException(ErrorCodes.TextureMismatch,
                $"The two subresources differ in size or format (A {a.Width}x{a.Height} {a.StoredFormat}{(ia != null ? " as " + ia : "")}, B {b.Width}x{b.Height} {b.StoredFormat}{(ib != null ? " as " + ib : "")}); texel comparison is refused.",
                null, new JsonObject
                {
                    ["a"] = new JsonObject { ["width"] = a.Width, ["height"] = a.Height, ["storedFormat"] = a.StoredFormat, ["interpretAs"] = ia, ["source"] = a.Source.DeepClone() },
                    ["b"] = new JsonObject { ["width"] = b.Width, ["height"] = b.Height, ["storedFormat"] = b.StoredFormat, ["interpretAs"] = ib, ["source"] = b.Source.DeepClone() },
                });
        var (imgA, decodeA) = a.Decode(ia, normalize);
        var (imgB, _) = b.Decode(ib, normalize);
        var region = TextureInputs.Regions(TextureOrigin.Regions(context.Args.Get("region"), screen, imgA.Height), imgA, 1)[0];
        var channels = TextureInputs.Channels(context.Args.Get("channels"), imgA);
        var result = TextureCompare.Compare(imgA, imgB, region, channels, new TextureCompare.Options(tol, rtol, pct, maxRegions, top), out var differs, out var key);
        var o = new JsonObject
        {
            ["a"] = a.Source,
            ["b"] = b.Source,
            ["decode"] = decodeA,
            ["sameBytes"] = a.Source["artifact"]?["sha256"]?.GetValue<string>() is { } sa && sa == b.Source["artifact"]?["sha256"]?.GetValue<string>(),
            ["origin"] = TextureOrigin.Describe(screen, imgA.Height),
            ["tolerance"] = new JsonObject { ["absolute"] = tol, ["relative"] = rtol },
            ["comparison"] = result,
            ["rules"] = "A channel differs when |a-b| > max(tolerance, relative-tolerance*max(|a|,|b|)), or exactly one side is NaN, or the sides are unequal infinities / infinity vs finite; NaN vs NaN is equal. "
                + "Difference statistics cover pairs where both values are finite (Neumaier sums); relative = |a-b|/max(|a|,|b|), 0 when both are 0; percentiles nearest rank. Regions: 8-connected differing texels.",
        };
        if (diffPng)
        {
            string path = GpuTextureRenderOperation.OutputPath(context, a, "diff.png");
            var mapping = TextureCompare.DiffPng(differs, key, region, diffRange, path);
            o["diffPng"] = PngInfo.Validate(path);
            o["diffMapping"] = mapping;
        }
        return o;
    }
}
