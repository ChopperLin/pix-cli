using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// G3.5 against the deterministic fixture (main.cpp): every work item that touches each resource,
/// and PIX's own binding count as the reconciliation oracle. Skipped when captures or host are absent.
/// </summary>
public class ResourceHistoryFixtureTests
{
    private static string? Ready()
    {
        string? capture = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return capture != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static JsonNode History(string capture, string ws, params string[] extra)
    {
        var (text, exit) = PixRun.Run(new[] { "gpu.resource-history", "--capture", capture, "--workspace", ws }.Concat(extra).ToArray());
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string[] Usages(JsonNode d) => d["usages"]!["items"]!.AsArray().Select(u =>
    {
        var parts = new List<string> { $"{u!["globalId"]}:{u["name"]}" };
        foreach (var p in u["apiParameters"]?.AsArray() ?? new JsonArray())
            parts.Add(p!["parameter"]!.GetValue<string>() + (p["context"]?["StateAfter"] is { } after ? "->" + after.GetValue<string>().Replace("D3D12_RESOURCE_STATE_", "") : ""));
        foreach (var v in u["boundViews"]?.AsArray() ?? new JsonArray())
            foreach (var b in v!["bindings"]!.AsArray())
                parts.Add(v["viewType"]!.GetValue<string>().Replace("PIX_RESOURCE_", "") + "@" + b!["stage"]!.GetValue<string>().Replace("PIX_GENERIC_PIPELINE_STAGE_", ""));
        return string.Join(" ", parts);
    }).ToArray();

    [Fact]
    public void OffscreenTargetHistoryMatchesFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = History(capture, ws, "--resource-name", "FixtureOffscreenRT");
        Assert.Equal(new[]
        {
            "6:DrawInstanced RENDER_TARGET_VIEW@OM",
            "7:ResourceBarrier pBarriers/Element/Transition/pResource->COPY_SOURCE",
            "8:CopyResource pSrcResource",
            "9:ResourceBarrier pBarriers/Element/Transition/pResource->RENDER_TARGET",
        }, Usages(d));
        // PIX knows 5 bindings; the RTV clear names a descriptor (res#1), so it stays an explicit candidate.
        var r = d["reconciliation"]!;
        Assert.Equal("incomplete", r["status"]!.GetValue<string>());
        Assert.Equal(5, r["pixBindingTotal"]!.GetValue<int>());
        Assert.Equal(4, r["matchedBindingTotal"]!.GetValue<int>());
        var unmatched = Assert.Single(r["unmatched"]!.AsArray())!;
        Assert.Equal("PROGRAM_BOUND", unmatched["bindingType"]!.GetValue<string>());
        var candidate = Assert.Single(unmatched["descriptorReferenceCandidates"]!.AsArray())!;
        Assert.Equal("ClearRenderTargetView", candidate["name"]!.GetValue<string>());
        Assert.Equal(4, candidate["globalId"]!.GetValue<int>());
    }

    [Fact]
    public void BuffersAndTexturesReconcileCompletely()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var expected = new Dictionary<string, string[]>
        {
            ["FixtureBackBuffer1"] = new[]
            {
                "7:ResourceBarrier pBarriers/Element/Transition/pResource->COPY_DEST",
                "8:CopyResource pDstResource",
                "9:ResourceBarrier pBarriers/Element/Transition/pResource->COMMON",
                "11:Present pResource",
            },
            ["FixtureComputeOut"] = new[] { "2:Dispatch UNORDERED_ACCESS_VIEW@CS", "3:ResourceBarrier pBarriers/UAV/pResource" },
            ["FixtureCheckerTex"] = new[] { "6:DrawInstanced SHADER_RESOURCE_VIEW@PS" },
            ["FixtureTriangleVB"] = new[] { "6:DrawInstanced VERTEX_BUFFER_VIEW@IA" },
            ["FixtureConstants"] = new[] { "6:DrawInstanced CONSTANT_BUFFER_VIEW@VS CONSTANT_BUFFER_VIEW@PS" },
        };
        foreach (var (name, usages) in expected)
        {
            var d = History(capture, ws, "--resource-name", name);
            Assert.Equal(usages, Usages(d));
            var r = d["reconciliation"]!;
            Assert.Equal("complete", r["status"]!.GetValue<string>());
            Assert.Equal(r["pixBindingTotal"]!.GetValue<int>(), r["matchedBindingTotal"]!.GetValue<int>());
        }
    }

    [Fact]
    public void UnknownResourceIsAnError()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { "gpu.resource-history", "--capture", capture, "--workspace", ws, "--api-object-id", "999999" });
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Contains("resource.not_found", text);
    }

    [Theory]
    [InlineData("gpu.resource-edges", "9999", ErrorCodes.QueueNotFound)]
    [InlineData("gpu.resource-history", "9999", ErrorCodes.QueueNotFound)]
    [InlineData("gpu.resource-edges", "17", ErrorCodes.QueueUnsupported)]
    public void RejectsInvalidQueueScopes(string operation, string queueId, string expected)
    {
        string capture = Ready() ?? throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, exit) = PixRun.Run(new[] { operation, "--capture", capture, "--workspace", ws, "--api-object-id", "6", "--queue-id", queueId });
        Assert.Equal(Program.ExitOperationFailed, exit);
        Assert.Equal(expected, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ValidQueueWithNoMatchingEdgesReturnsAnEmptyPage()
    {
        string capture = Ready() ?? throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (text, exit) = PixRun.Run(new[] { "gpu.resource-edges", "--capture", capture, "--workspace",
            Directory.CreateTempSubdirectory("pix-cli-ws-").FullName, "--queue-id", "1", "--api-object-id", "6",
            "--from-global-id", "99", "--to-global-id", "99" });
        Assert.Equal(Program.ExitOk, exit);
        var data = JsonNode.Parse(text)!["data"]!;
        Assert.Equal(0, data["total"]!.GetValue<int>());
        Assert.Empty(data["edges"]!.AsArray());
    }
}
