using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared plumbing for atoms backed by PIX's internal engine requests (L2, src/PixL2Host).</summary>
internal static class GpuL2
{
    public const string Source = "pix-l2";
    public static readonly ParameterSpec Flags = new("analysis-flags", "list", false, "Only ignore-incompatibilities.");

    public static void Label(OperationContext context, string request)
    {
        context.Provenance["source"] = Source;
        context.Provenance["sourceSupport"] =
            $"unsupported: PIX's internal engine request {request}, hosted headless in pix-l2-host; pinned to the exact admitted PIX build";
    }

    /// <summary>One L2 host request against the run-local copy. The caller's capture is never handed to PIX.</summary>
    public static JsonObject Request(OperationContext context, GpuPixtool.Run run, string label, JsonObject request)
    {
        request["capture"] = Path.GetFullPath(run.CopyPath);
        request["stepTimeoutMs"] = (int)Math.Min(int.MaxValue, run.Timeout.TotalMilliseconds);
        var result = new ApiHostRunner(run.Install, run.RunDirectory, kind: HostKind.L2).Run(label, request, run.Timeout + TimeSpan.FromSeconds(30));
        result.Invocation["captureReleaseWaitMs"] = WaitForRelease(run.CopyPath, TimeSpan.FromSeconds(30));
        context.Provenance["l2Host"] = result.Invocation.DeepClone();
        GpuApi.GpuDriverWarning(context, result.Invocation);
        return result.Data;
    }

    /// <summary>One item of an L2 batch: the handler's data, or the item's own error (CLI code, message, recovery, host details).</summary>
    public sealed record BatchItem(int Index, bool Ok, JsonObject? Data, JsonObject? Error, long? ElapsedMs);

    /// <summary>Most items one L2 batch takes (the host's own limit).</summary>
    public const int MaxBatchItems = 32;

    /// <summary>
    /// U3: several single L2 requests in ONE host process and ONE analysis session (pix-l2-host
    /// gpu.l2-batch): one open + StartAnalysis instead of one per request. Each item keeps its own
    /// result or error; a fatal item (timeout, device removal) stops the batch and the rest are
    /// batch.not_run. Item errors map to the same CLI codes as whole requests, including
    /// replay.gpu_reset when the driver logged errors during the run.
    /// </summary>
    public static (List<BatchItem> Items, JsonObject Batch) RequestBatch(OperationContext context, GpuPixtool.Run run, string label, IReadOnlyList<JsonObject> items, bool ignoreIncompatibilities)
    {
        if (items.Count == 0 || items.Count > MaxBatchItems)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"An L2 batch takes 1..{MaxBatchItems} items, got {items.Count}.");
        var request = new JsonObject
        {
            ["op"] = "gpu.l2-batch",
            ["ignoreIncompatibilities"] = ignoreIncompatibilities,
            ["items"] = new JsonArray(items.Select(i => (JsonNode)i.DeepClone()).ToArray()),
        };
        AdapterId(context, request);
        var data = Request(context, run, label, request);
        var driverEvents = context.Provenance["l2Host"]?["gpuDriverEvents"] as JsonObject ?? new JsonObject();
        var hostItems = data["items"]!.AsArray();
        if (hostItems.Count != items.Count)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"The L2 host answered {hostItems.Count} batch items for {items.Count} requested.");
        var list = new List<BatchItem>();
        foreach (var it in hostItems)
        {
            int index = it!["index"]!.GetValue<int>();
            long? ms = it["elapsedMs"]?.GetValue<long>();
            if (it["ok"]?.GetValue<bool>() == true)
            {
                list.Add(new BatchItem(index, true, it["data"]!.DeepClone().AsObject(), null, ms));
                continue;
            }
            var error = it["error"]!.AsObject();
            string code = error["code"]?.GetValue<string>() ?? "";
            string message = error["message"]?.GetValue<string>() ?? "L2 batch item failed.";
            JsonObject outError;
            if (code == "batch.not_run")
                outError = new JsonObject { ["code"] = ErrorCodes.BatchNotRun, ["message"] = message };
            else
            {
                var details = new JsonObject { ["hostError"] = error.DeepClone() };
                var ex = ApiHostRunner.GpuReset(HostKind.L2, code, message, details, driverEvents) ?? ApiHostRunner.MapHostError(HostKind.L2, code, message, details);
                outError = new JsonObject
                {
                    ["code"] = ex.Code, ["message"] = ex.Message, ["recovery"] = ex.Recovery?.DeepClone(), ["details"] = ex.Details?.DeepClone(),
                };
            }
            list.Add(new BatchItem(index, false, null, outError, ms));
        }
        return (list, data);
    }

    /// <summary>Per-item timing of a batch: the shared session's open + StartAnalysis once, then each item's own time.</summary>
    public static JsonObject BatchTimings(JsonObject batch, IEnumerable<BatchItem> items) => new()
    {
        ["sharedSession"] = batch["session"]?.DeepClone(),
        ["itemsMs"] = batch["itemsMs"]?.DeepClone(),
        ["perItemMs"] = new JsonArray(items.Select(i => (JsonNode?)(i.ElapsedMs is long v ? JsonValue.Create(v) : null)).ToArray()),
        ["stoppedBy"] = batch["stoppedBy"]?.DeepClone(),
    };

    /// <summary>
    /// The L2 host exits without PIX's teardown; PIX's replay process can hold the capture for a
    /// moment after the host is gone (observed: the next PIX API open reported the file missing).
    /// Waits until the copy opens with no writer, bounded; returns the wait, or -1 if it never did.
    /// </summary>
    private static long WaitForRelease(string path, TimeSpan bound)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) return sw.ElapsedMilliseconds;
            }
            catch (IOException) when (sw.Elapsed < bound) { Thread.Sleep(200); }
            catch (IOException) { return -1; }
        }
    }

    /// <summary>Global ID → event on its GPU queue, from the PIX API event lists (cached per capture).</summary>
    public static Dictionary<long, List<JsonObject>> GlobalIdIndex(OperationContext context, GpuPixtool.Run run)
    {
        var doc = GpuApiInventory.Load(context, run, "gpu.document");
        var map = new Dictionary<long, List<JsonObject>>();
        var queues = doc["queues"]!.AsArray().Where(q => q!["type"]?.GetValue<string>() != "cpu").ToList();
        GpuApi.PrimeQueues(context, run, queues.Select(q => q!["id"]!.GetValue<uint>()));
        foreach (var q in queues)
        {
            var (queue, events) = GpuApi.LoadEvents(context, run, q!["id"]!.GetValue<uint>());
            foreach (var e in events)
            {
                if (e.GlobalId is not long gid) continue;
                if (!map.TryGetValue(gid, out var list)) map[gid] = list = new List<JsonObject>();
                var ej = e.ToJson(includePath: true);
                ej["queueId"] = queue["id"]!.DeepClone();
                list.Add(ej);
            }
        }
        return map;
    }

    /// <summary>L2 atoms resolve Global IDs to events through the official PIX API event lists.</summary>
    public static void LabelEventSource(OperationContext context) =>
        context.Provenance["supportingSources"] = new JsonArray(
            JsonValue.Create("pix-api: queue event lists, to resolve each Global ID to its event (official)"));

    /// <summary>
    /// --adapter-id for L2 atoms: the same id the PIX API lists (gpu.replay-check adapters[].id = PIX's
    /// adapter LUID); the host selects it as the GUI's adapter selector does. Absent = PIX's choice.
    /// </summary>
    public static void AdapterId(OperationContext context, JsonObject request)
    {
        if (context.Args.Get("adapter-id") is not { } a) return;
        request["adapterId"] = ulong.TryParse(a, out ulong id) ? id
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--adapter-id must be an integer, got '{a}'.");
    }

    /// <summary>L2 supports only PIX's incompatibility override; other PIX API analysis flags have no L2 equivalent here.</summary>
    public static bool IgnoreIncompatibilities(OperationContext context)
    {
        var flags = GpuPixtool.SplitList(context.Args.Get("analysis-flags")).ToList();
        if (flags.FirstOrDefault(f => f != "ignore-incompatibilities") is { } bad)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--analysis-flags '{bad}' is not supported by the L2 host; only ignore-incompatibilities.");
        return flags.Count > 0;
    }
}

/// <summary>
/// G3.7: PIX's pixel history for texels of one texture (the GUI's Pixel History view): every
/// modification in the capture (recreation, clears, draws, copies, resolves) with the raw value
/// before and after, the pipeline stage and PIX's kill reason. Each record's Global ID is resolved
/// to its queue event through the PIX API event list. L2 source: unsupported, build-pinned. Replays.
/// </summary>
internal sealed class GpuPixelHistoryOperation : IOperation
{
    private const int MaxPixels = 16;

    public OperationSpec Spec { get; } = new(
        "gpu.pixel-history",
        "Pixel history of texels of one texture: each modification (recreation, clear, draw, copy, resolve) with Global ID and event, raw and decoded value before/after, stage and kill reason. L2 (PIX internal request, build-pinned). Replays.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("api-object-id", "int", false, "Texture resource id (gpu.resources). One of --api-object-id / --resource-name."),
            new ParameterSpec("resource-name", "string", false, "Exact debug name; must identify exactly one resource."),
            new ParameterSpec("pixel", "list", true, $"Texel coordinates x,y[;x,y...] (max {MaxPixels})."),
            new ParameterSpec("mip", "int", false, "Mip level.", "0"),
            new ParameterSpec("slice", "int", false, "Array slice.", "0"),
            new ParameterSpec("z", "int", false, "Depth slice of a 3D texture.", "0"),
            new ParameterSpec("sample", "int", false, "MSAA sample.", "0"),
            TextureOrigin.Parameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities (replay despite PIX's device incompatibility verdict)."),
            GpuPixtool.Timeout,
        },
        new[] { "G3.7" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_PIXEL_HISTORY");
        string? idArg = context.Args.Get("api-object-id"), nameArg = context.Args.Get("resource-name");
        if ((idArg == null) == (nameArg == null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Pass exactly one of --api-object-id or --resource-name.");
        var pixels = GpuResourceOperation.ParsePixels(context.Args.Get("pixel"));
        if (pixels.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--pixel is required (x,y[;x,y...]).");
        if (pixels.Count > MaxPixels) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxPixels} pixels per call.");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        bool screen = TextureOrigin.Screen(context);
        var sub = new Subresource(context.GetInt("mip", 0, 0, 64), context.GetInt("slice", 0, 0, int.MaxValue), context.GetInt("z", 0, 0, int.MaxValue), context.GetInt("sample", 0, 0, 64));

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);
        int? rows = screen ? MipRows(context, run, resourceId, sub.Mip) : null;
        var texturePixels = TextureOrigin.Pixels(pixels, screen, rows ?? 0, "--pixel");

        var events = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "pixel-history", HostRequest(resourceId, texturePixels, sub, ignore));
        var result = Shape(data, events, screen ? pixels : null);
        result["origin"] = TextureOrigin.Describe(screen, rows);
        result["session"] = data["session"]?.DeepClone();
        result["note"] = Note;
        return result;
    }

    internal const string Note = "Records are in PIX's order. 'recreation' is the texel's content at the start of the captured frame (no event). "
        + "beforeHex/afterHex are the texel bytes in memory order in PIX's record format; 'value' decodes them for common formats, otherwise it is an explicit decode error. "
        + "x,y are texture coordinates (PIX's); with --origin screen each pixel also carries the screen coordinates it was given.";

    internal sealed record Subresource(int Mip, int Slice, int Z, int Sample);

    internal static JsonObject HostRequest(ulong resourceId, IReadOnlyList<(int X, int Y)> pixels, Subresource sub, bool ignore) => new()
    {
        ["op"] = "gpu.pixel-history",
        ["apiObjectId"] = resourceId,
        ["pixels"] = new JsonArray(pixels.Select(p => (JsonNode)new JsonObject { ["x"] = p.X, ["y"] = p.Y }).ToArray()),
        ["mip"] = sub.Mip,
        ["slice"] = sub.Slice,
        ["z"] = sub.Z,
        ["sample"] = sub.Sample,
        ["ignoreIncompatibilities"] = ignore,
    };

    /// <summary>Rows of the texture at a mip level, from the PIX API's D3D12_RESOURCE_DESC (static inventory), for --origin screen.</summary>
    internal static int MipRows(OperationContext context, GpuPixtool.Run run, ulong resourceId, int mip)
    {
        var inventory = GpuApiInventory.Load(context, run, "gpu.resources");
        var r = inventory["resources"]!.AsArray().FirstOrDefault(x => x!["apiObjectId"]!.GetValue<ulong>() == resourceId)
            ?? throw new PixCliException(ErrorCodes.ResourceNotFound, $"The PIX API lists no resource {resourceId}.",
                PixCliException.RecoveryAction("list_resources", "Run gpu.resources to list apiObjectIds."));
        if (r["desc"]?["Height"] is not JsonValue h || r["desc"]?["Dimension"]?.GetValue<string>() is not ("D3D12_RESOURCE_DIMENSION_TEXTURE2D" or "D3D12_RESOURCE_DIMENSION_TEXTURE3D"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--origin screen needs a 2D/3D texture; resource {resourceId} is {r["desc"]?["Dimension"]}.");
        return (int)Math.Max(1L, h.GetValue<long>() >> mip);
    }

    /// <summary>Host pixel-history data as the atom reports it; <paramref name="screenPixels"/> (same order) labels each pixel with the screen coordinates it was given.</summary>
    internal static JsonObject Shape(JsonObject data, Dictionary<long, List<JsonObject>> events, IReadOnlyList<(int X, int Y)>? screenPixels)
    {
        var outPixels = new JsonArray();
        int i = 0;
        foreach (var p in data["pixels"]!.AsArray())
        {
            var o = new JsonObject { ["x"] = p!["x"]!.DeepClone(), ["y"] = p["y"]!.DeepClone() };
            if (screenPixels != null && i < screenPixels.Count) o["screen"] = new JsonObject { ["x"] = screenPixels[i].X, ["y"] = screenPixels[i].Y };
            i++;
            if (p["error"] is { } err)
            {
                o["error"] = err.DeepClone();
                o["width"] = p["width"]?.DeepClone();
                o["height"] = p["height"]?.DeepClone();
                outPixels.Add(o);
                continue;
            }
            o["status"] = p["status"]!.DeepClone();
            var records = p["records"]!.AsArray().Select(r => r!.AsObject()).ToList();
            // A typeless record (typically 'recreation': the resource's own format) is read with the view
            // format PIX recorded for a later modification of the same texel, when exactly one such format
            // of the same texel size exists; the record says so (decodedAs).
            var viewFormats = records.Select(r => r["format"]!.GetValue<string>()).Where(f => !TextureImage.IsTypeless(f)).Distinct().ToList();
            o["records"] = new JsonArray(records.Select(r => (JsonNode)Record(r, events, viewFormats)).ToArray());
            outPixels.Add(o);
        }
        return new JsonObject
        {
            ["resource"] = data["resource"]!.DeepClone(),
            ["subresource"] = data["subresource"]!.DeepClone(),
            ["engineIdEquivalence"] = data["engineIdEquivalence"]?.DeepClone(),
            ["pixels"] = outPixels,
        };
    }

    private static JsonObject Record(JsonObject r, Dictionary<long, List<JsonObject>> events, IReadOnlyList<string> viewFormats)
    {
        string format = r["format"]!.GetValue<string>();
        string decodeFormat = format;
        if (TextureImage.IsTypeless(format) && TypelessSize(format) is { } size)
        {
            var same = viewFormats.Where(f => TexelDecoder.BytesPerTexel(f) == size).ToList();
            if (same.Count == 1) decodeFormat = same[0];
        }
        var o = new JsonObject
        {
            ["modType"] = r["modType"]!.DeepClone(),
            ["globalId"] = r["globalId"]?.DeepClone(),
        };
        if (r["globalId"] is { } g)
        {
            var hits = events.GetValueOrDefault(g.GetValue<long>()) ?? new List<JsonObject>();
            o["event"] = hits.Count == 1 ? hits[0].DeepClone() : null;
            o["eventResolution"] = hits.Count switch { 0 => "not_found", 1 => "unique", _ => "ambiguous" };
            if (hits.Count > 1) o["eventCandidates"] = new JsonArray(hits.Select(h => (JsonNode)h.DeepClone()).ToArray());
        }
        o["stage"] = r["stage"]!.DeepClone();
        o["killReason"] = r["killReason"]!.DeepClone();
        o["format"] = format;
        if (decodeFormat != format)
            o["decodedAs"] = new JsonObject
            {
                ["format"] = decodeFormat,
                ["basis"] = "the record's format is typeless; this is the view format PIX recorded for the other modifications of this texel (the only one of this texel size)",
            };
        o["before"] = Value(r["beforeHex"]!.GetValue<string>(), decodeFormat);
        o["after"] = Value(r["afterHex"]!.GetValue<string>(), decodeFormat);
        o["slot"] = r["slot"]!.DeepClone();
        o["texel"] = r["texel"]!.DeepClone();
        return o;
    }

    /// <summary>Texel bytes of a TYPELESS format (R16G16B16A16_TYPELESS → 8); null when the size is not whole bytes or unknown.</summary>
    private static int? TypelessSize(string format)
    {
        string f = TextureImage.Strip(format);
        if (!f.EndsWith("_TYPELESS", StringComparison.Ordinal)) return null;
        string probe = f[..^"_TYPELESS".Length];
        return TextureImage.BytesPerTexel(probe + "_UINT") ?? TextureImage.BytesPerTexel(probe + "_UNORM");
    }

    private static JsonObject Value(string hex, string format)
    {
        byte[] raw = Convert.FromHexString(hex);
        int? bpt = TexelDecoder.BytesPerTexel(format);
        if (bpt == null || bpt > raw.Length)
            return new JsonObject { ["rawHex"] = hex, ["error"] = "decode.unsupported_format" };
        var bytes = raw.AsSpan(0, bpt.Value);
        var d = TexelDecoder.Decode(bytes, format, bpt.Value, 0, 0);
        var o = new JsonObject { ["rawHex"] = Convert.ToHexString(bytes) };
        if (d["error"] is { } e) o["error"] = e.DeepClone();
        else
        {
            o["channels"] = d["channels"]!.DeepClone();
            o["value"] = d["value"]!.DeepClone();
        }
        return o;
    }
}

/// <summary>
/// U3: gpu.pixel-history for several textures (each with its own texels and subresource) in ONE
/// L2 host process and ONE analysis session: one open + StartAnalysis for the whole batch instead of
/// one per resource (25–45 s each on a game capture). Each item has the single atom's result shape
/// and identity, or its own error (one bad item does not fail the others). L2, build-pinned. Replays once.
/// </summary>
internal sealed class GpuPixelHistoryBatchOperation : IOperation
{
    private const int MaxTargets = 8, MaxPixelsPerTarget = 16, MaxPixelsTotal = 64;

    public OperationSpec Spec { get; } = new(
        "gpu.pixel-history-batch",
        "Pixel history of texels of SEVERAL textures in one replay session (one StartAnalysis): per target the result of gpu.pixel-history (records with Global ID and event, decoded before/after, stage, kill reason) or its own error. L2 (PIX internal request, build-pinned). Replays once.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("targets", "string", true,
                $"Targets separated by '|', each apiObjectId[@mip[,slice[,z[,sample]]]]:x,y[;x,y...], e.g. '63638:899,495;1062,740|63623@0:1200,130'. Max {MaxTargets} targets, {MaxPixelsPerTarget} texels each, {MaxPixelsTotal} in all."),
            TextureOrigin.Parameter,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities (replay despite PIX's device incompatibility verdict)."),
            GpuPixtool.Timeout,
        },
        new[] { "G3.7" });

    internal sealed record Target(ulong ApiObjectId, GpuPixelHistoryOperation.Subresource Sub, List<(int X, int Y)> Pixels);

    internal static List<Target> ParseTargets(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--targets is required.");
        var list = new List<Target>();
        foreach (var part in spec.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = part.IndexOf(':');
            if (colon <= 0) throw Bad(part);
            string head = part[..colon];
            int at = head.IndexOf('@');
            string idText = at < 0 ? head : head[..at];
            if (!ulong.TryParse(idText, out ulong id)) throw Bad(part);
            var sub = new int[4];
            if (at >= 0)
            {
                var f = head[(at + 1)..].Split(',', StringSplitOptions.TrimEntries);
                if (f.Length is < 1 or > 4) throw Bad(part);
                for (int i = 0; i < f.Length; i++)
                    if (!int.TryParse(f[i], out sub[i]) || sub[i] < 0) throw Bad(part);
                if (sub[0] > 64 || sub[3] > 64) throw Bad(part);
            }
            List<(int X, int Y)> pixels;
            try { pixels = GpuResourceOperation.ParsePixels(part[(colon + 1)..]); }
            catch (PixCliException) { throw Bad(part); }
            if (pixels.Count == 0) throw Bad(part);
            if (pixels.Count > MaxPixelsPerTarget) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxPixelsPerTarget} texels per target ('{part}').");
            list.Add(new Target(id, new GpuPixelHistoryOperation.Subresource(sub[0], sub[1], sub[2], sub[3]), pixels));
        }
        if (list.Count == 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--targets is empty.");
        if (list.Count > MaxTargets) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxTargets} targets per call, got {list.Count}.");
        if (list.Sum(t => t.Pixels.Count) > MaxPixelsTotal) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"At most {MaxPixelsTotal} texels per call.");
        if (list.Select(t => (t.ApiObjectId, t.Sub)).Distinct().Count() != list.Count)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--targets lists the same resource and subresource twice; put all its texels in one target.");
        return list;

        static PixCliException Bad(string part) => new(ErrorCodes.UsageInvalidArgument,
            $"--targets entries are apiObjectId[@mip[,slice[,z[,sample]]]]:x,y[;x,y...] separated by '|'; got '{part}'.");
    }

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_PIXEL_HISTORY (several resources, one analysis session)");
        var targets = ParseTargets(context.Args.Get("targets"));
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        bool screen = TextureOrigin.Screen(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var rows = targets.Select(t => screen ? GpuPixelHistoryOperation.MipRows(context, run, t.ApiObjectId, t.Sub.Mip) : (int?)null).ToList();
        var requests = targets.Select((t, i) => GpuPixelHistoryOperation.HostRequest(t.ApiObjectId,
            TextureOrigin.Pixels(t.Pixels, screen, rows[i] ?? 0, $"target {i}"), t.Sub, ignore)).ToList();
        var events = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var (items, batch) = GpuL2.RequestBatch(context, run, "pixel-history-batch", requests, ignore);

        var outItems = new JsonArray();
        foreach (var it in items)
        {
            var t = targets[it.Index];
            var o = new JsonObject
            {
                ["index"] = it.Index,
                ["target"] = new JsonObject
                {
                    ["apiObjectId"] = t.ApiObjectId,
                    ["subresource"] = new JsonObject { ["mip"] = t.Sub.Mip, ["slice"] = t.Sub.Slice, ["z"] = t.Sub.Z, ["sample"] = t.Sub.Sample },
                    ["texels"] = t.Pixels.Count,
                },
                ["ok"] = it.Ok,
            };
            if (it.Ok)
            {
                foreach (var (k, v) in GpuPixelHistoryOperation.Shape(it.Data!, events, screen ? t.Pixels : null)) o[k] = v?.DeepClone();
                o["origin"] = TextureOrigin.Describe(screen, rows[it.Index]);
            }
            else o["error"] = it.Error;
            outItems.Add(o);
        }
        return new JsonObject
        {
            ["itemCount"] = items.Count,
            ["okCount"] = items.Count(i => i.Ok),
            ["items"] = outItems,
            ["timings"] = GpuL2.BatchTimings(batch, items),
            ["note"] = GpuPixelHistoryOperation.Note + " One analysis session serves every target; each target re-reads PIX's engine resource table and queries its own texels (rule 5). "
                + "An item PIX refuses keeps its own error; a timeout or device removal stops the batch and the remaining items are batch.not_run.",
        };
    }
}
