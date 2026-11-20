using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G3.10: PIX's buffer viewer format for the buffers bound at one work item: the engine's format text
/// (PIX_OP_GET_BUFFER_FORMATTING: cbuffer layout from shader reflection for CBVs, element struct for
/// structured SRVs/UAVs, vertex layout for VBs, argument layout for ExecuteIndirect), parsed by PIX's own
/// BufferFormatParser into leaf fields (path, bit offset, size, HLSL basic type). With --decode the
/// selected buffer's bytes (G3.4, PIX API) are decoded with that layout from the view offset PIX shows.
/// L2 (format) + PIX API (bytes); the format request needs no replay unless --replay true.
/// </summary>
internal sealed class GpuBufferFormatOperation : IOperation
{
    private static readonly Dictionary<string, string> Bindings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cbv"] = "CONSTANT", ["srv"] = "SRV", ["uav"] = "UAV", ["vb"] = "VERTEX", ["vertex"] = "VERTEX", ["indirect-args"] = "INDIRECT_ARGS",
    };

    public OperationSpec Spec { get; } = new(
        "gpu.buffer-format",
        "Buffer viewer formats at one work item: per bound buffer (CBV, SRV, UAV, VB, ExecuteIndirect arguments) PIX's engine format text (cbuffer layout from reflection, structured element, vertex layout), its parsed leaf fields and the view offset/stride; --decode decodes one buffer's bytes (PIX API, G3.4) with that layout. L2 + PIX API. Replays only with --decode or --replay true.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName,
            new ParameterSpec("stage", "string", false, "Only bind points of this stage (PIX's stage name: VS, PS, CS, IA, ...)."),
            new ParameterSpec("binding", "string", false, "Only this binding: cbv, srv, uav, vb, indirect-args (or PIX's binding name)."),
            new ParameterSpec("register", "int", false, "Only this register / slot index."),
            new ParameterSpec("space", "int", false, "Only this register space."),
            new ParameterSpec("decode", "bool", false, "Decode the bytes of the one selected buffer with PIX's layout (PIX API replay).", "false"),
            new ParameterSpec("before", "bool", false, "--decode: bytes immediately before the work item instead of after.", "false"),
            new ParameterSpec("first-element", "int", false, "--decode: first element (structured buffers, vertex buffers).", "0"),
            new ParameterSpec("max-elements", "int", false, "--decode: elements decoded; totals are exact.", "16"),
            new ParameterSpec("replay", "bool", false, "Start a PIX analysis for the format request (not needed on the fixtures).", "false"),
            Page.CursorParameter, Page.LimitParameter, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G3.10" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_ACTIVE_RESOURCES_LIST + PIX_OP_GET_BUFFER_FORMATTING (BufferFormattingRequest) + PIX's BufferFormatParser");
        string? stage = context.Args.Get("stage");
        string? binding = context.Args.Get("binding") is { } b ? Bindings.GetValueOrDefault(b, b.ToUpperInvariant()) : null;
        ulong? register = GpuShaderReferencesOperation.Optional(context, "register");
        ulong? space = GpuShaderReferencesOperation.Optional(context, "space");
        bool decode = PixtoolAtoms.GetBool(context, "decode", false);
        bool before = PixtoolAtoms.GetBool(context, "before", false);
        bool replay = PixtoolAtoms.GetBool(context, "replay", false);
        int first = context.GetInt("first-element", 0, 0, int.MaxValue);
        int maxElements = context.GetInt("max-elements", 16, 1, 4096);
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var request = new JsonObject { ["op"] = "gpu.buffer-format", ["globalId"] = gid, ["startAnalysis"] = replay, ["ignoreIncompatibilities"] = ignore };
        if (stage != null) request["stage"] = stage;
        if (binding != null) request["binding"] = binding;
        if (register != null) request["index"] = (uint)register.Value;
        if (space != null) request["space"] = (uint)space.Value;
        var data = GpuL2.Request(context, run, "buffer-format", request);
        var buffers = data["buffers"]!.AsArray().Select(x => x!.AsObject()).ToList();

        JsonObject? decoded = null;
        if (decode)
        {
            if (buffers.Count != 1)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--decode needs exactly one buffer; the filters select {buffers.Count}. Narrow with --stage / --binding / --register / --space.", null,
                    new JsonObject { ["selected"] = new JsonArray(buffers.Select(x => (JsonNode)JsonValue.Create(x["slotLabel"]!.GetValue<string>() + " (" + x["stage"] + ")")!).ToArray()) });
            decoded = Decode(context, run, ev, buffers[0], before, first, maxElements);
        }
        return new JsonObject
        {
            ["event"] = ev,
            ["analysisRunning"] = data["analysisRunning"]?.DeepClone(),
            ["buffers"] = page.Apply(buffers, x => x.DeepClone(), "items"),
            ["decoded"] = decoded,
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "format.text is PIX's engine format, verbatim; format.layout is PIX's BufferFormatParser result (constant-buffer packing for CBVs, structured otherwise): leaf paths, "
                + "bit offsets within one element, HLSL basic type and display hint. view.offsetBytes / strideBytes / elementCount are the bind point's view as PIX's buffer viewer shows it. "
                + "decoded values come from the PIX API buffer bytes (G3.4) after (or --before) the work item, read from view.offsetBytes; raw is the little-endian hex of each leaf; "
                + "value is null for basic types this decoder does not interpret (8-bit / 6-bit / 4-bit float formats).",
        };
    }

    private static JsonObject Decode(OperationContext context, GpuPixtool.Run run, JsonObject ev, JsonObject buffer, bool before, int first, int maxElements)
    {
        var format = buffer["format"]!.AsObject();
        if (format["state"]!.GetValue<string>() != "ok" || format["layout"]?["state"]?.GetValue<string>() != "ok")
            throw new PixCliException(ErrorCodes.StateUnavailable, $"PIX gave no parsable format for {buffer["slotLabel"]} (format.state {format["state"]}).", null, new JsonObject { ["format"] = format.DeepClone() });
        var layout = format["layout"]!.AsObject();
        ulong apiObjectId = buffer["resource"]!["apiObjectId"]!.GetValue<ulong>();
        string binPath = run.Artifact($"gid{ev["globalId"]}-res{apiObjectId}-{(before ? "before" : "after")}.bin");
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.resource-bytes");
        request["queueId"] = ev["queueId"]!.GetValue<uint>();
        request["index"] = ev["index"]!.GetValue<int>();
        request["expectName"] = ev["name"]!.GetValue<string>();
        request["apiObjectId"] = apiObjectId;
        request["subresource"] = 0u;
        request["beforeEvent"] = before;
        request["outPath"] = Path.GetFullPath(binPath);
        context.Provenance["supportingSources"]!.AsArray().Add("pix-api: buffer bytes (GetBufferBytesFromResource, G3.4; official)");
        var data = GpuApi.Request(context, run, "resource-bytes", request);
        if (data["kind"]?.GetValue<string>() != "buffer")
            throw new PixCliException(ErrorCodes.StateUnavailable, $"API object {apiObjectId} is not a buffer for the PIX API ({data["kind"]}).");
        byte[] bytes = File.ReadAllBytes(binPath);

        bool cbv = buffer["packing"]!.GetValue<string>() == "constant_buffer";
        long offset = buffer["view"]!["offsetBytes"]!.GetValue<long>();
        int elementBytes = layout["elementBytes"]!.GetValue<int>(), aligned = layout["alignedElementBytes"]!.GetValue<int>();
        uint viewStride = buffer["view"]!["strideBytes"]!.GetValue<uint>(), viewCount = buffer["view"]!["elementCount"]!.GetValue<uint>();
        long stride = cbv ? aligned : viewStride > 0 ? viewStride : aligned;
        long available = Math.Max(0, bytes.LongLength - offset);
        long total = cbv ? 1 : viewCount > 0 ? viewCount : stride > 0 ? (available - elementBytes) / stride + 1 : 0;
        if (total < 0) total = 0;
        var leaves = layout["leaves"]!.AsArray().Select(l => l!.AsObject()).ToList();
        var elements = new JsonArray();
        for (long e = first; e < total && e < first + maxElements; e++)
        {
            long baseByte = offset + e * stride;
            elements.Add(new JsonObject
            {
                ["element"] = e,
                ["byteOffset"] = baseByte,
                ["fields"] = new JsonArray(leaves.Select(l => (JsonNode)BufferFieldDecoder.Decode(bytes, baseByte, l)).ToArray()),
            });
        }
        return new JsonObject
        {
            ["slotLabel"] = buffer["slotLabel"]!.DeepClone(),
            ["stage"] = buffer["stage"]!.DeepClone(),
            ["apiObjectId"] = apiObjectId,
            ["beforeEvent"] = before,
            ["resourceBytes"] = bytes.Length,
            ["artifact"] = data["artifact"]?.DeepClone(),
            ["viewOffsetBytes"] = offset,
            ["strideBytes"] = stride,
            ["elementBytes"] = elementBytes,
            ["elementTotal"] = total,
            ["firstElement"] = first,
            ["returned"] = elements.Count,
            ["truncated"] = first + elements.Count < total,
            ["elements"] = elements,
            ["analysis"] = data["analysis"]?.DeepClone(),
        };
    }
}

/// <summary>Decodes one leaf of PIX's buffer layout (bit offset / size, HLSL basic type, display hint) from little-endian bytes.</summary>
internal static class BufferFieldDecoder
{
    public static JsonObject Decode(byte[] bytes, long elementByte, JsonObject leaf)
    {
        string basic = leaf["basicType"]!.GetValue<string>(), display = leaf["display"]!.GetValue<string>();
        long bit = elementByte * 8 + leaf["bitOffset"]!.GetValue<long>();
        int size = (int)leaf["bitSize"]!.GetValue<long>();
        var o = new JsonObject { ["path"] = leaf["path"]!.DeepClone(), ["type"] = leaf["type"]!.DeepClone() };
        if (size <= 0 || size > 64 || bit < 0 || bit + size > bytes.LongLength * 8)
        {
            o["state"] = "out_of_range";
            o["value"] = null;
            return o;
        }
        ulong raw = 0;
        for (int i = 0; i < size; i++)
        {
            long b = bit + i;
            if ((bytes[b >> 3] >> (int)(b & 7) & 1) != 0) raw |= 1UL << i;
        }
        o["raw"] = "0x" + raw.ToString("x" + ((size + 3) / 4).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        o["value"] = Value(raw, size, basic, display);
        return o;
    }

    internal static JsonNode? Value(ulong raw, int size, string basic, string display)
    {
        switch (basic)
        {
            case "BOOL8":
            case "BOOL32":
                return raw != 0;
            case "FLOAT16" when size == 16:
                return Finite((double)BitConverter.UInt16BitsToHalf((ushort)raw));
            case "FLOAT32" when size == 32:
                return Finite(BitConverter.UInt32BitsToSingle((uint)raw));
            case "FLOAT64" when size == 64:
                return Finite(BitConverter.UInt64BitsToDouble(raw));
            case "INT1" or "INT2" or "INT4" or "INT8" or "INT16" or "INT32" or "INT64":
                ulong max = size == 64 ? ulong.MaxValue : (1UL << size) - 1;
                long signed = size == 64 ? (long)raw : (raw & (1UL << (size - 1))) != 0 ? (long)(raw | ~max) : (long)raw;
                return display switch
                {
                    "SIGNED" => JsonValue.Create(signed),
                    "SIGNED_NORMALIZED" => JsonValue.Create(Math.Max(-1.0, signed / (double)((1L << (size - 1)) - 1))),
                    "UNSIGNED_NORMALIZED" => JsonValue.Create(raw / (double)max),
                    _ => JsonValue.Create(raw),
                };
            default:
                return null;
        }
    }

    /// <summary>JSON has no NaN/Inf: those come back as strings.</summary>
    private static JsonNode Finite(double d) => double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(double.IsNaN(d) ? "NaN" : d > 0 ? "+Inf" : "-Inf");
}
