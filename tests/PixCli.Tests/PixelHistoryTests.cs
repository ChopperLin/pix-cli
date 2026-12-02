using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>G3.7 (L2) against the fixture oracle (main.cpp). Skipped when the capture or the L2 host is absent.</summary>
public class PixelHistoryFixtureTests
{
    private static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static (JsonNode Root, int Exit) Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    [Fact]
    public void OffscreenTargetHistoryMatchesFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (root, exit) = Run("gpu.pixel-history", "--capture", capture, "--workspace", ws,
            "--resource-name", "FixtureOffscreenRT", "--pixel", "128,128;5,5;256,0");
        Assert.True(exit == Program.ExitOk, root.ToJsonString());
        Assert.Equal("pix-l2", root["provenance"]!["source"]!.GetValue<string>());
        var data = root["data"]!;
        Assert.True(data["engineIdEquivalence"]!["allSame"]!.GetValue<bool>());
        var pixels = data["pixels"]!.AsArray();

        static string Row(JsonNode r) => $"{r["modType"]}|{r["globalId"]}|{r["event"]?["name"]}|{r["stage"]}|{string.Join(",", r["after"]!["value"]!.AsArray().Select(v => v!.ToString()))}";

        // Inside the triangle: initial content, ClearRenderTargetView (GID 4) to the clear colour,
        // DrawInstanced (GID 6) to checker x tint (orange here). Clear colour 0.1 rounds to 25 (README: +-1).
        var inside = pixels[0]!;
        Assert.Equal("full", inside["status"]!.GetValue<string>());
        Assert.Equal(new[]
        {
            "recreation|||NONE|255,127,64,255",
            "clear|4|ClearRenderTargetView|OM|25,51,76,255",
            "draw|6|DrawInstanced|OM|255,127,64,255",
        }, inside["records"]!.AsArray().Select(r => Row(r!)).ToArray());

        // Outside the triangle: only the clear.
        Assert.Equal(new[] { "recreation|||NONE|25,51,76,255", "clear|4|ClearRenderTargetView|OM|25,51,76,255" },
            pixels[1]!["records"]!.AsArray().Select(r => Row(r!)).ToArray());

        Assert.Equal("pixel.out_of_range", pixels[2]!["error"]!.GetValue<string>());
    }

    [Fact]
    public void BufferIsRefusedExplicitly()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (root, exit) = Run("gpu.pixel-history", "--capture", capture, "--workspace", ws, "--resource-name", "FixtureComputeOut", "--pixel", "0,0");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.ResourceNotTexture, root["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void UnsupportedAnalysisFlagIsAUsageError()
    {
        var (root, exit) = Run("gpu.pixel-history", "--capture", "nope.wpix", "--api-object-id", "6", "--pixel", "0,0", "--analysis-flags", "debug-layer");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, root["error"]!["code"]!.GetValue<string>());
    }
}
