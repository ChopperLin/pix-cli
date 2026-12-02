using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.PIX;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G3.5: the GPU work items that use one resource, from the static document (no replay).
///
/// PIX's own per-resource path (<c>IPixD3D12Resource::GetViews</c> → <c>GetBindings</c> →
/// <c>IPixResourceBinding::GetEvent</c>) gives the binding kinds, but on 2610.28 the event it
/// returns has only <c>Name</c> set (the innermost enclosing marker); Index, GpuId and every other
/// field are 0, with or without a running analysis. So events are found by scanning every GPU work
/// item instead, matching the resource exactly in two ways:
///   1. API call parameters that name the resource object (<c>obj#&lt;id&gt;</c>: barriers, copies,
///      resolves, UAV clears, ...);
///   2. resource views PIX resolves as bound at the event (<c>GetProgramState</c> → views; draws
///      and dispatches).
/// PIX's binding list is then reconciled against the scan by (binding kind, marker name); PIX
/// bindings the scan did not find (e.g. RTV/DSV clears, which name a descriptor, not the
/// resource) are reported as unmatched with the same-marker work items that reference descriptors.
/// </summary>
internal static class ResourceHistory
{
    private const uint None = 0xFFFFFFFF;

    private sealed record WorkItem(uint QueueId, PIX_EVENT_INFO Info, string Name, string Marker, string? CallData);

    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        ulong resourceId = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        uint? onlyQueue = request["queueId"]?.GetValue<uint>();
        if (onlyQueue.HasValue) queues = [Requests.SelectGpuQueue(queues, onlyQueue)];

        bool edgesOnly = request["edgesOnly"]?.GetValue<bool>() == true;
        long? from = request["fromGlobalId"]?.GetValue<long>(), to = request["toGlobalId"]?.GetValue<long>();
        IPixD3D12Resource res = FindResource(doc, resourceId);
        string token = $"obj#{resourceId}";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var pixBindings = edgesOnly ? new JsonArray() : PixBindings(res);
        long bindingsMs = sw.ElapsedMilliseconds;

        sw.Restart();
        var usages = new List<(WorkItem Item, JsonObject Json, List<string> Kinds)>();
        var workItems = new List<WorkItem>();
        int stateQueries = 0, stateUnavailable = 0, unresolvedViews = 0;
        var unavailableByCall = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var q in queues)
        {
            if (q.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU) continue;
            uint qid = q.GetId();
            uint n = q.GetEventCount();
            var names = new string[n];
            var parents = new uint[n];
            var isMarker = new bool[n];
            for (uint i = 0; i < n; i++)
            {
                var e = PixApiExtensionsGpuCapture.GetEvent(q, i);
                if (e.Index != i) throw new HostException("api.inconsistent", $"GetEvent({i}) returned Index {e.Index}.");
                names[i] = e.Name.ToString() ?? "";
                parents[i] = e.ParentIndex;
                string? call = e.ApiCallData.ToString();
                // A marker has no API call data of its own (it is a PIX event, not an API call).
                isMarker[i] = string.IsNullOrEmpty(call);
                if (e.GpuId == None || e.GpuId < from || e.GpuId > to) continue;
                var item = new WorkItem(qid, e, names[i], InnermostMarker(i, names, parents, isMarker), call);
                workItems.Add(item);

                var json = new JsonObject();
                var kinds = new List<string>();
                if (call != null && call.Contains(token, StringComparison.Ordinal))
                {
                    var refs = ParameterReferences(call, token);
                    if (refs.Count > 0)
                    {
                        json["apiParameters"] = refs;
                        foreach (var r in refs) kinds.Add("API_PARAMETER");
                    }
                }
                stateQueries++;
                int unavailableBefore = stateUnavailable;
                var bound = BoundViews(doc, e, resourceId, ref stateUnavailable, ref unresolvedViews);
                if (stateUnavailable != unavailableBefore)
                {
                    string callName = names[i].Split('(')[0].Trim();
                    unavailableByCall[callName] = unavailableByCall.GetValueOrDefault(callName) + 1;
                }
                if (bound.Count > 0)
                {
                    json["boundViews"] = bound;
                    foreach (var b in bound)
                        foreach (var bt in b!["bindings"]!.AsArray())
                            kinds.Add(bt!["bindingType"]!.GetValue<string>().Replace("PIX_RESOURCE_BINDING_", ""));
                }
                if (kinds.Count > 0) usages.Add((item, json, kinds));
            }
        }
        long scanMs = sw.ElapsedMilliseconds;

        var reconciliation = edgesOnly ? null : Reconcile(pixBindings, usages, workItems);

        var list = new JsonArray();
        foreach (var (item, json, _) in usages)
        {
            var o = EventJson(item);
            foreach (var kv in json.ToList()) { json.Remove(kv.Key); o[kv.Key] = kv.Value; }
            list.Add(o);
        }
        return new JsonObject
        {
            ["resource"] = new JsonObject { ["apiObjectId"] = resourceId, ["name"] = res.GetName().ToString(), ["type"] = res.GetType().ToString() },
            ["scope"] = new JsonObject
            {
                ["queueId"] = onlyQueue,
                ["workItemsScanned"] = workItems.Count,
                ["programStateQueries"] = stateQueries,
                ["programStateUnavailable"] = stateUnavailable,
                // Per API call name: on the editor capture (survey, batch Y) these are the work items that bind no
                // pipeline (barriers, copies, clears, fences) and ExecuteIndirect parents (their draws/dispatches are
                // child work items with their own Global ID and program state). Facts, no interpretation.
                ["programStateUnavailableByCall"] = new JsonObject(unavailableByCall.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
                ["boundViewsWithUnknownResource"] = unresolvedViews,
            },
            ["usages"] = list,
            ["pixBindings"] = CompactPixBindings(pixBindings),
            ["reconciliation"] = reconciliation,
            ["timings"] = new JsonObject { ["pixBindingsMs"] = bindingsMs, ["scanMs"] = scanMs },
        };
    }

    private static IPixD3D12Resource FindResource(IPixGpuCaptureDocument doc, ulong resourceId)
    {
        var resources = PixApiExtensionsGpuCapture.GetD3D12Resources(doc);
        for (uint i = 0; i < resources.GetCount(); i++)
        {
            var r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource<IPixD3D12Resource>(resources, i);
            if ((ulong)r.GetApiObjectId() == resourceId) return r;
        }
        throw new HostException("resource.not_found", $"No resource with apiObjectId {resourceId}.");
    }

    private static string InnermostMarker(uint index, string[] names, uint[] parents, bool[] isMarker)
    {
        for (uint p = parents[index]; p != None && p < names.Length; p = parents[p])
            if (isMarker[p]) return names[p];
        return names[index];
    }

    private static JsonObject EventJson(WorkItem w) => new()
    {
        ["queueId"] = w.QueueId,
        ["index"] = w.Info.Index,
        ["globalId"] = w.Info.GpuId,
        ["name"] = w.Name,
        ["marker"] = w.Marker,
        ["commandListId"] = w.Info.CommandListId,
    };

    /// <summary>Every element whose text is exactly the resource token, with its path and scalar siblings.</summary>
    private static JsonArray ParameterReferences(string callXml, string token)
    {
        var arr = new JsonArray();
        XElement root;
        try { root = XElement.Parse(callXml); }
        catch (System.Xml.XmlException) { return new JsonArray(new JsonObject { ["error"] = "apiCallData is not well-formed XML", ["parameter"] = null }); }
        foreach (var el in root.Descendants().Where(d => !d.HasElements && d.Value == token))
        {
            var path = el.AncestorsAndSelf().TakeWhile(a => a != root).Reverse().Select(a => a.Name.LocalName);
            var o = new JsonObject { ["parameter"] = string.Join("/", path) };
            var parent = el.Parent;
            if (parent != null && parent != root)
            {
                var ctx = new JsonObject();
                foreach (var s in parent.Elements().Where(s => s != el && !s.HasElements))
                    ctx[s.Name.LocalName] = s.Value;
                // A barrier's Type/Flags live one level up (pBarriers/{Type, Flags, Transition/...}).
                if (parent.Parent != null && parent.Parent != root)
                    foreach (var s in parent.Parent.Elements().Where(s => !s.HasElements))
                        ctx.TryAdd(s.Name.LocalName, s.Value);
                if (ctx.Count > 0) o["context"] = ctx;
            }
            arr.Add(o);
        }
        return arr;
    }

    private static unsafe JsonArray BoundViews(IPixGpuCaptureDocument doc, PIX_EVENT_INFO e, ulong resourceId, ref int unavailable, ref int unresolvedViews)
    {
        var arr = new JsonArray();
        IPixGenericPipeline pipeline;
        IPixResourceViews views;
        try
        {
            var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e);
            if (PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state) == null) { unavailable++; return arr; }
            pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
            views = PixApiExtensionsGpuCaptureResources.GetResourceViews(pipeline);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NullReferenceException)
        {
            // Clears, copies, barriers and queue-level calls carry no bound views (E_FAIL / non-generic pipeline observed).
            unavailable++;
            return arr;
        }
        uint n = views.GetCount();
        Guid viewIid = typeof(IPixResourceView).GUID;
        for (uint i = 0; i < n; i++)
        {
            PIX_RESOURCE_VIEW_TYPE type;
            views.GetType(i, &type);
            views.GetView(i, &viewIid, out object viewObj);
            if (viewObj is not IPixD3D12ResourceView rv) continue;
            IPixD3D12Resource? r;
            try { r = PixApiExtensionsGpuCaptureResources.GetD3D12Resource(rv); }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                // Observed on a game capture: InvalidCastException from GetD3D12Resource for some
                // bound views. Their resource is unknown, so they are counted, never matched.
                unresolvedViews++;
                continue;
            }
            if (r == null || (ulong)r.GetApiObjectId() != resourceId) continue;
            arr.Add(new JsonObject
            {
                ["slot"] = i,
                ["viewType"] = type.ToString(),
                ["bindings"] = ProgramState.Bindings((IPixResourceView)viewObj),
            });
        }
        return arr;
    }

    /// <summary>PIX's bindings per view of the resource: kind, API parameter kind, stage, marker name.</summary>
    private static unsafe JsonArray PixBindings(IPixD3D12Resource res)
    {
        var views = PixApiExtensionsGpuCaptureResources.GetD3D12ResourceViews(res);
        uint viewCount = views.GetCount();
        Guid viewIid = typeof(IPixResourceView).GUID;
        Guid bindingIid = typeof(IPixResourceBinding).GUID;
        var arr = new JsonArray();
        for (uint v = 0; v < viewCount; v++)
        {
            PIX_RESOURCE_VIEW_TYPE viewType;
            views.GetType(v, &viewType);
            views.GetView(v, &viewIid, out object viewObj);
            var bindings = new JsonArray();
            if (viewObj is IPixResourceView view)
            {
                var vb = PixApiExtensionsGpuCaptureResources.GetResourceBindings(view);
                uint n = vb.GetCount();
                for (uint i = 0; i < n; i++)
                {
                    PIX_RESOURCE_BINDING_TYPE bt;
                    vb.GetViewType(i, &bt);
                    vb.GetViewBinding(i, &bindingIid, out object bObj);
                    var o = new JsonObject { ["bindingType"] = bt.ToString().Replace("PIX_RESOURCE_BINDING_", "") };
                    if (bObj is IPixResourceBinding b)
                    {
                        PIX_EVENT_INFO info;
                        b.GetEvent(&info);
                        o["markerName"] = info.Name.ToString();
                        if (b is IPixApiParameterResourceBinding ap)
                            o["apiParameter"] = ap.GetApiParameterType().ToString().Replace("PIX_API_PARAMETER_BINDING_", "");
                        else if (b is IPixProgramResourceBinding pb)
                            o["stage"] = Stage(() => PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(pb));
                        else if (b is IPixRootParameterResourceBinding rp)
                            o["stage"] = Stage(() => PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(rp));
                        else if (b is IPixDynamicHeapResourceBinding dh)
                            o["stage"] = Stage(() => PixApiExtensionsGpuCaptureResources.GetGenericPipelineStage(dh));
                    }
                    bindings.Add(o);
                }
            }
            arr.Add(new JsonObject { ["view"] = v, ["viewType"] = viewType.ToString(), ["bindingCount"] = bindings.Count, ["bindings"] = bindings });
        }
        return arr;
    }

    private static string? Stage(Func<PIX_GENERIC_PIPELINE_STAGE?> f)
    {
        try { return f()?.ToString().Replace("PIX_GENERIC_PIPELINE_STAGE_", ""); }
        catch (COMException) { return null; }
    }

    /// <summary>
    /// PIX lists bindings per view of the resource, but on 2610.28 every view of a resource carries
    /// the same list (fixture RT: RTV view and texture view 5 each; game scratch buffer: 382 views x
    /// 788). Views are therefore grouped by identical binding lists and each distinct list is
    /// compared once, as a multiset of (kind, marker), with the scanned usages. Leftover PIX
    /// bindings become explicit unmatched entries.
    /// </summary>
    private static JsonObject Reconcile(JsonArray pixViews, List<(WorkItem Item, JsonObject Json, List<string> Kinds)> usages, List<WorkItem> workItems)
    {
        var found = new Dictionary<(string Kind, string Marker), int>();
        foreach (var (item, _, kinds) in usages)
            foreach (var k in kinds)
                found[(k, item.Marker)] = found.GetValueOrDefault((k, item.Marker)) + 1;
        var viewTypes = pixViews.Select(v => v!["viewType"]!.GetValue<string>()).ToHashSet();
        var usedItems = usages.Select(u => u.Item).ToHashSet();

        var groups = new JsonArray();
        var unmatchedAll = new JsonArray();
        int pixTotal = 0, matchedTotal = 0;
        foreach (var g in pixViews.GroupBy(v => v!["bindings"]!.ToJsonString()))
        {
            var bindings = g.First()!["bindings"]!.AsArray();
            var want = new Dictionary<(string Kind, string Marker), int>();
            foreach (var b in bindings)
            {
                var key = (b!["bindingType"]!.GetValue<string>(), b["markerName"]?.GetValue<string>() ?? "");
                want[key] = want.GetValueOrDefault(key) + 1;
            }
            var viewIds = new JsonArray(g.Select(v => (JsonNode)JsonValue.Create(v!["view"]!.GetValue<uint>())!).ToArray());
            int total = want.Values.Sum(), matched = 0;
            foreach (var (key, count) in want)
            {
                int m = Math.Min(count, found.GetValueOrDefault(key));
                matched += m;
                if (count <= m) continue;
                // Work items in the same marker that name a descriptor (res#N) instead of a resource
                // and were not matched; RTV/DSV clears only if the resource has a view of that kind.
                var candidates = workItems
                    .Where(w => w.Marker == key.Marker && w.CallData != null && w.CallData.Contains(">res#", StringComparison.Ordinal)
                                && !usedItems.Contains(w)
                                && !(w.CallData.StartsWith("<ClearRenderTargetView>", StringComparison.Ordinal) && !viewTypes.Contains("PIX_RESOURCE_RENDER_TARGET_VIEW"))
                                && !(w.CallData.StartsWith("<ClearDepthStencilView>", StringComparison.Ordinal) && !viewTypes.Contains("PIX_RESOURCE_DEPTH_STENCIL_VIEW")))
                    .Select(w => (JsonNode)EventJson(w)).ToArray();
                unmatchedAll.Add(new JsonObject
                {
                    ["group"] = groups.Count,
                    ["bindingType"] = key.Kind,
                    ["markerName"] = key.Marker,
                    ["missing"] = count - m,
                    ["descriptorReferenceCandidates"] = new JsonArray(candidates),
                });
            }
            pixTotal += total;
            matchedTotal += matched;
            groups.Add(new JsonObject { ["group"] = groups.Count, ["views"] = viewIds, ["pixBindings"] = total, ["matched"] = matched });
        }
        return new JsonObject
        {
            ["status"] = unmatchedAll.Count == 0 ? "complete" : "incomplete",
            ["viewCount"] = pixViews.Count,
            ["distinctBindingLists"] = groups.Count,
            ["pixBindingTotal"] = pixTotal,
            ["matchedBindingTotal"] = matchedTotal,
            ["groups"] = groups,
            ["unmatched"] = unmatchedAll,
        };
    }

    /// <summary>PIX's binding lists, one per distinct list, with the views that carry it.</summary>
    public static JsonObject CompactPixBindings(JsonArray pixViews)
    {
        var groups = new JsonArray();
        var views = new JsonArray();
        var index = new Dictionary<string, int>();
        foreach (var v in pixViews)
        {
            string k = v!["bindings"]!.ToJsonString();
            if (!index.TryGetValue(k, out int gi))
            {
                gi = groups.Count;
                index[k] = gi;
                groups.Add(new JsonObject { ["group"] = gi, ["bindingCount"] = v["bindingCount"]!.DeepClone(), ["bindings"] = v["bindings"]!.DeepClone() });
            }
            views.Add(new JsonObject { ["view"] = v["view"]!.DeepClone(), ["viewType"] = v["viewType"]!.DeepClone(), ["group"] = gi });
        }
        return new JsonObject { ["views"] = views, ["groups"] = groups };
    }
}
