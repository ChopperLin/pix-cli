using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Timing;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>Shared labelling and host call for the timing operations that only PIX's internal storage layer offers.</summary>
internal static class TimingL2
{
    public static void Label(OperationContext context, string what)
    {
        context.Provenance["source"] = GpuL2.Source;
        context.Provenance["sourceSupport"] =
            $"unsupported: PIX's internal storage layer ({what}; Microsoft.PIX.Storage over PixStorage.dll), hosted in pix-l2-host without PIXApp or replay; pinned to the exact admitted PIX build";
    }

    /// <summary>One L2 host request on a run-local copy (the host opens the file by path; the caller's capture never reaches PIX).</summary>
    public static (JsonObject Data, CaptureFile Input, string Copy, string RunDir) Run(OperationContext context, string operation, string label, JsonObject request, string? runDir = null)
    {
        var install = context.AdmittedInstall;
        var capture = CaptureFile.Identify(context.Args.Get("capture")!);
        capture.RequireKind(CaptureKind.SqliteCapture, operation);
        using (TimingDatabase.Open(capture, install)) { }   // a timing capture, not another SQLite file
        context.Provenance["capture"] = capture.ToKey();
        runDir ??= context.Workspace.CreateRunDirectory(operation);
        context.Provenance["runDirectory"] = runDir;
        string copy = capture.CopyToRunDirectory(runDir);
        request["capture"] = Path.GetFullPath(copy);
        var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 600, 5, 7200));
        var host = new ApiHostRunner(install, runDir, kind: HostKind.L2).Run(label, request, timeout);
        context.Provenance["l2Host"] = host.Invocation.DeepClone();
        capture.VerifyUnchanged();
        return (host.Data, capture, copy, runDir);
    }

    public static readonly ParameterSpec Timeout = new("timeout-seconds", "int", false, "Bound for the PIX L2 host.", "600");
}

/// <summary>
/// T2.13: PIX's timing-capture Checklist: the built-in rule definitions and each rule's result and violation instances,
/// exactly as PIX computes them (Query.GetRuleDefinitions / AnalyzeRule over PixStorage's P3SGetRuleDefinitions /
/// P3SRunRule, what the GUI's NewTimingCaptureChecklistManager runs). User rule-extension DLLs are not loaded.
/// </summary>
internal sealed class TimingChecklistOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.checklist",
        "PIX's timing Checklist: built-in rules (id, title, description, category, severity) with PIX's result (Passed / Failed / NoData) and violation instances. L2 (PIX's internal storage layer, build-pinned), run on a run-local copy; no replay.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[] { TimingCommon.Capture, TimingL2.Timeout },
        new[] { "T2.13" });

    public JsonNode Execute(OperationContext context)
    {
        TimingL2.Label(context, "Query.GetRuleDefinitions / Query.AnalyzeRule = P3SGetRuleDefinitions / P3SRunRule");
        var (data, _, copy, _) = TimingL2.Run(context, Spec.Name, "checklist", new JsonObject { ["op"] = "timing.checklist" });
        PixtoolAtoms.TryDelete(copy);
        var rules = data["rules"]!.AsArray().Select(r => r!.AsObject()).OrderBy(r => r["id"]!.GetValue<uint>()).ToList();
        var items = new JsonArray(rules.Select(r =>
        {
            string? res = r["result"]?.GetValue<string>();
            var o = (JsonObject)r.DeepClone();
            // NewTimingCaptureChecklistManager: a failed analysis or NoData disables the rule; otherwise it is checked, with violations when Failed.
            o["guiState"] = res == null || res == "NoData" ? "disabled" : res == "Failed" ? "checked-with-violations" : "checked";
            o["state"] = res == null ? "unavailable" : res switch { "Passed" => "passed", "Failed" => "failed", _ => "no-data" };
            return (JsonNode)o;
        }).ToArray());
        return new JsonObject
        {
            ["total"] = rules.Count,
            ["rules"] = items,
            ["byState"] = new JsonObject(items.GroupBy(i => i!["state"]!.GetValue<string>()).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count()))),
            ["hostElapsedMs"] = data["elapsedMs"]?.DeepClone(),
            ["note"] = "PIX facts: PIX's built-in timing rules (source 'PIX', 'Built-in Rules') and PIX's own analysis of each on a run-local copy. state no-data = PIX found no data to judge (the GUI shows the rule disabled), " +
                       "unavailable = PIX's analysis call failed (analyzeHResult). Violation instances carry PIX's type (PixCpuEventInstance, ThreadRuleInstance, ...), id and details text. " +
                       "Rule-extension DLLs from PIX options (TimingCaptureChecklistExtensionPathList) are not loaded.",
        };
    }
}

/// <summary>
/// T2.15: PIX's timeline "Extract selected range": a new timing capture holding only [--begin-ns, --end-ns] of the input
/// (StorageRef.ExtractCapture = P3SExtractCaptureEx, what ExtractNewTimingCaptureRequest runs). Effectful: writes --out
/// only. PIX reads a run-local copy and writes into the run directory; the result is checked and moved to --out.
/// </summary>
internal sealed class TimingExtractRangeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.extract-range",
        "Extract a time range of a timing capture into a new capture (PIX's 'Extract selected range'). Effectful: creates --out; the input is never handed to PIX. L2 (PIX's internal storage layer, build-pinned); no replay.",
        "atom", "writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("begin-ns", "int", true, "Range start in ns (capture timebase, as timing.* reports)."),
            new ParameterSpec("end-ns", "int", true, "Range end in ns (> begin)."),
            new ParameterSpec("out", "path", true, "New capture to write (.wpix). Its directory must exist; an existing file needs --overwrite true."),
            new ParameterSpec("overwrite", "bool", false, "Replace an existing --out (never the input).", "false"),
            TimingL2.Timeout,
        },
        new[] { "T2.15" });

    public JsonNode Execute(OperationContext context)
    {
        long begin = TimingTrack.GetLong(context, "begin-ns") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--begin-ns is required.");
        long end = TimingTrack.GetLong(context, "end-ns") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns is required.");
        if (end <= begin) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--end-ns must be greater than --begin-ns.");
        bool overwrite = PixtoolAtoms.GetBool(context, "overwrite", false);
        string outPath = PixtoolAtoms.ResolveOutFile(context, Spec.Name, overwrite);
        TimingL2.Label(context, "StorageRef.ExtractCapture = P3SExtractCaptureEx");
        context.Provenance["effects"] = "writes --out (a new capture); PIX reads a run-local copy and writes into the run directory; the input capture is never handed to PIX";

        // The input's own range, for the report (read-only SQLite).
        var input = CaptureFile.Identify(context.Args.Get("capture")!);
        input.RequireKind(CaptureKind.SqliteCapture, Spec.Name);
        Dictionary<long, long> inFacts;
        using (var db = TimingDatabase.Open(input, context.AdmittedInstall)) inFacts = db.Facts();

        string? runDir = null, copy = null, target = null;
        try
        {
            var request = new JsonObject { ["op"] = "timing.extract-range", ["startNs"] = begin, ["endNs"] = end };
            // The target path must exist before the host runs, so the run directory is created first.
            runDir = context.Workspace.CreateRunDirectory(Spec.Name);
            target = Path.Combine(runDir, "pix-extract-" + Guid.NewGuid().ToString("N")[..8] + ".wpix");
            request["target"] = target;
            (var data, _, copy, _) = TimingL2.Run(context, Spec.Name, "extract-range", request, runDir);
            foreach (var side in new[] { "-wal", "-journal" })
                if (File.Exists(target + side))
                    throw new PixCliException(ErrorCodes.ArtifactInvalid, $"PIX left {Path.GetFileName(target + side)} next to the extracted capture; it was not finalised.");
            if (!File.Exists(target)) throw new PixCliException(ErrorCodes.ArtifactInvalid, "PIX reported success but wrote no capture.", null, data);
            var written = CaptureFile.Identify(target);
            Dictionary<long, long> outFacts;
            using (var db = TimingDatabase.Open(written, context.AdmittedInstall)) outFacts = db.Facts();
            bool replaced = File.Exists(outPath);
            File.Move(target, outPath, overwrite);
            input.VerifyUnchanged();
            JsonObject Facts(Dictionary<long, long> f) => new()
            {
                ["captureStartTime"] = f.TryGetValue(1, out long a) ? a : null,
                ["captureFirstReliableTime"] = f.TryGetValue(2, out long b) ? b : null,
                ["captureLastEventTime"] = f.TryGetValue(3, out long c) ? c : null,
                ["captureStopTime"] = f.TryGetValue(24, out long d) ? d : null,
                ["targetProcessId"] = f.TryGetValue(4, out long p) ? p : null,
            };
            return new JsonObject
            {
                ["input"] = input.ToKey(),
                ["output"] = CaptureFile.Identify(outPath).ToKey(),
                ["replacedExisting"] = replaced,
                ["requestedRange"] = new JsonObject { ["beginNs"] = begin, ["endNs"] = end, ["durationNs"] = end - begin },
                ["inputFacts"] = Facts(inFacts),
                ["outputFacts"] = Facts(outFacts),
                ["pixProgress"] = data["progress"]?.DeepClone(),
                ["pixElapsedMs"] = data["elapsedMs"]?.DeepClone(),
                ["note"] = "PIX writes the extracted capture itself (P3SExtractCaptureEx); timestamps keep the input's timebase. Read --out with the timing.* atoms. " +
                           "outputFacts are the new capture's CaptureFacts as PIX wrote them.",
            };
        }
        finally
        {
            if (copy != null) PixtoolAtoms.TryDelete(copy);
            if (target != null && File.Exists(target)) PixtoolAtoms.TryDelete(target);
        }
    }
}
