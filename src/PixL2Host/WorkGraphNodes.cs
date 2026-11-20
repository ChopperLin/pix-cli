using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G6.4: PIX's work graph nodes at one DispatchGraph, as the GUI's Pipeline view and Work Graph
/// Node Info viewer show them. The node list is the work graph tail of PIX_OP_GET_ACTIVE_RESOURCES_LIST
/// (PixWorkGraphsNode: shader name, node name, node array index, node index, entrypoint index);
/// per node, PIX's own public ViewWorkGraphsNodeInfoRequest (PIX_OP_VIEW_WORKGRAPHS_NODE_INFO,
/// request u32 Global ID + PixPipelineStage{DISPATCHGRAPH_NODE_SHADER, node index}) returns PIX's
/// data elements (level, name, typed value, set/hardware flags), kept verbatim in PIX's order.
/// </summary>
internal static class WorkGraphNodes
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        int maxNodes = request["maxNodes"]?.GetValue<int>() ?? 64;
        int maxElements = request["maxElementsPerNode"]?.GetValue<int>() ?? 512;
        bool nodeInfo = request["nodeInfo"]?.GetValue<bool>() ?? true;

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var active = ActiveResources.Get(session, gid, new PixPipelineStage { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_NONE, Index = 0 });
        var nodes = new JsonArray();
        foreach (var n in active.WorkGraphNodes.Take(maxNodes))
        {
            var o = new JsonObject
            {
                ["nodeIndex"] = n.NodeIndex,
                ["nodeName"] = ActiveResources.Text(n.NodeName),
                ["nodeArrayIndex"] = n.NodeArrayIndex,
                ["shaderName"] = ActiveResources.Text(n.ShaderName),
                ["entrypointIndex"] = n.EntrypointIndex == uint.MaxValue ? null : n.EntrypointIndex,
                ["isEntrypoint"] = n.EntrypointIndex != uint.MaxValue,
            };
            if (nodeInfo) o["info"] = Info(session, gid, n.NodeIndex, maxElements);
            nodes.Add(o);
        }
        var nodeBindPoints = active.BindPoints
            .Where(b => b.Slot.Stage.Type is PixPipelineStageType.PIX_PIPELINE_STAGE_DISPATCHGRAPH_NODE_SHADER or PixPipelineStageType.PIX_PIPELINE_STAGE_DISPATCHGRAPH_NODE_INPUTS)
            .Select(b => (JsonNode)ActiveResources.BindPointJson(b)).ToArray();
        return new JsonObject
        {
            ["globalId"] = gid,
            ["nodes"] = new JsonObject { ["total"] = active.WorkGraphNodes.Length, ["returned"] = nodes.Count, ["truncated"] = active.WorkGraphNodes.Length > nodes.Count, ["items"] = nodes },
            ["nodeBindPoints"] = new JsonArray(nodeBindPoints),
            ["activeResourceListBytes"] = active.BlobBytes,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    private static JsonNode Info(Session session, uint gid, uint nodeIndex, int maxElements)
    {
        var stage = new PixPipelineStage { Type = PixPipelineStageType.PIX_PIPELINE_STAGE_DISPATCHGRAPH_NODE_SHADER, Index = nodeIndex };
        try
        {
            var req = session.Run(new ViewWorkGraphsNodeInfoRequest(session.Document, null, gid, stage, null), $"ViewWorkGraphsNodeInfoRequest node {nodeIndex}");
            var elements = req.Elements;
            if (elements == null) return new JsonObject { ["state"] = "empty", ["note"] = "PIX returned no data elements for this node." };
            var items = new JsonArray();
            int total = (int)elements.Count;
            for (int i = 0; i < total && i < maxElements; i++)
            {
                var e = elements[i];
                items.Add(new JsonObject
                {
                    ["level"] = e.level,
                    ["name"] = e.name,
                    ["value"] = Value(e.value),
                    ["valueType"] = e.value?.GetType().Name,
                    ["set"] = e.setState,
                    ["hardwareValue"] = e.isHardwareValue,
                });
            }
            return new JsonObject { ["state"] = "present", ["total"] = total, ["returned"] = items.Count, ["truncated"] = total > items.Count, ["elements"] = items };
        }
        catch (HostException ex)
        {
            return new JsonObject { ["state"] = "unavailable", ["error"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
        }
    }

    private static JsonNode? Value(object? v) => v switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        byte or short or int or long or ushort or uint or ulong => JsonValue.Create(Convert.ToDecimal(v)),
        float f => float.IsFinite(f) ? JsonValue.Create((double)f) : JsonValue.Create(f.ToString("R")),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString("R")),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(v.ToString()),
    };
}
