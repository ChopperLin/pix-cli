using Xunit;

namespace PixCli.Tests;

/// <summary>G2.14 against the fixture oracle: main.cpp compiles fixture.hlsl with D3DCompileFromFile (DXBC, /Zi /Od /Ges) for vs_5_1 / ps_5_1 / cs_5_1.</summary>
public class ShaderSymbolsFixtureTests
{
    [Fact]
    public void ShaderSymbolsMatchFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = L2Fixture.Workspace();
        var d = L2Fixture.Data("gpu.shader-symbols", "--capture", capture, "--workspace", ws);
        var rows = d["shaders"]!["items"]!.AsArray().Select(s =>
            $"{s!["shaderId"]}|{s["stage"]}|{s["pdb"]!["status"]}|{s["compileOptions"]!["ilType"]}|{s["compileOptions"]!["target"]}|{s["compileOptions"]!["entryPoint"]}|{s["compileOptions"]!["flags"]}").ToArray();
        // Shader ids are the PIX API's (gpu.state / gpu.shader-references): VS 5, PS 6, CS 7.
        Assert.Equal(new[]
        {
            "5|VS|loaded|DXBC|vs_5_1|VSMain|/Zi /Od /Ges",
            "6|PS|loaded|DXBC|ps_5_1|PSMain|/Zi /Od /Ges",
            "7|CS|loaded|DXBC|cs_5_1|CSMain|/Zi /Od /Ges",
        }, rows);
        Assert.Equal(3, d["summary"]!["pdbLoaded"]!.GetValue<int>());

        // The embedded source is the fixture's fixture.hlsl (compared with LF line endings).
        var src = Assert.Single(d["shaders"]!["items"]![0]!["sources"]!.AsArray())!["file"]!;
        Assert.EndsWith("fixture.hlsl", src["path"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        string hlsl = Path.Combine(RepoRoot(), "fixtures", "d3d12-fixture", "fixture.hlsl");
        string text = File.ReadAllText(hlsl).Replace("\r\n", "\n");
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))), src["sha256"]!.GetValue<string>());
        Assert.Equal(text.Length, src["textLength"]!.GetValue<int>());

        var atDraw = L2Fixture.Data("gpu.shader-symbols", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal(new[] { 5, 6 }, atDraw["shaders"]!["items"]!.AsArray().Select(s => s!["shaderId"]!.GetValue<int>()).ToArray());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PixCli.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
