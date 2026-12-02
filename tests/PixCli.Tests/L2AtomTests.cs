using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>G2.7 / G2.8 / G1.4 / G1.5 (L2) against the fixture oracle (main.cpp). Skipped without capture or hosts.</summary>
public class L2AtomFixtureTests
{
    private static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        var root = JsonNode.Parse(text)!;
        Assert.Equal("pix-l2", root["provenance"]!["source"]!.GetValue<string>());
        return root["data"]!;
    }

    private static string[] Gids(JsonNode usages) =>
        usages["items"]!.AsArray().Select(u => $"{u!["globalId"]}:{u["event"]?["name"]}").ToArray();

    [Fact]
    public void ShaderReferencesMatchFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("gpu.shader-references", "--capture", capture, "--workspace", ws);
        Assert.Equal(3, d["shaderTotal"]!.GetValue<int>());
        // Shader ids are the PIX API's (gpu.state): VS 5 and PS 6 at the draw, CS 7 at the dispatch.
        var rows = d["shaders"]!["items"]!.AsArray()
            .Select(s => $"{s!["shaderId"]}|{s["stage"]}|{string.Join(",", Gids(s["usages"]!))}").ToArray();
        Assert.Equal(new[] { "5|VS|6:DrawInstanced", "6|PS|6:DrawInstanced", "7|CS|2:Dispatch" }, rows);

        var atDraw = Data("gpu.shader-references", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal(2, atDraw["shaders"]!["total"]!.GetValue<int>());
    }

    [Fact]
    public void PsoUsageMatchesFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("gpu.pso-usage", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal("FixtureTrianglePSO", d["resolvedFrom"]!["psoName"]!.GetValue<string>());
        var pso = Assert.Single(d["psos"]!.AsArray())!;
        Assert.StartsWith("verified", pso["identity"]!.GetValue<string>());
        Assert.Equal(new[] { "6:DrawInstanced" }, Gids(pso["usages"]!));

        // Ids as given: compute PSO 12 is used by the dispatch; root signature 11 is not a PSO and comes back empty, unverified.
        var raw = Data("gpu.pso-usage", "--capture", capture, "--workspace", ws, "--pso-api-object-id", "12,11");
        var byId = raw["psos"]!.AsArray().ToDictionary(p => p!["psoApiObjectId"]!.GetValue<ulong>());
        Assert.Equal(new[] { "2:Dispatch" }, Gids(byId[12]!["usages"]!));
        Assert.Equal(0, byId[11]!["usages"]!["total"]!.GetValue<int>());
        Assert.StartsWith("unverified", byId[11]!["identity"]!.GetValue<string>());
    }

    [Fact]
    public void WarningsMatchFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var stat = Data("gpu.warnings", "--capture", capture, "--workspace", ws, "--group", "static-analysis");
        var clear = stat["warnings"]!["items"]!.AsArray().Single(w => w!["idName"]!.GetValue<string>() == "PIX_TITLE_WARNING_ID_INEFFICIENT_CLEAR_COLORS")!;
        // The fixture clears its render target to (0.1, 0.2, 0.3, 1): ClearRenderTargetView, Global ID 4.
        var target = clear["instances"]!.AsArray().Single()!["cells"]!.AsArray().Single()!["target"]!;
        Assert.Equal(4, target["globalId"]!.GetValue<int>());
        Assert.Equal("ClearRenderTargetView", target["event"]!["name"]!.GetValue<string>());

        var analysis = Data("gpu.warnings", "--capture", capture, "--workspace", ws, "--group", "warnings-analysis");
        var split = analysis["warnings"]!["items"]!.AsArray().Single(w => w!["idName"]!.GetValue<string>() == "PIX_TITLE_WARNING_ID_TRANSITION_SPLIT_BARRIER_RECOMMENDATIONS")!;
        var cells = split["instances"]!.AsArray().Single()!["cells"]!.AsArray();
        Assert.Equal(7, cells[0]!["target"]!["globalId"]!.GetValue<int>());      // ResourceBarrier RT -> COPY_SOURCE
        Assert.Equal(6, cells[1]!["target"]!["apiObjectId"]!.GetValue<int>());   // FixtureOffscreenRT

        // The fixture is debug-layer clean.
        var sdk = Data("gpu.warnings", "--capture", capture, "--workspace", ws, "--group", "sdk-layers");
        Assert.Equal(0, sdk["warningTotal"]!.GetValue<int>());
    }

    [Fact]
    public void DriverReportedIsAnswerOrExplicitUnsupported()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // Observed on an RTX 5080: E_NOTIMPL. Another adapter may implement it; either way the state is explicit.
        var (text, exit) = PixRun.Run(new[] { "gpu.warnings", "--capture", capture, "--workspace", ws, "--group", "driver-reported" });
        if (exit == Program.ExitOk) return;
        Assert.Equal(ErrorCodes.FeatureUnsupportedByAdapter, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void MeshMatchesFixtureTriangle()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("gpu.mesh", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");
        var input = d["input"]!;
        Assert.Equal("TRILIST", input["topology"]!.GetValue<string>());
        Assert.Equal(3, input["vertexCount"]!.GetValue<int>());
        Assert.Equal(20, input["vertexBuffers"]![0]!["stride"]!.GetValue<int>());
        Assert.Equal("DXGI_FORMAT_R32G32B32_FLOAT", input["position"]!["format"]!.GetValue<string>());
        // main.cpp vertices; the VS passes position through (offset 0) and writes w = 1.
        static string Row(JsonNode a) => string.Join(",", a.AsArray().Select(v => v!.ToString()));
        Assert.Equal(new[] { "-0.5,-0.5,0.5", "0,0.5,0.5", "0.5,-0.5,0.5" }, input["positions"]!["items"]!.AsArray().Select(p => Row(p!)).ToArray());
        var vs = d["vsOutput"]!["outputs"]![0]!["vertices"]!["items"]!.AsArray();
        Assert.Equal(new[] { "-0.5,-0.5,0.5,1", "0,0.5,0.5,1", "0.5,-0.5,0.5,1" }, vs.Select(v => Row(v!["SV_Position"]!)).ToArray());
        Assert.Equal(new[] { "0,1", "0.5,0", "1,1" }, vs.Select(v => Row(v!["TEXCOORD"]!)).ToArray());
    }

    [Fact]
    public void NameMismatchIsRefusedBeforeReplay()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "gpu.shader-output", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "Dispatch" });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.EventNameMismatch, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
