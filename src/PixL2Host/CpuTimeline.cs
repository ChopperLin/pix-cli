using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G1.8: PIX's CPU-side views of a GPU capture, as the GUI builds them on open (no replay):
/// <list type="bullet">
/// <item>engine contexts: PIX_OP_GET_AVAILABLE_ENGINE_CONTEXTS (string table, int n, ContextInfo[n]),
/// as EventListRefreshRequests.GetEngineContexts parses it;</item>
/// <item>CPU context event list: PIX_OP_GET_EVENT_LIST per static column (PixEventListColumnInfo:
/// context, column, eventCount → u32 n + n elements), exactly the GUI's request per context and
/// column (columns from PIX_OP_GET_SUPPORTED_COLUMNS, minus start time 5 and effective Global ID 7);</item>
/// <item>scheduler timeline ("CPU Updates" lane): CBTimelineRequest (PIX_OP_GET_COMMAND_BUFFER_TIMELINE,
/// CB_TIMELINE_VERSION_OPTIMIZED): kickoffs (engine context, captured kickoff and atomic segment
/// index, Global ID range), swaps (Present: interval, planes) and CPU memory updates, with PIX's
/// own descriptions and its skip rule (AlwaysSkip / CopyFirstTimeOnly updates are dropped).</item>
/// </list>
/// The official PIX API's CPU queue GetEvent is never used (it crashed the process, AGENTS rule 13).
/// </summary>
internal static class CpuTimeline
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        bool wantEvents = request["cpuEvents"]?.GetValue<bool>() ?? true;
        bool wantScheduler = request["scheduler"]?.GetValue<bool>() ?? true;
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? false;
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        var doc = session.Document;

        // Engine contexts.
        var ctxReq = session.Send(PixOpcode.PIX_OP_GET_AVAILABLE_ENGINE_CONTEXTS, null!);
        var p = new BlobParser(ctxReq.ResponseBlob);
        if (!p.ParseStringTable(out var table)) throw new HostException("l2.unexpected_shape", "Engine context answer has no string table.");
        int n = p.ParseStruct<int>();
        var infos = new ContextInfo[n];
        if (n > 0 && !p.ParseStructArray(infos)) throw new HostException("l2.unexpected_shape", "Engine context array did not parse.");
        string Str(uint i) => i < table.Length ? table[i] : $"<string {i}>";
        var contexts = new JsonArray(infos.Select(c => (JsonNode)new JsonObject
        {
            ["engineContextId"] = c.engineContextId,
            ["name"] = Str(c.engineContextName),
            ["type"] = c.Type.ToString().Replace("PIX_CONTEXT_TYPE_", "").ToLowerInvariant(),
            ["eventCount"] = c.eventCount,
            ["adapterId"] = c.adapterId,
            ["adapterName"] = Str(c.adapterName),
        }).ToArray());

        var result = new JsonObject { ["contexts"] = contexts, ["blobBytesRemaining"] = p.BytesRemaining };

        if (wantEvents)
        {
            var colReq = session.Send(PixOpcode.PIX_OP_GET_SUPPORTED_COLUMNS, null!);
            var supported = GpuBaseDocument.ParseSupportedColumnsBlob(colReq.ResponseBlob);
            var staticColumns = supported.Columns.Where(c => c.IsStatic && c.id != 5 && c.id != 7).ToList();
            result["staticColumns"] = new JsonArray(staticColumns.Select(c => (JsonNode)new JsonObject { ["id"] = c.id, ["name"] = c.name, ["flags"] = c.flags }).ToArray());
            var cpu = new JsonArray();
            // CPU context: every static column (the GUI's request set). GPU contexts: only name, parent, Global ID,
            // command list id and Moment (the capture-order sequence shared by all contexts), to order queue-level calls.
            var gpuColumnIds = new uint[] { 1, 3, 4, 259, 260 };
            foreach (var c in infos.Where(c => c.eventCount > 0 && c.Type != EngineContextType.PIX_CONTEXT_TYPE_SCHEDULER))
            {
                bool isCpu = c.Type == EngineContextType.PIX_CONTEXT_TYPE_CPU;
                var columns = new JsonObject();
                var errors = new JsonArray();
                foreach (var col in staticColumns.Where(col => isCpu || gpuColumnIds.Contains(col.id)))
                {
                    var blob = new BlobBuilder().Append(new PixEventListColumnInfo { EngineContext = c.engineContextId, columnId = col.id, eventCount = c.eventCount }).ToBlob();
                    var req = session.TrySend(PixOpcode.PIX_OP_GET_EVENT_LIST, blob);
                    if (req.Result.Failed)
                    {
                        errors.Add(new JsonObject { ["columnId"] = col.id, ["name"] = col.name, ["hresult"] = $"0x{req.Result.ErrorCode:X8}", ["error"] = req.Result.ErrorCodeName });
                        continue;
                    }
                    var ep = new BlobParser(req.ResponseBlob);
                    uint count = ep.ParseStruct<uint>();
                    var values = new JsonArray();
                    var types = new SortedSet<string>(StringComparer.Ordinal);
                    for (uint i = 0; i < count; i++)
                    {
                        object? v = ep.ParseElement();
                        types.Add(v?.GetType().Name ?? "null");
                        values.Add(Value(v, col.id == 1));
                    }
                    columns[col.id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["name"] = col.name,
                        ["count"] = count,
                        ["elementTypes"] = new JsonArray(types.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                        ["bytesRemaining"] = ep.BytesRemaining,
                        ["values"] = values,
                    };
                }
                cpu.Add(new JsonObject
                {
                    ["engineContextId"] = c.engineContextId,
                    ["type"] = c.Type.ToString().Replace("PIX_CONTEXT_TYPE_", "").ToLowerInvariant(),
                    ["name"] = Str(c.engineContextName),
                    ["eventCount"] = c.eventCount,
                    ["columns"] = columns,
                    ["columnErrors"] = errors,
                });
            }
            result["eventContexts"] = cpu;
        }

        if (wantScheduler)
        {
            var tl = session.Run(new CBTimelineRequest(doc, CommandBufferTimelineVersion.CB_TIMELINE_VERSION_OPTIMIZED, null), "PIX_OP_GET_COMMAND_BUFFER_TIMELINE");
            var items = new JsonArray();
            foreach (var e in tl.timelineEvents)
            {
                var o = new JsonObject { ["token"] = e.Token.ToString().Replace("CB_TIMELINE_", "").ToLowerInvariant(), ["description"] = e.Description };
                switch (e.Token)
                {
                    case CommandBufferTimelineToken.CB_TIMELINE_KICKOFF:
                        var k = e.Kickoff;
                        o["timelineIndex"] = k.TimelineIndex;
                        o["engineContextId"] = k.EngineContext;
                        o["engineContextName"] = doc.GetEngineContextById(k.EngineContext)?.Name;
                        o["capturedKickoffIndex"] = k.CapturedKickoffIndex;
                        o["capturedAtomicSegmentIndex"] = k.CapturedAtomicSegmentIndex;
                        o["globalIdStart"] = k.GpuIdStart;
                        o["globalIdCount"] = k.NumGpuIds;
                        break;
                    case CommandBufferTimelineToken.CB_TIMELINE_SWAP:
                        var s = e.Swap;
                        o["timelineIndex"] = s.TimelineIndex;
                        o["swapInterval"] = s.SwapInterval;
                        o["plane0Enabled"] = s.SwapPlane0.IsEnabled != 0;
                        o["plane1Enabled"] = s.SwapPlane1.IsEnabled != 0;
                        o["resourcePtr0"] = s.ResourcePtr0;
                        o["resourcePtr1"] = s.ResourcePtr1;
                        break;
                    case CommandBufferTimelineToken.CB_TIMELINE_CPU_MEMORY_UPDATE:
                        var m = e.MemoryUpdate;
                        o["timelineIndex"] = m.TimelineIndex;
                        o["address"] = m.Address;
                        o["sizeBytes"] = m.SizeBytes;
                        o["fenceWrite"] = m.FenceMemCopy != 0;
                        o["fenceValue"] = m.FenceMemCopy != 0 ? m.FenceValue : null;
                        o["completeBeforeKickoffIndex"] = m.CompleteBeforeKickoffIndex;
                        break;
                }
                items.Add(o);
            }
            result["scheduler"] = new JsonObject
            {
                ["version"] = "CB_TIMELINE_VERSION_OPTIMIZED",
                ["allocatedMemoryRanges"] = tl.allocatedMemoryRanges.Count,
                ["entries"] = items,
            };
        }
        result["session"] = session.Steps.DeepClone();
        return result;
    }

    private static JsonNode? Value(object? v, bool trimName) => v switch
    {
        null => null,
        string s => trimName ? s.TrimEnd(' ', '\r', '\n') : s,
        bool b => b,
        int i => i,
        uint u => u,
        long l => l,
        ulong ul => ul,
        short sh => sh,
        ushort us => us,
        byte by => by,
        sbyte sb => sb,
        float f => float.IsFinite(f) ? f : f.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => double.IsFinite(d) ? d : d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Enum e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture),
        _ => new JsonObject { ["type"] = v.GetType().FullName, ["text"] = v.ToString() },
    };
}
