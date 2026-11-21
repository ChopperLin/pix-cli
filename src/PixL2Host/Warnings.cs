using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G1.4 / G1.5: PIX's Warnings view for one warning group, through PIX's own public
/// TitleWarningsGetRequest (PIX_OP_GET_TITLE_WARNINGS) and TitleWarningsSerializer. Groups:
/// static-analysis, dynamic-analysis, sdk-layers (D3D debug layer messages), gpu-validation,
/// warnings-analysis, driver-reported. Each warning keeps PIX's instance table: column headers and
/// per-instance cells as PIX renders them, plus the typed navigation target of link cells.
/// </summary>
internal static class Warnings
{
    public static readonly (string Name, PixTitleWarningGroup Group)[] Groups =
    {
        ("static-analysis", PixTitleWarningGroup.PIX_WARNING_GROUP_STATIC_ANALYSIS),
        ("dynamic-analysis", PixTitleWarningGroup.PIX_WARNING_GROUP_DYNAMIC_ANALYSIS),
        ("sdk-layers", PixTitleWarningGroup.PIX_WARNING_GROUP_SDK_LAYERS),
        ("gpu-validation", PixTitleWarningGroup.PIX_WARNING_GROUP_GPU_VALIDATION),
        ("warnings-analysis", PixTitleWarningGroup.PIX_WARNING_GROUP_WARNINGS_ANALYSIS),
        ("driver-reported", PixTitleWarningGroup.PIX_WARNING_GROUP_DRIVER_REPORTED_MESSAGES),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        string groupName = request["group"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.group is required.");
        var match = Groups.FirstOrDefault(g => g.Name == groupName);
        if (match.Name == null) throw new HostException("host.usage", $"Unknown warning group '{groupName}'.");
        int maxInstances = request["maxInstancesPerWarning"]?.GetValue<int>() ?? 1000;

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var req = session.Run(new TitleWarningsGetRequest(session.Document, match.Group, Array.Empty<TitleWarningData>(), null), "TitleWarningsGetRequest " + groupName);
        long ms = sw.ElapsedMilliseconds;
        var list = req.ResultWarningsData;
        if (list == null) throw new HostException("l2.unexpected_shape", "TitleWarningsGetRequest succeeded without warning data.");

        var warnings = new JsonArray();
        foreach (var w in list)
        {
            var o = new JsonObject
            {
                ["id"] = (uint)w.Id,
                ["idName"] = Enum.IsDefined(w.Id) ? w.Id.ToString() : null,
                ["isSdkLayerMessage"] = w.IsSdkLayerWarning,
                ["priority"] = w.Priority.ToString(),
                ["category"] = w.Category.ToString(),
                ["flags"] = w.Flags.ToString(),
                ["description"] = w.Description,
                ["helpText"] = w.UsePerInstanceHelpText ? null : w.HelpText,
            };
            var table = w.InstanceTable;
            if (table != null)
            {
                o["columns"] = new JsonArray(table.Columns.Select(c => (JsonNode)new JsonObject { ["header"] = c.HeaderText, ["type"] = c.Type.ToString() }).ToArray());
                o["instanceCount"] = table.Instances.Count;
                o["instancesTruncated"] = table.Instances.Count > maxInstances;
                o["instances"] = new JsonArray(table.Instances.Take(maxInstances).Select(i => (JsonNode)new JsonObject
                {
                    ["helpText"] = w.UsePerInstanceHelpText ? i.HelpText : null,
                    ["cells"] = new JsonArray(i.Cells.Select(Cell).ToArray()),
                }).ToArray());
            }
            else
            {
                o["instanceCount"] = 0;
            }
            warnings.Add(o);
        }
        return new JsonObject
        {
            ["group"] = groupName,
            ["warningCount"] = list.Count,
            ["warnings"] = warnings,
            ["requestMs"] = ms,
            ["pix3FileDirty"] = req.Pix3FileDirty,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    private static JsonNode Cell(WarningInstanceCell cell)
    {
        var o = new JsonObject();
        switch (cell)
        {
            case WarningInstanceCellNavLink link:
                // PIX's NavigationObject.CreateFromNavLink returns null for an API object / PSO id of 0 and for
                // view ids it has no link for; the cell's ToString then throws (seen on DLSSRR-ON warnings-analysis).
                // The GUI shows no link text there; the raw view and parameters are still reported.
                o["text"] = link.NavObject?.ToString();
                if (link.NavObject == null) o["textState"] = "absent: PIX builds no navigation object for this link (object id 0 or a view without a link)";
                o["kind"] = "link";
                o["target"] = NavTarget(link.NavLink);
                break;
            case WarningInstanceCellResourceStates:
                o["text"] = cell.ToString();
                o["kind"] = "resource-states";
                break;
            default:
                o["text"] = cell.ToString();
                o["kind"] = "text";
                break;
        }
        return o;
    }

    /// <summary>PixNavLinkParameters is a union selected by the view id: report the member that view implies.</summary>
    private static JsonObject NavTarget(PixNavLink link)
    {
        var p = link.Parameters;
        var o = new JsonObject { ["view"] = link.ViewId.ToString().Replace("PIX_VIEW_", "") };
        switch (link.ViewId)
        {
            case PIX_VIEW_ID.PIX_VIEW_EVENT_LIST_BY_GLOBAL_ID:
                o["globalId"] = p.GlobalId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_EVENT_LIST_BY_QUEUE_ID:
                o["engineContextId"] = p.EngineContextQueueId.engineContextId;
                o["queueId"] = p.EngineContextQueueId.QueueId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_OBJECT_TABLE:
                o["apiObjectId"] = p.ApiObjectId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_OBJECT_TABLE_WITH_SUBRESOURCE_INDEX:
                o["apiObjectId"] = p.ApiObjectIdSubresourceIndex.ApiObjectId;
                o["subresource"] = p.ApiObjectIdSubresourceIndex.SubresourceIndex;
                break;
            case PIX_VIEW_ID.PIX_VIEW_DESCRIPTOR_HEAP_TABLE_VIEW:
                o["apiObjectId"] = p.ApiObjectIdIndexInHeap.ApiObjectId;
                o["indexInHeap"] = p.ApiObjectIdIndexInHeap.IndexInHeap;
                break;
            case PIX_VIEW_ID.PIX_VIEW_PSO_TABLE:
                o["psoApiObjectId"] = p.PsoApiObjectId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_RESOURCE_BROWSER:
            case PIX_VIEW_ID.PIX_VIEW_RESOURCE_TABLE:
                o["engineResourceId"] = p.GpuResourceId;
                break;
            default:
                o["unmappedParameter"] = p.ApiObjectId;
                break;
        }
        return o;
    }
}
