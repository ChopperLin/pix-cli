using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>
/// Batch N: the plugin-dependent rows (G2.13, G4.5, G5.2, G5.4) replayed on the machine's second adapter,
/// the AMD Radeon iGPU (VEN_1002 DEV_13C0, driver 32.0.13031.8021), with --adapter-id and
/// ignore-incompatibilities (both fixtures were captured on the RTX 5080). PIX 2610.28 loads no GPU
/// plugin there ("PpiAmdRadeonPlugin-x64.dll does not support this adapter" after the plugin's
/// "Location of registry variable with GPU driver version was not found."), but the AMD driver itself
/// answers GPU disassembly. Skipped without the fixtures, the hosts or an AMD Radeon adapter. Adapter
/// ids are LUIDs (they change across reboots), so each test resolves the id by name first.
/// </summary>
public class AmdAdapterTests
{
    private const string AmdName = "AMD Radeon";

    private static string Ws() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

    private static (JsonNode Root, int Exit) Run(params string[] args)
    {
        var (text, exit) = PixRun.Run(args);
        return (JsonNode.Parse(text)!, exit);
    }

    private static JsonNode Data(params string[] args)
    {
        var (root, exit) = Run(args);
        Assert.True(exit == Program.ExitOk, root.ToJsonString());
        return root["data"]!;
    }

    /// <summary>The AMD adapter's PIX id from gpu.replay-check, or null when this machine has none.</summary>
    private static string? AmdAdapter(string capture)
    {
        var d = Data("gpu.replay-check", "--capture", capture, "--workspace", Ws());
        var a = d["analysis"]?["adapters"]?.AsArray().FirstOrDefault(x => x!["name"]!.GetValue<string>().StartsWith(AmdName, StringComparison.Ordinal));
        return a?["id"]!.GetValue<ulong>().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static (string Capture, string Adapter)? Ready(string fixture, bool l2)
    {
        string? capture = FixtureOracleTests.FixturePath(fixture);
        if (capture == null || ApiHostRunner.Locate() == null || (l2 && ApiHostRunner.Locate(HostKind.L2) == null)) return null;
        return AmdAdapter(capture) is { } id ? (capture, id) : null;
    }

    private static string Isa(JsonNode shader) => File.ReadAllText(shader["isa"]!["items"]![0]!["text"]!["path"]!.GetValue<string>());

    [Fact]
    public void DriverGivesComputeIsaWithoutMappingsOrResourceUses()
    {
        if (Ready("fixture-gpu.wpix", l2: true) is not var (capture, amd)) throw new FixtureUnavailableException("Required fixture, host or AMD adapter unavailable.");
        var d = Data("gpu.shader-disassembly", "--capture", capture, "--workspace", Ws(), "--global-id", "2", "--expect-name", "Dispatch",
            "--adapter-id", amd, "--analysis-flags", "ignore-incompatibilities", "--text", "isa", "--limit", "500");
        var session = d["session"]!;
        Assert.Equal(amd, session["analysisAdapter"]!["id"]!.GetValue<long>().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("request", session["analysisAdapter"]!["chosenBy"]!.GetValue<string>());
        var log = session["pixLogPluginLines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        Assert.Contains(log, l => l.Contains("PpiAmdRadeonPlugin-x64.dll does not support this adapter", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("No GPU plugin loaded.", StringComparison.Ordinal));

        var s = Assert.Single(d["shaders"]!.AsArray())!;
        Assert.Equal("available", s["isa"]!["state"]!.GetValue<string>());
        // CSMain: computeOut[id.x] = id.x * multiplier as GFX10.3 (RDNA2) wave32 ISA.
        string isa = Isa(s);
        Assert.Contains("asic(GFX10_3)", isa, StringComparison.Ordinal);
        Assert.Contains("type(CS)", isa, StringComparison.Ordinal);
        Assert.Contains("v_mul_lo_u32", isa, StringComparison.Ordinal);
        Assert.Contains("buffer_store_dword", isa, StringComparison.Ordinal);
        Assert.Contains(d["text"]!["lines"]!.AsArray(), l => l!["text"]!.GetValue<string>().Contains("s_endpgm", StringComparison.Ordinal));
        // No GPU↔IL mappings (E_PIX_INLINE_SOURCE_NOT_SUPPORTED) and no per-instruction resource uses.
        Assert.Equal("E_PIX_INLINE_SOURCE_NOT_SUPPORTED", s["gpuInstructionMappingResult"]!["error"]!.GetValue<string>());
        Assert.Equal("unavailable", s["isa"]!["items"]![0]!["mappings"]!["state"]!.GetValue<string>());
        Assert.Equal("none_reported", s["resourceUses"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void DriverGivesDxilIsaPerPipelineAndNoneForTheMeshPipeline()
    {
        if (Ready(Path.Combine("modern", "fixture-modern.wpix"), l2: true) is not var (capture, amd)) throw new FixtureUnavailableException("Required fixture, host or AMD adapter unavailable.");
        string ws = Ws();
        var bindless = Data("gpu.shader-disassembly", "--capture", capture, "--workspace", ws, "--global-id", "10", "--stage", "ps",
            "--adapter-id", amd, "--analysis-flags", "ignore-incompatibilities", "--text", "none");
        var ps = Assert.Single(bindless["shaders"]!.AsArray())!;
        Assert.Equal("DXIL", ps["ilType"]!.GetValue<string>());
        Assert.Equal("available", ps["isa"]!["state"]!.GetValue<string>());
        Assert.Contains("image_sample_lz", Isa(ps), StringComparison.Ordinal); // ResourceDescriptorHeap[3].SampleLevel
        Assert.Equal("available", ps["il"]!["mappings"]!["state"]!.GetValue<string>()); // IL↔HLSL from the embedded PDB

        // Tessellation: the driver merges VS+HS into one hardware HS and runs DS as a hardware GS.
        var tess = Data("gpu.shader-disassembly", "--capture", capture, "--workspace", ws, "--global-id", "19",
            "--adapter-id", amd, "--analysis-flags", "ignore-incompatibilities", "--text", "none")["shaders"]!.AsArray();
        string Type(string stage) => Isa(tess.Single(x => x!["stage"]!.GetValue<string>() == stage)!).Split('\n').First(l => l.Contains("type(", StringComparison.Ordinal)).Trim();
        Assert.Equal(("type(HS)", "type(HS)", "type(GS)", "type(PS)"), (Type("VS"), Type("HS"), Type("DS"), Type("PS")));

        // The mesh pipeline (AS + MS + PS) comes back as one entry with empty text.
        var mesh = Data("gpu.shader-disassembly", "--capture", capture, "--workspace", ws, "--global-id", "17",
            "--adapter-id", amd, "--analysis-flags", "ignore-incompatibilities", "--text", "none")["shaders"]!.AsArray();
        Assert.Equal(new[] { "AS", "MS", "PS" }, mesh.Select(x => x!["stage"]!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.All(mesh, x => Assert.Equal("empty_from_adapter", x!["isa"]!["state"]!.GetValue<string>()));
    }

    [Fact]
    public void UnknownAdapterIdIsRefusedByTheL2Host()
    {
        if (Ready("fixture-gpu.wpix", l2: true) is not var (capture, _)) throw new FixtureUnavailableException("Required fixture, host or AMD adapter unavailable.");
        var (root, exit) = Run("gpu.shader-disassembly", "--capture", capture, "--workspace", Ws(), "--global-id", "2", "--adapter-id", "1", "--text", "none");
        Assert.NotEqual(Program.ExitOk, exit);
        Assert.Equal(ErrorCodes.UsageInvalidArgument, root["error"]!["code"]!.GetValue<string>());
        Assert.Equal("adapter.not_found", root["error"]!["details"]!["hostError"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void PluginFeaturesAreUnsupportedButPixFeaturesWork()
    {
        if (Ready("fixture-gpu.wpix", l2: false) is not var (capture, amd)) throw new FixtureUnavailableException("Required fixture, host or AMD adapter unavailable.");
        string ws = Ws();
        string[] onAmd = { "--adapter-id", amd, "--analysis-flags", "ignore-incompatibilities" };

        // G4.5: pipeline statistics work; live shader profiling has no plugin.
        var stats = Data(new[] { "gpu.shader-stats", "--capture", capture, "--workspace", ws, "--global-id", "6" }.Concat(onAmd).ToArray());
        uint Counter(string name) => stats["invocationCounts"]!["counters"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!["value"]!.GetValue<uint>();
        Assert.Equal((3u, 8192u), (Counter("VS Invocations"), Counter("PS Invocations")));
        Assert.Equal("unsupported_by_adapter", stats["profiling"]!["state"]!.GetValue<string>());
        Assert.Contains("a GPU Plugin wasn't found for the current GPU", stats["profiling"]!["pixReason"]!.GetValue<string>(), StringComparison.Ordinal);

        // G5.2: the occupancy catalog itself is a plugin feature (0x8ABC0009), not the permission gate.
        var (occ, occExit) = Run(new[] { "gpu.occupancy", "--capture", capture, "--workspace", ws, "--collect", "false" }.Concat(onAmd).ToArray());
        Assert.NotEqual(Program.ExitOk, occExit);
        Assert.Equal(ErrorCodes.FeatureUnsupportedByAdapter, occ["error"]!["code"]!.GetValue<string>());
        Assert.Equal("0x8ABC0009", occ["error"]!["details"]!["hostError"]!["details"]!["hresult"]!.GetValue<string>());

        // G5.4: PIX's 9 experiments, none from a plugin; Quad Histogram equals the RTX 5080 oracle.
        var dr = Data(new[] { "gpu.drpix", "--capture", capture, "--workspace", ws, "--help-text", "false", "--experiments", "Quad Histogram" }.Concat(onAmd).ToArray());
        Assert.Equal((9, 0), (dr["bySource"]!["pix"]!.GetValue<int>(), dr["bySource"]!["gpu-plugin"]!.GetValue<int>()));
        var qh = Assert.Single(dr["run"]!["results"]!.AsArray())!;
        Assert.Equal("ok", qh["state"]!.GetValue<string>());
        var total = qh["metrics"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == "Total Quads" && m["valueLabel"]!.GetValue<string>() == "Count")!;
        Assert.Equal(2112ul, total["value"]!["value"]!.GetValue<ulong>());
    }
}
