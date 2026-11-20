using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G3.3 / G3.4 / G3.6: contents of one resource immediately after (or before) one GPU work item,
/// from a PIX API replay. Raw bytes + footprint as an artifact; optional texel decode and PNG.
/// </summary>
internal sealed class GpuResourceOperation : IOperation
{
    private const int MaxPixels = 64;

    public OperationSpec Spec { get; } = new(
        "gpu.resource",
        "Read a texture subresource or buffer as it is after (or before) one GPU work item: raw bytes + footprint (+ .texture.json identity sidecar for the texture atoms), optional texel values (--pixel, incl. BC1-BC7) and PNG (8-bit RGBA/BGRA and BC1-BC5/BC7 as stored; other decodable formats through gpu.texture-render's default, recorded mapping). Replays.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Event index of the GPU work item. One of --index / --global-id."),
            new ParameterSpec("global-id", "int", false, "Global ID of the GPU work item."),
            new ParameterSpec("expect-name", "string", false, "Fail with event.name_mismatch unless the event has exactly this name."),
            new ParameterSpec("api-object-id", "int", false, "Resource id (gpu.resources / gpu.state). One of --api-object-id / --resource-name."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new ParameterSpec("subresource", "int", false, "Texture subresource index.", "0"),
            new ParameterSpec("before", "bool", false, "true: contents immediately before the event instead of after.", "false"),
            new ParameterSpec("pixel", "list", false, "Texel coordinates x,y[;x,y...] to decode (max 64)."),
            new ParameterSpec("png", "bool", false, "Also write a PNG: 8-bit RGBA/BGRA and BC1-BC5/BC7 as stored; other decodable formats with the recorded default display mapping (see gpu.texture-render).", "false"),
            TextureOrigin.Parameter,
            GpuApi.QueueId,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G3.3", "G3.4", "G3.6" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        string? indexArg = context.Args.Get("index"), gidArg = context.Args.Get("global-id");
        if ((indexArg == null) == (gidArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --index or --global-id.");
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --resource-name.");
        var pixels = ParsePixels(context.Args.Get("pixel"));
        bool screen = TextureOrigin.Screen(context);
        bool before = Bool(context, "before");
        bool png = Bool(context, "png");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        GpuEvent? ev = indexArg != null
            ? (int.TryParse(indexArg, out int ix) && ix >= 0 && ix < events.Count ? events[ix] : null)
            : (long.TryParse(gidArg, out long gid) ? events.FirstOrDefault(e => e.GlobalId == gid) : null);
        if (ev == null)
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with {(indexArg != null ? "index " + indexArg : "Global ID " + gidArg)} on queue {queue["id"]}.");
        if (context.Args.Get("expect-name") is { } expected && expected != ev.Name)
            throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");

        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : ResolveByName(context, run, nameArg!);

        uint subresource = (uint)context.GetInt("subresource", 0, 0, int.MaxValue);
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

        var artifact = data["artifact"]!.DeepClone().AsObject();
        byte[] bytes = File.ReadAllBytes(binPath);
        if (bytes.LongLength != artifact["bytes"]!.GetValue<long>())
            throw new PixCliException(ErrorCodes.ArtifactInvalid, "Resource bytes file size differs from the host's report.");

        var result = new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["event"] = ev.ToJson(includePath: true),
            ["resource"] = data["resource"]!.DeepClone(),
            ["kind"] = data["kind"]!.DeepClone(),
            ["beforeEvent"] = before,
            ["artifact"] = artifact,
        };
        if (data["kind"]!.GetValue<string>() == "texture")
        {
            var fp = data["footprint"]!.AsObject();
            result["subresource"] = data["subresource"]!.DeepClone();
            result["textureFormat"] = data["textureFormat"]!.DeepClone();
            result["footprint"] = fp.DeepClone();
            // Identity sidecar: gpu.texture-stats / -render / -compare reduce this .bin with --artifact, without another replay.
            TextureInputs.WriteSidecar(binPath, run, context, queue, ev, data);
            result["textureArtifact"] = Path.ChangeExtension(binPath, null) + ".texture.json";
            string format = fp["format"]!.GetValue<string>();
            int rowPitch = fp["rowPitch"]!.GetValue<int>(), width = fp["width"]!.GetValue<int>(), height = fp["height"]!.GetValue<int>();
            if (pixels.Count > 0)
            {
                var texels = TextureOrigin.Pixels(pixels, screen, height, "--pixel");
                var values = new JsonArray(texels.Select(p => (JsonNode)(p.X < width && p.Y < height
                    ? TexelDecoder.Decode(bytes, format, rowPitch, p.X, p.Y)
                    : new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["error"] = "pixel.out_of_range" })).ToArray());
                result["pixels"] = screen ? TextureOrigin.Annotate(values, pixels) : values;
                result["origin"] = TextureOrigin.Describe(screen, height);
            }
            if (png)
            {
                string pngPath = run.Artifact(label + ".png");
                if (TexelDecoder.TryWritePng(bytes, format, width, height, rowPitch, pngPath, out string? encoding))
                {
                    var info = PngInfo.Validate(pngPath);
                    info["encoding"] = encoding;
                    result["png"] = info;
                }
                else
                    result["png"] = RenderFallback(context, bytes, format, width, height, rowPitch, pngPath);
            }
        }
        else if (pixels.Count > 0)
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--pixel applies to textures; this resource is a buffer (use the raw artifact).");
        }
        else
        {
            // Identity sidecar: gpu.buffer-compare reduces this .bin with --a-artifact / --b-artifact, without another replay.
            BufferArtifacts.WriteSidecar(binPath, run, context, queue, ev, data, before);
            result["bufferArtifact"] = BufferArtifacts.SidecarPath(binPath);
        }
        result["analysis"] = data["analysis"]?.DeepClone();
        return result;
    }

    /// <summary>
    /// Formats without an 8-bit encoding (float / HDR, UNORM16, R32, depth, integer, BC6H): the
    /// gpu.texture-render default mapping, recorded. TYPELESS formats stay explicit errors.
    /// </summary>
    private static JsonObject RenderFallback(OperationContext context, byte[] bytes, string format, int width, int height, int rowPitch, string pngPath)
    {
        TextureImage img;
        try { img = TextureImage.Decode(bytes, format, width, height, rowPitch, normalize: true); }
        catch (TextureDecodeException ex)
        {
            return new JsonObject
            {
                ["error"] = "png.unsupported_format", ["format"] = format, ["decodeError"] = ex.Code,
                ["note"] = ex.Code == "decode.typeless_format"
                    ? "Typeless format: use gpu.texture-render --artifact <this .bin> --interpret-as <view format>."
                    : "No decoder for this format; use the raw artifact and footprint.",
            };
        }
        var region = TexelRegion.Whole(img);
        var mapping = GpuTextureRenderOperation.Mapping(context, img, region, 1);
        var description = TextureRender.Render(img, region, mapping, pngPath);
        var info = PngInfo.Validate(pngPath);
        info["encoding"] = "display mapping (gpu.texture-render defaults), not raw values";
        info["mapping"] = description;
        return info;
    }

    private static bool Bool(OperationContext context, string name)
    {
        if (context.Args.Get(name) is not { } s) return false;
        return bool.TryParse(s, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{name} must be true or false.");
    }

    internal static ulong ResolveByName(OperationContext context, GpuPixtool.Run run, string name)
    {
        var inventory = GpuApiInventory.Load(context, run, "gpu.resources");
        var matches = inventory["resources"]!.AsArray().Where(r => r!["name"]?.GetValue<string>() == name).ToList();
        if (matches.Count == 1) return matches[0]!["apiObjectId"]!.GetValue<ulong>();
        throw new PixCliException(matches.Count == 0 ? ErrorCodes.ResourceNotFound : ErrorCodes.UsageInvalidArgument,
            $"--resource-name '{name}' matches {matches.Count} resources; use --api-object-id.",
            PixCliException.RecoveryAction("list_resources", "Run gpu.resources --name-contains <text>."),
            new JsonObject { ["candidates"] = new JsonArray(matches.Take(20).Select(m => (JsonNode)JsonValue.Create(m!["apiObjectId"]!.GetValue<ulong>())!).ToArray()) });
    }

    internal static bool ParseBool(OperationContext context, string name) => Bool(context, name);

    internal static List<(int X, int Y)> ParsePixels(string? spec)
    {
        var list = new List<(int, int)>();
        if (string.IsNullOrWhiteSpace(spec)) return list;
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var xy = part.Split(',', StringSplitOptions.TrimEntries);
            if (xy.Length != 2 || !int.TryParse(xy[0], out int x) || !int.TryParse(xy[1], out int y) || x < 0 || y < 0)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--pixel entries are x,y separated by ';', got '{part}'.");
            list.Add((x, y));
        }
        if (list.Count > MaxPixels) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxPixels} pixels per call.");
        return list;
    }
}

/// <summary>
/// G3.3 / G3.4 in bulk: several (Global ID, resource, subresource, before/after) reads in one PIX API
/// analysis session, so N reads cost one StartAnalysis instead of N. Each texture read gets the same
/// .bin + .texture.json sidecar as gpu.resource (the texture atoms reduce it with --artifact), and
/// optional texel values (--pixel, with --interpret-as for TYPELESS resources).
/// </summary>
internal sealed class GpuResourceBatchOperation : IOperation
{
    private const int MaxReads = 32;

    public OperationSpec Spec { get; } = new(
        "gpu.resource-batch",
        "Read several texture subresources / buffers at several GPU work items in ONE replay session (one StartAnalysis): per read raw bytes + footprint + .texture.json sidecar (as gpu.resource), optional texel values at --pixel (TYPELESS via --interpret-as). A read PIX refuses is reported on its item; a device removal stops the batch. Replays.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("reads", "string", true, $"Reads separated by ';', each globalId,apiObjectId[,subresource[,before|after[,viewFormat]]] (default subresource 0, after; viewFormat overrides --interpret-as for that read's --pixel decode and is recorded), e.g. '2832,60532;2779,63634,0,after,R32_FLOAT'. Max {MaxReads}."),
            new ParameterSpec("pixel", "list", false, "Texel coordinates x,y[;x,y...] decoded in every texture read (max 64)."),
            TextureOrigin.Parameter,
            TextureInputs.InterpretAs,
            TextureInputs.Domain,
            GpuApi.QueueId,
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G3.3", "G3.4", "G3.6" });

    internal readonly record struct Read(long GlobalId, ulong ApiObjectId, uint Subresource, bool Before, string? InterpretAs = null);

    internal static List<Read> ParseReads(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--reads is required.");
        var list = new List<Read>();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var f = part.Split(',', StringSplitOptions.TrimEntries);
            bool ok = f.Length is >= 2 and <= 5
                && long.TryParse(f[0], out long gid) && gid >= 0
                && ulong.TryParse(f[1], out ulong obj)
                && (f.Length < 3 || uint.TryParse(f[2], out _))
                && (f.Length < 4 || f[3] is "before" or "after")
                && (f.Length < 5 || (f[4].Length > 0 && f[4].All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_')));
            if (!ok)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--reads entries are globalId,apiObjectId[,subresource[,before|after[,viewFormat]]]; got '{part}'.");
            list.Add(new Read(long.Parse(f[0]), ulong.Parse(f[1]), f.Length >= 3 ? uint.Parse(f[2]) : 0, f.Length >= 4 && f[3] == "before", f.Length == 5 ? f[4] : null));
        }
        if (list.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--reads is empty.");
        if (list.Count > MaxReads) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxReads} reads per call, got {list.Count}.");
        if (list.Select(r => (r.GlobalId, r.ApiObjectId, r.Subresource, r.Before)).Distinct().Count() != list.Count)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--reads lists the same read twice.");
        return list;
    }

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var reads = ParseReads(context.Args.Get("reads"));
        var pixels = GpuResourceOperation.ParsePixels(context.Args.Get("pixel"));
        string? interpretAs = context.Args.Get("interpret-as");
        bool normalize = TextureInputs.Normalize(context);
        bool screen = TextureOrigin.Screen(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
        var planned = new List<(Read Read, GpuEvent Event, string Label, string Bin)>();
        var arr = new JsonArray();
        foreach (var r in reads)
        {
            GpuEvent ev = events.FirstOrDefault(e => e.GlobalId == r.GlobalId)
                ?? throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {r.GlobalId} on queue {queue["id"]}.");
            string label = $"gid{ev.GlobalId}-res{r.ApiObjectId}-sub{r.Subresource}-{(r.Before ? "before" : "after")}";
            string bin = run.Artifact(label + ".bin");
            planned.Add((r, ev, label, bin));
            arr.Add(new JsonObject
            {
                ["index"] = ev.Index, ["expectName"] = ev.Name, ["apiObjectId"] = r.ApiObjectId,
                ["subresource"] = r.Subresource, ["beforeEvent"] = r.Before, ["outPath"] = Path.GetFullPath(bin),
            });
        }
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.resource-bytes-batch");
        request["queueId"] = queue["id"]!.GetValue<uint>();
        request["reads"] = arr;
        var data = GpuApi.Request(context, run, "resource-bytes-batch", request);
        var hostItems = data["items"]!.AsArray();
        if (hostItems.Count != planned.Count)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"The host answered {hostItems.Count} reads for {planned.Count} requested.");

        var items = new JsonArray();
        int failed = 0;
        for (int i = 0; i < planned.Count; i++)
        {
            var (r, ev, label, bin) = planned[i];
            var h = hostItems[i]!.AsObject();
            var item = new JsonObject
            {
                ["read"] = i,
                ["event"] = ev.ToJson(includePath: true),
                ["resource"] = h["resource"]?.DeepClone(),
                ["beforeEvent"] = r.Before,
                ["readMs"] = h["readMs"]?.DeepClone(),
            };
            if (h["error"] is JsonObject err)
            {
                failed++;
                item["error"] = err.DeepClone();
                items.Add(item);
                continue;
            }
            item["kind"] = h["kind"]?.DeepClone();
            var artifact = h["artifact"]!.DeepClone().AsObject();
            byte[] bytes = File.ReadAllBytes(bin);
            if (bytes.LongLength != artifact["bytes"]!.GetValue<long>())
                throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Read {i}: bytes file size differs from the host's report.");
            item["artifact"] = artifact;
            if (h["kind"]?.GetValue<string>() == "texture")
            {
                var fp = h["footprint"]!.AsObject();
                item["subresource"] = h["subresource"]?.DeepClone();
                item["textureFormat"] = h["textureFormat"]?.DeepClone();
                item["footprint"] = fp.DeepClone();
                TextureInputs.WriteSidecar(bin, run, context, queue, ev, h);
                item["textureArtifact"] = Path.ChangeExtension(bin, null) + ".texture.json";
                if (pixels.Count > 0)
                    item["pixels"] = DecodePixels(bytes, fp, r.InterpretAs ?? interpretAs, normalize, pixels, screen);
            }
            else
            {
                BufferArtifacts.WriteSidecar(bin, run, context, queue, ev, h, r.Before);
                item["bufferArtifact"] = BufferArtifacts.SidecarPath(bin);
            }
            items.Add(item);
        }
        return new JsonObject
        {
            ["queue"] = queue.DeepClone(),
            ["summary"] = new JsonObject { ["reads"] = planned.Count, ["succeeded"] = planned.Count - failed, ["failed"] = failed, ["analysisSessions"] = 1 },
            ["items"] = items,
            ["analysis"] = data["analysis"]?.DeepClone(),
        };
    }

    /// <summary>Texel values through the texture decoder (so --interpret-as covers TYPELESS); decode failures stay on the item.</summary>
    private static JsonNode DecodePixels(byte[] bytes, JsonObject fp, string? interpretAs, bool normalize, List<(int X, int Y)> pixels, bool screen)
    {
        int height = fp["height"]!.GetValue<int>();
        if (screen && pixels.Any(p => p.Y >= height))
            return new JsonObject { ["error"] = ErrorCodes.UsageInvalidArgument, ["message"] = $"A screen row is outside this read's {height} rows." };
        var input = new TextureInput(new JsonObject(), bytes, fp["format"]!.GetValue<string>(), fp["width"]!.GetValue<int>(), fp["height"]!.GetValue<int>(), fp["rowPitch"]!.GetValue<int>());
        TextureImage img;
        JsonObject decode;
        try { (img, decode) = input.Decode(interpretAs, normalize); }
        catch (PixCliException ex)
        {
            return new JsonObject { ["error"] = ex.Code, ["message"] = ex.Message };
        }
        if (!screen) return new JsonObject { ["decode"] = decode, ["texels"] = PixelValues(img, pixels) };
        return new JsonObject
        {
            ["decode"] = decode,
            ["origin"] = TextureOrigin.Describe(true, height),
            ["texels"] = TextureOrigin.Annotate(PixelValues(img, TextureOrigin.Pixels(pixels, true, height, "--pixel")), pixels),
        };
    }

    /// <summary>Decoded channel values at texels; NaN / Inf as strings, out-of-range coordinates as an item error.</summary>
    internal static JsonArray PixelValues(TextureImage img, List<(int X, int Y)> pixels)
    {
        var list = new JsonArray();
        foreach (var (x, y) in pixels)
        {
            if (x >= img.Width || y >= img.Height) { list.Add(new JsonObject { ["x"] = x, ["y"] = y, ["error"] = "pixel.out_of_range" }); continue; }
            var values = new JsonObject();
            for (int c = 0; c < img.ChannelCount; c++)
            {
                double v = img[x, y, c];
                values[img.Channels[c].Name] = double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(double.IsNaN(v) ? "NaN" : v > 0 ? "+Inf" : "-Inf");
            }
            list.Add(new JsonObject { ["x"] = x, ["y"] = y, ["values"] = values });
        }
        return list;
    }
}
