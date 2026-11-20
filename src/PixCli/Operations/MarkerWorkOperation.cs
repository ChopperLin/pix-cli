using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G1.10: what a marker's subtree holds as GPU work PIX recorded, by API call kind: draws,
/// dispatches, rays, mesh, ExecuteIndirect, graphs (shader work) and barriers, copies, clears,
/// resolves, AS builds, queries, meta commands (no shader of the title). PIX replays only recorded
/// API calls, so a subtree with 0 shader work items holds no shader dispatch replay could run,
/// whatever its name says. Facts only (counts by call name); no verdict. Wrapper over gpu.events
/// (PIX API) and, for barrier entries, gpu.event's ApiCallData.
/// </summary>
internal sealed class GpuMarkerWorkOperation : IOperation
{
    /// <summary>Exact API call names per category. Names outside the table are "other" and listed by name.</summary>
    internal static readonly (string Category, bool Shader, string[] Names)[] Categories =
    {
        ("draw", true, new[] { "DrawInstanced", "DrawIndexedInstanced" }),
        ("dispatch", true, new[] { "Dispatch" }),
        ("dispatchRays", true, new[] { "DispatchRays" }),
        ("dispatchMesh", true, new[] { "DispatchMesh" }),
        ("executeIndirect", true, new[] { "ExecuteIndirect" }),
        ("dispatchGraph", true, new[] { "DispatchGraph" }),
        ("barrier", false, new[] { "ResourceBarrier", "Barrier" }),
        ("copy", false, new[] { "CopyBufferRegion", "CopyTextureRegion", "CopyResource", "CopyTiles", "WriteBufferImmediate", "AtomicCopyBufferUINT", "AtomicCopyBufferUINT64" }),
        ("clear", false, new[] { "ClearRenderTargetView", "ClearDepthStencilView", "ClearUnorderedAccessViewUint", "ClearUnorderedAccessViewFloat", "DiscardResource" }),
        ("resolve", false, new[] { "ResolveSubresource", "ResolveSubresourceRegion", "ResolveQueryData" }),
        ("accelerationStructure", false, new[] { "BuildRaytracingAccelerationStructure", "CopyRaytracingAccelerationStructure", "EmitRaytracingAccelerationStructurePostbuildInfo" }),
        ("query", false, new[] { "BeginQuery", "EndQuery" }),
        ("metaCommand", false, new[] { "InitializeMetaCommand", "ExecuteMetaCommand" }),
        ("sync", false, new[] { "Signal", "Wait", "Present", "ExecuteCommandLists" }),
    };

    private static readonly Dictionary<string, int> CategoryOf = Categories
        .SelectMany((c, i) => c.Names.Select(n => (n, i))).ToDictionary(x => x.n, x => x.i, StringComparer.Ordinal);

    private const int MaxBarrierCalls = 20_000;

    public OperationSpec Spec { get; } = new(
        "gpu.marker-work",
        "GPU work PIX recorded under a marker (or every marker), counted by API call kind: shader work (draw, dispatch, rays, mesh, ExecuteIndirect, graph) vs barriers, copies, clears, resolves, AS builds, queries, meta commands; optional barrier entries by type. A subtree with 0 shader work items holds nothing replay can re-run as shaders. Facts only. No replay.",
        "wrapper", "writesLocalArtifacts", "pix-api",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("index", "int", false, "Marker event index (gpu.events). Without it, every event with children is listed (filters, paging)."),
            new ParameterSpec("expect-name", "string", false, "With --index: fail with event.name_mismatch unless the event has exactly this name."),
            new ParameterSpec("name-contains", "string", false, "List mode: case-insensitive substring filter on the marker name."),
            new ParameterSpec("without-shader-work", "bool", false, "List mode: true keeps markers with >= 1 GPU work item and 0 shader work items."),
            new ParameterSpec("outermost", "bool", false, "List mode: drop a marker when an ancestor also passes the filters.", "false"),
            new ParameterSpec("barrier-entries", "bool", false, $"With --index: read each barrier call's parameters and count barrier entries by type (at most {MaxBarrierCalls} calls).", "false"),
            new ParameterSpec("max-work-items", "int", false, "With --index: GPU work items listed (in event order; totals are exact).", "200"),
            new ParameterSpec("cpu-timeline", "bool", false, "With --index: also scan PIX's CPU Timeline event names (gpu.cpu-timeline, L2 static, cached) for vendor extension calls. Frame-wide: CPU events are not scoped to the marker.", "false"),
            GpuApi.QueueId,
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G1.10" });

    private sealed class Counts
    {
        public readonly long[] ByCategory = new long[Categories.Length];
        public long Other, Events, WorkItems, NonWorkEvents, NonWorkCalls, VendorExtensionCalls;
        public long? FirstGid, LastGid;
        public readonly Dictionary<string, long> OtherNames = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> NonWorkCallNames = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> VendorNames = new(StringComparer.Ordinal);

        public long ShaderWork => Categories.Select((c, i) => c.Shader ? ByCategory[i] : 0).Sum();

        public void AddSelf(GpuEvent e)
        {
            Events++;
            string call = CallName(e.Name);
            if (IsVendorExtensionCall(call))
            {
                VendorExtensionCalls++;
                VendorNames[call] = VendorNames.GetValueOrDefault(call) + 1;
            }
            if (e.GlobalId is not long gid)
            {
                NonWorkEvents++;
                // A leaf without a Global ID is a recorded call that is not GPU work (state setting, Reset, Close, ...).
                if (e.ChildCount == 0)
                {
                    NonWorkCalls++;
                    NonWorkCallNames[call] = NonWorkCallNames.GetValueOrDefault(call) + 1;
                }
                return;
            }
            WorkItems++;
            FirstGid = FirstGid == null ? gid : Math.Min(FirstGid.Value, gid);
            LastGid = LastGid == null ? gid : Math.Max(LastGid.Value, gid);
            string name = CallName(e.Name);
            if (CategoryOf.TryGetValue(name, out int ci)) ByCategory[ci]++;
            else
            {
                Other++;
                OtherNames[name] = OtherNames.GetValueOrDefault(name) + 1;
            }
        }

        public void Add(Counts c)
        {
            for (int i = 0; i < ByCategory.Length; i++) ByCategory[i] += c.ByCategory[i];
            Other += c.Other; Events += c.Events; WorkItems += c.WorkItems; NonWorkEvents += c.NonWorkEvents;
            NonWorkCalls += c.NonWorkCalls; VendorExtensionCalls += c.VendorExtensionCalls;
            foreach (var (k, v) in c.NonWorkCallNames) NonWorkCallNames[k] = NonWorkCallNames.GetValueOrDefault(k) + v;
            foreach (var (k, v) in c.VendorNames) VendorNames[k] = VendorNames.GetValueOrDefault(k) + v;
            if (c.FirstGid != null) FirstGid = FirstGid == null ? c.FirstGid : Math.Min(FirstGid.Value, c.FirstGid.Value);
            if (c.LastGid != null) LastGid = LastGid == null ? c.LastGid : Math.Max(LastGid.Value, c.LastGid.Value);
            foreach (var (k, v) in c.OtherNames) OtherNames[k] = OtherNames.GetValueOrDefault(k) + v;
        }

        /// <summary>Exact facts about the range as flags: no_gpu_work (no Global ID inside), no_shader_work (work items, none a draw / dispatch / rays / mesh / ExecuteIndirect / graph).</summary>
        public JsonArray Flags()
        {
            var f = new JsonArray();
            if (WorkItems == 0) f.Add("no_gpu_work");
            else if (ShaderWork == 0) f.Add("no_shader_work");
            if (VendorExtensionCalls > 0) f.Add("vendor_extension_calls_recorded");
            return f;
        }

        public JsonObject ToJson()
        {
            var cat = new JsonObject();
            for (int i = 0; i < Categories.Length; i++) cat[Categories[i].Category] = ByCategory[i];
            cat["other"] = Other;
            return new JsonObject
            {
                ["descendantEvents"] = Events,
                ["gpuWorkItems"] = WorkItems,
                ["shaderWorkItems"] = ShaderWork,
                ["nonShaderWorkItems"] = WorkItems - ShaderWork,
                ["hasDrawOrDispatch"] = ShaderWork > 0,
                ["flags"] = Flags(),
                ["eventsWithoutGlobalId"] = NonWorkEvents,
                ["recordedNonWorkCalls"] = NonWorkCalls,
                ["recordedNonWorkCallNames"] = Named(NonWorkCallNames, 20),
                ["vendorExtensionCallsRecorded"] = VendorExtensionCalls,
                ["vendorExtensionCallNames"] = Named(VendorNames, 20),
                ["globalIdRange"] = FirstGid == null ? null : new JsonObject { ["first"] = FirstGid, ["last"] = LastGid },
                ["workItemsByKind"] = cat,
                ["otherWorkItemNames"] = new JsonArray(OtherNames.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => (JsonNode)new JsonObject { ["name"] = kv.Key, ["count"] = kv.Value }).ToArray()),
            };
        }
    }

    private static JsonArray Named(Dictionary<string, long> names, int max) =>
        new(names.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(max)
            .Select(kv => (JsonNode)new JsonObject { ["name"] = kv.Key, ["count"] = kv.Value }).ToArray());

    /// <summary>Call-name prefixes of vendor driver-extension entry points (NVAPI, NGX, AMD AGS, Intel extensions).</summary>
    internal static readonly string[] VendorExtensionPrefixes = { "NvAPI", "NVAPI", "NvApi", "NGX", "Ngx", "NVSDK_NGX", "agsDriverExtensions", "AGS", "AmdExt", "AmdDxExt", "INTC", "IntelExt" };

    internal static bool IsVendorExtensionCall(string callName) =>
        VendorExtensionPrefixes.Any(p => callName.StartsWith(p, StringComparison.Ordinal));

    /// <summary>PIX's display prefix for markers not written in the pix3.h (WinPixEventRuntime) format.</summary>
    internal const string LegacyMarkerPrefix = "<deprecated - use pix3.h instead>";

    internal static JsonObject MarkerName(string name) => name.StartsWith(LegacyMarkerPrefix, StringComparison.Ordinal)
        ? new JsonObject
        {
            ["text"] = name[LegacyMarkerPrefix.Length..].Trim(),
            ["pixPrefix"] = LegacyMarkerPrefix,
            ["encoding"] = "not pix3.h: PIX shows this prefix for markers that were not written in the pix3.h (WinPixEventRuntime) format",
        }
        : new JsonObject { ["text"] = name, ["pixPrefix"] = null, ["encoding"] = "no PIX prefix" };

    internal static string CallName(string eventName)
    {
        int p = eventName.IndexOf('(');
        return (p >= 0 ? eventName[..p] : eventName).Trim();
    }

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        context.Provenance["source"] = "wrapper over pix-api (gpu.events, gpu.event ApiCallData)";
        bool cpuTimeline = context.Args.Get("cpu-timeline") is { } ct
            && (bool.TryParse(ct, out bool ctb) ? ctb : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--cpu-timeline must be true or false."));
        if (cpuTimeline && context.Args.Get("index") == null)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--cpu-timeline needs --index (one marker).");
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var (queue, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));

        // Subtree counts bottom-up: parents precede children, so a reverse pass folds each event into its parent.
        var counts = new Counts[events.Count];
        for (int i = 0; i < events.Count; i++) counts[i] = new Counts();
        for (int i = events.Count - 1; i >= 0; i--)
        {
            int p = events[i].Parent;
            if (p < 0) continue;
            counts[p].AddSelf(events[i]);
            counts[p].Add(counts[i]);
        }

        if (context.Args.Get("index") is { } ixArg)
        {
            if (!int.TryParse(ixArg, out int ix) || ix < 0 || ix >= events.Count)
                throw new PixCliException(ErrorCodes.EventNotFound, $"No event with index {ixArg} on queue {queue["id"]}.");
            var ev = events[ix];
            if (context.Args.Get("expect-name") is { } expected && expected != ev.Name)
                throw new PixCliException(ErrorCodes.EventNameMismatch, $"Event {ev.Index} is '{ev.Name}', not '{expected}'.");
            int maxItems = context.GetInt("max-work-items", 200, 0, 100_000);
            var c = counts[ix];
            var subtree = Subtree(events, ix);
            var work = subtree.Where(e => e.GlobalId != null).ToList();
            var o = new JsonObject
            {
                ["queue"] = queue.DeepClone(),
                ["marker"] = ev.ToJson(includePath: true),
                ["markerName"] = MarkerName(ev.Name),
                ["work"] = c.ToJson(),
                ["fact"] = Fact(ev, c),
                ["workItems"] = new JsonObject
                {
                    ["total"] = work.Count,
                    ["returned"] = Math.Min(maxItems, work.Count),
                    ["truncated"] = work.Count > maxItems,
                    ["items"] = new JsonArray(work.Take(maxItems).Select(e => (JsonNode)new JsonObject
                    {
                        ["index"] = e.Index, ["globalId"] = e.GlobalId, ["name"] = e.Name, ["kind"] = Kind(e.Name),
                    }).ToArray()),
                },
                ["replayNote"] = Note,
            };
            if (bool.TryParse(context.Args.Get("barrier-entries") ?? "false", out bool be) && be)
                o["barrierEntries"] = BarrierEntries(context, run, queue, subtree);
            if (cpuTimeline) o["cpuTimelineExtensionCalls"] = CpuTimelineExtensionCalls(context, run);
            return o;
        }

        if (context.Args.Get("barrier-entries") is "true")
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--barrier-entries needs --index (one marker).");
        string? nc = context.Args.Get("name-contains");
        bool? without = context.Args.Get("without-shader-work") is { } w ? (bool.TryParse(w, out bool wb) ? wb : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--without-shader-work must be true or false.")) : null;
        bool outermost = bool.TryParse(context.Args.Get("outermost") ?? "false", out bool ob) ? ob : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--outermost must be true or false.");
        bool Pass(int i) => events[i].ChildCount > 0
            && (nc == null || events[i].Name.Contains(nc, StringComparison.OrdinalIgnoreCase))
            && (without == null || (without.Value ? counts[i].WorkItems > 0 && counts[i].ShaderWork == 0 : counts[i].ShaderWork > 0));
        var pass = new bool[events.Count];
        for (int i = 0; i < events.Count; i++) pass[i] = Pass(i);
        var list = Enumerable.Range(0, events.Count).Where(i => pass[i] && (!outermost || !Ancestors(events, i).Any(a => pass[a]))).ToList();
        var page = Page.From(context);
        var result = page.Apply(list, i => new JsonObject
        {
            ["marker"] = events[i].ToJson(includePath: true),
            ["markerName"] = MarkerName(events[i].Name),
            ["work"] = counts[i].ToJson(),
            ["fact"] = Fact(events[i], counts[i]),
        }, "markers");
        result["queue"] = queue.DeepClone();
        result["filter"] = new JsonObject { ["nameContains"] = nc, ["withoutShaderWork"] = without, ["outermost"] = outermost };
        result["eventCountAll"] = events.Count;
        result["replayNote"] = Note;
        return result;
    }

    private const string Note = "Counts are of API calls PIX recorded in this queue's event list (GPU work items have a Global ID). PIX replays exactly these calls: "
        + "work a library or driver performed without recording a call here has no event, and replay does not re-run it. Shader work = draw, dispatch, dispatchRays, dispatchMesh, executeIndirect, dispatchGraph. "
        + "flags no_gpu_work / no_shader_work are facts about the recorded calls, not a verdict; vendorExtensionCallsRecorded counts events whose call name starts with a vendor extension prefix (NvAPI, NGX, AGS, ...): 0 means PIX recorded none, not that none was made.";

    /// <summary>Vendor extension call names among PIX's CPU Timeline events (static L2 answer, cached per capture).</summary>
    private static JsonObject CpuTimelineExtensionCalls(OperationContext context, GpuPixtool.Run run)
    {
        var data = GpuCpuTimelineOperation.Load(context, run);
        var names = new Dictionary<string, long>(StringComparer.Ordinal);
        long total = 0;
        foreach (var c in data["eventContexts"]!.AsArray().Select(c => c!.AsObject()).Where(c => c["type"]!.GetValue<string>() == "cpu"))
            foreach (var n in c["columns"]?["1"]?["values"]?.AsArray() ?? new JsonArray())
            {
                total++;
                string call = CallName(n?.GetValue<string>() ?? "");
                if (IsVendorExtensionCall(call)) names[call] = names.GetValueOrDefault(call) + 1;
            }
        return new JsonObject
        {
            ["source"] = "pix-l2 gpu.cpu-timeline (CPU Timeline context, static, no replay)",
            ["cpuEventsScanned"] = total,
            ["vendorExtensionCalls"] = names.Values.Sum(),
            ["names"] = Named(names, 50),
            ["scope"] = "frame-wide: PIX's CPU events are not placed inside GPU markers",
        };
    }

    private static IEnumerable<int> Ancestors(IReadOnlyList<GpuEvent> events, int i)
    {
        for (int p = events[i].Parent; p >= 0; p = events[p].Parent) yield return p;
    }

    private static List<GpuEvent> Subtree(IReadOnlyList<GpuEvent> events, int root)
    {
        var inside = new bool[events.Count];
        inside[root] = true;
        var list = new List<GpuEvent>();
        for (int i = root + 1; i < events.Count; i++)
        {
            int p = events[i].Parent;
            if (p >= 0 && inside[p]) { inside[i] = true; list.Add(events[i]); }
        }
        return list;
    }

    internal static string Kind(string eventName) =>
        CategoryOf.TryGetValue(CallName(eventName), out int ci) ? Categories[ci].Category : "other";

    private static string Fact(GpuEvent ev, Counts c)
    {
        var parts = Categories.Select((cat, i) => (cat.Category, n: c.ByCategory[i])).Where(x => x.n > 0).Select(x => $"{x.n} {x.Category}").ToList();
        if (c.Other > 0) parts.Add($"{c.Other} other");
        return $"'{ev.Name}' (event {ev.Index}) holds {c.WorkItems} GPU work items ({(parts.Count == 0 ? "none" : string.Join(", ", parts))}); shader work items: {c.ShaderWork}.";
    }

    /// <summary>Barrier entries by D3D12 barrier type, from each barrier call's ApiCallData (one host request).</summary>
    private static JsonObject BarrierEntries(OperationContext context, GpuPixtool.Run run, JsonObject queue, List<GpuEvent> subtree)
    {
        var calls = subtree.Where(e => e.GlobalId != null && Kind(e.Name) == "barrier").ToList();
        if (calls.Count == 0) return new JsonObject { ["calls"] = 0, ["entries"] = 0, ["byType"] = new JsonObject() };
        if (calls.Count > MaxBarrierCalls)
            throw new PixCliException(ErrorCodes.OutputTooLarge, $"{calls.Count} barrier calls exceed the {MaxBarrierCalls} bound for --barrier-entries; pick a smaller marker.");
        var data = GpuApi.Request(context, run, "barrier-calls", new JsonObject
        {
            ["op"] = "gpu.queue-events",
            ["queueId"] = queue["id"]!.GetValue<uint>(),
            ["includeApiCallData"] = true,
            ["indices"] = new JsonArray(calls.Select(e => (JsonNode)JsonValue.Create(e.Index)!).ToArray()),
        });
        var byIndex = data["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!.AsObject());
        var byType = new SortedDictionary<string, long>(StringComparer.Ordinal);
        long declared = 0, entries = 0, unparsed = 0, mismatched = 0;
        foreach (var call in calls)
        {
            // Identity re-check (rule 5): the host's event must be the one listed.
            if (!byIndex.TryGetValue(call.Index, out var e) || e["name"]?.GetValue<string>() != call.Name || e["globalId"]?.GetValue<long>() != call.GlobalId)
                throw new PixCliException(ErrorCodes.Internal, $"Event {call.Index} changed identity between host requests.");
            var parsed = ParseBarrierCall(e["apiCallData"]?.GetValue<string>());
            if (parsed == null) { unparsed++; continue; }
            declared += parsed.Value.Declared;
            entries += parsed.Value.Types.Count;
            if (parsed.Value.Declared != parsed.Value.Types.Count) mismatched++;
            foreach (var t in parsed.Value.Types) byType[t] = byType.GetValueOrDefault(t) + 1;
        }
        var types = new JsonObject();
        foreach (var (k, v) in byType) types[k] = v;
        return new JsonObject
        {
            ["calls"] = calls.Count,
            ["declaredEntries"] = declared,
            ["entries"] = entries,
            ["byType"] = types,
            ["unparsedCalls"] = unparsed,
            ["callsWhereDeclaredDiffersFromListed"] = mismatched,
            ["source"] = "ApiCallData: NumBarriers / NumBarrierGroups (declared) and the Type elements PIX lists per entry (pBarriers / pBarrierGroups)",
        };
    }

    /// <summary>ResourceBarrier: NumBarriers + pBarriers/Type; Barrier (enhanced): NumBarrierGroups + pBarrierGroups/Type.</summary>
    internal static (long Declared, List<string> Types)? ParseBarrierCall(string? xml)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (XmlException) { return null; }
        string countName = root.Name.LocalName == "Barrier" ? "NumBarrierGroups" : "NumBarriers";
        string listName = root.Name.LocalName == "Barrier" ? "pBarrierGroups" : "pBarriers";
        if (!long.TryParse(root.Element(countName)?.Value, out long declared)) return null;
        var types = root.Elements(listName)
            .SelectMany(p => p.Elements("Type").Any() ? p.Elements("Type") : p.Elements().SelectMany(x => x.Elements("Type")))
            .Select(t => t.Value.Replace("D3D12_RESOURCE_BARRIER_TYPE_", "").Replace("D3D12_BARRIER_TYPE_", ""))
            .ToList();
        return (declared, types);
    }
}
