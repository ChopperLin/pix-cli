using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Invocation coordinate parsing for gpu.shader-debug / gpu.shader-exceptions (no PIX needed).</summary>
public class ShaderInvocationParsingTests
{
    private static string Items(List<JsonObject> l) => string.Join(";", l.Select(o => $"{o["a"]},{o["b"]},{o["c"]}"));

    [Fact]
    public void ParsesPerStageForms()
    {
        Assert.Equal("5,0,0", Items(ShaderInvocations.Parse("cs", "5", false, 1)));
        Assert.Equal("1,2,3", Items(ShaderInvocations.Parse("cs", "1,2,3", false, 1)));
        Assert.Equal("128,64,0", Items(ShaderInvocations.Parse("ps", "128,64", false, 1)));
        Assert.Equal("2,1,0", Items(ShaderInvocations.Parse("vs", "2,1", false, 1)));
        Assert.Equal("0,0,0;1,0,0;2,0,0;9,0,0", Items(ShaderInvocations.Parse("cs", "0-2; 9", true, 16)));
        Assert.Equal("3,7,0;4,7,0", Items(ShaderInvocations.Parse("ps", "3-4,7", true, 16)));
    }

    [Theory]
    [InlineData("ps", "5")]          // a pixel needs x,y
    [InlineData("vs", "1,2,3")]      // vertex[,instance] only
    [InlineData("cs", "-1")]
    [InlineData("cs", "4-2")]
    [InlineData("cs", "")]
    public void RejectsBadForms(string stage, string text)
    {
        var ex = Assert.Throws<PixCliException>(() => ShaderInvocations.Parse(stage, text, true, 16));
        Assert.Equal(ErrorCodes.UsageInvalidArgument, ex.Code);
    }

    [Fact]
    public void BoundsAndSingleInvocation()
    {
        Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => ShaderInvocations.Parse("cs", "0-63", true, 8)).Code);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => ShaderInvocations.Parse("cs", "0-1", false, 8)).Code);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, Assert.Throws<PixCliException>(() => ShaderInvocations.Parse("cs", "1;2", false, 8)).Code);
    }
}

/// <summary>
/// G4.3 / G4.4 (L2) and G4.5 (PIX API) against the fixture oracle (main.cpp, fixture.hlsl).
/// Skipped without the capture or the hosts. The NaN/Inf variant (fixture-fault.hlsl) runs only when its
/// capture is present (PIX_CLI_FAULT_FIXTURE or fixture-fault.wpix in the fixture directory).
/// </summary>
public class ShaderExecutionFixtureTests
{
    private static string? Ready(string name = "fixture-gpu.wpix")
    {
        string? capture = name == "fixture-fault.wpix" && Environment.GetEnvironmentVariable("PIX_CLI_FAULT_FIXTURE") is { Length: > 0 } f && File.Exists(f)
            ? f : FixtureOracleTests.FixturePath(name);
        return capture != null && ApiHostRunner.Locate(HostKind.L2) != null && ApiHostRunner.Locate() != null ? capture : null;
    }

    private static (JsonNode Root, int Exit) Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    private static JsonNode Data(string source, params string[] args)
    {
        var (root, exit) = Run(args);
        Assert.True(exit == Program.ExitOk, root.ToJsonString());
        Assert.Equal(source, root["provenance"]!["source"]!.GetValue<string>());
        return root["data"]!;
    }

    private static Dictionary<string, JsonNode> ByName(JsonNode list) =>
        list.AsArray().ToDictionary(v => v!["name"]!.GetValue<string>(), v => v!);

    private static double F(Dictionary<string, JsonNode> d, string name) => d[name]["bits"]!["float"]!.GetValue<double>();

    [Fact]
    public void ComputeThreadTraceWritesTwiceTheThreadId()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-l2", "gpu.shader-debug", "--capture", capture, "--workspace", ws,
            "--global-id", "2", "--expect-name", "Dispatch", "--stage", "cs", "--invocation", "5");
        Assert.Equal(5, d["invocation"]!["threadId"]![0]!.GetValue<int>());
        Assert.True(d["steps"]!["completed"]!.GetValue<bool>());
        // CSMain: computeOut[id.x] = id.x * multiplier (root constant 2): imul writes 10 into r0.x, store_structured stores it.
        var first = d["steps"]!["items"]![0]!;
        Assert.Equal(47, first["sourceLine"]!.GetValue<int>());
        var r0 = ByName(first["changed"]!)["r0.x"];
        Assert.Equal(10u, r0["bits"]!["uint"]!.GetValue<uint>());
        var il = ByName(d["final"]!["il"]!);
        Assert.Equal(5u, il["vThreadID.x"]["bits"]!["uint"]!.GetValue<uint>());
        Assert.Equal(2u, il["cb0[1][0].x"]["bits"]!["uint"]!.GetValue<uint>());
        Assert.Equal("5 (0x5)", ByName(d["final"]!["hlsl"]!)["id.x"]["value"]!.GetValue<string>());
        Assert.Equal("available", d["sourceLevel"]!.GetValue<string>());
        Assert.Contains("fixture.hlsl", d["sourceFile"]!["path"]!.GetValue<string>());
        foreach (var part in new[] { "trace", "shader", "debugInfo" })
            Assert.True(File.Exists(d["trace"]![part]!["path"]!.GetValue<string>()), part);
    }

    [Fact]
    public void PixelAndVertexTracesMatchFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        // Pixel (128,128): white checker texel x tint (1, 0.5, 0.25, 1) = orange (255,127,64,255).
        var ps = Data("pix-l2", "gpu.shader-debug", "--capture", capture, "--workspace", ws,
            "--global-id", "6", "--stage", "ps", "--invocation", "128,128");
        var o = ByName(ps["final"]!["il"]!);
        Assert.Equal(new[] { 1.0, 0.5, 0.25, 1.0 }, new[] { F(o, "o0.x"), F(o, "o0.y"), F(o, "o0.z"), F(o, "o0.w") });
        Assert.Equal(new[] { 1.0, 1.0, 1.0, 1.0 }, new[] { F(o, "r0.x"), F(o, "r0.y"), F(o, "r0.z"), F(o, "r0.w") }); // sampled texel: white

        // Vertex 1: (0, 0.5, 0.5 | 0.5, 0) passed through (offset 0).
        var vs = Data("pix-l2", "gpu.shader-debug", "--capture", capture, "--workspace", ws,
            "--global-id", "6", "--stage", "vs", "--invocation", "1");
        var v = ByName(vs["final"]!["il"]!);
        Assert.Equal(new[] { 0.0, 0.5, 0.5, 1.0, 0.5, 0.0 }, new[] { F(v, "o0.x"), F(v, "o0.y"), F(v, "o0.z"), F(v, "o0.w"), F(v, "o1.x"), F(v, "o1.y") });

        // A pixel the triangle does not cover has no invocation.
        var (root, exit) = Run("gpu.shader-debug", "--capture", capture, "--workspace", ws, "--global-id", "6", "--stage", "ps", "--invocation", "5,5");
        Assert.Equal(Program.ExitOperationFailed, exit);
        Assert.Equal(ErrorCodes.DebugNoInvocation, root["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void FixtureComputeHasNoNanOrInf()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-l2", "gpu.shader-exceptions", "--capture", capture, "--workspace", ws,
            "--global-id", "2", "--stage", "cs", "--invocations", "0-63;64", "--limit", "500");
        var c = d["counts"]!;
        Assert.Equal(65, c["invocations"]!.GetValue<int>());
        Assert.Equal(64, c["none"]!.GetValue<int>());
        Assert.Equal(0, c["nanOrInf"]!.GetValue<int>());
        Assert.Equal(1, c["noInvocation"]!.GetValue<int>()); // thread 64 is outside Dispatch(1,1,1) x numthreads(64,1,1)
        Assert.Equal("no_invocation", d["items"]!["items"]![64]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void FaultVariantNanAndInfThreadsAreFound()
    {
        string? capture = Ready("fixture-fault.wpix");
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        var d = Data("pix-l2", "gpu.shader-exceptions", "--capture", capture, "--workspace", ws,
            "--global-id", "2", "--stage", "cs", "--invocations", "0-63", "--state", "nan_or_inf");
        Assert.Equal(2, d["counts"]!["nanOrInf"]!.GetValue<int>());
        Assert.Equal(62, d["counts"]!["none"]!.GetValue<int>());
        var hits = d["items"]!["items"]!.AsArray();
        // fixture-fault.hlsl: thread 7 stores sqrt(zero - 1) (NaN, line 52), thread 9 stores 1 / zero (+Inf, line 56).
        Assert.Equal(new[] { "7|52|nan", "9|56|+inf" }, hits.Select(h =>
            $"{h!["invocation"]!["threadId"]![0]}|{h["instruction"]!["sourceLine"]}|{h["changed"]!.AsArray().Single()!["bits"]!["floatClass"]}").ToArray());
        // Real float results, not comparison masks (batch U: DXBC all-ones masks are flagged apart).
        Assert.All(hits, h => Assert.Equal("float_nan_or_inf", h!["hitKind"]!.GetValue<string>()));
        Assert.Equal(0, d["counts"]!["nanOrInfAllOnesMask"]!.GetValue<int>());
    }

    [Fact]
    public void ShaderStatsInvocationCountsMatchFixture()
    {
        string? capture = Ready();
        if (capture == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        string ws = Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;
        static Dictionary<string, long> Counts(JsonNode d) => d["invocationCounts"]!["counters"]!.AsArray()
            .ToDictionary(c => c!["name"]!.GetValue<string>(), c => c!["value"]!.GetValue<long>());
        var draw = Data("pix-api", "gpu.shader-stats", "--capture", capture, "--workspace", ws, "--global-id", "6", "--expect-name", "DrawInstanced");
        Assert.Equal("available", draw["invocationCounts"]!["state"]!.GetValue<string>());
        var c = Counts(draw);
        // One triangle (3 vertices) covering 8192 pixels of the 256x256 target (base 128 px, height 128 px).
        Assert.Equal(3, c["VS Invocations"]);
        Assert.Equal(3, c["IA Vertices"]);
        Assert.Equal(1, c["IA Primitives"]);
        Assert.Equal(8192, c["PS Invocations"]);
        Assert.Equal(0, c["CS Invocations"]);
        Assert.Contains(draw["profiling"]!["state"]!.GetValue<string>(), new[] { "available", "unsupported_by_adapter" });

        var dispatch = Data("pix-api", "gpu.shader-stats", "--capture", capture, "--workspace", ws, "--global-id", "2", "--profile", "false");
        Assert.Equal(64, Counts(dispatch)["CS Invocations"]);
        Assert.Equal(0, Counts(dispatch)["PS Invocations"]);
    }
}
