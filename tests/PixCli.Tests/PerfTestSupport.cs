using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// Shared helpers for the performance atoms (G5.x, G0.1 counter values). Collection may be gated
/// by the performance-logging permission on the test machine: gated tests accept exactly the
/// explicit blocked state (pix.counter_permission_missing with PIX's own error name and token
/// evidence) or, when collection works, assert the success shape.
/// </summary>
internal static class PerfTestSupport
{
    public static string? Fixture()
    {
        string? p = FixtureOracleTests.FixturePath("fixture-gpu.wpix");
        return p != null && ApiHostRunner.Locate() != null ? p : null;
    }

    public static string Workspace() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

    public static (JsonNode Root, int Exit) Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    public static JsonNode Data(params string[] args)
    {
        var (root, exit) = Run(args);
        Assert.True(exit == Program.ExitOk, root.ToJsonString());
        return root["data"]!;
    }

    /// <summary>
    /// Like <see cref="Data"/>, but a GPU driver error logged during the run (warning
    /// gpu.driver_errors_during_run) stops the test before values are compared: one PIX API counter
    /// read during an nvlddmkm 153 burst returned ok with CS Invocations 0 at the fixture's Dispatch.
    /// The failure carries that warning's events, so <see cref="GpuFaultAwareTestFramework"/> reports
    /// it as "inconclusive: GPU driver fault" (skipped), not as failed.
    /// </summary>
    public static JsonNode DataWithoutGpuDriverErrors(params string[] args)
    {
        var (root, exit) = Run(args);
        Assert.True(exit == Program.ExitOk, root.ToJsonString());
        var w = root["warnings"]?.AsArray().FirstOrDefault(x => x?["code"]?.GetValue<string>() == "gpu.driver_errors_during_run");
        Assert.True(w == null, "GPU driver errors during the replay; values not compared: " + w?.ToJsonString());
        return root["data"]!;
    }

    /// <summary>True when the result is the explicit permission-gated state (and checks that state); false on success.</summary>
    public static bool IsPermissionBlocked(JsonNode root, int exit, string expectedStepPrefix)
    {
        if (exit == Program.ExitOk) return false;
        var error = root["error"]!;
        Assert.True(error["code"]!.GetValue<string>() == ErrorCodes.CounterPermissionMissing, root.ToJsonString());
        Assert.Equal("grant_counter_permission", error["recovery"]!["action"]!.GetValue<string>());
        var host = error["details"]!["hostError"]!["details"]!;
        Assert.Equal("0x8ABC0076", host["hresult"]!.GetValue<string>());
        Assert.Equal("E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS", host["pixError"]!.GetValue<string>());
        Assert.StartsWith(expectedStepPrefix, host["step"]!.GetValue<string>(), StringComparison.Ordinal);
        var evidence = error["details"]!["permissionEvidence"]!;
        Assert.Equal("E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS", evidence["pixError"]!.GetValue<string>());
        Assert.NotNull(evidence["token"]);
        return true;
    }
}

/// <summary>Capture-free unit facts of the permission evidence.</summary>
public class PerfPermissionUnitTests
{
    [Fact]
    public void EvidenceNamesPixErrorAndReadsTokenOnly()
    {
        var e = PerfPermission.Evidence();
        Assert.Equal("0x8ABC0076", e["hresult"]!.GetValue<string>());
        Assert.Equal("E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS", e["pixError"]!.GetValue<string>());
        var token = e["token"]!.AsObject();
        Assert.True(token.ContainsKey("performanceLogUsersEnabled") || token.ContainsKey("error"));
        // -1967390602 is the value PIX's PixErrorCode enum gives this name.
        Assert.Equal(0x8ABC0076u, unchecked((uint)-1967390602));
    }
}
