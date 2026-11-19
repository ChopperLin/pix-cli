using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

public class ApiCallParseTests
{
    [Fact]
    public void ParsesParametersInOrderWithNesting()
    {
        var call = GpuEventOperation.ParseApiCall(
            "<ResourceBarrier><this>ID3D12GraphicsCommandList obj#4</this><NumBarriers>1</NumBarriers>" +
            "<pBarriers><Type>D3D12_RESOURCE_BARRIER_TYPE_UAV</Type><UAV><pResource>obj#9</pResource></UAV></pBarriers></ResourceBarrier>");
        Assert.Equal("ResourceBarrier", call["function"]!.GetValue<string>());
        var p = call["parameters"]!.AsArray();
        Assert.Equal(new[] { "this", "NumBarriers", "pBarriers" }, p.Select(x => x!["name"]!.GetValue<string>()));
        Assert.Equal("1", p[1]!["value"]!.GetValue<string>());
        var uav = p[2]!["fields"]!.AsArray()[1]!;
        Assert.Equal("UAV", uav["name"]!.GetValue<string>());
        Assert.Equal("obj#9", uav["fields"]![0]!["value"]!.GetValue<string>());
    }

    [Fact]
    public void MalformedXmlIsReportedNotThrown()
    {
        var call = GpuEventOperation.ParseApiCall("<Draw><a>1</Draw>");
        Assert.NotNull(call["parseError"]);
    }
}

public class ApiHostRunnerTests
{
    [Fact]
    public void HostWithoutResponseIsReportedAsCrash()
    {
        PixInstallation install;
        try { install = PixLocator.ResolveAdmitted(null); }
        catch (PixCliException) { return; } // needs an admitted PIX install
        string runDir = Directory.CreateTempSubdirectory("pix-cli-api-").FullName;
        // cmd.exe ignores the arguments, reads the closed stdin and exits 0 without writing a response.
        var runner = new ApiHostRunner(install, runDir, Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var ex = Assert.Throws<PixCliException>(() => runner.Run("crash", new JsonObject { ["op"] = "gpu.document" }, TimeSpan.FromSeconds(30)));
        Assert.Equal(ErrorCodes.ApiHostCrashed, ex.Code);
    }
}

/// <summary>PIX API atoms against the deterministic fixture (skipped when captures or host are absent).</summary>
public class ApiFixtureOracleTests
{
    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = Program.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string? Ready(string name)
    {
        string? capture = FixtureOracleTests.FixturePath(name);
        return capture != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    [Fact]
    public void ApiEventsEqualPixtoolEvents()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var api = Run("gpu.events", "--capture", capture, "--workspace", ws, "--limit", "500");
        var tool = Run("gpu.events", "--capture", capture, "--workspace", ws, "--source", "pixtool", "--limit", "500");
        static string[] Key(JsonNode d) => d["events"]!.AsArray()
            .Select(e => $"{e!["index"]}|{e["parent"]}|{e["name"]}|{e["globalId"]}|{e["depth"]}|{e["childCount"]}").ToArray();
        Assert.Equal(34, api["eventCountAll"]!.GetValue<int>());
        Assert.Equal(Key(tool), Key(api));
        Assert.Equal("FixtureDirectQueue", api["queue"]!["name"]!.GetValue<string>().Split('(', ')')[1]);
    }

    [Fact]
    public void InfoReportsWriterAndQueues()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var info = Run("gpu.info", "--capture", capture, "--workspace", ws);
        Assert.Equal("2026", info["fileFormat"]!.GetValue<string>());
        Assert.Equal("1.0.261028001-release", info["writtenByPix"]!.GetValue<string>());
        Assert.Equal("d3d12-fixture.exe", info["application"]!.GetValue<string>());
        var queues = info["queues"]!.AsArray();
        Assert.Contains(queues, q => q!["type"]!.GetValue<string>() == "graphics" && q["eventCount"]!.GetValue<int>() == 34);
        Assert.Contains(queues, q => q!["type"]!.GetValue<string>() == "cpu");
    }

    [Fact]
    public void EventReturnsTypedDrawParameters()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.event", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");
        Assert.Equal("Frame / OffscreenPass", data["event"]!["path"]!.GetValue<string>());
        var p = data["apiCall"]!["parameters"]!.AsArray().ToDictionary(x => x!["name"]!.GetValue<string>(), x => x!["value"]?.GetValue<string>());
        Assert.Equal("3", p["VertexCountPerInstance"]);
        Assert.Equal("1", p["InstanceCount"]);

        var marker = Run("gpu.event", "--capture", capture, "--workspace", ws, "--index", "11");
        Assert.Equal("OffscreenPass", marker["event"]!["name"]!.GetValue<string>());
        Assert.Equal("marker-or-no-call", marker["kind"]!.GetValue<string>());

        var (text, _) = Program.Run(new[] { "gpu.event", "--capture", capture, "--workspace", ws, "--index", "23", "--expect-name", "Dispatch" });
        Assert.Equal(ErrorCodes.EventNameMismatch, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ResourcesMatchFixtureOracle()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.resources", "--capture", capture, "--workspace", ws, "--limit", "500");
        var byName = data["resources"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);

        var rt = byName["FixtureOffscreenRT"];
        Assert.Equal(256, rt["desc"]!["Width"]!.GetValue<int>());
        Assert.Equal(256, rt["desc"]!["Height"]!.GetValue<int>());
        Assert.Equal("DXGI_FORMAT_R8G8B8A8_UNORM", rt["desc"]!["Format"]!.GetValue<string>());
        Assert.Contains("D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET", rt["desc"]!["Flags"]!.GetValue<string>());
        var color = rt["clearValue"]!["color"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray();
        Assert.Equal(new[] { 0.1, 0.2, 0.3, 1.0 }, color.Select(c => Math.Round(c, 3)));

        Assert.Equal(1.0, byName["FixtureDepth"]["clearValue"]!["depthStencil"]!["Depth"]!.GetValue<double>());
        Assert.Equal("DXGI_FORMAT_D32_FLOAT", byName["FixtureDepth"]["desc"]!["Format"]!.GetValue<string>());
        Assert.Equal(64, byName["FixtureCheckerTex"]["desc"]!["Width"]!.GetValue<int>());
        Assert.Equal(60, byName["FixtureTriangleVB"]["desc"]!["Width"]!.GetValue<int>()); // 3 x (float3 + float2)
        Assert.Equal("D3D12_RESOURCE_DIMENSION_BUFFER", byName["FixtureComputeOut"]["desc"]!["Dimension"]!.GetValue<string>());

        var textures = Run("gpu.resources", "--capture", capture, "--workspace", ws, "--dimension", "texture2d");
        Assert.All(textures["resources"]!.AsArray(), r => Assert.Equal("D3D12_RESOURCE_DIMENSION_TEXTURE2D", r!["desc"]!["Dimension"]!.GetValue<string>()));

        var objects = Run("gpu.objects", "--capture", capture, "--workspace", ws);
        Assert.Equal(data["resourceCountAll"]!.GetValue<int>(), objects["countsByType"]!["PIX_API_OBJECT_TYPE_RESOURCE"]!.GetValue<int>());
    }

    [Fact]
    public void CpuQueueIsRefusedExplicitly()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) return;
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, _) = Program.Run(new[] { "gpu.events", "--capture", capture, "--workspace", ws, "--queue-id", "17" });
        Assert.Equal(ErrorCodes.QueueUnsupported, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
