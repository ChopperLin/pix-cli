using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.4: PIX's Descriptor Heaps view. Without --global-id: the heaps PIX lists. With --global-id
/// and --heap-id: that heap's descriptors as they are at that work item (kind, referenced resource,
/// view description), paged, plus the official PIX API's bindings at the event (heap index per
/// descriptor-table binding, resource) cross-checked against the heap's descriptor at that index.
/// Heap list and contents: L2 (PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS / _GET_DESCRIPTOR_HEAP_CONTENT),
/// no replay. Bindings: PIX API static document.
/// </summary>
internal sealed class GpuDescriptorHeapsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.descriptor-heaps",
        "Descriptor heaps PIX lists; with --global-id and --heap-id, that heap's descriptors at the work item (index, kind, referenced resource, view fields), paged, and the PIX API's bindings at the event (heap index, resource) cross-checked against them. L2 (PIX internal request, build-pinned) + PIX API. No replay.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", false, "Work item whose heap contents to read (required with --heap-id)."),
            new ParameterSpec("heap-id", "int", false, "Descriptor heap API object id (from this operation without --heap-id, or gpu.object-inventory --type descriptor_heap)."),
            new ParameterSpec("expect-name", "string", false, "Fail with event.name_mismatch unless the Global ID's event has exactly this name."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G2.4" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS / PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT");
        var page = Page.From(context);
        ulong? gid = GpuShaderReferencesOperation.Optional(context, "global-id");
        ulong? heapId = GpuShaderReferencesOperation.Optional(context, "heap-id");
        if (heapId != null && gid == null)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--heap-id needs --global-id: heap contents are read as they are at one work item.");
        if (gid > uint.MaxValue) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--global-id is out of range.");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        JsonObject? ev = null;
        JsonObject? api = null;
        var probeIndices = new List<uint>();
        if (gid != null)
        {
            var index = GpuL2.GlobalIdIndex(context, run);
            GpuL2.LabelEventSource(context);
            var hits = index.GetValueOrDefault((long)gid.Value) ?? new List<JsonObject>();
            if (hits.Count == 0)
                throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {gid} on any GPU queue.",
                    PixCliException.RecoveryAction("list_events", "Run gpu.events --has-global-id true."));
            if (hits.Count > 1)
                throw new PixCliException(ErrorCodes.EventNotFound, $"Global ID {gid} names {hits.Count} events; it does not identify one work item.", null,
                    new JsonObject { ["candidates"] = new JsonArray(hits.Select(h => (JsonNode)h.DeepClone()).ToArray()) });
            ev = hits[0];
            string name = ev["name"]!.GetValue<string>();
            if (context.Args.Get("expect-name") is { } expected && expected != name)
                throw new PixCliException(ErrorCodes.EventNameMismatch, $"Global ID {gid} is '{name}', not '{expected}'.");
            api = ApiBindings(context, run, ev);
            foreach (var b in api["bindings"]?.AsArray() ?? new JsonArray())
                if (b!["descriptorHeapIndex"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number) probeIndices.Add(b["descriptorHeapIndex"]!.GetValue<uint>());
        }

        var request = new JsonObject { ["op"] = "gpu.descriptor-heaps" };
        if (heapId != null)
        {
            request["globalId"] = (uint)gid!.Value;
            request["heapIds"] = new JsonArray(heapId.Value);
            request["descriptorStart"] = page.Offset;
            request["descriptorCount"] = page.Limit;
            request["descriptorIndices"] = new JsonArray(probeIndices.Distinct().Take(256).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        }
        var data = GpuL2.Request(context, run, "descriptor-heaps", request);

        var result = new JsonObject
        {
            ["heaps"] = new JsonArray(data["heaps"]!.AsArray().Select(h => (JsonNode)HeapRow(h!.AsObject())).ToArray()),
            ["heapTotal"] = data["heapCount"]!.DeepClone(),
        };
        if (ev != null)
        {
            result["globalId"] = gid;
            result["event"] = ev.DeepClone();
            result["apiBindings"] = api;
        }
        if (heapId != null)
        {
            var c = data["contents"]!.AsArray().Single()!.AsObject();
            if (c["error"] is JsonObject err)
            {
                if (err["code"]?.GetValue<string>() == "resource.not_found")
                    throw new PixCliException(ErrorCodes.ResourceNotFound, err["message"]!.GetValue<string>(),
                        PixCliException.RecoveryAction("list_heaps", "Run gpu.descriptor-heaps without --heap-id to list heap ids."));
                throw new PixCliException(ErrorCodes.L2RequestFailed, err["message"]?.GetValue<string>() ?? "Descriptor heap content request failed.", null, new JsonObject { ["hostError"] = err.DeepClone() });
            }
            int total = c["descriptorTotal"]!.GetValue<int>();
            var descriptors = c["descriptors"]!.AsArray().Select(d => (JsonNode)Descriptor(d!.AsObject())).ToArray();
            int next = page.Offset + descriptors.Length;
            result["heapApiObjectId"] = heapId;
            result["descriptors"] = new JsonObject
            {
                ["total"] = total,
                ["returned"] = descriptors.Length,
                ["cursor"] = page.Offset.ToString(CultureInfo.InvariantCulture),
                ["nextCursor"] = next < total ? next.ToString(CultureInfo.InvariantCulture) : null,
                ["truncated"] = next < total,
                ["items"] = new JsonArray(descriptors),
            };
            var rowsSeen = descriptors.Select(d => d!.AsObject()).Concat(c["probes"]!.AsArray().Select(p => Descriptor(p!.AsObject()))).ToList();
            result["crossCheck"] = CrossCheck(api, c["probes"]!.AsArray().Select(p => Descriptor(p!.AsObject())).ToList(), heapId.Value, total, HeapKind(rowsSeen));
            result["shape"] = c["shape"]?.DeepClone();
        }
        result["session"] = data["session"]?.DeepClone();
        result["timingsMs"] = new JsonObject { ["list"] = data["listMs"]?.DeepClone(), ["content"] = data["contentMs"]?.DeepClone() };
        result["note"] = "Descriptors are PIX's rows verbatim: kind and fields as PIX displays them; engineResource is PIX's engine resource reference (res#N), resourceApiObjectId the API object PIX links from pResource. "
            + "PIX's heap list reports descriptorCount 0xFFFFFFFF for every heap on 2610.28 (kept raw); descriptors.total is the number of rows PIX returned for the heap.";
        return result;
    }

    private static JsonObject HeapRow(JsonObject h)
    {
        uint raw = h["descriptorCount"]!.GetValue<uint>();
        return new JsonObject
        {
            ["apiObjectId"] = h["apiObjectId"]!.DeepClone(),
            ["label"] = h["name"]!.DeepClone(),
            ["descriptorCount"] = raw == uint.MaxValue ? null : raw,
            ["descriptorCountRaw"] = raw,
            ["descriptorCountState"] = raw == uint.MaxValue ? "not reported by PIX's heap list (0xFFFFFFFF); read the heap's contents for its row count" : "reported",
        };
    }

    private static JsonObject Descriptor(JsonObject d)
    {
        var o = new JsonObject
        {
            ["index"] = d["index"]!.DeepClone(),
            ["kind"] = d["kind"]!.DeepClone(),
            ["engineResource"] = d["value"]?.DeepClone(),
        };
        if (d["link"]?["engineResourceId"] is { } er) o["engineResourceId"] = er.DeepClone();
        var fields = d["fields"]!.AsArray();
        var pResource = fields.FirstOrDefault(f => f!["name"]?.GetValue<string>() == "pResource");
        o["resourceApiObjectId"] = pResource?["link"]?["apiObjectId"]?.DeepClone();
        o["fields"] = new JsonArray(fields.Select(f => (JsonNode)new JsonObject
        {
            ["level"] = f!["level"]!.GetValue<uint>() - 1,
            ["name"] = f["name"]!.DeepClone(),
            ["value"] = f["value"]?.DeepClone(),
            ["link"] = f["link"]?.DeepClone(),
        }).ToArray());
        return o;
    }

    /// <summary>The PIX API's bindings at the event, from the static document. Events without program state are an explicit state.</summary>
    private static JsonObject ApiBindings(OperationContext context, GpuPixtool.Run run, JsonObject ev)
    {
        try
        {
            var data = GpuApi.Request(context, run, "descriptor-heap-bindings", new JsonObject
            {
                ["op"] = "gpu.descriptor-heap-bindings",
                ["queueId"] = ev["queueId"]!.GetValue<uint>(),
                ["index"] = ev["index"]!.GetValue<int>(),
                ["expectName"] = ev["name"]!.GetValue<string>(),
            });
            return new JsonObject
            {
                ["source"] = "pix-api (official, static document): GetProgramState → GetResourceViews → GetBindings",
                ["state"] = "available",
                ["descriptorHeaps"] = data["descriptorHeaps"]!.DeepClone(),
                ["bindings"] = data["bindings"]!.DeepClone(),
            };
        }
        catch (PixCliException ex) when (ex.Code == ErrorCodes.StateUnavailable)
        {
            return new JsonObject { ["source"] = "pix-api", ["state"] = "unavailable", ["reason"] = ex.Message };
        }
    }

    /// <summary>
    /// What the heap holds, from the kinds of the rows read (this page and the probed indices):
    /// "sampler" (only Sampler rows), "cbv_srv_uav" (only view rows), else "unknown".
    /// </summary>
    internal static string HeapKind(IEnumerable<JsonObject> rows)
    {
        bool sampler = false, view = false;
        foreach (var r in rows)
        {
            string k = r["kind"]?.GetValue<string>() ?? "";
            if (k.Length == 0) continue;
            if (k.Contains("Sampler", StringComparison.OrdinalIgnoreCase)) sampler = true; else view = true;
        }
        return sampler == view ? "unknown" : sampler ? "sampler" : "cbv_srv_uav";
    }

    /// <summary>
    /// Each descriptor-table binding the PIX API reports (heap index i, resource R) against this heap's
    /// descriptor i. The API does not name the heap (GetDescriptorHeap answers 0x80070490 on 2610.28).
    /// A binding cannot read this heap when its view type belongs to the other heap type (sampler vs
    /// CBV/SRV/UAV) or its index is beyond this heap's rows: such bindings are not applicable, not
    /// disagreements. Sampler bindings are compared field by field (PIX API GetSamplerDesc vs PIX's
    /// descriptor-heap view), with both values kept: the two sources can differ (MinLOD / MaxLOD on 2610.28).
    /// </summary>
    internal static JsonObject CrossCheck(JsonObject? api, List<JsonObject> probes, ulong heapId, long heapRows, string heapKind)
    {
        if (api?["state"]?.GetValue<string>() != "available")
            return new JsonObject { ["state"] = "not checked", ["reason"] = "no PIX API program state at this event" };
        var rows = new JsonArray();
        int agree = 0, total = 0, notApplicable = 0, notProbed = 0, samplersCompared = 0, samplersAgreeing = 0;
        var fieldDisagreements = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in api["bindings"]!.AsArray())
        {
            if (b!["descriptorHeapIndex"]?.GetValueKind() != System.Text.Json.JsonValueKind.Number) continue;
            uint i = b["descriptorHeapIndex"]!.GetValue<uint>();
            bool isSampler = b["viewType"]?.GetValue<string>() == "PIX_RESOURCE_SAMPLER";
            var row = new JsonObject
            {
                ["slot"] = b["slot"]!.DeepClone(),
                ["viewType"] = b["viewType"]!.DeepClone(),
                ["stage"] = b["stage"]?.DeepClone(),
                ["rootParameterIndex"] = b["rootParameterIndex"]?.DeepClone(),
                ["descriptorHeapIndex"] = i,
            };
            rows.Add(row);
            if (heapKind != "unknown" && (heapKind == "sampler") != isSampler)
            {
                notApplicable++;
                row["agrees"] = null;
                row["state"] = $"not applicable: a {(isSampler ? "sampler" : "CBV/SRV/UAV")} binding reads a {(isSampler ? "sampler" : "CBV/SRV/UAV")} heap; heap {heapId} holds {(heapKind == "sampler" ? "samplers" : "CBV/SRV/UAV descriptors")}";
                continue;
            }
            if (i >= heapRows)
            {
                notApplicable++;
                row["agrees"] = null;
                row["state"] = $"not applicable: index {i} is beyond heap {heapId}'s {heapRows} rows, so the binding reads another heap";
                continue;
            }
            var d = probes.FirstOrDefault(p => p["index"]!.GetValue<uint>() == i);
            if (d == null)
            {
                notProbed++;
                row["agrees"] = null;
                row["state"] = "not probed (more distinct indices than the probe bound)";
                continue;
            }
            row["heapDescriptorKind"] = d["kind"]?.DeepClone();
            if (isSampler)
            {
                var cmp = CompareSampler(b["samplerDesc"] as JsonObject, d);
                row["samplerFields"] = cmp.Fields;
                row["agrees"] = cmp.Agrees;
                row["state"] = cmp.Agrees switch
                {
                    true => "same sampler description in both sources",
                    false => "sampler fields differ between the PIX API and PIX's descriptor-heap view (both kept)",
                    null => "not compared (no PIX API sampler description)",
                };
                if (cmp.Agrees != null)
                {
                    samplersCompared++;
                    if (cmp.Agrees == true) samplersAgreeing++;
                    foreach (var f in cmp.Fields.Where(f => f!["agrees"]?.GetValue<bool>() == false))
                        fieldDisagreements[f!["field"]!.GetValue<string>()] = fieldDisagreements.GetValueOrDefault(f["field"]!.GetValue<string>()) + 1;
                }
                continue;
            }
            ulong? apiRes = b["resource"]?["apiObjectId"]?.GetValue<ulong>();
            ulong? heapRes = d["resourceApiObjectId"]?.GetValue<ulong>();
            total++;
            bool ok = apiRes != null && apiRes == heapRes;
            if (ok) agree++;
            row["apiResourceApiObjectId"] = apiRes;
            row["heapResourceApiObjectId"] = heapRes;
            row["agrees"] = ok;
            row["state"] = ok ? "same resource" : "differs";
        }
        var disagreements = new JsonObject();
        foreach (var (k, v) in fieldDisagreements) disagreements[k] = v;
        return new JsonObject
        {
            ["heapApiObjectId"] = heapId,
            ["heapKind"] = heapKind,
            ["heapKindBasis"] = "kinds of the heap rows read (this page and the probed indices)",
            ["heapRows"] = heapRows,
            ["comparedBindings"] = total,
            ["agreeing"] = agree,
            ["notApplicable"] = notApplicable,
            ["notProbed"] = notProbed,
            ["samplers"] = new JsonObject
            {
                ["compared"] = samplersCompared,
                ["agreeing"] = samplersAgreeing,
                ["fieldDisagreements"] = disagreements,
                ["sources"] = "pixApi = IPixSampler GetSamplerDesc (official PIX API, static document); descriptorHeapView = PIX's Descriptor Heaps view row (L2). Values are each source's own text / number.",
            },
            ["rows"] = rows,
        };
    }

    private static readonly string[] SamplerEnumPrefixes = { "D3D12_FILTER_", "D3D12_TEXTURE_ADDRESS_MODE_", "D3D12_COMPARISON_FUNC_", "D3D12_SAMPLER_FLAG_" };

    /// <summary>Field-by-field: enum names without the D3D12_ prefix, numbers at the heap view's printed precision (6 significant digits), FLT_MAX as float.MaxValue.</summary>
    internal static (JsonArray Fields, bool? Agrees) CompareSampler(JsonObject? apiDesc, JsonObject heapRow)
    {
        var fields = new JsonArray();
        if (apiDesc == null || apiDesc["error"] != null)
            return (fields, null);
        var heapFields = (heapRow["fields"] as JsonArray ?? new JsonArray()).Where(f => f!["level"]?.GetValue<uint>() == 0)
            .GroupBy(f => f!["name"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.First()!["value"], StringComparer.Ordinal);
        bool all = true;
        foreach (var (name, apiValue) in apiDesc)
        {
            if (!heapFields.TryGetValue(name, out var heapValue))
            {
                fields.Add(new JsonObject { ["field"] = name, ["pixApi"] = apiValue?.DeepClone(), ["descriptorHeapView"] = null, ["agrees"] = null, ["state"] = "absent from the heap view" });
                continue;
            }
            bool? same = SameSamplerValue(apiValue, heapValue);
            if (same == false) all = false;
            fields.Add(new JsonObject { ["field"] = name, ["pixApi"] = apiValue?.DeepClone(), ["descriptorHeapView"] = heapValue?.DeepClone(), ["agrees"] = same });
        }
        return (fields, all);
    }

    private static bool? SameSamplerValue(JsonNode? api, JsonNode? heap)
    {
        var a = Numbers(api);
        var h = Numbers(heap);
        if (a != null && h != null)
            return a.Count == h.Count && a.Zip(h).All(p => p.First == p.Second || Math.Abs(p.First - p.Second) <= 1e-5 * Math.Max(Math.Abs(p.First), Math.Abs(p.Second)));
        if (api is JsonValue av && av.TryGetValue(out string? at) && heap is JsonValue hv && hv.TryGetValue(out string? ht))
        {
            foreach (var p in SamplerEnumPrefixes) if (at.StartsWith(p, StringComparison.Ordinal)) at = at[p.Length..];
            return string.Equals(at, ht, StringComparison.Ordinal);
        }
        return null;
    }

    /// <summary>A number, a list of numbers, or the heap view's text form ("0.00000f", "FLT_MAX", "(0.0f, 0.0f, 0.0f, 0.0f)"); null when not numeric.</summary>
    private static List<double>? Numbers(JsonNode? v)
    {
        switch (v)
        {
            case JsonArray arr:
            {
                var l = new List<double>();
                foreach (var x in arr) { var n = Numbers(x); if (n == null || n.Count != 1) return null; l.Add(n[0]); }
                return l;
            }
            case JsonValue jv when jv.TryGetValue(out double d):
                return new List<double> { d };
            case JsonValue jv when jv.TryGetValue(out string? text):
            {
                var parts = text.Trim().TrimStart('(').TrimEnd(')').Split(',', StringSplitOptions.TrimEntries);
                var l = new List<double>();
                foreach (var part in parts)
                {
                    string t = part.EndsWith('f') && !part.EndsWith("inf", StringComparison.OrdinalIgnoreCase) ? part[..^1] : part;
                    if (t == "FLT_MAX") l.Add(float.MaxValue);
                    else if (t == "-FLT_MAX") l.Add(-float.MaxValue);
                    else if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) l.Add(x);
                    else return null;
                }
                return l;
            }
            default:
                return null;
        }
    }
}
