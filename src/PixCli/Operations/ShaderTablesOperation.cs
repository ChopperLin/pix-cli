using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G6.2: shader tables of one DispatchRays from the official PIX API (static document, no replay):
/// IPixRaytracingPipeline::GetShaderTable per stage → IPixShaderTable (records, raw bytes, backing
/// resource) → IPixShaderRecord (export name, local root signature). The record view joins those
/// facts with the DispatchRays call's own table ranges (start offset, size, stride; PIX's
/// ApiCallData from the same document): each record's bytes are cut at the call's stride, split into
/// the 32-byte shader identifier and the local root arguments, and the root arguments are decoded
/// by the record's local root signature (32-bit constants 4-byte aligned, descriptors and tables
/// 8-byte aligned, in parameter order). PIX's own record count is reported next to the call's.
/// </summary>
internal sealed class GpuShaderTablesOperation : IOperation
{
    private const int IdentifierBytes = 32;
    private static readonly (string Key, string CallField)[] Tables =
    {
        ("rayGeneration", "RayGenerationShaderRecord"), ("miss", "MissShaderTable"), ("hitGroup", "HitGroupTable"), ("callable", "CallableShaderTable"),
    };

    public OperationSpec Spec { get; } = new(
        "gpu.shader-tables",
        "Shader tables of one DispatchRays: per table (ray generation, miss, hit group, callable) the call's range, PIX's records with export name, shader identifier, local root signature and decoded root arguments, plus the global root signature. PIX API, no replay.",
        "atom", "writesLocalArtifacts", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the DispatchRays."),
            DrawTarget.ExpectName,
            new ParameterSpec("tables", "list", false, "Subset of ray-generation, miss, hit-group, callable.", "all"),
            new ParameterSpec("max-records", "int", false, "Records listed per table; totals are always exact.", "64"),
            GpuApi.QueueId,
            GpuPixtool.Timeout,
        },
        new[] { "G6.2" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var wanted = GpuPixtool.SplitList(context.Args.Get("tables")).ToList();
        var names = new Dictionary<string, string> { ["ray-generation"] = "rayGeneration", ["miss"] = "miss", ["hit-group"] = "hitGroup", ["callable"] = "callable" };
        if (wanted.Count == 0 || wanted.SequenceEqual(new[] { "all" })) wanted = names.Keys.ToList();
        if (wanted.FirstOrDefault(w => !names.ContainsKey(w)) is { } bad)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Unknown table '{bad}'; use {string.Join(", ", names.Keys)}.");
        int maxRecords = context.GetInt("max-records", 64, 0, 100_000);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out _);
        var state = GpuApi.Request(context, run, "raytracing-state", new JsonObject
        {
            ["op"] = "gpu.raytracing-state",
            ["queueId"] = ev["queueId"]!.GetValue<uint>(),
            ["index"] = ev["index"]!.GetValue<int>(),
            ["expectName"] = ev["name"]!.GetValue<string>(),
            ["maxRecords"] = maxRecords,
            ["maxTableBytes"] = 16 * 1024 * 1024,
        });
        var call = DispatchRaysRanges(state["event"]?["apiCallData"]?.GetValue<string>());

        var tables = new JsonObject();
        foreach (var (key, field) in Tables)
        {
            if (!wanted.Contains(names.First(n => n.Value == key).Key)) continue;
            tables[key] = Table(key, state["shaderTables"]?[key] as JsonObject, call.GetValueOrDefault(field), maxRecords);
        }
        // U5: tables whose start address lies in a heap: the placed resource covering the call's start offset (gpu.heaps).
        var heapTables = tables.Select(t => t.Value as JsonObject).Where(t => t?["resource"]?["kind"]?.GetValue<string>() == "heap").ToList();
        if (heapTables.Count > 0)
        {
            var heaps = HeapBacking.Heaps(context, run);
            foreach (var t in heapTables)
            {
                var r = t!["resource"]!.AsObject();
                ulong heapId = r["apiObjectId"]!.GetValue<ulong>();
                if (L(t["dispatchRange"]?["startOffset"]) is long off && t["dispatchRange"]?["resource"]?.GetValue<string>() == $"obj#{heapId}" && heaps.TryGetValue(heapId, out var heap))
                {
                    var placement = HeapBacking.Placement(heap, (ulong)off);
                    placement["offsetBasis"] = "the DispatchRays call's StartAddress {Offset, ResourceOrHeap} (PIX ApiCallData)";
                    r["placement"] = placement;
                }
                else r["placement"] = new JsonObject { ["state"] = "unknown", ["reason"] = "The call's start address does not name this heap with an offset." };
            }
        }
        return new JsonObject
        {
            ["event"] = ev,
            ["programType"] = state["programType"]?.DeepClone(),
            ["globalRootSignature"] = state["globalRootSignature"]?.DeepClone(),
            ["shaders"] = state["shaders"]?.DeepClone(),
            ["dispatch"] = call.TryGetValue("dimensions", out var dims) ? dims.DeepClone() : null,
            ["tables"] = tables,
            ["note"] = "recordCount is PIX's (IPixShaderTable::GetRecordCount); dispatchedRecordCount is the DispatchRays range (SizeInBytes / StrideInBytes; 1 for ray generation). "
                + "PIX's table bytes start at the call's start address and can run to the end of the buffer, so records past the call's range are kept and marked inDispatchedRange=false. "
                + "rootArguments are decoded by pix-cli from the record bytes and the local root signature; shader identifiers are driver-specific bytes.",
        };
    }

    /// <summary>DispatchRays desc from PIX's ApiCallData XML: per table start offset, resource, size, stride.</summary>
    internal static Dictionary<string, JsonObject> DispatchRaysRanges(string? xml)
    {
        var d = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(xml)) return d;
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (System.Xml.XmlException) { return d; }
        var desc = root.Element("pDesc");
        if (root.Name.LocalName != "DispatchRays" || desc == null) return d;
        foreach (var (_, field) in Tables)
        {
            var t = desc.Element(field);
            if (t == null) continue;
            var o = new JsonObject
            {
                ["startOffset"] = Num(t.Element("StartAddress")?.Element("Offset")?.Value),
                ["resource"] = t.Element("StartAddress")?.Element("ResourceOrHeap")?.Value,
                ["sizeInBytes"] = Num(t.Element("SizeInBytes")?.Value),
            };
            if (t.Element("StrideInBytes") is { } s) o["strideInBytes"] = Num(s.Value);
            d[field] = o;
        }
        d["dimensions"] = new JsonObject
        {
            ["width"] = Num(desc.Element("Width")?.Value), ["height"] = Num(desc.Element("Height")?.Value), ["depth"] = Num(desc.Element("Depth")?.Value),
        };
        return d;
    }

    private static long? L(JsonNode? n) => n is JsonValue v && v.TryGetValue(out long x) ? x : null;

    private static long? Num(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : null;

    private static JsonObject Table(string key, JsonObject? pix, JsonObject? call, int maxRecords)
    {
        var o = new JsonObject { ["dispatchRange"] = call?.DeepClone() };
        long? size = L(call?["sizeInBytes"]);
        long? stride = key == "rayGeneration" ? size : L(call?["strideInBytes"]);
        long? dispatched = size == null ? null : size == 0 ? 0 : key == "rayGeneration" ? 1 : stride is > 0 ? size / stride : null;
        o["dispatchedRecordCount"] = dispatched;
        if (pix == null) { o["state"] = "unknown"; return o; }
        if (pix["state"]?.GetValue<string>() != "present")
        {
            // PIX has no table for this stage; with an empty call range that is the expected absence.
            o["state"] = size == 0 ? "absent" : pix["state"]?.DeepClone();
            o["pix"] = pix.DeepClone();
            return o;
        }
        o["state"] = "present";
        o["recordCount"] = pix["recordCount"]?.DeepClone();
        o["resource"] = pix["resource"]?.DeepClone();
        o["pixRawBytes"] = pix["rawBytes"] is JsonObject rb ? new JsonObject { ["size"] = rb["size"]?.DeepClone(), ["sha256"] = rb["sha256"]?.DeepClone() } : null;
        o["recordStride"] = stride;
        string? hex = pix["rawBytes"]?["hex"]?.GetValue<string>();
        byte[]? raw = hex != null ? Convert.FromHexString(hex) : null;
        var records = new JsonArray();
        foreach (var r in pix["records"]?["items"]?.AsArray() ?? new JsonArray())
        {
            if (records.Count >= maxRecords) break;
            int i = r!["index"]!.GetValue<int>();
            var j = new JsonObject
            {
                ["index"] = i,
                ["byteOffset"] = stride is > 0 ? i * stride : null,
                ["inDispatchedRange"] = dispatched is long n ? i < n : null,
                ["exportName"] = r["exportName"]?.DeepClone(),
                ["localRootSignature"] = r["localRootSignature"]?.DeepClone(),
            };
            if (raw != null && stride is long st && st >= IdentifierBytes && (i + 1) * st <= raw.Length)
            {
                var bytes = raw.AsSpan((int)(i * st), (int)st);
                j["shaderIdentifierHex"] = Convert.ToHexString(bytes[..IdentifierBytes]);
                j["rootArgumentsHex"] = Convert.ToHexString(bytes[IdentifierBytes..]);
                j["rootArguments"] = dispatched is long dn && i >= dn
                    ? new JsonObject { ["state"] = "not_decoded", ["note"] = "outside the DispatchRays range of this table" }
                    : DecodeRootArguments(bytes[IdentifierBytes..].ToArray(), r["localRootSignature"] as JsonObject);
            }
            else
            {
                j["recordBytes"] = new JsonObject { ["state"] = "unavailable", ["note"] = "PIX's raw bytes do not cover this record at the call's stride." };
            }
            records.Add(j);
        }
        int total = pix["records"]?["total"]?.GetValue<int>() ?? records.Count;
        o["records"] = new JsonObject { ["total"] = total, ["returned"] = records.Count, ["truncated"] = total > records.Count, ["items"] = records };
        return o;
    }

    /// <summary>Local root arguments in parameter order (D3D12: constants 4-byte aligned, descriptors/tables 8-byte aligned).</summary>
    internal static JsonNode DecodeRootArguments(byte[] args, JsonObject? localRootSignature)
    {
        if (localRootSignature?["parameters"] is not JsonArray parameters)
            return new JsonObject { ["state"] = "no_local_root_signature", ["bytes"] = args.Length };
        var list = new JsonArray();
        int off = 0;
        foreach (var p in parameters)
        {
            string type = p!["Type"]?.GetValue<string>() ?? "";
            var item = new JsonObject { ["parameterIndex"] = p["index"]?.DeepClone(), ["type"] = type.Replace("D3D12_ROOT_PARAMETER_TYPE_", "") };
            if (type.EndsWith("32BIT_CONSTANTS", StringComparison.Ordinal))
            {
                int n = p["Constant"]?["Num32BitValues"]?.GetValue<int>() ?? p["Constants"]?["Num32BitValues"]?.GetValue<int>() ?? 0;
                off = (off + 3) & ~3;
                item["byteOffset"] = off;
                if (off + 4 * n > args.Length) { item["error"] = "root arguments shorter than the local root signature"; list.Add(item); break; }
                var u = new JsonArray();
                var f = new JsonArray();
                for (int k = 0; k < n; k++)
                {
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(args.AsSpan(off + 4 * k));
                    u.Add(v);
                    float fv = BitConverter.Int32BitsToSingle((int)v);
                    f.Add(float.IsFinite(fv) ? (double)fv : fv.ToString("R", CultureInfo.InvariantCulture));
                }
                item["uint32"] = u;
                item["float32"] = f;
                off += 4 * n;
            }
            else
            {
                off = (off + 7) & ~7;
                item["byteOffset"] = off;
                if (off + 8 > args.Length) { item["error"] = "root arguments shorter than the local root signature"; list.Add(item); break; }
                item[type.EndsWith("DESCRIPTOR_TABLE", StringComparison.Ordinal) ? "gpuDescriptorHandle" : "gpuVirtualAddress"] = $"0x{BinaryPrimitives.ReadUInt64LittleEndian(args.AsSpan(off)):X16}";
                off += 8;
            }
            list.Add(item);
        }
        return new JsonObject { ["state"] = "decoded", ["bytesUsed"] = off, ["bytes"] = args.Length, ["parameters"] = list };
    }
}
