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
            result["crossCheck"] = CrossCheck(api, c["probes"]!.AsArray().Select(p => Descriptor(p!.AsObject())).ToList(), heapId.Value);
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
    /// Each descriptor-table binding the PIX API reports (heap index i, resource R) against this heap's
    /// descriptor i. The API does not name the heap (GetDescriptorHeap answers 0x80070490 on 2610.28),
    /// so a disagreement can also mean the binding reads another heap; it is reported, never resolved.
    /// </summary>
    private static JsonObject CrossCheck(JsonObject? api, List<JsonObject> probes, ulong heapId)
    {
        if (api?["state"]?.GetValue<string>() != "available")
            return new JsonObject { ["state"] = "not checked", ["reason"] = "no PIX API program state at this event" };
        var rows = new JsonArray();
        int agree = 0, total = 0;
        foreach (var b in api["bindings"]!.AsArray())
        {
            if (b!["descriptorHeapIndex"]?.GetValueKind() != System.Text.Json.JsonValueKind.Number) continue;
            uint i = b["descriptorHeapIndex"]!.GetValue<uint>();
            ulong? apiRes = b["resource"]?["apiObjectId"]?.GetValue<ulong>();
            var d = probes.FirstOrDefault(p => p["index"]!.GetValue<uint>() == i);
            ulong? heapRes = d?["resourceApiObjectId"]?.GetValue<ulong>();
            if (b["viewType"]?.GetValue<string>() == "PIX_RESOURCE_SAMPLER")
            {
                // Samplers name no resource, so there is nothing to compare by identity.
                rows.Add(new JsonObject
                {
                    ["slot"] = b["slot"]!.DeepClone(), ["viewType"] = b["viewType"]!.DeepClone(), ["stage"] = b["stage"]?.DeepClone(),
                    ["rootParameterIndex"] = b["rootParameterIndex"]?.DeepClone(), ["descriptorHeapIndex"] = i,
                    ["agrees"] = null, ["state"] = "not compared (sampler: no resource identity)",
                });
                continue;
            }
            total++;
            bool ok = d != null && apiRes != null && apiRes == heapRes;
            if (ok) agree++;
            rows.Add(new JsonObject
            {
                ["slot"] = b["slot"]!.DeepClone(),
                ["viewType"] = b["viewType"]!.DeepClone(),
                ["stage"] = b["stage"]?.DeepClone(),
                ["rootParameterIndex"] = b["rootParameterIndex"]?.DeepClone(),
                ["descriptorHeapIndex"] = i,
                ["apiResourceApiObjectId"] = apiRes,
                ["heapDescriptorKind"] = d?["kind"]?.DeepClone(),
                ["heapResourceApiObjectId"] = heapRes,
                ["agrees"] = ok,
                ["state"] = d == null ? "index outside this heap" : ok ? "same resource" : "differs (the binding may read another heap)",
            });
        }
        return new JsonObject
        {
            ["heapApiObjectId"] = heapId,
            ["comparedBindings"] = total,
            ["agreeing"] = agree,
            ["rows"] = rows,
        };
    }
}
