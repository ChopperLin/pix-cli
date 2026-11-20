using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T2.14: bookmarks stored in a timing capture (PIX's Bookmarks pane / timeline bookmarks): lane anchor, time range,
/// viewport, author and comment, read from the <c>Bookmarks</c> table. Read only: writing bookmarks (PIX GUI, MCP
/// pix_set_bookmark) modifies the capture and is not offered. Oracle: MCP pix_get_bookmarks (same rows, ids, times, lane).
/// </summary>
internal sealed class TimingBookmarksOperation : IOperation
{
    /// <summary>PIX's BookmarkLocationType (Microsoft.PIX.Storage), with the MCP's lane names.</summary>
    private static readonly Dictionary<long, string> Lanes = new()
    {
        [1] = "cpu_core", [2] = "cpu_thread", [3] = "api_queue", [4] = "ds_queue", [5] = "controller", [6] = "win32_device", [7] = "scheduler",
        [8] = "custom_data", [9] = "video_frame", [10] = "thread_critical_path", [11] = "memory_usage", [12] = "metrics_view", [13] = "frame_event",
        [14] = "residence_operation",
    };

    public OperationSpec Spec { get; } = new(
        "timing.bookmarks",
        "Bookmarks stored in the timing capture: id, lane (type and id, resolved to the thread / core / API queue / custom data lane where the capture has it), time range, stored and effective viewport, author, comment. Read only. Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("location-type", "string", false, "Only this lane type: " + string.Join(" | ", Lanes.Values) + "."),
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T2.14" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string? lane = context.Args.Get("location-type");
        if (lane != null && !Lanes.ContainsValue(lane)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--location-type must be one of " + string.Join(", ", Lanes.Values) + ".");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "Bookmarks, Threads, Cores, ApiCommandQueue, CustomDataTypeInfo, Win32Device, Strings");
        if (db.Scalar<long>("select count(*) from sqlite_master where type = 'table' and name = 'Bookmarks'") == 0)
            return new JsonObject
            {
                ["state"] = "absent", ["total"] = null, ["bookmarks"] = null,
                ["note"] = "This capture has no Bookmarks table (not a value of zero bookmarks).",
            };
        var threads = TimingTrack.ThreadNames(db);
        var processes = TimingTrack.ProcessNames(db);
        var cores = db.Rows("select Id from Cores").Select(r => TimingCommon.L(r["Id"])).ToHashSet();
        var queues = db.Rows("select q.Id, n.Value name, t.Value type from ApiCommandQueue q left join Strings n on n.Id = q.NameId left join Strings t on t.Id = q.TypeId")
            .ToDictionary(r => TimingCommon.L(r["Id"]));
        var custom = db.Rows("select t.Id, n.Value name from CustomDataTypeInfo t left join Strings n on n.Id = t.NameId").ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);
        var devices = db.Rows("select d.Id, s.Value name from Win32Device d left join Strings s on s.Id = d.NameId").ToDictionary(r => TimingCommon.L(r["Id"]), r => r["name"] as string);

        var rows = db.Rows("select Id, LocationEnum, LocationId, StartTimestamp, EndTimestamp, StartViewportTimestamp, EndViewportTimestamp, Author, Comment from Bookmarks order by Id")
            .Select(r => (Row: r, Lane: Lanes.GetValueOrDefault(TimingCommon.L(r["LocationEnum"]))))
            .Where(x => lane == null || x.Lane == lane).ToList();
        int nulTerminated = 0;
        var result = page.Apply(rows, x =>
        {
            var r = x.Row;
            long start = TimingCommon.L(r["StartTimestamp"]), end = TimingCommon.L(r["EndTimestamp"]);
            long vs = TimingCommon.L(r["StartViewportTimestamp"]), ve = TimingCommon.L(r["EndViewportTimestamp"]);
            long locType = TimingCommon.L(r["LocationEnum"]), locId = TimingCommon.L(r["LocationId"]);
            // PIX's ManagedBookmarkInfo: the stored viewport is used only when it overlaps the bookmark's range.
            bool viewportUsed = end > vs && start < ve;
            return new JsonObject
            {
                ["id"] = TimingCommon.L(r["Id"]),
                ["lane"] = new JsonObject
                {
                    ["type"] = x.Lane ?? "unknown",
                    ["typeValue"] = locType,
                    ["locationId"] = locId,
                    ["resolved"] = Resolve(x.Lane, locId, threads, processes, cores, queues, custom, devices),
                },
                ["startNs"] = start,
                ["endNs"] = end,
                ["durationNs"] = end - start,
                ["viewport"] = new JsonObject
                {
                    ["storedStartNs"] = vs,
                    ["storedEndNs"] = ve,
                    ["startNs"] = viewportUsed ? vs : start,
                    ["endNs"] = viewportUsed ? ve : end,
                    ["source"] = viewportUsed ? "stored" : "bookmark-range (stored viewport does not overlap the range)",
                },
                ["author"] = Text(r["Author"], ref nulTerminated),
                ["comment"] = Text(r["Comment"], ref nulTerminated),
            };
        }, "bookmarks");
        result["state"] = rows.Count == 0 ? "empty" : "stored";
        result["trailingNulStrippedOnPage"] = nulTerminated;
        result["byLaneType"] = new JsonObject(rows.GroupBy(x => x.Lane ?? "unknown").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count())));
        result["note"] = "PIX facts from the Bookmarks table (ids, lane type = PIX BookmarkLocationType with the MCP's names, location id, times in ns, author = the MCP's name, comment = its description). " +
                         "viewport: stored values and PIX's effective viewport (ManagedBookmarkInfo: the stored viewport when it overlaps the range, else the range). " +
                         "PIX stores author / comment with a trailing NUL, which is dropped (PIX's readers stop at it). lane.resolved: pix-cli lookup of the location id in the lane's table " +
                         "(cpu_thread = procThreadId as PIX's MCP documents; cpu_core, api_queue, custom_data, win32_device by id); other lane types are reported raw. state empty = the table exists with no rows.";
        return result;
    }

    private static string? Text(object? v, ref int nul)
    {
        if (v is not string s) return null;
        int i = s.IndexOf('\0');
        if (i < 0) return s;
        nul++;
        return s[..i];
    }

    private static JsonObject? Resolve(string? lane, long id, Dictionary<long, string?> threads, Dictionary<long, string?> processes, HashSet<long> cores,
        Dictionary<long, Dictionary<string, object?>> queues, Dictionary<long, string?> custom, Dictionary<long, string?> devices)
    {
        switch (lane)
        {
            case "cpu_thread" or "thread_critical_path":
                long pid = TimingTrack.Pid(id), tid = TimingTrack.Tid(id);
                return new JsonObject
                {
                    ["procThreadId"] = id, ["pid"] = pid, ["tid"] = tid,
                    ["found"] = threads.ContainsKey(id), ["threadName"] = threads.GetValueOrDefault(id), ["process"] = processes.GetValueOrDefault(pid),
                };
            case "cpu_core":
                return new JsonObject { ["core"] = id, ["found"] = cores.Contains(id) };
            case "api_queue":
                return queues.TryGetValue(id, out var q)
                    ? new JsonObject { ["apiQueueId"] = id, ["found"] = true, ["name"] = q["name"] as string, ["type"] = q["type"] as string }
                    : new JsonObject { ["apiQueueId"] = id, ["found"] = false };
            case "custom_data":
                return new JsonObject { ["customDataTypeId"] = id, ["found"] = custom.ContainsKey(id), ["name"] = custom.GetValueOrDefault(id)?.Replace("{}", "", StringComparison.Ordinal) };
            case "win32_device":
                return new JsonObject { ["deviceId"] = id, ["found"] = devices.ContainsKey(id), ["name"] = devices.GetValueOrDefault(id) };
            default:
                return null;
        }
    }
}
