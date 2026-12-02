using System.Text.Json.Nodes;
using Xunit;

namespace PixCli.Tests;

/// <summary>G2.11 against the fixture oracle: main.cpp's OffscreenPass state at DrawInstanced (Global ID 6).</summary>
public class D3DStateFixtureTests
{
    [Fact]
    public void DrawStateMatchesFixture()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.d3d-state", "--capture", capture, "--workspace", L2Fixture.Workspace(), "--global-id", "6", "--limit", "500");
        var byPath = d["elements"]!["items"]!.AsArray().GroupBy(e => e!["path"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.First()!);
        string V(string path) => byPath[path]["value"]!.ToString();

        // RSSetViewports {0, 0, 256, 256, 0, 1}, RSSetScissorRects {0, 0, 256, 256}.
        Assert.Equal(new[] { "0", "0", "256", "256", "0", "1" },
            new[] { "TopLeftX", "TopLeftY", "Width", "Height", "MinDepth", "MaxDepth" }.Select(f => V("Viewports/Viewport 0/" + f)).ToArray());
        Assert.Equal(new[] { "0", "0", "256", "256" }, new[] { "left", "top", "right", "bottom" }.Select(f => V("Scissor Rects/Scissor Rect 0/" + f)).ToArray());
        Assert.Equal("D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST", V("PrimitiveTopology"));
        Assert.Equal("R8G8B8A8_UNORM", V("Render Targets/RTV 0/Format"));
        Assert.Equal("D32_FLOAT", V("Depth/Stencil Info/DepthStencilView/Format"));
        Assert.Equal("D3D12_CULL_MODE_NONE", V("Rasterizer/CullMode"));
        Assert.Equal("D3D12_COMPARISON_FUNC_LESS", V("Depth/Stencil Info/PSO State/DepthFunc"));
        Assert.Equal("obj#10", V("Pipeline State")); // FixtureTrianglePSO
        // The fixture sets no blend factor, stencil ref or shading rate.
        Assert.Equal("<Not set>", V("Blend/BlendFactor"));
        Assert.Equal("<Not set>", V("Depth/Stencil Info/Command List State/FrontStencilRef"));
        Assert.Equal("<Not set>", V("Shading Rate"));
        // Root argument 0: SetGraphicsRootConstantBufferView(0, FixtureConstants); 1: SRV table at heap 13 index 0.
        var rs = byPath.Keys.Single(k => k.StartsWith("RootSignature (Graphics", StringComparison.Ordinal) && !k.Contains('/'));
        Assert.Equal("Heap#13, index 0", V(rs + "/01 - Descriptor Table"));
        Assert.Equal("<Not set>", V(rs + "/03 - Constants/SrcData/00 - Constant"));

        // PIX compares with the queue's previous Global ID: 5, ClearDepthStencilView, whose tree is much smaller.
        Assert.Equal(5, d["comparedWith"]!["globalId"]!.GetValue<int>());
        Assert.Equal("ClearDepthStencilView", d["comparedWith"]!["event"]!["name"]!.GetValue<string>());
        Assert.Equal("different", byPath["Pipeline State"]["previousAtPath"]!.GetValue<string>());
        Assert.Equal("obj#12", byPath["Pipeline State"]["previousValue"]!.GetValue<string>()); // FixtureComputePSO, still set after the dispatch
    }

    [Fact]
    public void ComparisonWithTheDispatchFindsTheGraphicsSetup()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = L2Fixture.Data("gpu.d3d-state", "--capture", capture, "--workspace", L2Fixture.Workspace(), "--global-id", "6", "--previous-global-id", "2",
            "--path-prefix", "Viewports", "--changed-only", "true");
        Assert.Equal(2, d["comparedWith"]!["globalId"]!.GetValue<int>());
        Assert.Equal("caller", d["comparedWith"]!["source"]!.GetValue<string>());
        // Viewports are set between the dispatch and the draw: viewport 0 is new at the draw.
        var items = d["elements"]!["items"]!.AsArray();
        var width = Assert.Single(items, e => e!["path"]!.GetValue<string>() == "Viewports/Viewport 0/Width")!;
        Assert.Equal("256", width["value"]!.ToString());
        Assert.Equal("absent", width["previousAtPath"]!.GetValue<string>());
        Assert.All(items, e => Assert.NotEqual("same", e!["previousAtPath"]!.GetValue<string>()));
    }
}
