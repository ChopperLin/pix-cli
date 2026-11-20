using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Timing;

namespace PixCli.Operations;

/// <summary>
/// T1.6 file I/O lane: Win32 I/O devices (Win32Device), file operations (PixStorage's FileEvents
/// virtual table, rowid = PIX MCP instanceId) and per-file aggregates. Operation types use the
/// numbering PIX's MCP server decodes (0 Create, 2 Close, 4 Read, 5 Write); the virtual table's own
/// Type text calls 2 "unknown", so the number is authoritative.
/// </summary>
internal sealed class TimingFileIoOperation : IOperation
{
    private static readonly Dictionary<long, string> Types = new() { [0] = "Create", [2] = "Close", [4] = "Read", [5] = "Write" };

    public OperationSpec Spec { get; } = new(
        "timing.file-io",
        "File I/O lane: --view devices (Win32 devices with op counts), operations (begin/end/duration, process, thread, file, offset, size, type, flags, NTSTATUS) or files (per-file op counts and bytes). Paged.",
        "atom", "none", "timing-sqlite",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("view", "string", false, "devices | operations | files.", "devices"),
            new ParameterSpec("device-id", "int", false, "operations/files: only this ioDeviceId (from --view devices)."),
            new ParameterSpec("process", "string", false, "operations/files: title (default, as PIX shows by default) | all | <pid>.", "title"),
            TimingTrack.ThreadParam, TimingTrack.TidParam,
            new ParameterSpec("type", "string", false, "operations: Create | Close | Read | Write."),
            new ParameterSpec("path-contains", "string", false, "Case-insensitive substring of the file path."),
            TimingCommon.Range, TimingTrack.BeginNs, TimingTrack.EndNs,
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.6" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string view = context.Args.Get("view") ?? "devices";
        if (view is not ("devices" or "operations" or "files")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--view must be devices, operations or files.");
        using var db = TimingCommon.Open(context, Spec.Name);
        TimingTrack.Label(context, "FileEvents (virtual), FileInfo, Win32Device, Strings");
        var sw = Stopwatch.StartNew();
        var recording = TimingTrack.Recording(db, "CaptureFileIO");
        if (TimingTrack.NotRecorded(recording, view, "File I/O events") is { } absent) return absent;
        var devices = db.Rows("select d.Id, s.Value name, d.IOCount, d.TitleIOCount, d.MaxFileIOLevel from Win32Device d left join Strings s on s.Id = d.NameId order by d.Id");
        var deviceNames = devices.ToDictionary(d => TimingCommon.L(d["Id"]), d => d["name"] as string);

        JsonObject result;
        if (view == "devices")
        {
            result = page.Apply(devices, d => new JsonObject
            {
                ["ioDeviceId"] = TimingCommon.L(d["Id"]),
                ["name"] = d["name"] as string,
                ["opCount"] = TimingCommon.L(d["IOCount"]),
                ["titleOpCount"] = TimingCommon.L(d["TitleIOCount"]),
                ["maxOpLevel"] = TimingCommon.L(d["MaxFileIOLevel"]),
            }, "devices");
        }
        else
        {
            var (begin, end, window) = TimingTrack.Window(context, db);
            var ops = Operations(context, db, begin, end);
            if (view == "operations")
            {
                result = page.Apply(ops, o => o.ToJson(deviceNames), "operations");
            }
            else
            {
                var files = ops.GroupBy(o => (o.DeviceId, o.FileId))
                    .Select(g => new JsonObject
                    {
                        ["ioDeviceId"] = g.Key.DeviceId,
                        ["device"] = deviceNames.GetValueOrDefault(g.Key.DeviceId),
                        ["fileId"] = g.Key.FileId,
                        ["path"] = g.First().Path,
                        ["operations"] = g.Count(),
                        ["byType"] = new JsonObject(g.GroupBy(o => o.TypeName).OrderBy(t => t.Key, StringComparer.Ordinal)
                            .Select(t => new KeyValuePair<string, JsonNode?>(t.Key, new JsonObject
                            {
                                ["count"] = t.Count(),
                                ["bytes"] = t.Sum(o => o.Size),
                                ["totalDurationNs"] = t.Sum(o => o.End - o.Begin),
                                ["maxDurationNs"] = t.Max(o => o.End - o.Begin),
                            }))),
                        ["bytesRead"] = g.Where(o => o.Type == 4).Sum(o => o.Size),
                        ["bytesWritten"] = g.Where(o => o.Type == 5).Sum(o => o.Size),
                        ["processes"] = new JsonArray(g.Select(o => o.Pid).Distinct().Order().Select(p => (JsonNode)p).ToArray()),
                        ["firstBeginNs"] = g.Min(o => o.Begin),
                        ["lastEndNs"] = g.Max(o => o.End),
                    })
                    .OrderByDescending(f => f["operations"]!.GetValue<int>()).ThenBy(f => f["ioDeviceId"]!.GetValue<long>()).ThenBy(f => f["fileId"]!.GetValue<long>())
                    .ToList();
                result = page.Apply(files, f => f, "files");
                result["operationsInWindow"] = ops.Count;
            }
            result["window"] = window;
            result["filter"] = new JsonObject
            {
                ["process"] = context.Args.Get("process") ?? "title",
                ["deviceId"] = TimingTrack.GetLong(context, "device-id"),
                ["type"] = context.Args.Get("type"),
                ["pathContains"] = context.Args.Get("path-contains"),
            };
        }
        result["state"] = "recorded";
        result["recording"] = recording;
        result["timings"] = new JsonObject { ["queryMs"] = sw.ElapsedMilliseconds };
        result["note"] = "Operations whose begin timestamp lies in the window, ordered by (begin, instanceId); --process title by default (PIX's default visible process). " +
                         "flags0/flags1 and status (NTSTATUS) are raw. PIX's MCP 'parallelLevel' (overlap level) is not exposed: it is not a column of FileEvents.";
        return result;
    }

    internal sealed record Op(long InstanceId, long Begin, long End, long DeviceId, long FileId, string? Path, long ProcThreadId, long Offset, long Size, long Type, long Flags0, long Flags1, long Status)
    {
        public long Pid => TimingTrack.Pid(ProcThreadId);
        public long Tid => TimingTrack.Tid(ProcThreadId);
        public string TypeName => Types.TryGetValue(Type, out var t) ? t : "type " + Type.ToString(CultureInfo.InvariantCulture);

        public JsonObject ToJson(Dictionary<long, string?> devices) => new()
        {
            ["instanceId"] = InstanceId,
            ["beginNs"] = Begin,
            ["endNs"] = End,
            ["durationNs"] = End - Begin,
            ["pid"] = Pid,
            ["tid"] = Tid,
            ["ioDeviceId"] = DeviceId,
            ["device"] = devices.GetValueOrDefault(DeviceId),
            ["fileId"] = FileId,
            ["path"] = Path,
            ["type"] = TypeName,
            ["typeValue"] = Type,
            ["offset"] = Offset,
            ["size"] = Size,
            ["flags0"] = Flags0,
            ["flags1"] = Flags1,
            ["status"] = "0x" + ((uint)Status).ToString("X8", CultureInfo.InvariantCulture),
        };
    }

    internal static List<Op> Operations(OperationContext context, TimingDatabase db, long begin, long end)
    {
        var where = new List<string> { "+e.BeginTimestamp >= $b", "+e.BeginTimestamp <= $e" };
        var p = new List<(string, object?)> { ("$b", begin), ("$e", end) };
        string process = context.Args.Get("process") ?? "title";
        if (process == "title") { where.Add("(+e.ProcThreadId >> 32) = $pid"); p.Add(("$pid", TimingTrack.TitlePid(db))); }
        else if (process != "all")
        {
            if (!long.TryParse(process, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pid))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--process must be title, all or a pid.");
            where.Add("(+e.ProcThreadId >> 32) = $pid"); p.Add(("$pid", pid));
        }
        if (TimingTrack.GetLong(context, "device-id") is long dev) { where.Add("+e.DeviceId = $dev"); p.Add(("$dev", dev)); }
        var thread = TimingTrack.ResolveThread(context, db);
        if (thread != null) { where.Add("+e.ProcThreadId = $t"); p.Add(("$t", thread.ProcThreadId)); }
        if (context.Args.Get("type") is { } type)
        {
            var match = Types.FirstOrDefault(kv => string.Equals(kv.Value, type, StringComparison.OrdinalIgnoreCase));
            if (match.Value == null) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--type must be Create, Close, Read or Write.");
            where.Add("+e.TypeId = $type"); p.Add(("$type", match.Key));
        }
        if (context.Args.Get("path-contains") is { } pc) { where.Add("instr(lower(s.Value), lower($pc)) > 0"); p.Add(("$pc", pc)); }

        // FileEvents is joined to FileInfo by hand: no constraint may reach the virtual table (see TimingTrack).
        return db.Rows($@"select e.rowid id, e.BeginTimestamp b, e.EndTimestamp z, e.DeviceId d, e.FileId f, s.Value path, e.ProcThreadId pt,
                                 e.Offset o, e.Size n, e.TypeId t, e.Flags0 f0, e.Flags1 f1, e.Status st
                          from FileEvents e left join FileInfo fi on fi.Id = +e.FileId left join Strings s on s.Id = fi.NameId
                          where {string.Join(" and ", where)} order by e.BeginTimestamp, id", p.ToArray())
            .Select(r => new Op(TimingCommon.L(r["id"]), TimingCommon.L(r["b"]), TimingCommon.L(r["z"]), TimingCommon.L(r["d"]), TimingCommon.L(r["f"]),
                r["path"] as string, TimingCommon.L(r["pt"]), TimingCommon.L(r["o"]), TimingCommon.L(r["n"]), TimingCommon.L(r["t"]),
                TimingCommon.L(r["f0"]), TimingCommon.L(r["f1"]), TimingCommon.L(r["st"]))).ToList();
    }
}
