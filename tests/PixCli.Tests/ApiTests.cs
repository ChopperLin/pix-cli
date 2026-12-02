using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

public class ResourceFlagTests
{
    [Theory]
    [InlineData("D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET", true)]
    [InlineData("D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS | D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET", true)]
    [InlineData("D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS", true)]
    [InlineData("D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET_OTHER", false)]
    [InlineData(null, false)]
    public void MatchesWholeFlagsInPixDescriptions(string? flags, bool expected) =>
        Assert.Equal(expected, GpuResourcesOperation.HasResourceFlag(flags, "D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET"));
}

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
        catch (PixCliException missing) { throw new FixtureUnavailableException(missing.Message); } // needs an admitted PIX install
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
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static string? Ready(string name)
    {
        string? capture = FixtureOracleTests.FixturePath(name);
        return capture != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    [Fact]
    public void FailedRequestReplacesPreviousHostProvenance()
    {
        string capture = Ready("fixture-gpu.wpix") ?? throw new FixtureUnavailableException("Required fixture or PIX API host unavailable.");
        var args = PixCli.Cli.ArgParser.Parse(new[] { "gpu.info", "--capture", capture, "--workspace", Directory.CreateTempSubdirectory().FullName });
        var context = new OperationContext { Args = args };
        using var run = GpuPixtool.Prepare(context, "gpu.info");
        GpuApi.Request(context, run, "document", new JsonObject { ["op"] = "gpu.document" });
        var ex = Assert.Throws<PixCliException>(() => GpuApi.Request(context, run, "bad-queue",
            new JsonObject { ["op"] = "gpu.queue-events", ["queueId"] = uint.MaxValue }));
        Assert.Equal(ErrorCodes.QueueNotFound, ex.Code);
        Assert.Equal("bad-queue.request.json", Path.GetFileName(context.Provenance["apiHost"]!["requestPath"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(ex.Details!["invocation"], context.Provenance["apiHost"]));
    }

    [Fact]
    public void ApiEventsEqualPixtoolEvents()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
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
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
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
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var data = Run("gpu.event", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");
        Assert.Equal("Frame / OffscreenPass", data["event"]!["path"]!.GetValue<string>());
        var p = data["apiCall"]!["parameters"]!.AsArray().ToDictionary(x => x!["name"]!.GetValue<string>(), x => x!["value"]?.GetValue<string>());
        Assert.Equal("3", p["VertexCountPerInstance"]);
        Assert.Equal("1", p["InstanceCount"]);

        var marker = Run("gpu.event", "--capture", capture, "--workspace", ws, "--index", "11");
        Assert.Equal("OffscreenPass", marker["event"]!["name"]!.GetValue<string>());
        Assert.Equal("marker-or-no-call", marker["kind"]!.GetValue<string>());

        var (text, _) = PixRun.Run(new[] { "gpu.event", "--capture", capture, "--workspace", ws, "--index", "23", "--expect-name", "Dispatch" });
        Assert.Equal(ErrorCodes.EventNameMismatch, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ResourcesMatchFixtureOracle()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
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
    public void StateAtDrawMatchesFixtureOracle()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var s = Run("gpu.state", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");

        var pso = s["pipelineState"]!;
        Assert.Equal("FixtureTrianglePSO", pso["name"]!.GetValue<string>());
        var g = pso["graphics"]!;
        Assert.Equal("D3D12_CULL_MODE_NONE", g["RasterizerState"]!["CullMode"]!.GetValue<string>());
        Assert.Equal("D3D12_COMPARISON_FUNC_LESS", g["DepthStencilState"]!["DepthFunc"]!.GetValue<string>());
        Assert.Equal("D3D12_DEPTH_WRITE_MASK_ALL", g["DepthStencilState"]!["DepthWriteMask"]!.GetValue<string>());
        Assert.Equal("DXGI_FORMAT_R8G8B8A8_UNORM", g["RTVFormats"]![0]!.GetValue<string>());
        Assert.Equal("DXGI_FORMAT_D32_FLOAT", g["DSVFormat"]!.GetValue<string>());
        Assert.Equal(new[] { "POSITION", "TEXCOORD" }, g["InputLayout"]!["elements"]!.AsArray().Select(e => e!["SemanticName"]!.GetValue<string>()));

        var rs = s["rootSignature"]!;
        Assert.Equal("FixtureRootSignature", rs["name"]!.GetValue<string>());
        Assert.Equal(new[] { "D3D12_ROOT_PARAMETER_TYPE_CBV", "D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE", "D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE", "D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS" },
            rs["parameters"]!.AsArray().Select(p => p!["Type"]!.GetValue<string>()));

        var views = s["resourceViews"]!.AsArray();
        string? Res(string type) => views.First(v => v!["viewType"]!.GetValue<string>() == type)!["resource"]?["name"]?.GetValue<string>();
        Assert.Equal("FixtureConstants", Res("PIX_RESOURCE_CONSTANT_BUFFER_VIEW"));
        Assert.Equal("FixtureCheckerTex", Res("PIX_RESOURCE_SHADER_RESOURCE_VIEW"));
        Assert.Equal("FixtureOffscreenRT", Res("PIX_RESOURCE_RENDER_TARGET_VIEW"));
        Assert.Equal("FixtureDepth", Res("PIX_RESOURCE_DEPTH_STENCIL_VIEW"));
        Assert.Equal("FixtureTriangleVB", Res("PIX_RESOURCE_VERTEX_BUFFER_VIEW"));
        var sampler = views.First(v => v!["viewType"]!.GetValue<string>() == "PIX_RESOURCE_STATIC_SAMPLER")!["desc"]!;
        Assert.Equal("D3D12_FILTER_MIN_MAG_MIP_POINT", sampler["Filter"]!.GetValue<string>());
        Assert.Equal("D3D12_TEXTURE_ADDRESS_MODE_CLAMP", sampler["AddressU"]!.GetValue<string>());
        var srv = views.First(v => v!["viewType"]!.GetValue<string>() == "PIX_RESOURCE_SHADER_RESOURCE_VIEW")!["desc"]!.AsObject();
        Assert.True(srv.ContainsKey("Texture2D"));
        Assert.False(srv.ContainsKey("Buffer")); // union reduced to the member ViewDimension selects

        var cs = Run("gpu.state", "--capture", capture, "--workspace", ws, "--global-id", "2", "--expect-name", "Dispatch", "--sections", "pipeline,views");
        Assert.Equal("FixtureComputePSO", cs["pipelineState"]!["name"]!.GetValue<string>());
        var uav = cs["resourceViews"]!.AsArray().First(v => v!["viewType"]!.GetValue<string>() == "PIX_RESOURCE_UNORDERED_ACCESS_VIEW")!;
        Assert.Equal("FixtureComputeOut", uav["resource"]!["name"]!.GetValue<string>());
        Assert.Equal(64, uav["desc"]!["Buffer"]!["NumElements"]!.GetValue<int>());
        Assert.Null(cs["rootSignature"]);

        var (text, _) = PixRun.Run(new[] { "gpu.state", "--capture", capture, "--workspace", ws, "--index", "2" });
        Assert.Equal(ErrorCodes.StateUnavailable, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void ReplayCheckReportsPixVerdict()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var ok = Run("gpu.replay-check", "--capture", capture, "--workspace", ws);
        // The fixture is re-captured on this machine, so PIX should accept it as is; on another
        // GPU/driver the verdict is replay.incompatible_device, which is equally a valid answer.
        Assert.Contains(ok["verdict"]!.GetValue<string>(), new[] { "ok", ErrorCodes.ReplayIncompatibleDevice });
        Assert.NotNull(ok["captureEnvironment"]!["driverVersion"]);
    }

    [Fact]
    public void ReplayCheckReportsPixVerdictForOlderDriver()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string? older = FixtureOracleTests.FixturePath(Path.Combine("drv-610.88", "fixture-gpu.wpix"));
        if (older == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string? Driver(string path) => Run("gpu.info", "--capture", path, "--workspace", ws)["driverVersion"]?.GetValue<string>();
        string? currentDriver = Driver(capture), staleDriver = Driver(older);
        if (string.IsNullOrWhiteSpace(currentDriver) || string.IsNullOrWhiteSpace(staleDriver) || staleDriver == currentDriver)
            throw new FixtureUnavailableException("The old-driver replay check requires two captures recorded with distinct driver versions.");
        var stale = Run("gpu.replay-check", "--capture", older, "--workspace", ws);
        Assert.False(stale["replayable"]!.GetValue<bool>());
        Assert.Equal(ErrorCodes.ReplayIncompatibleDevice, stale["verdict"]!.GetValue<string>());
        Assert.Contains("different drivers", stale["analysis"]!["notifications"]!["incompatibleDevice"]![0]!.GetValue<string>());
    }

    [Fact]
    public void ResourceContentsMatchFixtureOracle()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        string[] flags = { "--analysis-flags", "ignore-incompatibilities" }; // oracle independent of the local driver
        JsonNode R(params string[] a) => Run(a.Concat(flags).ToArray());
        static int[] Px(JsonNode d, int i) => d["pixels"]![i]!["value"]!.AsArray().Select(v => v!.GetValue<int>()).ToArray();

        // Render target after its clear: (0.1, 0.2, 0.3, 1) as RGBA8 everywhere.
        var clear = R("gpu.resource", "--capture", capture, "--workspace", ws, "--global-id", "4", "--expect-name", "ClearRenderTargetView",
                      "--resource-name", "FixtureOffscreenRT", "--pixel", "0,0;255,255");
        Assert.Equal(256, clear["footprint"]!["width"]!.GetValue<int>());
        Assert.Equal(new[] { 25, 51, 76, 255 }, Px(clear, 0));
        Assert.Equal(new[] { 25, 51, 76, 255 }, Px(clear, 1));

        // After the draw: checker x tint inside the triangle (orange or navy), clear colour outside.
        var draw = R("gpu.resource", "--capture", capture, "--workspace", ws, "--global-id", "6", "--resource-name", "FixtureOffscreenRT",
                     "--pixel", "128,100;5,5", "--png", "true");
        Assert.Contains(Px(draw, 0), new[] { new[] { 255, 127, 64, 255 }, new[] { 0, 0, 64, 255 } }.Select(a => a).ToList(), new IntArrayComparer());
        Assert.Equal(new[] { 25, 51, 76, 255 }, Px(draw, 1));
        Assert.Equal(256, draw["png"]!["width"]!.GetValue<int>());

        // Checker texture: white if (x/8 + y/8) is even, else blue.
        var checker = R("gpu.resource", "--capture", capture, "--workspace", ws, "--global-id", "6", "--resource-name", "FixtureCheckerTex",
                        "--pixel", "0,0;8,0;9,9;63,0");
        Assert.Equal(new[] { 255, 255, 255, 255 }, Px(checker, 0));
        Assert.Equal(new[] { 0, 0, 255, 255 }, Px(checker, 1));
        Assert.Equal(new[] { 255, 255, 255, 255 }, Px(checker, 2));
        Assert.Equal(new[] { 0, 0, 255, 255 }, Px(checker, 3));

        // Structured UAV after the dispatch: i * 2.
        var buffer = R("gpu.resource", "--capture", capture, "--workspace", ws, "--global-id", "2", "--resource-name", "FixtureComputeOut");
        Assert.Equal("buffer", buffer["kind"]!.GetValue<string>());
        var bytes = File.ReadAllBytes(buffer["artifact"]!["path"]!.GetValue<string>());
        var values = Enumerable.Range(0, bytes.Length / 4).Select(i => BitConverter.ToUInt32(bytes, i * 4)).ToArray();
        Assert.Equal(Enumerable.Range(0, 64).Select(i => (uint)(i * 2)), values);
    }

    [Fact]
    public void ResourceBatchReadsEqualSingleReadsInOneSession()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // FixtureOffscreenRT 6 after clear GID 4 and after draw GID 6, FixtureCheckerTex 14 at GID 6, FixtureComputeOut 9 after dispatch GID 2.
        var d = Run("gpu.resource-batch", "--capture", capture, "--workspace", ws, "--analysis-flags", "ignore-incompatibilities",
                    "--reads", "4,6;6,6;6,14;2,9", "--pixel", "0,0;5,5;8,0");
        Assert.Equal(1, d["summary"]!["analysisSessions"]!.GetValue<int>());
        Assert.Equal(4, d["summary"]!["succeeded"]!.GetValue<int>());
        var items = d["items"]!.AsArray();
        static double[] V(JsonNode item, int p) => item["pixels"]!["texels"]![p]!["values"]!.AsObject().Select(kv => kv.Value!.GetValue<double>()).ToArray();
        // RGBA8_UNORM normalized: clear colour (25, 51, 76, 255) / 255.
        double[] clear = { 25 / 255.0, 51 / 255.0, 76 / 255.0, 1 };
        Assert.Equal(clear, V(items[0]!, 0), new ToleranceComparer(1e-9));
        Assert.Equal(clear, V(items[1]!, 1), new ToleranceComparer(1e-9)); // (5,5) outside the triangle after the draw
        Assert.Equal(new double[] { 1, 1, 1, 1 }, V(items[2]!, 0), new ToleranceComparer(1e-9)); // checker white at (0,0)
        Assert.Equal(new double[] { 0, 0, 1, 1 }, V(items[2]!, 2), new ToleranceComparer(1e-9)); // blue at (8,0)
        Assert.Equal("buffer", items[3]!["kind"]!.GetValue<string>());
        var bytes = File.ReadAllBytes(items[3]!["artifact"]!["path"]!.GetValue<string>());
        Assert.Equal(Enumerable.Range(0, 64).Select(i => (uint)(i * 2)), Enumerable.Range(0, bytes.Length / 4).Select(i => BitConverter.ToUInt32(bytes, i * 4)));
        // Every texture read leaves a sidecar the texture atoms accept.
        var stats = Run("gpu.texture-stats", "--artifact", items[1]!["artifact"]!["path"]!.GetValue<string>(), "--workspace", ws);
        Assert.NotNull(stats);
    }

    [Fact]
    public void ResourceBatchReadSpecIsStrict()
    {
        var reads = GpuResourceBatchOperation.ParseReads("2832,60532; 2823,60531,0,before");
        Assert.Equal(new GpuResourceBatchOperation.Read(2832, 60532, 0, false), reads[0]);
        Assert.Equal(new GpuResourceBatchOperation.Read(2823, 60531, 0, true), reads[1]);
        Assert.Equal("R32_FLOAT", GpuResourceBatchOperation.ParseReads("2779,63634,0,after,R32_FLOAT")[0].InterpretAs);
        foreach (var bad in new[] { "", "2832", "2832,x", "2832,1,0,later", "1,2;1,2", "1,2;1,2,0,after", "1,2,0,after,R32 FLOAT", string.Join(";", Enumerable.Range(0, 33).Select(i => $"{i},1")) })
            Assert.Throws<PixCliException>(() => GpuResourceBatchOperation.ParseReads(bad));
    }

    private sealed class ToleranceComparer(double tolerance) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= tolerance;
        public int GetHashCode(double v) => 0;
    }

    private sealed class IntArrayComparer : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? x, int[]? y) => x != null && y != null && x.SequenceEqual(y);
        public int GetHashCode(int[] a) => a.Aggregate(17, (h, v) => h * 31 + v);
    }

    [Fact]
    public void CpuQueueIsRefusedExplicitly()
    {
        string? capture = Ready("fixture-gpu.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var (text, _) = PixRun.Run(new[] { "gpu.events", "--capture", capture, "--workspace", ws, "--queue-id", "17" });
        Assert.Equal(ErrorCodes.QueueUnsupported, JsonNode.Parse(text)!["error"]!["code"]!.GetValue<string>());
    }
}
