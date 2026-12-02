using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

internal static class TargetExports
{
    internal static void ValidateTarget(string target)
    {
        if (target != "depth" && !(target.Length == 4 && target.StartsWith("rtv", StringComparison.Ordinal) && target[3] is >= '0' and <= '7'))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Expected rtv0..rtv7 or depth, got '{target}'.");
    }

    internal static (uint Gid, string Slot)[] ParseTargets(string? raw)
    {
        var inputs = (raw ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (inputs.Length > 16) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "At most 16 images per request.");
        return inputs.Select(pair =>
        {
            var parts = pair.Split(':');
            if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint gid))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Expected globalId:target, got '{pair}'.");
            ValidateTarget(parts[1]);
            return (Gid: gid, Slot: parts[1]);
        }).ToArray();
    }

    internal static void Append(PixtoolCommandLine cmd, string path, uint gid, string target)
    {
        cmd.Command("save-resource").Positional(path).Option("global-id", gid.ToString(CultureInfo.InvariantCulture));
        if (target == "depth") cmd.Flag("depth");
        else cmd.Option("rtv", target[3..]);
    }

    internal static JsonObject Image(JsonObject ev, string target, string png) => new()
    {
        ["event"] = ev.DeepClone(), ["target"] = target, ["artifact"] = PngInfo.Validate(png),
        ["displayMapping"] = target == "depth" ? "pixtool depth visualization" : "pixtool render target PNG",
        ["note"] = target == "depth" ? "Depth PNG is PIX's visual representation, not raw depth values." : null,
    };
}

internal sealed class GpuExportTargetsOperation : IOperation
{
    public OperationSpec Spec { get; } = new("gpu.export-targets",
        "Export up to 16 event targets in request order. One cross-queue identity check and a shared pixtool command chain. Per-image status, PNG metadata and invocation timings.",
        "wrapper", "writesLocalArtifacts", "pixtool", new[] { GpuPixtool.Capture,
        new ParameterSpec("targets", "list", true, "Comma-separated Global ID and slot pairs, e.g. 6:depth,6:rtv0."), GpuPixtool.Timeout }, new[] { "G3.2" });

    public JsonNode Execute(OperationContext context)
    {
        PixtoolAtoms.Label(context, "writesLocalArtifacts");
        var targets = TargetExports.ParseTargets(context.Args.Get("targets"));

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        GpuL2.LabelEventSource(context);
        var index = GpuL2.GlobalIdIndex(context, run);
        var rows = new JsonArray();
        var pending = new List<int>();
        for (int i = 0; i < targets.Length; i++)
        {
            var row = new JsonObject { ["index"] = i, ["globalId"] = targets[i].Gid, ["target"] = targets[i].Slot };
            rows.Add(row);
            try
            {
                row["event"] = GlobalIdTarget.Resolve(index, targets[i].Gid);
                pending.Add(i);
            }
            catch (PixCliException ex) { Fail(row, ex); }
        }

        var runs = new JsonArray();
        var chainErrors = new JsonArray();
        var timer = Stopwatch.StartNew();
        string Png(int i) => run.Artifact($"image-{i}-gid{targets[i].Gid}-{targets[i].Slot}.png");
        while (pending.Count > 0)
        {
            var remaining = run.Timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                var exhausted = new PixCliException(ErrorCodes.PixtoolTimeout, $"Export target batch exhausted its {run.Timeout.TotalSeconds:0}s time budget.");
                foreach (int i in pending) Fail(rows[i]!.AsObject(), exhausted);
                pending.Clear();
                break;
            }
            var cmd = run.OpenCapture();
            foreach (int i in pending) TargetExports.Append(cmd, Png(i), targets[i].Gid, targets[i].Slot);
            PixCliException? failure = null;
            try { runs.Add(run.Runner.RunChecked($"targets-{runs.Count}", cmd, remaining).ToJson()); }
            catch (PixCliException ex)
            {
                failure = ex;
                runs.Add(ex.Details?["invocation"]?.DeepClone());
                chainErrors.Add(new JsonObject { ["invocationIndex"] = runs.Count - 1, ["code"] = ex.Code, ["message"] = ex.Message,
                    ["details"] = ex.Details?.DeepClone(), ["recovery"] = ex.Recovery?.DeepClone() });
            }

            int consumed = 0;
            bool stopped = false;
            foreach (int i in pending)
            {
                var row = rows[i]!.AsObject();
                row["invocationIndex"] = runs.Count - 1;
                consumed++;
                if (stopped)
                {
                    Fail(row, new PixCliException(ErrorCodes.BatchNotRun, "The pixtool chain stopped at an earlier command."));
                    continue;
                }
                if (failure != null && !File.Exists(Png(i)))
                {
                    Fail(row, failure);
                    if (failure.Code == ErrorCodes.TargetUnavailable) break;
                    stopped = true;
                    continue;
                }
                try
                {
                    var img = TargetExports.Image(row["event"]!.AsObject(), targets[i].Slot, Png(i));
                    row["artifact"] = img["artifact"]!.DeepClone();
                    row["displayMapping"] = img["displayMapping"]!.DeepClone();
                    if (img["note"] != null) row["note"] = img["note"]!.DeepClone();
                    row["ok"] = true;
                }
                catch (PixCliException ex) { Fail(row, failure ?? ex); }
            }
            pending.RemoveRange(0, consumed);
        }
        int succeeded = rows.Count(r => r!["ok"]!.GetValue<bool>());
        return new JsonObject { ["images"] = rows, ["total"] = rows.Count, ["succeeded"] = succeeded, ["chainErrors"] = chainErrors,
            ["status"] = succeeded == rows.Count ? "complete" : succeeded == 0 ? "failed" : "partial",
            ["pixtoolOpenCount"] = runs.Count, ["replayCount"] = null, ["invocations"] = runs,
            ["timingNote"] = "elapsedMs includes open, replay and export. PIX does not report separate durations for each image." };
    }

    private static void Fail(JsonObject row, PixCliException ex)
    {
        row["ok"] = false;
        row["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details?.DeepClone() };
    }
}
