using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// U1: how a render target is stored relative to the screen, measured instead of guessed. The texture
/// (a replay read as gpu.resource, or a saved texture artifact) and the capture's screenshot (PIX API
/// primary plane, no replay) are both reduced to luminance, box-averaged onto the same coarse grid, and
/// compared in four orientations (identity, flip_y, flip_x, rotate_180) by Spearman rank correlation
/// (insensitive to tone mapping and exposure) and Pearson correlation of log(1 + luminance). The result
/// lists every score, the best orientation and its margin; it names the --origin value that applies.
/// A comparison is only evidence when the texture shows the same scene as the screenshot (a colour
/// target of the presented frame); a low best score or a small margin is reported as inconclusive.
/// </summary>
internal sealed class GpuOrientationOperation : IOperation
{
    private static readonly string[] Orientations = { "identity", "flip_y", "flip_x", "rotate_180" };

    public OperationSpec Spec { get; } = new(
        "gpu.orientation",
        "Measure how a render target is stored relative to the screen: the texture (replay read or saved artifact) and the capture screenshot (PIX API, no replay) reduced to luminance on a common grid and compared in four orientations (identity, flip_y, flip_x, rotate_180) by Spearman and log-Pearson correlation; reports every score, the best orientation with its margin, and the matching --origin value. Inconclusive when scores are low or close.",
        "wrapper", "launchesProcesses", "pix-api | artifact",
        TextureInputs.Scope("", "Texture").Concat(new[]
        {
            TextureInputs.InterpretAs,
            new ParameterSpec("grid", "int", false, "Columns of the comparison grid (rows follow the screenshot's aspect), 8..256.", "64"),
            new ParameterSpec("min-score", "string", false, "Best Spearman score below this is inconclusive.", "0.5"),
            new ParameterSpec("min-margin", "string", false, "Best minus second-best Spearman score below this is inconclusive.", "0.1"),
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState,
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        }).ToArray(),
        new[] { "G0.9", "G3.12" });

    public JsonNode Execute(OperationContext context)
    {
        int gridW = context.GetInt("grid", 64, 8, 256);
        double minScore = TextureInputs.Double(context, "min-score") ?? 0.5, minMargin = TextureInputs.Double(context, "min-margin") ?? 0.1;

        var input = TextureInputs.Load(context, Spec.Name, "");
        TextureInputs.Label(context, input);
        var (img, decode) = input.Decode(context.Args.Get("interpret-as"), normalize: true);

        // The screenshot of the texture's own capture: from --capture, else the artifact sidecar's capture (hash re-checked).
        string capturePath = context.Args.Get("capture") ?? input.Source["capture"]?["path"]?.GetValue<string>()
            ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "The texture artifact names no capture; pass --capture for its screenshot.");
        TextureImage shot;
        JsonObject shotInfo;
        using (var run = GpuPixtool.Prepare(context, Spec.Name, capturePath, "captureScreenshot"))
        {
            if (input.Source["capture"]?["sha256"]?.GetValue<string>() is { } texSha && texSha != run.Capture.Sha256)
                throw new PixCliException(ErrorCodes.ArtifactInvalid, "The texture artifact comes from a different capture than the screenshot's (SHA-256 differ).");
            string bin = run.Artifact("screenshot.primary.bin");
            var data = GpuApi.Request(context, run, "screenshot", new JsonObject { ["op"] = "gpu.screenshot", ["outPath"] = Path.GetFullPath(bin) });
            if (data["state"]?.GetValue<string>() != "present")
                throw new PixCliException(ErrorCodes.StateUnavailable, "The capture has no screenshot (PIX API GetCapturedScreenshot).", null,
                    new JsonObject { ["hresult"] = data["hresult"]?.DeepClone(), ["message"] = data["message"]?.DeepClone() });
            string format = data["format"]!.GetValue<string>();
            int w = data["width"]!.GetValue<int>(), h = data["height"]!.GetValue<int>(), pitch = data["rowPitchBytes"]!.GetValue<int>();
            try { shot = TextureImage.Decode(File.ReadAllBytes(bin), format, w, h, pitch, normalize: true); }
            catch (TextureDecodeException ex)
            {
                throw new PixCliException(ErrorCodes.ResourceFormatUnsupported, $"The screenshot's format {format} does not decode: {ex.Message}");
            }
            shotInfo = new JsonObject { ["source"] = "pix-api GetCapturedScreenshot (primary plane, no replay)", ["width"] = w, ["height"] = h, ["format"] = format, ["artifact"] = bin };
        }

        int gridH = Math.Max(4, (int)Math.Round(gridW * (double)shot.Height / shot.Width));
        var a = Grid(Luma(img), img.Width, img.Height, gridW, gridH);
        var b = Grid(Luma(shot), shot.Width, shot.Height, gridW, gridH);
        double aspectT = (double)img.Width / img.Height, aspectS = (double)shot.Width / shot.Height;

        var scores = new JsonArray();
        var ranked = new List<(string Name, double Spearman)>();
        foreach (var o in Orientations)
        {
            var t = Transform(a, gridW, gridH, o);
            var (sp, pe, n) = Correlate(t, b);
            scores.Add(new JsonObject { ["orientation"] = o, ["spearman"] = Num(sp), ["pearsonLog"] = Num(pe), ["cells"] = n });
            ranked.Add((o, double.IsFinite(sp) ? sp : double.NegativeInfinity));
        }
        var order = ranked.OrderByDescending(r => r.Spearman).ToList();
        double margin = order[0].Spearman - order[1].Spearman;
        bool conclusive = double.IsFinite(order[0].Spearman) && order[0].Spearman >= minScore && margin >= minMargin;
        string best = order[0].Name;
        return new JsonObject
        {
            ["texture"] = input.Source,
            ["decode"] = decode,
            ["screenshot"] = shotInfo,
            ["grid"] = new JsonObject { ["columns"] = gridW, ["rows"] = gridH, ["reduction"] = "luminance 0.2126 r + 0.7152 g + 0.0722 b (one channel: that channel), box average of finite values per cell" },
            ["aspect"] = new JsonObject { ["texture"] = Num(aspectT), ["screenshot"] = Num(aspectS), ["matches"] = Math.Abs(aspectT - aspectS) / aspectS < 0.01 },
            ["scores"] = scores,
            ["verdict"] = new JsonObject
            {
                ["state"] = conclusive ? "measured" : "inconclusive",
                ["best"] = conclusive ? best : null,
                ["bestScored"] = best,
                ["bestSpearman"] = Num(order[0].Spearman),
                ["margin"] = Num(margin),
                ["thresholds"] = new JsonObject { ["minScore"] = minScore, ["minMargin"] = minMargin },
                ["originOption"] = !conclusive ? null : best switch
                {
                    "identity" => "texture",
                    "flip_y" => "screen",
                    _ => "none: --origin converts only a vertical flip; convert by hand",
                },
                ["meaning"] = !conclusive ? "No orientation stands out; the texture may not show the presented image (other content, other resolution of the scene, or a nearly symmetric image)."
                    : best switch
                    {
                        "identity" => "Texture rows run like screen rows: texture coordinates are screen coordinates (scaled by the size ratio).",
                        "flip_y" => "The texture is stored bottom-up relative to the screen: texture row = H - 1 - screen row.",
                        "flip_x" => "The texture is mirrored horizontally relative to the screen: texture column = W - 1 - screen column.",
                        _ => "The texture is rotated 180 degrees relative to the screen.",
                    },
            },
            ["note"] = "Orientation is a property of how the game renders this target, measured here for this texture only; it is not assumed for other targets. "
                + "Scores compare the texture with the capture's screenshot (the presented image), so a target that does not show the presented scene gives no evidence.",
        };
    }

    private static JsonNode? Num(double v) => double.IsFinite(v) ? JsonValue.Create(Math.Round(v, 4)) : null;

    /// <summary>Per-texel luminance (NaN where a channel is not finite).</summary>
    internal static double[] Luma(TextureImage img)
    {
        var colour = new[] { "r", "g", "b" }.Select(img.ChannelIndex).ToArray();
        bool rgb = colour.All(c => c >= 0);
        int n = img.ChannelCount;
        var l = new double[(long)img.Width * img.Height];
        for (long i = 0; i < l.LongLength; i++)
        {
            long o = i * n;
            l[i] = rgb ? 0.2126 * img.Values[o + colour[0]] + 0.7152 * img.Values[o + colour[1]] + 0.0722 * img.Values[o + colour[2]] : img.Values[o];
        }
        return l;
    }

    /// <summary>Box average of finite values onto gw x gh cells (row-major); NaN for a cell with none.</summary>
    internal static double[] Grid(double[] values, int w, int h, int gw, int gh)
    {
        var sum = new double[gw * gh];
        var count = new int[gw * gh];
        for (int y = 0; y < h; y++)
        {
            int gy = (int)((long)y * gh / h);
            for (int x = 0; x < w; x++)
            {
                double v = values[(long)y * w + x];
                if (!double.IsFinite(v)) continue;
                int c = gy * gw + (int)((long)x * gw / w);
                sum[c] += v;
                count[c]++;
            }
        }
        var g = new double[gw * gh];
        for (int i = 0; i < g.Length; i++) g[i] = count[i] > 0 ? sum[i] / count[i] : double.NaN;
        return g;
    }

    internal static double[] Transform(double[] g, int gw, int gh, string orientation)
    {
        var t = new double[g.Length];
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
            {
                int sx = orientation is "flip_x" or "rotate_180" ? gw - 1 - x : x;
                int sy = orientation is "flip_y" or "rotate_180" ? gh - 1 - y : y;
                t[y * gw + x] = g[sy * gw + sx];
            }
        return t;
    }

    /// <summary>Spearman (average ranks for ties) and Pearson of log(1 + max(v, 0)) over cells finite in both.</summary>
    internal static (double Spearman, double PearsonLog, int Cells) Correlate(double[] a, double[] b)
    {
        var idx = Enumerable.Range(0, a.Length).Where(i => double.IsFinite(a[i]) && double.IsFinite(b[i])).ToArray();
        if (idx.Length < 3) return (double.NaN, double.NaN, idx.Length);
        var xa = idx.Select(i => a[i]).ToArray();
        var xb = idx.Select(i => b[i]).ToArray();
        double sp = Pearson(Ranks(xa), Ranks(xb));
        double pe = Pearson(xa.Select(v => Math.Log(1 + Math.Max(v, 0))).ToArray(), xb.Select(v => Math.Log(1 + Math.Max(v, 0))).ToArray());
        return (sp, pe, idx.Length);
    }

    internal static double[] Ranks(double[] v)
    {
        var order = Enumerable.Range(0, v.Length).OrderBy(i => v[i]).ToArray();
        var r = new double[v.Length];
        for (int i = 0; i < order.Length;)
        {
            int j = i;
            while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
            double avg = (i + j) / 2.0;
            for (int k = i; k <= j; k++) r[order[k]] = avg;
            i = j + 1;
        }
        return r;
    }

    internal static double Pearson(double[] x, double[] y)
    {
        double mx = x.Average(), my = y.Average(), sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double dx = x[i] - mx, dy = y[i] - my;
            sxy += dx * dy;
            sxx += dx * dx;
            syy += dy * dy;
        }
        return sxx == 0 || syy == 0 ? double.NaN : sxy / Math.Sqrt(sxx * syy);
    }
}
