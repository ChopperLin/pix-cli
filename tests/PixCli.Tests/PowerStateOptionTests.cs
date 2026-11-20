using System.Text.Json.Nodes;
using PixCli.Contracts;
using Xunit;

namespace PixCli.Tests;

/// <summary>--power-state on replay atoms (Batch S): declared where analysis flags are, validated before any replay.</summary>
public class PowerStateOptionTests
{
    [Theory]
    [InlineData("gpu.counter-values")]
    [InlineData("gpu.occupancy")]
    [InlineData("gpu.replay-check")]
    [InlineData("gpu.timing")]
    public void ReplayAtomsDeclareIt(string op)
    {
        var (text, exit) = PixRun.Run(new[] { op, "--help" });
        Assert.Equal(Program.ExitOk, exit);
        var parameters = JsonNode.Parse(text)!["data"]!["parameters"]!.AsArray();
        Assert.Contains(parameters, p => p!["name"]!.GetValue<string>() == "--power-state");
    }

    [Fact]
    public void GpuPowerStatesKeepsItsOwnSetter()
    {
        var (text, _) = PixRun.Run(new[] { "gpu.power-states", "--help" });
        var names = JsonNode.Parse(text)!["data"]!["parameters"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("--set-power-state", names);
        Assert.DoesNotContain("--power-state", names);
    }

    [Fact]
    public void NonIntegerIsUsageErrorBeforeAnyReplay()
    {
        var (text, exit) = PixRun.Run(new[] { "gpu.replay-check", "--capture", Path.Combine(Path.GetTempPath(), "no-such-capture.wpix"), "--power-state", "-1" });
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
