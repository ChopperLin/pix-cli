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
                result["pixels"] = new JsonArray(pixels.Select(p => (JsonNode)(p.X < width && p.Y < height
                    ? TexelDecoder.Decode(bytes, format, rowPitch, p.X, p.Y)
                    : new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["error"] = "pixel.out_of_range" })).ToArray());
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
