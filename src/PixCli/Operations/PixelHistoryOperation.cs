using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared plumbing for atoms backed by PIX's internal engine requests (L2, src/PixL2Host).</summary>
internal static class GpuL2
{
    public const string Source = "pix-l2";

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
        var doc = GpuApi.Request(context, run, "document", new JsonObject { ["op"] = "gpu.document" });
        var map = new Dictionary<long, List<JsonObject>>();
        foreach (var q in doc["queues"]!.AsArray())
        {
            if (q!["type"]?.GetValue<string>() == "cpu") continue;
            var (queue, events) = GpuApi.LoadEvents(context, run, q["id"]!.GetValue<uint>());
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

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        ulong resourceId = idArg != null
            ? (ulong.TryParse(idArg, out ulong v) ? v : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--api-object-id must be an integer, got '{idArg}'."))
            : GpuResourceOperation.ResolveByName(context, run, nameArg!);

        var request = new JsonObject
        {
            ["op"] = "gpu.pixel-history",
            ["apiObjectId"] = resourceId,
            ["pixels"] = new JsonArray(pixels.Select(p => (JsonNode)new JsonObject { ["x"] = p.X, ["y"] = p.Y }).ToArray()),
            ["mip"] = context.GetInt("mip", 0, 0, 64),
            ["slice"] = context.GetInt("slice", 0, 0, int.MaxValue),
            ["z"] = context.GetInt("z", 0, 0, int.MaxValue),
            ["sample"] = context.GetInt("sample", 0, 0, 64),
            ["ignoreIncompatibilities"] = ignore,
        };
        var events = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var data = GpuL2.Request(context, run, "pixel-history", request);

        var outPixels = new JsonArray();
        foreach (var p in data["pixels"]!.AsArray())
        {
            var o = new JsonObject { ["x"] = p!["x"]!.DeepClone(), ["y"] = p["y"]!.DeepClone() };
            if (p["error"] is { } err)
            {
                o["error"] = err.DeepClone();
                o["width"] = p["width"]?.DeepClone();
                o["height"] = p["height"]?.DeepClone();
                outPixels.Add(o);
                continue;
            }
            o["status"] = p["status"]!.DeepClone();
            o["records"] = new JsonArray(p["records"]!.AsArray().Select(r => (JsonNode)Record(r!.AsObject(), events)).ToArray());
            outPixels.Add(o);
        }
        return new JsonObject
        {
            ["resource"] = data["resource"]!.DeepClone(),
            ["subresource"] = data["subresource"]!.DeepClone(),
            ["engineIdEquivalence"] = data["engineIdEquivalence"]?.DeepClone(),
            ["pixels"] = outPixels,
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "Records are in PIX's order. 'recreation' is the texel's content at the start of the captured frame (no event). "
                + "beforeHex/afterHex are the texel bytes in memory order in PIX's record format; 'value' decodes them for common formats, otherwise it is an explicit decode error.",
        };
    }

    private static JsonObject Record(JsonObject r, Dictionary<long, List<JsonObject>> events)
    {
        string format = r["format"]!.GetValue<string>();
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
        o["before"] = Value(r["beforeHex"]!.GetValue<string>(), format);
        o["after"] = Value(r["afterHex"]!.GetValue<string>(), format);
        o["slot"] = r["slot"]!.DeepClone();
        o["texel"] = r["texel"]!.DeepClone();
        return o;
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
