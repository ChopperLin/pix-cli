using System.Text.Json.Nodes;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Shared plumbing for the batch I L2 atoms (G2.9, G2.11, G2.12, G2.14, G3.9). Skipped without capture or hosts.</summary>
internal static class L2Fixture
{
    public static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    public static JsonNode Data(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        var root = JsonNode.Parse(text)!;
        Assert.Equal("pix-l2", root["provenance"]!["source"]!.GetValue<string>());
        // Clean shutdown: the L2 host left no process behind (rule 8).
        Assert.Empty(root["provenance"]!["l2Host"]!["leftoverProcesses"]!.AsArray());
        return root["data"]!;
    }

    public static string Workspace() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
}

/// <summary>G2.9 against the fixture oracle (main.cpp / fixture.hlsl).</summary>
public class BindingsFixtureTests
{
    private static string Row(JsonNode b) =>
        $"{b["stage"]}|{b["slotLabel"]}|{b["apiName"]}|{b["shaderName"]}|{(b["bound"]!.GetValue<bool>() ? "B" : "-")}{(b["referenced"]!.GetValue<bool>() ? "R" : "-")}{(b["invalid"]!.GetValue<bool>() ? "I" : "-")}";

    [Fact]
    public void DrawBindingsMatchFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.bindings", "--capture", capture, "--workspace", L2Fixture.Workspace(), "--global-id", "6", "--expect-name", "DrawInstanced");
        // PIX lists the binding without a replay on this fixture.
        Assert.False(d["replay"]!["analysisRunning"]!.GetValue<bool>());
        var rows = d["bindPoints"]!["items"]!.AsArray().Select(b => Row(b!)).OrderBy(r => r, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "GLOBAL_STATE|Pipeline State|FixtureTrianglePSO||BR-",
            "GLOBAL_STATE|Root Signature|FixtureRootSignature||BR-",
            "IA|VB 0|FixtureTriangleVB||BR-",
            "OM|Depth|FixtureDepth||BR-",
            "OM|RTV 0|FixtureOffscreenRT||BR-",
            // fixture.hlsl: cbuffer FixtureConstants : b0 (VS and PS), Texture2D checker : t0, SamplerState pointClamp : s0 (static).
            "PS|CBV 0|FixtureConstants|FixtureConstants|BR-",
            "PS|SRV 0|FixtureCheckerTex|checker|BR-",
            "PS|Shader|||BR-",
            "PS|Static Sampler 0||pointClamp|BR-",
            "VS|CBV 0|FixtureConstants|FixtureConstants|BR-",
            "VS|Shader|||BR-",
        }, rows);
        var srv = d["bindPoints"]!["items"]!.AsArray().Single(b => b!["slotLabel"]!.GetValue<string>() == "SRV 0")!;
        // main.cpp: root parameter 1 = SRV table at heap FixtureSrvUavHeap index 0 (heap API object 13); root signature 11.
        Assert.Equal(1, srv["rootSignatureSource"]!["parameterIndex"]!.GetValue<int>());
        Assert.Equal(13, srv["rootSignatureSource"]!["descriptorHeapApiObjectId"]!.GetValue<int>());
        Assert.Equal(0, srv["rootSignatureSource"]!["descriptorHeapIndex"]!.GetValue<int>());
        Assert.Equal("static", srv["dynamicIndex"]!.GetValue<string>());
        Assert.Equal("not_shown_by_pix_on_windows", srv["state"]!["status"]!.GetValue<string>());
        Assert.Equal(0, d["summary"]!["outOfBoundsAccesses"]!.GetValue<int>());
    }

    [Fact]
    public void DispatchBindingsMatchFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.bindings", "--capture", capture, "--workspace", L2Fixture.Workspace(), "--global-id", "2", "--stage", "CS");
        var rows = d["bindPoints"]!["items"]!.AsArray().Select(b => Row(b!)).OrderBy(r => r, StringComparer.Ordinal).ToArray();
        // fixture.hlsl: RWStructuredBuffer computeOut : u0; cbuffer ComputeConstants : b1 (root constant, parameter 3); the PS-only SRV/CBV are not listed for CS.
        Assert.Equal(new[] { "CS|Root Constants 1||ComputeConstants|BR-", "CS|Shader|||BR-", "CS|UAV 0|FixtureComputeOut|computeOut|BR-" }, rows);
        var uav = d["bindPoints"]!["items"]!.AsArray().Single(b => b!["slotLabel"]!.GetValue<string>() == "UAV 0")!;
        Assert.Equal(2, uav["rootSignatureSource"]!["parameterIndex"]!.GetValue<int>());
        Assert.Equal(1, uav["rootSignatureSource"]!["descriptorHeapIndex"]!.GetValue<int>());
    }
}
