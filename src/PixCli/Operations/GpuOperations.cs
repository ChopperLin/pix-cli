using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared plumbing for GPU-capture atoms backed by pixtool.</summary>
internal static class GpuPixtool
{
    public static readonly ParameterSpec Capture = new("capture", "path", true, "GPU capture (.wpix). Never modified; pixtool works on a run-local copy.");
    public static readonly ParameterSpec Timeout = new("timeout-seconds", "int", false, "Bound for the pixtool run (open + replay analysis).", "300");

    public sealed class Run : IDisposable
    {
        public required CaptureFile Capture { get; init; }
        public required PixInstallation Install { get; init; }
        public required string RunDirectory { get; init; }
        public required PixtoolRunner Runner { get; init; }
        public required TimeSpan Timeout { get; init; }

        public string? WorkspaceRoot { get; init; }
        public JsonObject? Provenance { get; init; }
        /// <summary>Provenance key of the capture copy ("captureCopy"; a second capture's side gets its own, e.g. "captureCopyB").</summary>
        public string CopyProvenanceKey { get; init; } = "captureCopy";

        private string? copyPath;
        private CaptureCache.Lease? lease;

        /// <summary>
        /// The pix-cli-owned copy PIX is allowed to see, made on first use. PIX may treat an opened
        /// path as a temporary capture and delete or rewrite it. With the capture cache enabled the
        /// copy is a sealed, exclusively leased cache entry (re-checked after the run, discarded if
        /// PIX changed it); otherwise a fresh copy in the run directory.
        /// </summary>
        public string CopyPath => copyPath ??= MakeCopy();

        private string MakeCopy()
        {
            if (WorkspaceRoot == null || !CaptureCache.Enabled) return Capture.CopyToRunDirectory(RunDirectory);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            lease = CaptureCache.Acquire(WorkspaceRoot, Capture.Path, Capture.Sha256, Capture.Bytes, Timeout);
            if (Provenance != null)
                Provenance[CopyProvenanceKey] = new JsonObject { ["path"] = lease.CopyPath, ["origin"] = lease.Origin, ["leaseWaitMs"] = lease.WaitMs, ["ms"] = sw.ElapsedMilliseconds };
            return lease.CopyPath;
        }

        public PixtoolCommandLine OpenCapture() => new PixtoolCommandLine().Command("open-capture").Positional(CopyPath);

        public string Artifact(string fileName) => Path.Combine(RunDirectory, fileName);

        /// <summary>Deletes only the exact run-local copy (validated location and length), then checks the original.</summary>
        public void Dispose()
        {
            if (lease != null)
            {
                lease.Dispose();
                if (Provenance?[CopyProvenanceKey] is JsonObject cc) cc["afterRun"] = lease.AfterRun;
                lease = null;
                Capture.VerifyUnchanged();
                return;
            }
            if (copyPath == null)
            {
                Capture.VerifyUnchanged();
                return;
            }
            var copy = new FileInfo(copyPath);
            if (copy.Exists
                && string.Equals(copy.DirectoryName, Path.GetFullPath(RunDirectory), StringComparison.OrdinalIgnoreCase)
                && copy.Length == Capture.Bytes)
            {
                try { copy.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            Capture.VerifyUnchanged();
        }
    }

    /// <param name="capturePath">Default: --capture. A second capture (texture compare side B) passes its own path and provenance key.</param>
    public static Run Prepare(OperationContext context, string operation, string? capturePath = null, string provenanceKey = "capture")
    {
        capturePath ??= context.Args.Get("capture")
            ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.",
                PixCliException.RecoveryAction("describe_operation", $"Run `pix-cli describe {operation}`."));
        var install = context.AdmittedInstall;
        var capture = CaptureFile.Identify(capturePath, context.Workspace.Root);
        capture.RequireKind(CaptureKind.GpuCapture, operation);
        context.Provenance[provenanceKey] = capture.ToKey();

        string runDir = context.Workspace.CreateRunDirectory(operation);
        context.Provenance[provenanceKey == "capture" ? "runDirectory" : "runDirectory" + provenanceKey["capture".Length..]] = runDir;
        return new Run
        {
            Capture = capture,
            Install = install,
            RunDirectory = runDir,
            Runner = new PixtoolRunner(install, runDir),
            Timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 300, 5, 3600)),
            WorkspaceRoot = context.Workspace.Root,
            Provenance = context.Provenance,
            CopyProvenanceKey = provenanceKey == "capture" ? "captureCopy" : "captureCopy" + provenanceKey["capture".Length..],
        };
    }

    public static IEnumerable<string> SplitList(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// G0.1 / G1.1: event list (tree via parent index). Source "api" (default): PIX API, no replay,
/// adds commandListId. Source "pixtool": save-event-list (full replay analysis), needed for counters.
/// Both sources were matched row for row on 2610.28 (index, parent, name, Global ID).
/// </summary>
internal sealed class GpuEventsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.events",
        "Event list of a GPU capture: index, parent, name, Global ID, depth; optional counter columns (pixtool source). Paged.",
        "atom", "writesLocalArtifacts", "pix-api | pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("source", "string", false, "api (PIX API, no replay) or pixtool (save-event-list; replays, required for counters).", "api"),
            GpuApi.QueueId,
            new ParameterSpec("queue-name", "string", false, "pixtool source only: queue whose event list to read. Default: pixtool's default queue."),
            new ParameterSpec("name-contains", "string", false, "Case-insensitive substring filter on event name."),
            new ParameterSpec("parent", "int", false, "Only direct children of this event index (-1 for roots)."),
            new ParameterSpec("subtree", "int", false, "Only this event and its descendants (event order, root first); combines with the other filters."),
            new ParameterSpec("subtree-depth", "int", false, "With --subtree: descendants at most this many levels below the root (0 = the root only). Default: all."),
            new ParameterSpec("has-global-id", "bool", false, "true: only GPU work items (have a Global ID); false: only the others."),
            new ParameterSpec("counters", "list", false, "Comma-separated counter name patterns ('*' wildcard). Needs counter permissions."),
            new ParameterSpec("counter-groups", "list", false, "Comma-separated counter group patterns, e.g. D3D*."),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "G0.1", "G1.1" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        string? queue = context.Args.Get("queue-name");
        var counters = GpuPixtool.SplitList(context.Args.Get("counters")).ToList();
        var groups = GpuPixtool.SplitList(context.Args.Get("counter-groups")).ToList();
        bool wantsCounters = counters.Count > 0 || groups.Count > 0;
        string source = context.Args.Get("source") ?? "api";

        IReadOnlyList<GpuEvent> all;
        JsonNode? queueNode;
        if (source == "api")
        {
            if (wantsCounters || queue != null)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--counters, --counter-groups and --queue-name need --source pixtool.");
            GpuApi.Label(context);
            using var run = GpuPixtool.Prepare(context, Spec.Name);
            var (q, events) = GpuApi.LoadEvents(context, run, GpuApi.ParseQueueId(context));
            all = events;
            queueNode = q.DeepClone();
        }
        else if (source == "pixtool")
        {
            if (context.Args.Get("queue-id") != null)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--queue-id needs --source api; use --queue-name with pixtool.");
            context.Provenance["source"] = "pixtool";
            all = EventListCsv.Parse(ReadPixtoolCsv(context, queue, counters, groups, wantsCounters));
            queueNode = queue ?? "default";
        }
        else
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--source must be api or pixtool, got '{source}'.");
        }
        return Respond(context, page, all, queueNode);
    }

    private string ReadPixtoolCsv(OperationContext context, string? queue, List<string> counters, List<string> groups, bool wantsCounters)
    {
        string csvText;
        string cacheState;
        using (var run = GpuPixtool.Prepare(context, Spec.Name))
        {
            string cachePath = Path.Combine(context.Workspace.Root, "cache", "gpu-events", run.Capture.Sha256, PixCli.Tools.CacheFingerprint.Current,
                run.Install.Admission!.Profile, "queue-" + Uri.EscapeDataString(queue ?? "default") + ".csv");
            if (!wantsCounters && File.Exists(cachePath))
            {
                csvText = File.ReadAllText(cachePath);
                cacheState = "hit";
            }
            else
            {
                string csvPath = run.Artifact("events.csv");
                var cmd = run.OpenCapture().Command("save-event-list").Positional(csvPath);
                if (queue != null) cmd.Option("queue-name", queue);
                foreach (var c in counters) cmd.Option("counters", PixtoolCounterPattern(c));
                foreach (var g in groups) cmd.Option("counter-groups", PixtoolCounterPattern(g));
                var inv = run.Runner.RunChecked("save-event-list", cmd, run.Timeout);
                if (!File.Exists(csvPath))
                    throw new PixCliException(ErrorCodes.ArtifactInvalid, "pixtool reported success but wrote no event list.", null, new JsonObject { ["invocation"] = inv.ToJson() });
                csvText = File.ReadAllText(csvPath);
                cacheState = wantsCounters ? "bypassed (counters are measured per replay)" : "miss";
                var driverEvents = PixCli.Tools.GpuDriverEvents.Query(inv.Process.StartedUtc, inv.Process.EndedUtc);
                if (PixCli.Tools.GpuDriverEvents.Any(driverEvents))
                {
                    var invJson = inv.ToJson();
                    invJson["gpuDriverEvents"] = driverEvents;
                    GpuApi.GpuDriverWarning(context, invJson);
                }
                if (wantsCounters) EnsureCountersCollected(csvText, counters, inv, driverEvents);
                if (!wantsCounters)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    File.Copy(csvPath, cachePath, overwrite: true);
                }
            }
        }
        context.Provenance["cache"] = cacheState;
        return csvText;
    }

    /// <summary>
    /// pixtool 2610.28 matches --counters / --counter-groups as a whole-name regular expression after
    /// turning '*' into '.*' (observed: "TOP to EOP Duration (ns)" matched nothing, "...\(ns\)" matched
    /// the column, "*Start Time \(ns\)" matched both start-time columns). pix-cli's contract is a plain
    /// name with '*' as the only wildcard, so every other regex metacharacter is escaped.
    /// </summary>
    internal static string PixtoolCounterPattern(string glob)
    {
        var sb = new System.Text.StringBuilder(glob.Length + 8);
        foreach (char ch in glob)
        {
            if (ch != '*' && "\\^$.|?+()[]{}".Contains(ch)) sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>pix-cli's counter-name pattern: whole name, ordinal, '*' matches any run of characters.</summary>
    internal static bool GlobMatches(string glob, string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name,
            "^" + System.Text.RegularExpressions.Regex.Escape(glob).Replace("\\*", ".*") + "$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>
    /// pixtool exits 0 and silently drops a counter's column when PIX disables its GPU plugin
    /// (observed: "GPU Plugin initialization failed: 0x81dd0100 ... unsupported by Perfworks" during
    /// a GPU driver error burst). An exactly named counter missing from the CSV is an error, never null.
    /// </summary>
    internal static void EnsureCountersCollected(string csvText, IEnumerable<string> requested, PixCli.Tools.PixtoolRunner.Invocation inv, JsonObject? driverEvents)
    {
        string header = csvText.Split('\n', 2)[0];
        var columns = header.Split(',').Select(c => c.Trim().TrimStart('﻿')).ToList();
        // A wildcard pattern that matched no column is missing too: pixtool exits 0 either way.
        var missing = requested.Where(c => !columns.Any(col => GlobMatches(c, col))).ToList();
        if (missing.Count == 0) return;
        string log = File.Exists(inv.LogPath) ? File.ReadAllText(inv.LogPath) : "";
        var plugin = PixCli.Tools.GpuDriverEvents.PluginFailures(log);
        throw new PixCliException(ErrorCodes.CounterNotCollected,
            $"pixtool succeeded but its event list has no column for {string.Join(", ", missing)}" + (plugin.Count > 0 ? $"; PIX disabled its GPU plugin: {plugin[0]}" : "."),
            PixCliException.RecoveryAction("inspect_run_directory", inv.LogPath),
            new JsonObject
            {
                ["missingCounters"] = new JsonArray(missing.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                ["pluginFailure"] = new JsonArray(plugin.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
                ["gpuDriverEvents"] = driverEvents?.DeepClone(),
                ["invocation"] = inv.ToJson(),
            });
    }

    private static JsonNode Respond(OperationContext context, Page page, IReadOnlyList<GpuEvent> all, JsonNode? queueNode)
    {
        IEnumerable<GpuEvent> filtered = all;
        JsonObject? subtree = null;
        if (context.Args.Get("subtree") is { } st)
        {
            if (!int.TryParse(st, NumberStyles.None, CultureInfo.InvariantCulture, out int root))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--subtree must be an event index, got '{st}'.");
            if (root >= all.Count)
                throw new PixCliException(ErrorCodes.EventNotFound, $"No event with index {root} (the queue has {all.Count} events).",
                    PixCliException.RecoveryAction("list_events", "Run gpu.events --parent -1 for the roots."));
            int? maxDepth = context.Args.Get("subtree-depth") != null ? context.GetInt("subtree-depth", 0, 0, 10_000) : null;
            var members = Subtree(all, root, maxDepth);
            filtered = members;
            subtree = new JsonObject
            {
                ["root"] = all[root].ToJson(includePath: true),
                ["depthLimit"] = maxDepth,
                ["events"] = members.Count,
                ["workItems"] = members.Count(e => e.GlobalId != null),
            };
        }
        else if (context.Args.Get("subtree-depth") != null)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--subtree-depth needs --subtree.");
        if (context.Args.Get("name-contains") is { } nc)
            filtered = filtered.Where(e => e.Name.Contains(nc, StringComparison.OrdinalIgnoreCase));
        if (context.Args.Get("parent") is { } ps)
        {
            int parent = int.TryParse(ps, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int p) && p >= -1
                ? p : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--parent must be an event index or -1, got '{ps}'.");
            filtered = filtered.Where(e => e.Parent == parent);
        }
        if (context.Args.Get("has-global-id") is { } hg)
        {
            bool want = bool.TryParse(hg, out bool b) ? b : throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--has-global-id must be true or false.");
            filtered = filtered.Where(e => e.GlobalId.HasValue == want);
        }
        var list = filtered.ToList();

        var result = page.Apply(list, e => e.ToJson(includePath: context.Detail), "events");
        if (subtree != null)
        {
            subtree["note"] = "total counts the subtree events that pass the other filters; subtree.events counts all of them.";
            result["subtree"] = subtree;
        }
        result["queue"] = queueNode;
        result["eventCountAll"] = all.Count;
        result["counterColumns"] = all.Count > 0 ? all[0].Counters.Count : 0;
        result["keyNote"] = "Event identity is queue + index + name; globalId exists only for GPU work items. Use index or globalId with gpu.event, globalId with gpu.export-target.";
        return result;
    }

    /// <summary>The root and its descendants in event order (parents precede children), optionally depth-bounded relative to the root.</summary>
    internal static List<GpuEvent> Subtree(IReadOnlyList<GpuEvent> all, int root, int? maxDepth)
    {
        var inside = new bool[all.Count];
        inside[root] = true;
        var list = new List<GpuEvent> { all[root] };
        int rootDepth = all[root].Depth;
        for (int i = root + 1; i < all.Count; i++)
        {
            int p = all[i].Parent;
            if (p < 0 || !inside[p]) continue;
            inside[i] = true;
            if (maxDepth == null || all[i].Depth - rootDepth <= maxDepth.Value) list.Add(all[i]);
        }
        return list;
    }
}

/// <summary>G0.3: the screenshot stored in the capture.</summary>
internal sealed class GpuScreenshotOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.screenshot", "Save the capture-time screenshot as PNG in the run directory.",
        "atom", "writesLocalArtifacts", "pixtool",
        new[] { GpuPixtool.Capture, GpuPixtool.Timeout },
        new[] { "G0.3" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string png = run.Artifact("screenshot.png");
        run.Runner.RunChecked("save-screenshot", run.OpenCapture().Command("save-screenshot").Positional(png), run.Timeout);
        return new JsonObject { ["artifact"] = PngInfo.Validate(png) };
    }
}

/// <summary>G3.2: a render target or depth buffer as bound at one GPU work item, as PNG.</summary>
internal sealed class GpuExportTargetOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "gpu.export-target",
        "Replay to one GPU work item (by Global ID) and save its render target (rtvN) or a depth visualization as PNG.",
        "atom", "writesLocalArtifacts", "pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("global-id", "int", true, "Global ID of the GPU work item (from gpu.events)."),
            new ParameterSpec("target", "string", false, "rtv0..rtv7, or depth (a visual representation, not raw depth values).", "rtv0"),
            GpuPixtool.Timeout,
        },
        new[] { "G3.2" });

    public JsonNode Execute(OperationContext context)
    {
        long globalId = context.GetInt("global-id", -1, 0, int.MaxValue);
        if (globalId < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--global-id is required.");
        string target = context.Args.Get("target") ?? "rtv0";
        bool depth = target == "depth";
        int rtv = 0;
        if (!depth && !(target.StartsWith("rtv", StringComparison.Ordinal)
                        && int.TryParse(target.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out rtv) && rtv is >= 0 and <= 7))
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--target must be rtv0..rtv7 or depth, got '{target}'.");
        }

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        string csvPath = run.Artifact("events.csv");
        string png = run.Artifact($"gid{globalId}-{target}.png");
        var cmd = run.OpenCapture()
            .Command("save-event-list").Positional(csvPath)
            .Command("save-resource").Positional(png)
            .Option("global-id", globalId.ToString(CultureInfo.InvariantCulture));
        if (depth) cmd.Flag("depth");
        else cmd.Option("rtv", rtv.ToString(CultureInfo.InvariantCulture));

        PixCliException? failure = null;
        try { run.Runner.RunChecked("save-resource", cmd, run.Timeout); }
        catch (PixCliException ex) { failure = ex; }

        // The event list is written before save-resource runs; use it to resolve the exact event.
        GpuEvent? ev = File.Exists(csvPath) ? EventListCsv.Parse(File.ReadAllText(csvPath)).FirstOrDefault(e => e.GlobalId == globalId) : null;
        if (ev == null && File.Exists(csvPath))
        {
            throw new PixCliException(ErrorCodes.EventNotFound, $"No event with Global ID {globalId} in this capture.",
                PixCliException.RecoveryAction("list_events", "Run gpu.events --has-global-id true to list GPU work items."));
        }
        if (failure != null) throw failure;

        return new JsonObject
        {
            ["event"] = ev!.ToJson(includePath: true),
            ["target"] = target,
            ["artifact"] = PngInfo.Validate(png),
            ["note"] = depth ? "Depth PNG is PIX's visual representation, not raw depth values." : null,
        };
    }
}

/// <summary>
/// Migrates an older-format GPU capture into a new file (pixtool upgrade-gpu-capture). pixtool works
/// on a run-local copy and writes only to --out; the caller's capture is never touched.
/// </summary>
internal sealed class CaptureUpgradeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "capture.upgrade",
        "Migrate an older-format GPU capture to the admitted PIX's format, writing a new file. Effectful: creates --out.",
        "atom", "writesLocalArtifacts", "pixtool",
        new[]
        {
            GpuPixtool.Capture,
            new ParameterSpec("out", "path", true, "New .wpix to write. Must not exist; its directory must exist."),
            GpuPixtool.Timeout,
        },
        new[] { "G0.8 (migration)" });

    public JsonNode Execute(OperationContext context)
    {
        string outArg = context.Args.Get("out") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out is required.",
            PixCliException.RecoveryAction("describe_operation", "Run `pix-cli describe capture.upgrade`."));
        string outPath = Path.GetFullPath(outArg);
        string? input = context.Args.Get("capture");
        if (input != null && string.Equals(Path.GetFullPath(input), outPath, StringComparison.OrdinalIgnoreCase))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--out must differ from --capture; the input is never overwritten.");
        if (File.Exists(outPath))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out already exists: {outPath}",
                PixCliException.RecoveryAction("choose_new_out", "Pass a path that does not exist yet."));
        if (!Directory.Exists(Path.GetDirectoryName(outPath)))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Directory of --out does not exist: {Path.GetDirectoryName(outPath)}");

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var before = run.Capture.Container;
        var cmd = new PixtoolCommandLine().Command("upgrade-gpu-capture").Positional(run.CopyPath).Option("dest", outPath);
        var inv = run.Runner.RunChecked("upgrade-gpu-capture", cmd, run.Timeout);
        if (!File.Exists(outPath))
            throw new PixCliException(ErrorCodes.ArtifactInvalid, "pixtool reported success but wrote no upgraded capture.", null, new JsonObject { ["invocation"] = inv.ToJson() });
        var upgraded = CaptureFile.Identify(outPath);
        if (upgraded.Kind != CaptureKind.GpuCapture)
            throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Upgraded file is a {CaptureFile.KindName(upgraded.Kind)}, not a GPU capture.");
        return new JsonObject
        {
            ["input"] = run.Capture.ToKey(),
            ["output"] = upgraded.ToKey(),
            ["changedLayout"] = before?.Layout != upgraded.Container?.Layout,
            ["next"] = "Use the output path with gpu.* operations.",
        };
    }
}

/// <summary>Capture identity without starting PIX.</summary>
internal sealed class CaptureInfoOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "capture.info", "Identity of a capture file (path, size, SHA-256, container kind). Starts no PIX process.",
        "atom", "none", "cli",
        new[] { new ParameterSpec("capture", "path", true, "Capture file (.wpix).") },
        new[] { "G0.8 (partial)", "T0.1 (partial)" });

    public JsonNode Execute(OperationContext context)
    {
        string path = context.Args.Get("capture") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--capture is required.");
        var capture = CaptureFile.Identify(path);
        context.Provenance["capture"] = capture.ToKey();
        return new JsonObject
        {
            ["capture"] = capture.ToKey(),
            ["next"] = capture.Kind switch
            {
                CaptureKind.GpuCapture => "Use gpu.* operations (start with gpu.events).",
                CaptureKind.SqliteCapture => "Use timing.* operations (start with timing.info).",
                _ => "No pix-cli operations support this container kind yet.",
            },
        };
    }
}
