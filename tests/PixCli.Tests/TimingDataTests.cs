using System.Text.Json.Nodes;
using PixCli.Timing;
using Xunit;

namespace PixCli.Tests;

/// <summary>Unit tests for the batch-J1 timing helpers (no capture needed).</summary>
public class TimingDataUnitTests
{
    [Fact]
    public void D3D12NamesFollowPublicHeaders()
    {
        Assert.Equal("DXGI_FORMAT_R8G8B8A8_UNORM", D3D12Names.Format(28));
        Assert.Equal("DXGI_FORMAT_D32_FLOAT", D3D12Names.Format(40));
        Assert.Equal("DXGI_FORMAT_UNKNOWN", D3D12Names.Format(0));
        Assert.Equal("DXGI_FORMAT_B4G4R4A4_UNORM", D3D12Names.Format(115));
        Assert.Equal("DXGI_FORMAT_A4B4G4R4_UNORM", D3D12Names.Format(191));
        Assert.Null(D3D12Names.Format(120));
        Assert.Equal(new[] { "SHARED", "DENY_BUFFERS", "ALLOW_DISPLAY", "DENY_NON_RT_DS_TEXTURES" }, D3D12Names.HeapFlags(141));
        Assert.Equal(new[] { "ALLOW_UNORDERED_ACCESS" }, D3D12Names.ResourceFlags(4));
        Assert.Equal(new[] { "ALLOW_RENDER_TARGET", "0x10000" }, D3D12Names.ResourceFlags(0x10001));
        Assert.Equal("CommandAllocator", D3D12Names.ObjectType(4));
        Assert.Equal("Command Allocator", D3D12Names.ObjectTypeText(4));
    }

    [Fact]
    public void MarkerEncodingsFollowPix()
    {
        Assert.Equal("Standard", TimingBlobs.SubTypeName(0));
        Assert.Equal("GpuBegin", TimingBlobs.SubTypeName(1));
        Assert.Equal("GpuEnd", TimingBlobs.SubTypeName(2));
        Assert.Equal("#FFFF0000", TimingBlobs.Color(0xFFFF0000));
        Assert.Equal("#00000003", TimingBlobs.Color(3));
        Assert.Equal(20012, TimingBlobs.InstanceId(4, 12));
        Assert.Equal("ContextSwitch", TimingHealth.FamilyName(3));
        Assert.Equal("CpuSample", TimingHealth.FamilyName(7));
        Assert.Equal("FileData", TimingHealth.FamilyName(8));
        Assert.Null(TimingHealth.FamilyName(1));
    }
}

/// <summary>
/// Batch-J1 fixture tests (T0.3, T0.4, T1.8-T1.11, T1.16). fixture-timing.wpix (PIX_CLI_FIXTURES) and
/// fixture-timing-full.wpix / oracle-timing.wpix (PIX_CLI_TIMING_FIXTURES) were matched record for record
/// against PixTimingCapturesMcp.exe and PIX's P3S queries (tools/probes/timing-p3s-oracle/compare_j1.py);
/// the numbers below are those oracle results, and the shapes are the fixture program's known behaviour
/// (fixtures/d3d12-fixture: one command list per frame with GPU events Frame > ComputePass, OffscreenPass,
/// PresentCopy; no PIXSetMarker). Skipped when the captures are absent.
/// </summary>
public class TimingDataFixtureTests
{
    private const long MainThread = 133899900467128;   // fixture-timing: d3d12-fixture.exe pid 31176, tid 47032

    private static string? Fixture() => FixtureOracleTests.FixturePath("fixture-timing.wpix");

    private static string? Extra(string name)
    {
        string? dir = Environment.GetEnvironmentVariable("PIX_CLI_TIMING_FIXTURES");
        if (string.IsNullOrEmpty(dir))
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && dir == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "PixCli.slnx"))) dir = Path.Combine(d.FullName, ".local", "fixtures", "timing-extra");
        string? p = dir == null ? null : Path.Combine(dir, name);
        return p != null && File.Exists(p) ? p : null;
    }

    private static JsonNode Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        return JsonNode.Parse(text)!["data"]!;
    }

    private static List<JsonNode> All(string items, params string[] args)
    {
        var list = new List<JsonNode>();
        string? cursor = null;
        while (true)
        {
            var a = args.Concat(new[] { "--limit", "500" }).Concat(cursor == null ? Array.Empty<string>() : new[] { "--cursor", cursor }).ToArray();
            var d = Run(a);
            list.AddRange(d[items]!.AsArray().Select(x => x!));
            cursor = d["nextCursor"]?.GetValue<string>();
            if (cursor == null) return list;
        }
    }

    [Fact]
    public void HealthReportsMetadataAndDroppedData()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var d = Run("timing.health", "--capture", capture);
        var meta = d["metadata"]!.AsArray().ToDictionary(m => m!["name"]!.GetValue<string>(), m => m!["value"]);
        Assert.Equal("d3d12-fixture.exe", meta["Target Process Name"]!.GetValue<string>());
        Assert.Equal("1.0.261028001-release", meta["PIX Version"]!.GetValue<string>());
        Assert.StartsWith("CaptureCpuSamples:2", meta["Capture Options"]!.GetValue<string>());
        Assert.True(meta["ProcessorDeliveredPerformance"]!["omitted"]!.GetValue<bool>());
        Assert.Equal(13, meta.Count);
        Assert.Equal(32, d["facts"]!["processorCount"]!.GetValue<long>());

        var h = d["health"]!;
        Assert.Equal(0, h["lostEtw"]!["lostEvents"]!.GetValue<long>());        // = P3S CaptureFacts.LostEtwEvents
        Assert.Equal(9, h["lostEtw"]!["checkpoints"]!.GetValue<long>());
        var byType = h["dropped"]!["byType"]!.AsArray().ToDictionary(x => x!["family"]!.GetValue<string>(), x => x!["dropped"]!.GetValue<long>());
        Assert.Equal(739, byType["ContextSwitch"]);                               // = P3SQueryDroppedDataCounts
        Assert.Equal(218, byType["CpuSample"]);
        Assert.Equal("incomplete", h["summary"]!["verdict"]!.GetValue<string>());
        Assert.Equal(2, h["messages"]!.GetValue<long>());
        Assert.Equal(1, h["summary"]!["truncatedCount"]!.GetValue<long>());

        var lanes = Run("timing.health", "--capture", capture, "--view", "dropped", "--type", "3", "--limit", "1");
        Assert.Equal(739, lanes["total"]!.GetValue<int>());
        var msgs = Run("timing.health", "--capture", capture, "--view", "messages");
        Assert.StartsWith("Image lookup failed", msgs["messages"]![0]!["text"]!.GetValue<string>());

        var info = Run("timing.info", "--capture", capture);
        Assert.Equal(364, info["processCount"]!.GetValue<long>());
        Assert.Equal(9596, info["threadCount"]!.GetValue<long>());
        Assert.Equal(32, info["coreCount"]!.GetValue<long>());
        Assert.Equal("incomplete", info["health"]!["verdict"]!.GetValue<string>());
    }

    [Fact]
    public void InventoryListsProcessesThreadsAndCores()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var procs = Run("timing.inventory", "--capture", capture, "--name-contains", "d3d12-fixture");
        var title = procs["processes"]!.AsArray().Single(p => p!["isTitle"]!.GetValue<bool>())!;
        Assert.Equal(31176, title["pid"]!.GetValue<long>());
        Assert.Equal(364, Run("timing.inventory", "--capture", capture, "--limit", "1")["total"]!.GetValue<int>());   // = MCP tc_query_processes

        var threads = Run("timing.inventory", "--capture", capture, "--view", "threads", "--limit", "1");
        Assert.Equal(9596, threads["total"]!.GetValue<int>());                    // = P3S QueryThreads over every process
        var main = Run("timing.inventory", "--capture", capture, "--view", "threads", "--instrumented", "true")["threads"]!.AsArray()
            .Single(t => t!["procThreadId"]!.GetValue<long>() == MainThread)!;
        Assert.Equal(3680, main["pixMarkerCount"]!.GetValue<long>());
        Assert.Equal(7819, main["apiMarkerCount"]!.GetValue<long>());
        Assert.Equal(1112, main["contextSwitchCount"]!.GetValue<long>());
        Assert.Single(main["basePriority"]!.AsArray());
        Assert.StartsWith("0x", main["affinity"]![0]!["mask"]!.GetValue<string>());

        var cores = Run("timing.inventory", "--capture", capture, "--view", "cores", "--limit", "100");
        Assert.Equal(32, cores["total"]!.GetValue<int>());
        Assert.Equal(32, cores["physicalCores"]!.GetValue<long>());
        Assert.Equal(11181, cores["cores"]!.AsArray().Single(c => c!["core"]!.GetValue<long>() == 16)!["contextSwitchCount"]!.GetValue<long>());
        Assert.All(cores["cores"]!.AsArray(), c => Assert.NotNull(c!["efficiencyClass"]));
    }

    [Fact]
    public void MarkersAreTheCpuRecordsOfGpuEvents()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var names = Run("timing.markers", "--capture", capture)["markers"]!.AsArray();
        Assert.Equal(new[] { "Frame", "ComputePass", "OffscreenPass", "PresentCopy", "$END GPU EVENT" }, names.Select(n => n!["name"]!.GetValue<string>()));
        Assert.All(names.Take(4), n =>
        {
            Assert.Equal(460, n!["cpuCount"]!.GetValue<long>());                  // = MCP tc_query_pix_markers count
            Assert.Equal(460, n["cpuInstancesBySubType"]!["GpuBegin"]!.GetValue<int>());
            Assert.Equal(459, n["cpuInstancesBySubType"]!["GpuEnd"]!.GetValue<int>());
        });

        var cpu = All("markers", "timing.markers", "--capture", capture, "--view", "cpu", "--thread", MainThread.ToString(), "--range", "all");
        Assert.Equal(3680, cpu.Count);                                            // = MCP tc_query_markers_in_thread, record for record
        Assert.DoesNotContain(cpu, m => m["subType"]!.GetValue<string>() == "Standard");   // the fixture calls no PIXSetMarker
        var first = cpu[0];
        Assert.Equal(5000, first["instanceId"]!.GetValue<long>());
        Assert.Equal("Frame", first["name"]!.GetValue<string>());
        Assert.Equal("GpuBegin", first["subType"]!.GetValue<string>());
        Assert.Equal("#00000000", first["color"]!.GetValue<string>());
        Assert.Equal(new[] { "Frame", "ComputePass" }, cpu.Take(2).Select(m => m["name"]!.GetValue<string>()));

        var gpu = Run("timing.markers", "--capture", capture, "--view", "gpu", "--range", "all");
        Assert.Equal(0, gpu["total"]!.GetValue<int>());
        Assert.Equal("recorded", gpu["recording"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void GpuWorkMatchesTheFixtureFrame()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var queues = Run("timing.gpu-work", "--capture", capture)["queues"]!.AsArray();
        var q = queues.Single(x => x!["name"]?.GetValue<string>() == "FixtureDirectQueue")!;
        Assert.Equal("Direct", q["type"]!.GetValue<string>());
        Assert.Equal(459, q["apiExecutionCount"]!.GetValue<long>());
        Assert.Equal(7344, q["gpuWorkCount"]!.GetValue<long>());
        Assert.Equal(6, q["maxGpuWorkLevel"]!.GetValue<long>());

        var exec = Run("timing.gpu-work", "--capture", capture, "--view", "executions", "--range", "all", "--limit", "2");
        Assert.Equal(459, exec["total"]!.GetValue<int>());                        // = P3S QueryGpuApiExecutionInApiQueue
        var e0 = exec["executions"]![0]!;
        Assert.Equal(115951300, e0["submitNs"]!.GetValue<long>());
        Assert.Equal(117835888, e0["beginNs"]!.GetValue<long>());
        Assert.Null(e0["frameToken"]);
        var cl = e0["commandLists"]!.AsArray().Single()!;                         // one ExecuteCommandLists(1, lists) per frame
        Assert.Equal(16, cl["gpuWorkCount"]!.GetValue<int>());
        Assert.Equal(5000, cl["firstApiMarkerId"]!.GetValue<long>());             // = P3S QueryCommandListApiMarkers
        Assert.Equal(5015, cl["lastApiMarkerId"]!.GetValue<long>());

        // The 16 API calls of one RenderFrame (main.cpp) and the GPU work each produced.
        var work = Run("timing.gpu-work", "--capture", capture, "--view", "work", "--execution-id", "1", "--range", "all", "--limit", "100");
        Assert.Equal(16, work["total"]!.GetValue<int>());
        Assert.Equal(new[] { "BeginEvent", "BeginEvent", "Dispatch", "ResourceBarrier", "EndEvent", "BeginEvent", "ClearRenderTargetView", "ClearDepthStencilView",
                             "DrawInstanced", "EndEvent", "BeginEvent", "ResourceBarrier", "CopyResource", "ResourceBarrier", "EndEvent", "EndEvent" },
            work["work"]!.AsArray().OrderBy(w => w!["apiMarkerId"]!.GetValue<long>()).Select(w => w!["name"]!.GetValue<string>()));
        Assert.All(work["work"]!.AsArray(), w => Assert.Equal("3D", w!["hardwareQueue"]!.GetValue<string>()));
        Assert.Equal(7344, Run("timing.gpu-work", "--capture", capture, "--view", "work", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());  // = MCP, levels 0..6

        var markers = Run("timing.gpu-work", "--capture", capture, "--view", "api-markers", "--thread", MainThread.ToString(), "--range", "all", "--limit", "3");
        Assert.Equal(7819, markers["total"]!.GetValue<int>());                    // = MCP tc_query_api_markers_in_range
        var dispatch = Run("timing.gpu-work", "--capture", capture, "--view", "api-markers", "--name-contains", "Dispatch", "--range", "all", "--limit", "1");
        Assert.Equal(460, dispatch["total"]!.GetValue<int>());
        Assert.Single(dispatch["apiMarkers"]![0]!["gpuWork"]!.AsArray());
    }

    [Fact]
    public void CpuGpuLinksPairEveryGpuExecutionWithItsCpuMarkers()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var execs = All("executions", "timing.cpu-gpu-links", "--capture", capture, "--range", "all");
        Assert.Equal(1836, execs.Count);                                          // 459 frames x 4 GPU events = P3S
        Assert.All(execs, e =>
        {
            Assert.Equal(2, e["linkedMarkers"]!.GetValue<int>());
            Assert.Equal(e["name"]!.GetValue<string>(), e["cpuBegin"]!["name"]!.GetValue<string>());
            Assert.Equal(MainThread, e["cpuEnd"]!["procThreadId"]!.GetValue<long>());
            Assert.True(e["cpuBegin"]!["cpuToGpuNs"]!.GetValue<long>() > 0);
        });
        var e0 = execs[0];
        Assert.Equal(10000, e0["gpuExecutionId"]!.GetValue<long>());
        Assert.Equal(5000, e0["cpuBegin"]!["cpuMarkerId"]!.GetValue<long>());
        Assert.Equal(10003, e0["cpuEnd"]!["cpuMarkerId"]!.GetValue<long>());

        var links = Run("timing.cpu-gpu-links", "--capture", capture, "--view", "links", "--range", "all", "--limit", "1");
        Assert.Equal(3672, links["total"]!.GetValue<int>());
        Assert.Equal(3672, links["linkCount"]!.GetValue<int>());
        var one = Run("timing.cpu-gpu-links", "--capture", capture, "--view", "links", "--cpu-marker-id", "5000", "--range", "all");
        Assert.Equal(10000, one["links"]!.AsArray().Single()!["gpu"]!["gpuExecutionId"]!.GetValue<long>());

        var unlinked = Run("timing.cpu-gpu-links", "--capture", capture, "--view", "unlinked", "--range", "all", "--limit", "20");
        Assert.Equal(8, unlinked["total"]!.GetValue<int>());                     // last frame's 4 begins + 4 unpaired '$END GPU EVENT'
        Assert.Equal(4, unlinked["markers"]!.AsArray().Count(m => m!["name"]!.GetValue<string>() == "$END GPU EVENT"));
    }

    [Fact]
    public void CustomDataHoldsVSyncAndNoGpuFrames()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var t = Run("timing.custom-data", "--capture", capture)["types"]!.AsArray().Single()!;
        Assert.Equal("MonitorLane", t["typeDefinition"]!.GetValue<string>());
        Assert.Equal("Monitor #1", t["displayName"]!.GetValue<string>());
        Assert.Equal("VSync", t["markers"]![0]!["name"]!.GetValue<string>());
        var vs = All("markers", "timing.custom-data", "--capture", capture, "--view", "markers", "--name-contains", "VSync", "--range", "all");
        Assert.Equal(461, vs.Count);                                              // = P3S QueryCustomMarkersInDataType
        Assert.True(vs.Zip(vs.Skip(1)).All(p => p.Second["timestampNs"]!.GetValue<long>() > p.First["timestampNs"]!.GetValue<long>()));
        Assert.Equal(0, Run("timing.custom-data", "--capture", capture, "--view", "executions", "--range", "all")["total"]!.GetValue<int>());

        var frames = Run("timing.custom-data", "--capture", capture, "--view", "frames");
        Assert.Equal("not-stored", frames["state"]!.GetValue<string>());          // = P3S QueryGpuFramesStored false
        Assert.Null(frames["total"]);
        Assert.Null(frames["frames"]);
        Assert.Equal(1, frames["placeholderRows"]!.GetValue<long>());
    }

    [Fact]
    public void ApiObjectsAreTheFixtureResources()
    {
        string? capture = Fixture();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var objs = Run("timing.api-objects", "--capture", capture, "--range", "all", "--limit", "100")["objects"]!.AsArray();
        Assert.Equal(17, objs.Count);                                             // = MCP tc_query_api_objects, record for record
        JsonNode Named(string n) => objs.Single(o => o!["names"]!.AsArray().Any(x => x!.GetValue<string>() == n))!;
        var tex = Named("FixtureCheckerTex");
        Assert.Equal("FixtureCheckerTex (Resource 1)", tex["displayName"]!.GetValue<string>());
        Assert.Equal("DXGI_FORMAT_R8G8B8A8_UNORM", tex["resource"]!["format"]!.GetValue<string>());
        Assert.Equal(64, tex["resource"]!["width"]!.GetValue<long>());
        Assert.Equal("TEXTURE2D", tex["resource"]!["dimensionName"]!.GetValue<string>());
        var depth = Named("FixtureDepth")["resource"]!;
        Assert.Equal("DXGI_FORMAT_D32_FLOAT", depth["format"]!.GetValue<string>());
        Assert.Equal(new[] { "ALLOW_DEPTH_STENCIL" }, depth["flags"]!.AsArray().Select(f => f!.GetValue<string>()));
        var uav = Named("FixtureComputeOut")["resource"]!;
        Assert.Equal(256, uav["width"]!.GetValue<long>());                       // 64 x uint32
        Assert.Equal("BUFFER", uav["dimensionName"]!.GetValue<string>());
        Assert.Equal(new[] { "ALLOW_UNORDERED_ACCESS" }, uav["flags"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.Equal("UPLOAD", Named("FixtureConstants")["resource"]!["heap"]!["type"]!.GetValue<string>());
        var heap = Named("FixtureSrvUavHeap")["descriptorHeap"]!;
        Assert.Equal("CBV_SRV_UAV", heap["descriptorHeapType"]!.GetValue<string>());
        Assert.Equal(2, heap["descriptorCount"]!.GetValue<long>());
        Assert.True(heap["shaderVisible"]!.GetValue<bool>());
        Assert.Equal("DIRECT", Named("FixtureAllocator")["commandAllocator"]!["commandListType"]!.GetValue<string>());
        Assert.Equal("PipelineState", Named("FixtureTrianglePSO")["type"]!.GetValue<string>());
        Assert.All(objs, o => Assert.False(o!["hasEndTime"]!.GetValue<bool>()));

        var largest = Run("timing.api-objects", "--capture", capture, "--range", "all", "--sort", "size", "--type", "Resource", "--limit", "1");
        Assert.Equal(262144, largest["objects"]![0]!["sizeBytes"]!.GetValue<long>());
        Assert.Equal("empty", largest["threadApiObjectEvents"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void FullCaptureMatchesMatrixCounts()
    {
        string? capture = Extra("fixture-timing-full.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        Assert.Equal(4272, Run("timing.cpu-gpu-links", "--capture", capture, "--view", "links", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(541, Run("timing.custom-data", "--capture", capture, "--view", "markers", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(534, Run("timing.gpu-work", "--capture", capture, "--view", "executions", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(8544, Run("timing.gpu-work", "--capture", capture, "--view", "work", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(9162, Run("timing.gpu-work", "--capture", capture, "--view", "api-markers", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(4312, Run("timing.markers", "--capture", capture, "--view", "cpu", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        Assert.Equal(17, Run("timing.api-objects", "--capture", capture, "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
        var h = Run("timing.health", "--capture", capture)["health"]!["dropped"]!["byType"]!.AsArray()
            .ToDictionary(x => x!["family"]!.GetValue<string>(), x => x!["dropped"]!.GetValue<long>());
        Assert.Equal(2389, h["ContextSwitch"]);                                   // = P3SQueryDroppedDataCounts
        Assert.Equal(390, h["CpuSample"]);
        Assert.Equal(2231, h["FileData"]);
    }

    [Fact]
    public void CaptureWithoutD3DHasEmptyGpuFamilies()
    {
        string? capture = Extra("oracle-timing.wpix");   // python.exe: GPU timing recorded, no D3D12 work
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        Assert.Equal(0, Run("timing.markers", "--capture", capture)["total"]!.GetValue<int>());
        Assert.Equal(0, Run("timing.gpu-work", "--capture", capture, "--view", "executions", "--range", "all")["total"]!.GetValue<int>());
        Assert.Equal(0, Run("timing.cpu-gpu-links", "--capture", capture, "--range", "all")["total"]!.GetValue<int>());
        Assert.Equal(0, Run("timing.api-objects", "--capture", capture, "--range", "all")["total"]!.GetValue<int>());
        Assert.Equal(463, Run("timing.custom-data", "--capture", capture, "--view", "markers", "--range", "all", "--limit", "1")["total"]!.GetValue<int>());
    }
}
