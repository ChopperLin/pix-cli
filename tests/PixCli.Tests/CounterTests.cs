using System.Text.Json.Nodes;
using PixCli.Host;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>G0.2 against the fixture: PIX API counter catalog vs pixtool list-counters and the D3D12 pipeline statistics.</summary>
public class CounterCatalogFixtureTests
{
    private static readonly string[] TimingColumns =
        { "EOP Start Time (ns)", "EOP to EOP Duration (ns)", "Execution Start Time (ns)", "TOP to EOP Duration (ns)" };

    [Fact]
    public void CatalogEqualsPixtoolAndPipelineStatistics()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        if (capture == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "gpu.counters", "--capture", capture, "--workspace", ws, "--limit", "500", "--descriptions", "false" });
        Assert.True(exit == Program.ExitOk, text);
        var data = JsonNode.Parse(text)!["data"]!;
        int total = data["counterTotal"]!.GetValue<int>();
        Assert.True(total > 0);

        // All counter names, paged through.
        var names = new List<string>();
        var ids = new List<uint>();
        for (string? cursor = "0"; cursor != null;)
        {
            var (pageText, _) = PixRun.Run(new[] { "gpu.counters", "--capture", capture, "--workspace", ws, "--limit", "500", "--descriptions", "false", "--cursor", cursor });
            var page = JsonNode.Parse(pageText)!["data"]!["counters"]!;
            foreach (var c in page["items"]!.AsArray())
            {
                names.Add(c!["name"]!.GetValue<string>());
                ids.Add(c["id"]!.GetValue<uint>());
            }
            cursor = page["nextCursor"]?.GetValue<string>();
        }
        Assert.Equal(total, names.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());

        // Oracle 1: pixtool list-counters on a run-local copy = API names plus the four timing columns.
        var install = PixLocator.ResolveAdmitted(null);
        string runDir = Directory.CreateTempSubdirectory("pix-cli-lc-").FullName;
        string copy = Path.Combine(runDir, "capture.wpix");
        File.Copy(capture, copy);
        var inv = new PixtoolRunner(install, runDir).Run("list-counters",
            new PixtoolCommandLine().Command("open-capture").Positional(copy).Command("list-counters"), TimeSpan.FromMinutes(5));
        Assert.Equal(0, inv.Process.ExitCode);
        var pixtool = File.ReadAllLines(inv.Process.StdoutPath).Where(l => l.Length > 0 && !l.StartsWith("  ", StringComparison.Ordinal)).ToList();
        Assert.Equal(names, pixtool.Where(n => !TimingColumns.Contains(n)).ToList());
        Assert.All(TimingColumns, t => Assert.Contains(t, pixtool));

        // Oracle 2: D3D's pipeline statistics group holds the 11 D3D12_QUERY_DATA_PIPELINE_STATISTICS fields.
        var group = data["groups"]!.AsArray().Single(g => g!["name"]!.GetValue<string>() == "D3D: Pipeline Statistics")!;
        var (gText, _) = PixRun.Run(new[] { "gpu.counters", "--capture", capture, "--workspace", ws, "--group-id", group["id"]!.ToString(), "--descriptions", "false" });
        var stats = JsonNode.Parse(gText)!["data"]!["counters"]!["items"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(new[]
        {
            "CS Invocations", "Clipper Primitives In", "Clipper Primitives Out", "DS Invocations", "GS Invocations", "GS Primitives",
            "HS Invocations", "IA Primitives", "IA Vertices", "PS Invocations", "VS Invocations",
        }, stats);
    }
}
