using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>gpu.shader (G2.6) against the deterministic fixture. Skipped when the capture or the API host is absent.</summary>
public class ShaderFixtureOracleTests
{
    private static string? RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PixCli.slnx")))
            {
                string p = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
                return File.Exists(p) ? p : null;
            }
        }
        return null;
    }

    /// <summary>Worktree checkouts have no .local/; fall back to the main checkout's fixtures.</summary>
    private static string? Capture()
    {
        string? p = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return p != null && ApiHostRunner.Locate() != null ? p : null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").TrimEnd();

    [Fact]
    public void SourceOfDrawShadersEqualsFixtureHlsl()
    {
        string? capture = Capture();
        string? hlsl = RepoFile("fixtures", "d3d12-fixture", "fixture.hlsl");
        if (capture == null || hlsl == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // Ignore PIX's driver-compatibility verdict so the oracle does not depend on the local driver.
        var data = Run("gpu.shader", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced",
                       "--analysis-flags", "ignore-incompatibilities");
        Assert.Equal("analysis", data["path"]!.GetValue<string>());
        var shaders = data["shaders"]!.AsArray().ToDictionary(s => s!["stage"]!.GetValue<string>(), s => s!);
        Assert.Equal("VSMain", shaders["PIX_SHADER_STAGE_VERTEX"]["entryPoint"]!.GetValue<string>());
        Assert.Equal("vs_5_1", shaders["PIX_SHADER_STAGE_VERTEX"]["target"]!.GetValue<string>());
        Assert.Equal("PSMain", shaders["PIX_SHADER_STAGE_PIXEL"]["entryPoint"]!.GetValue<string>());
        Assert.Equal("ps_5_1", shaders["PIX_SHADER_STAGE_PIXEL"]["target"]!.GetValue<string>());

        foreach (var s in shaders.Values)
        {
            var source = s["code"]!["source"]!;
            Assert.Equal("available", source["state"]!.GetValue<string>());
            var node = source["nodes"]![0]!;
            Assert.EndsWith("fixture.hlsl", node["name"]!.GetValue<string>());
            Assert.False(node["truncated"]!.GetValue<bool>());
            Assert.Equal(Normalize(File.ReadAllText(hlsl)), Normalize(node["text"]!.GetValue<string>()));
            // DXBC (FXC sm5.1) shaders: PIX 2610.28 returns E_NOTIMPL for IL and ISA nodes; reported, not hidden.
            Assert.Equal("error", s["code"]!["il"]!["state"]!.GetValue<string>());
            Assert.Equal("0x80004001", s["code"]!["il"]!["hresult"]!.GetValue<string>());
        }
    }

    [Fact]
    public void DispatchHasComputeShader()
    {
        string? capture = Capture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.shader", "--capture", capture, "--workspace", ws, "--global-id", "2", "--stage", "compute", "--code", "source",
                       "--analysis-flags", "ignore-incompatibilities");
        var cs = data["shaders"]!.AsArray().Single()!;
        Assert.Equal("PIX_SHADER_STAGE_COMPUTE", cs["stage"]!.GetValue<string>());
        Assert.Equal("CSMain", cs["entryPoint"]!.GetValue<string>());
        Assert.Equal("cs_5_1", cs["target"]!.GetValue<string>());
        Assert.Null(cs["code"]!["il"]);
        Assert.Contains("CSMain", cs["code"]!["source"]!["nodes"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void StaticPathAndMarkersAreExplicit()
    {
        string? capture = Capture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.shader", "--capture", capture, "--workspace", ws, "--global-id", "6", "--replay", "false");
        Assert.Equal("static", data["path"]!.GetValue<string>());
        Assert.All(data["shaders"]!.AsArray(), s =>
        {
            foreach (var kv in s!["code"]!.AsObject())
            {
                Assert.Equal("error", kv.Value!["state"]!.GetValue<string>());
                Assert.Equal("0x8ABC0024", kv.Value!["hresult"]!.GetValue<string>());
            }
        });

        var (text, _) = PixRun.Run(new[] { "gpu.shader", "--capture", capture, "--workspace", ws, "--index", "2", "--replay", "false" });
        Assert.Equal(ErrorCodes.StateUnavailable, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
