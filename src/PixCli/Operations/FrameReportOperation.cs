using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Cli;
using PixCli.Contracts;

namespace PixCli.Operations;

internal sealed class GpuFrameReportOperation : IOperation
{
    public OperationSpec Spec { get; } = new("gpu.frame-report",
        "Bundle a queue overview, selected target images and optional resource evidence into a portable directory with Markdown and versioned JSON.",
        "wrapper", "writesLocalArtifacts", "pix-api + pixtool", new[] { GpuPixtool.Capture,
            new ParameterSpec("targets", "list", true, "Global ID and target pairs as for gpu.export-targets."),
            new ParameterSpec("resource-id", "int", false, "Include one resource's paged static edges."),
            new ParameterSpec("from-global-id", "int", false, "First Global ID for resource edges."),
            new ParameterSpec("to-global-id", "int", false, "Last Global ID for resource edges."), GpuPixtool.Timeout }, new[] { "G0.8", "G1.1", "G3.2", "G3.5" });

    public JsonNode Execute(OperationContext context)
    {
        context.Provenance["sourceSupport"] = GpuApi.SourceSupport + " + " + PixtoolAtoms.SourceSupport;
        context.Provenance["effects"] = "writesLocalArtifacts";
        var bounds = GpuFrameOutlineOperation.Bounds(context);
        var resourceId = GpuShaderReferencesOperation.Optional(context, "resource-id");
        if (resourceId == null && (bounds.From != null || bounds.To != null))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "Resource edge bounds require --resource-id.");
        TargetExports.ParseTargets(context.Args.Get("targets"));
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var overallTimer = Stopwatch.StartNew();
        var receipts = new JsonArray();
        JsonObject Collect(IOperation op, params (string Key, string? Value)[] options)
        {
            var remaining = run.Timeout - overallTimer.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new PixCliException(ErrorCodes.PixtoolTimeout, $"Frame report exhausted its {run.Timeout.TotalSeconds:0}s time budget before {op.Spec.Name}.");
            int seconds = Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 5, 3600);
            var args = new Dictionary<string, string> { ["capture"] = run.Capture.Path, ["workspace"] = context.Workspace.Root,
                ["pix-dir"] = run.Install.InstallDir, ["timeout-seconds"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            foreach (var (key, value) in options) if (value != null) args[key] = value;
            var child = new OperationContext { Args = new ParsedArgs { Operation = op.Spec.Name, Options = args } };
            child.Provenance["source"] = op.Spec.SourceTier;
            var timer = Stopwatch.StartNew();
            var data = op.Execute(child)!.AsObject();
            if (child.Provenance["capture"]?["sha256"]?.GetValue<string>() != run.Capture.Sha256
                || child.Provenance["pix"]?["buildTag"]?.GetValue<string>() != run.Install.Admission!.BuildTag)
                throw new PixCliException(ErrorCodes.ArtifactInvalid, "Capture or build changed while collecting report evidence.");
            receipts.Add(new JsonObject { ["operation"] = op.Spec.Name, ["elapsedMs"] = timer.ElapsedMilliseconds,
                ["provenance"] = child.Provenance.DeepClone(), ["warnings"] = child.Warnings.DeepClone() });
            foreach (var warning in child.Warnings) context.Warnings.Add(warning?.DeepClone());
            return data;
        }

        var overview = Collect(new GpuFrameOverviewOperation(), ("limit", Page.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var exports = Collect(new GpuExportTargetsOperation(), ("targets", context.Args.Get("targets")));
        string bundle = run.Artifact("report");
        Directory.CreateDirectory(bundle);
        var report = new StringBuilder("# GPU frame report").AppendLine().AppendLine();
        report.AppendLine($"Capture SHA-256 `{run.Capture.Sha256}` ({run.Capture.Bytes} bytes), PIX `{run.Install.Admission!.BuildTag}`.").AppendLine();
        report.AppendLine("## Queues").AppendLine().AppendLine("| ID | Type | Events | Work items | Indirect shader children |")
            .AppendLine("|---:|---|---:|---:|---:|");
        foreach (var q in overview["queues"]!.AsArray())
            report.AppendLine($"| {q!["id"]} | {q["type"]} | {q["eventCount"]} | {q["workItems"]} | {q["indirectShaderChildren"]} |");
        if (overview["truncated"]!.GetValue<bool>()) report.AppendLine($"Additional queues start at cursor {overview["nextCursor"]}.");
        report.AppendLine().AppendLine("## Target images").AppendLine();
        foreach (var row in exports["images"]!.AsArray())
        {
            string label = $"Queue {row!["event"]?["queueId"]}, Global ID {row["globalId"]}, {row["target"]}";
            if (row["ok"]!.GetValue<bool>())
            {
                var artifact = row["artifact"]!;
                string image = $"image-{row["index"]}.png";
                string path = Path.Combine(bundle, image);
                File.Copy(artifact["path"]!.GetValue<string>(), path);
                var copy = PngInfo.Validate(path);
                foreach (string key in new[] { "sha256", "width", "height", "bitDepth" })
                    if (!JsonNode.DeepEquals(copy[key], artifact[key])) throw new PixCliException(ErrorCodes.ArtifactInvalid, $"Copied image disagrees on {key}.");
                artifact["path"] = image;
                report.AppendLine($"**{label}** · {artifact["width"]} × {artifact["height"]}, {artifact["bitDepth"]} bits per channel")
                    .AppendLine().AppendLine($"![{label}]({image})").AppendLine();
            }
            else report.AppendLine($"Global ID {row["globalId"]}, {row["target"]} · `{row["error"]!["code"]}`").AppendLine();
        }
        JsonNode? screenshot = null;
        if (exports["status"]!.GetValue<string>() != "complete")
        {
            // Preserve the original captured frame as an independent reference when a replay output is missing.
            try
            {
                var stored = Collect(new GpuScreenshotOperation())["artifact"]!;
                string destination = Path.Combine(bundle, "capture-time.png");
                File.Copy(stored["path"]!.GetValue<string>(), destination);
                var copy = PngInfo.Validate(destination);
                if (!JsonNode.DeepEquals(stored["sha256"], copy["sha256"]))
                    throw new PixCliException(ErrorCodes.ArtifactInvalid, "Capture-time image changed during copy.");
                copy["path"] = "capture-time.png";
                screenshot = copy;
                report.AppendLine("## Capture-time reference").AppendLine().AppendLine("![Screenshot stored in the capture](capture-time.png)").AppendLine();
            }
            catch (PixCliException ex) { screenshot = new JsonObject { ["error"] = ex.Code, ["message"] = ex.Message }; }
        }
        JsonObject? edges = null;
        if (resourceId != null)
        {
            edges = Collect(new GpuResourceHistoryOperation(edges: true), ("api-object-id", context.Args.Get("resource-id")),
                ("from-global-id", context.Args.Get("from-global-id")), ("to-global-id", context.Args.Get("to-global-id")), ("limit", Page.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            report.AppendLine("## Resource evidence").AppendLine().AppendLine($"Resource {resourceId}, {edges["total"]} edges. The evidence file includes {edges["returned"]} rows.").AppendLine();
            foreach (var edge in edges["edges"]!.AsArray().Take(16))
                report.AppendLine($"- Queue {edge!["queueId"]}, Global ID {edge["globalId"]} · {edge["evidence"]} · {edge["role"]}");
            report.AppendLine();
        }
        report.AppendLine("## Unverified").AppendLine().AppendLine("Dynamic shader accesses and branch execution were not collected. Static binding counts describe the views PIX returned.");
        var evidence = new JsonObject { ["schema"] = "pix-cli/frame-report/1", ["capture"] = run.Capture.ToKey(),
            ["pixBuild"] = run.Install.Admission.BuildTag, ["overview"] = overview, ["exports"] = exports,
            ["resourceEdges"] = edges, ["captureTimeReference"] = screenshot, ["receipts"] = receipts };
        File.WriteAllText(Path.Combine(bundle, "evidence.json"), evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(bundle, "report.md"), report.ToString());
        return new JsonObject { ["directory"] = bundle, ["report"] = "report.md", ["evidence"] = "evidence.json",
            ["status"] = exports["status"]!.DeepClone(), ["imagesRequested"] = exports["total"]!.DeepClone(), ["imagesWritten"] = exports["succeeded"]!.DeepClone() };
    }
}
