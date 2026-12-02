using Xunit;

namespace PixCli.Tests;

/// <summary>G2.12 against the fixture oracle: main.cpp SetComputeRoot32BitConstant(3, 2u, 0) before Dispatch (Global ID 2).</summary>
public class RootConstantsFixtureTests
{
    [Fact]
    public void DispatchRootConstantIsTwo()
    {
        string? capture = L2Fixture.Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = L2Fixture.Workspace();
        var d = L2Fixture.Data("gpu.root-constants", "--capture", capture, "--workspace", ws, "--global-id", "2", "--expect-name", "Dispatch");
        var rc = Assert.Single(d["rootConstants"]!.AsArray())!;
        Assert.Equal("CS", rc["stage"]!.GetValue<string>());
        Assert.Equal(3, rc["rootParameterIndex"]!.GetValue<int>());
        Assert.Equal(11, rc["rootSignatureApiObjectId"]!.GetValue<int>());
        Assert.Equal("ComputeConstants", rc["shaderName"]!.GetValue<string>());
        // Root parameter 3: 32-bit constants, b1 space 0, one value (main.cpp params[3].Constants = {1, 0, 1}).
        Assert.Equal(1, rc["pixFields"]!["shaderRegister"]!.GetValue<int>());
        Assert.Equal(1, rc["pixFields"]!["num32BitValues"]!.GetValue<int>());
        var v = Assert.Single(rc["values"]!.AsArray())!;
        Assert.Equal(2u, v["uint32"]!.GetValue<uint>());
        Assert.Equal(2, v["int32"]!.GetValue<int>());
        // No replay: PIX answers from the capture document.
        Assert.Equal("not started (no replay)", d["session"]!["analysis"]!.GetValue<string>());

        // The draw sets no 32-bit constants on its graphics root signature: PIX lists no root-constant binding there.
        var draw = L2Fixture.Data("gpu.root-constants", "--capture", capture, "--workspace", ws, "--global-id", "6");
        Assert.Equal(0, draw["rootConstantCount"]!.GetValue<int>());
    }
}
