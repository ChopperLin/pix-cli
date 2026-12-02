using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;
using PixCli.Host;
using PixCli.Operations;
using PixCli.Tools;
using Xunit;

namespace PixCli.Tests;

/// <summary>Capture-free facts of batch R: section classification (absent vs empty), flag decoding, registry.</summary>
public class DumpSectionTests
{
    private static JsonObject Summary(params (string Section, string Availability, bool Present)[] entries) => new()
    {
        ["content"] = new JsonArray(entries.Select(e => (JsonNode)new JsonObject
        {
            ["section"] = e.Section,
            ["command"] = "x",
            ["availability"] = e.Availability,
            ["present"] = e.Present,
        }).ToArray()),
    };

    [Fact]
    public void AbsentIsNeverEmpty()
    {
        var s = Summary(("Page Faults", "absent", false));
        var c = DumpSection.Classify(s, "Page Faults", 0);
        Assert.Equal(DumpSection.StateAbsent, c.State);
        Assert.False(c.HasData);
    }

    [Fact]
    public void PresentWithZeroUnfilteredItemsIsEmpty()
    {
        var s = Summary(("Resources", "0 resources", true));
        Assert.Equal(DumpSection.StateEmpty, DumpSection.Classify(s, "Resources", 0).State);
        Assert.Equal(DumpSection.StatePresent, DumpSection.Classify(s, "Resources", null).State); // filtered: stays present
        Assert.Equal(0, DumpSection.Classify(s, "Resources", 0).AvailabilityCount);
    }

    [Fact]
    public void UnknownStaysUnknownUnlessItemsAreListed()
    {
        var s = Summary(("Queues / Events", "unknown", false));
        Assert.Equal(DumpSection.StateUnknown, DumpSection.Classify(s, "Queues / Events", 0).State);
        Assert.Equal(DumpSection.StatePresent, DumpSection.Classify(s, "Queues / Events", 3).State);
        Assert.Equal(DumpSection.StateUnknown, DumpSection.Classify(s, "Not In Map", 5).State);
    }

    [Fact]
    public void ParseFailedIsDistinct()
    {
        var s = Summary(("GPU State", "parse-failed", false));
        Assert.Equal(DumpSection.StateParseFailed, DumpSection.Classify(s, "GPU State", null).State);
    }

    [Fact]
    public void AvailabilityCountIsParsed()
    {
        var s = Summary(("API Objects", "68 objects", true));
        Assert.Equal(68, DumpSection.Classify(s, "API Objects", 68).AvailabilityCount);
    }

    [Fact]
    public void DeviceFlagsDecodeNamedAndUnnamedBits()
    {
        var d = DumpFileDetailsOperation.DecodeFlags(JsonValue.Create("1073742080"));
        Assert.Equal("0x40000100", d["hex"]!.GetValue<string>());
        Assert.Equal("D3D12_DEVICE_FLAG_SHADER_INSTRUMENTATION_ENABLED", Assert.Single(d["names"]!.AsArray())!.GetValue<string>());
        Assert.Equal("0x40000000", d["unnamedBits"]!.GetValue<string>());
        Assert.Equal("unknown", DumpFileDetailsOperation.DecodeFlags(JsonValue.Create("x"))["state"]!.GetValue<string>());
    }

    [Fact]
    public void UnnamedPlaceholderBecomesNull()
    {
        Assert.Null(DumpAtoms.Name(JsonValue.Create("(unnamed)")));
        Assert.Null(DumpAtoms.Name(JsonValue.Create("")));
        Assert.Equal("FixtureDepth", DumpAtoms.Name(JsonValue.Create("FixtureDepth"))!.GetValue<string>());
    }

    [Theory]
    [InlineData("dump.summary", "D1")]
    [InlineData("dump.dred", "D2")]
    [InlineData("dump.queues", "D1")]
    [InlineData("dump.events", "D2")]
    [InlineData("dump.page-faults", "D3")]
    [InlineData("dump.waves", "D4")]
    [InlineData("dump.shader", "D5")]
    [InlineData("dump.resources", "D6")]
    [InlineData("dump.api-objects", "D7")]
    [InlineData("dump.gpu-state", "D8")]
    [InlineData("dump.file-details", "D9")]
    [InlineData("dump.journal", "D1")]
    [InlineData("dump.blobs", "D10")]
    public void OperationIsDescribedWithItsRow(string op, string row)
    {
        var (text, exit) = Program.Run(new[] { "describe", op });
        Assert.Equal(Program.ExitOk, exit);
        Assert.Contains(row, text);
        Assert.Contains("\"source\":\"dxdmp\"", text);
    }

    [Fact]
    public void TruncatedDumpIsCaptureInvalid()
    {
        try { PixLocator.ResolveAdmitted(null); } catch (PixCliException ex) { throw new FixtureUnavailableException(ex.Message); }
        string dir = Directory.CreateTempSubdirectory("pix-cli-r-").FullName;
        string path = Path.Combine(dir, "x.dxdmp");
        File.WriteAllBytes(path, new byte[] { 0x6D, 0x44, 0x70, 0x47, 1, 0, 0, 0 }.Concat(new byte[200]).ToArray());
        var (text, exit) = Program.Run(new[] { "dump.summary", "--dump", path, "--workspace", dir });
        Assert.Equal(Program.ExitOperationFailed, exit);
        var err = JsonNode.Parse(text)!["error"]!;
        Assert.Equal(ErrorCodes.CaptureInvalid, err["code"]!.GetValue<string>());
        Assert.Equal("E_PIX_DUMP_TRUNCATED", err["details"]!["pixError"]!.GetValue<string>());
    }

    [Fact]
    public void GpuCaptureIsRefusedAsWrongKind()
    {
        try { PixLocator.ResolveAdmitted(null); } catch (PixCliException ex) { throw new FixtureUnavailableException(ex.Message); }
        string dir = Directory.CreateTempSubdirectory("pix-cli-r-").FullName;
        string path = Path.Combine(dir, "x.wpix");
        File.WriteAllBytes(path, "GFXA\0\0\0\0GFXB"u8.ToArray());
        var (text, exit) = Program.Run(new[] { "dump.summary", "--dump", path, "--workspace", dir });
        Assert.Equal(Program.ExitOperationFailed, exit);
        Assert.Contains(ErrorCodes.CaptureWrongKind, text);
    }
}

/// <summary>
/// Batch R: D1-D10 against the real WER DX dump of a PIX replay of fixtures/d3d12-fixture (RTX 5080,
/// driver 32.0.16.1742, minimal fidelity). Oracles: the fixture source (object names), DxDmp.exe and
/// the PIX API's IPixDxDumpFileDocument (independent path through pixapi.dll). Static reads only.
/// </summary>
public class DumpFixtureTests
{
    private const string Sha = "321a6b4f6219317bd460c0305812f2afe7ef74ae6654325cc3b5dbba67a73619";

    // Names the replay gives its objects that come from main.cpp (FixtureDevice / DirectQueue /
    // CommandList / heaps / BackBuffer0 / CheckerUpload are not live under these names in the replay).
    private static readonly string[] FixtureResources =
        { "FixtureConstants", "FixtureOffscreenRT", "FixtureBackBuffer1", "FixtureTriangleVB", "FixtureCheckerTex", "FixtureDepth", "FixtureComputeOut" };
    private static readonly string[] FixtureObjects =
        { "FixtureAllocator", "FixtureTrianglePSO", "FixtureComputePSO", "FixtureRootSignature", "FixtureFence" };

    private static string? Dump()
    {
        string? path = FixtureOracleTests.FixturePath(Path.Combine("dxdmp", "WinPixEngineHost-2026-11-20-07-18-48.dxdmp"));
        if (path == null) return null;
        try { PixLocator.ResolveAdmitted(null); } catch (PixCliException) { return null; }
        return path;
    }

    private static string Ws() => Directory.CreateTempSubdirectory("pix-cli-ws-").FullName;

    private static (JsonNode Data, JsonNode Envelope) Run(params string[] args)
    {
        var (text, exit) = Program.Run(args);
        Assert.True(exit == Program.ExitOk, text);
        var env = JsonNode.Parse(text)!;
        return (env["data"]!, env);
    }

    private static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private static HashSet<string> MainCppNames()
    {
        string? main = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null && main == null; dir = dir.Parent)
        {
            string c = Path.Combine(dir.FullName, "fixtures", "d3d12-fixture", "main.cpp");
            if (File.Exists(c)) main = c;
        }
        Assert.NotNull(main);
        string src = File.ReadAllText(main!);
        var names = Regex.Matches(src, "L\"(Fixture[A-Za-z0-9]*)\"").Select(m => m.Groups[1].Value).ToHashSet();
        // FixtureBackBuffer + index (std::to_wstring(i)) for the two swap-chain buffers.
        if (names.Remove("FixtureBackBuffer")) { names.Add("FixtureBackBuffer0"); names.Add("FixtureBackBuffer1"); }
        return names;
    }

    [Fact]
    public void SummaryIsTheHangBucketAndClassifiesEverySection()
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (d, env) = Run("dump.summary", "--dump", dump, "--workspace", Ws());
        Assert.Equal(Sha, d["dumpKey"]!["sha256"]!.GetValue<string>());
        Assert.Equal(9592, d["dumpKey"]!["bytes"]!.GetValue<long>());
        Assert.Equal("WinPIX_release_2610.28001", d["dumpKey"]!["pixBuild"]!.GetValue<string>());
        Assert.Equal("1.0.2610.28001", env["provenance"]!["dxdmp"]!["fileVersion"]!.GetValue<string>());
        Assert.Equal("dxdmp", env["provenance"]!["source"]!.GetValue<string>());
        Assert.True(env["provenance"]!["dumpCopy"]!["unchangedAfterRun"]!.GetValue<bool>());
        Assert.Equal("hang", d["crash"]!["crashType"]!.GetValue<string>());
        Assert.Equal("Device Hang (TDR)", d["crash"]!["errorBucket"]!.GetValue<string>());
        Assert.Equal("D3D12_DEVICE_ERROR_DEVICE_HUNG", d["crash"]!["deviceErrorCode"]!.GetValue<string>());
        Assert.Null(d["crash"]!["documentationLink"]);
        Assert.Equal("NVIDIA GeForce RTX 5080", d["adapter"]!["description"]!.GetValue<string>());
        Assert.Equal("32.0.16.1742", d["adapter"]!["driverVersion"]!.GetValue<string>());
        Assert.Equal("absent", d["driverBlob"]!["state"]!.GetValue<string>());

        var states = d["sections"]!.AsArray().ToDictionary(s => s!["section"]!.GetValue<string>(), s => s!["state"]!.GetValue<string>());
        Assert.Equal(new Dictionary<string, string>
        {
            ["DRED"] = "absent", ["Page Faults"] = "absent", ["Shader Waves"] = "absent", ["Resources"] = "present",
            ["API Objects"] = "present", ["Queues / Events"] = "unknown", ["GPU State"] = "absent", ["GPU Status"] = "absent",
            ["Application Blobs"] = "absent", ["D3D12 Journal"] = "present",
        }, states);
        // DxDmp prints waveCount 0 for the absent section: pix-cli reports no count.
        Assert.Equal("absent", d["counts"]!["waves"]!["state"]!.GetValue<string>());
        Assert.Null(d["counts"]!["waves"]!["value"]);
        Assert.Equal("unknown", d["counts"]!["queues"]!["state"]!.GetValue<string>());
        Assert.Equal(Sha, Hash(dump));
    }

    [Theory]
    [InlineData("dump.page-faults", "pageFaults", "absent")]
    [InlineData("dump.waves", "waves", "absent")]
    [InlineData("dump.blobs", "blobs", "absent")]
    [InlineData("dump.queues", "queues", "unknown")]
    [InlineData("dump.events", "events", "unknown")]
    public void SectionsWithoutDataAreNotEmptyLists(string op, string itemsName, string state)
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (d, _) = Run(op, "--dump", dump, "--workspace", Ws());
        Assert.Equal(state, d["state"]!.GetValue<string>());
        Assert.Equal(state, d["section"]!["state"]!.GetValue<string>());
        Assert.True(d.AsObject().ContainsKey(itemsName));
        Assert.Null(d[itemsName]);
        Assert.Null(d["total"]);
        // DxDmp itself answered an empty list: that is kept only as evidence.
        Assert.Equal(0, (d["dxdmpReturned"]!["totalCount"] ?? d["dxdmpReturned"]!["queueTotalCount"])!.GetValue<long>());
    }

    [Fact]
    public void DredGpuStateShaderAndBlobExtractionAreAbsent()
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (dred, _) = Run("dump.dred", "--dump", dump, "--workspace", Ws());
        Assert.Equal("absent", dred["state"]!.GetValue<string>());
        Assert.Null(dred["autoBreadcrumbs"]);
        Assert.Null(dred["pageFault"]);
        Assert.Contains("does not contain DRED", dred["unavailableReason"]!.GetValue<string>());

        var (gpu, _) = Run("dump.gpu-state", "--dump", dump, "--workspace", Ws());
        Assert.Equal("absent", gpu["gpuState"]!["state"]!.GetValue<string>());
        Assert.Null(gpu["gpuState"]!["tables"]);
        Assert.Equal("absent", gpu["gpuStatus"]!["state"]!.GetValue<string>());
        Assert.Null(gpu["gpuStatus"]!["text"]);

        var (shader, _) = Run("dump.shader", "--dump", dump, "--wave", "0", "--workspace", Ws());
        Assert.Equal("absent", shader["state"]!.GetValue<string>());
        Assert.Null(shader["shader"]);

        string ws = Ws();
        string outDir = Path.Combine(ws, "blobs-out");
        var (blobs, env) = Run("dump.blobs", "--dump", dump, "--out-dir", outDir, "--workspace", ws);
        Assert.Equal("absent", blobs["extraction"]!["state"]!.GetValue<string>());
        Assert.Equal(0, blobs["extraction"]!["written"]!.GetValue<int>());
        Assert.False(Directory.Exists(outDir));
        Assert.Contains("--out-dir", env["provenance"]!["effects"]!.GetValue<string>());
        Assert.Equal(Sha, Hash(dump));
    }

    [Fact]
    public void ResourcesCarryTheFixtureNamesAndResolveAnAddress()
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (d, _) = Run("dump.resources", "--dump", dump, "--workspace", Ws(), "--limit", "50");
        Assert.Equal("present", d["state"]!.GetValue<string>());
        Assert.Equal(12, d["total"]!.GetValue<int>());
        var items = d["resources"]!.AsArray().Select(r => r!.AsObject()).ToList();
        var named = items.Select(r => r["name"]?.GetValue<string>()).OfType<string>().ToList();
        Assert.Equal(FixtureResources.OrderBy(n => n), named.OrderBy(n => n));
        Assert.Subset(MainCppNames(), named.ToHashSet());
        Assert.Equal(5, items.Count(r => r["name"] == null));
        var constants = items.Single(r => r["name"]?.GetValue<string>() == "FixtureConstants");
        Assert.Equal(256, constants["sizeBytes"]!.GetValue<long>());
        Assert.Equal("D3D12_RESOURCE_DIMENSION_BUFFER", constants["dimension"]!.GetValue<string>());
        var vb = items.Single(r => r["name"]?.GetValue<string>() == "FixtureTriangleVB");
        Assert.Equal(60, vb["sizeBytes"]!.GetValue<long>()); // 3 vertices x 20 bytes (main.cpp)
        var depth = items.Single(r => r["name"]?.GetValue<string>() == "FixtureDepth");
        Assert.Equal("DXGI_FORMAT_D32_FLOAT", depth["format"]!.GetValue<string>());
        Assert.Equal("absent", depth["addressRange"]!.GetValue<string>());
        Assert.Null(depth["gpuVirtualAddress"]);

        ulong va = constants["gpuVirtualAddress"]!.GetValue<ulong>();
        var (hit, _) = Run("dump.resources", "--dump", dump, "--workspace", Ws(), "--address", $"0x{va + 16:X}");
        Assert.Equal(1, hit["total"]!.GetValue<int>());
        Assert.Equal("FixtureConstants", hit["resources"]![0]!["name"]!.GetValue<string>());
        var (miss, _) = Run("dump.resources", "--dump", dump, "--workspace", Ws(), "--address", "0x1");
        Assert.Equal("present", miss["state"]!.GetValue<string>()); // the section is present, the filter matched nothing
        Assert.Equal(0, miss["total"]!.GetValue<int>());
        Assert.Empty(miss["resources"]!.AsArray());
    }

    [Fact]
    public void ApiObjectsPageAndCarryTheFixtureNames()
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (d, _) = Run("dump.api-objects", "--dump", dump, "--workspace", Ws(), "--limit", "500");
        Assert.Equal(68, d["total"]!.GetValue<int>());
        var objs = d["objects"]!.AsArray().Select(o => o!.AsObject()).ToList();
        Assert.Equal(Enumerable.Range(0, 68), objs.Select(o => o["apiObjectId"]!.GetValue<int>()));
        var named = objs.Select(o => o["name"]?.GetValue<string>() ?? "").Where(n => n.StartsWith("Fixture", StringComparison.Ordinal)).ToHashSet();
        Assert.Equal(FixtureResources.Concat(FixtureObjects).ToHashSet(), named);
        Assert.Subset(MainCppNames(), named);
        Assert.Equal("STATE_OBJECT", objs.Single(o => o["name"]?.GetValue<string>() == "FixtureTrianglePSO")["type"]!.GetValue<string>());
        Assert.Equal(12, objs.Count(o => o["type"]!.GetValue<string>() == "RESOURCE"));

        var (p, _) = Run("dump.api-objects", "--dump", dump, "--workspace", Ws(), "--limit", "5", "--cursor", "65");
        Assert.Equal(3, p["returned"]!.GetValue<int>());
        Assert.Null(p["nextCursor"]);
        Assert.Equal(65, p["objects"]![0]!["apiObjectId"]!.GetValue<int>());
        var (p2, _) = Run("dump.api-objects", "--dump", dump, "--workspace", Ws(), "--limit", "5", "--cursor", "10");
        Assert.Equal("15", p2["nextCursor"]!.GetValue<string>());
        Assert.True(p2["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public void FileDetailsAndJournal()
    {
        string? dump = Dump();
        if (dump == null) throw new FixtureUnavailableException("Required fixture or host unavailable.");
        var (d, _) = Run("dump.file-details", "--dump", dump, "--workspace", Ws());
        Assert.Equal("28b44803-e4b2-11f1-8c6a-acf23c2614c0", d["file"]!["dumpGuid"]!.GetValue<string>());
        Assert.False(d["file"]!.AsObject().ContainsKey("filePath"));
        Assert.Equal("NVIDIA GeForce RTX 5080", d["adapter"]!["description"]!.GetValue<string>());
        Assert.Equal("0x10DE", d["adapter"]!["vendorId"]!.GetValue<string>());
        Assert.Equal("notSupported", d["featureCaps"]!["driverTier"]!.GetValue<string>());
        Assert.Equal("noOverhead", d["driverConfig"]!["overheadLevel"]!.GetValue<string>());
        // Replay device: shader instrumentation on, no debug layer, GBV or DRED flags.
        var names = d["deviceConfig"]!["flagsDecoded"]!["names"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "D3D12_DEVICE_FLAG_SHADER_INSTRUMENTATION_ENABLED" }, names);
        Assert.Equal("10.0.26100", d["os"]!["version"]!.GetValue<string>());
        Assert.Equal(1, d["cpu"]!["packageCount"]!.GetValue<int>());
        Assert.Equal("DDR5", d["memory"]!["memoryType"]!.GetValue<string>());

        var (j, _) = Run("dump.journal", "--dump", dump, "--workspace", Ws());
        Assert.Equal("present", j["state"]!.GetValue<string>());
        Assert.Equal(4, j["total"]!.GetValue<int>());
        Assert.Equal("Escape", j["entries"]![0]!["message"]!.GetValue<string>());
    }

    /// <summary>The PIX API's dump document (pixapi.dll, independent of DxDmp's JSON) gives the same facts.</summary>
    [Fact]
    public void PixApiDocumentAgreesWithDxDmp()
    {
        string? dump = Dump();
        if (dump == null || ApiHostRunner.Locate() == null) throw new FixtureUnavailableException("Required fixture or product host unavailable.");
        var install = PixLocator.ResolveAdmitted(null);
        string runDir = Ws();
        string copy = Path.Combine(runDir, "oracle.dxdmp");
        File.Copy(dump, copy);
        var api = new ApiHostRunner(install, runDir).Run("dxdump", new JsonObject { ["op"] = "dxdump.document", ["capture"] = copy }, TimeSpan.FromSeconds(120)).Data;
        Assert.Equal(Sha, Hash(copy));

        var (summary, _) = Run("dump.summary", "--dump", dump, "--workspace", Ws());
        Assert.Equal(summary["crash"]!["errorBucket"]!.GetValue<string>(), api["errorBucket"]!.GetValue<string>());
        Assert.Equal(summary["crash"]!["deviceErrorCode"]!.GetValue<string>(), api["deviceErrorCode"]!.GetValue<string>());
        Assert.Equal(summary["file"]!["dumpGuid"]!.GetValue<string>(), api["guid"]!.GetValue<string>());
        Assert.Equal(summary["file"]!["dumpVersion"]!.GetValue<int>(), api["version"]!.GetValue<int>());
        Assert.Equal(DateTimeOffset.Parse(summary["file"]!["creationTimeUtc"]!.GetValue<string>()), DateTimeOffset.Parse(api["creationTimeUtc"]!.GetValue<string>()));
        Assert.Equal(summary["crash"]!["briefDescription"]!.GetValue<string>(), api["briefSummary"]!.GetValue<string>());
        Assert.Null(api["documentationLink"]);
        // UMD version: PIX packs 32.0.16.1742 as four 16-bit fields.
        ulong v = api["adapter"]!["DriverVersion"]!.GetValue<ulong>();
        Assert.Equal(summary["adapter"]!["driverVersion"]!.GetValue<string>(), $"{v >> 48}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}");
        Assert.Equal("D3D12_DUMP_FILE_DRIVER_TIER_NOT_SUPPORTED", api["featureData"]!["DumpFileDriverTier"]!.GetValue<string>());

        var sections = api["sections"]!;
        // D6: same 12 resources, same order, names (null / "" = "(unnamed)"), GPU VA and size.
        var (res, _) = Run("dump.resources", "--dump", dump, "--workspace", Ws(), "--limit", "50");
        Assert.Equal("ok", sections["resources"]!["call"]!.GetValue<string>());
        Assert.Equal(12, sections["resources"]!["count"]!.GetValue<int>());
        var apiRes = sections["resources"]!["items"]!.AsArray();
        var cliRes = res["resources"]!.AsArray();
        for (int i = 0; i < 12; i++)
        {
            string? an = apiRes[i]!["name"]?.GetValue<string>();
            Assert.Equal(string.IsNullOrEmpty(an) ? null : an, cliRes[i]!["name"]?.GetValue<string>());
            ulong apiVa = apiRes[i]!["gpuVirtualAddress"]!.GetValue<ulong>(), apiSize = apiRes[i]!["sizeBytes"]!.GetValue<ulong>();
            if (apiVa == 0 && apiSize == 0) Assert.Equal("absent", cliRes[i]!["addressRange"]!.GetValue<string>());
            else
            {
                Assert.Equal(apiVa, cliRes[i]!["gpuVirtualAddress"]!.GetValue<ulong>());
                Assert.Equal(apiSize, cliRes[i]!["sizeBytes"]!.GetValue<ulong>());
            }
            Assert.Equal(apiRes[i]!["desc"]!["Dimension"]!.GetValue<string>(), cliRes[i]!["dimension"]!.GetValue<string>());
            Assert.Equal(apiRes[i]!["desc"]!["Format"]!.GetValue<string>(), cliRes[i]!["format"]!.GetValue<string>());
        }
        var checker = apiRes.Single(r => r!["name"]?.GetValue<string>() == "FixtureCheckerTex")!;
        Assert.Equal(64, checker["desc"]!["Width"]!.GetValue<int>()); // main.cpp: 64x64 checker

        // D7: same 68 objects, ids, names, types.
        var (objs, _) = Run("dump.api-objects", "--dump", dump, "--workspace", Ws(), "--limit", "500");
        Assert.Equal(68, sections["apiObjects"]!["count"]!.GetValue<int>());
        var apiObjs = sections["apiObjects"]!["items"]!.AsArray();
        var cliObjs = objs["objects"]!.AsArray();
        for (int i = 0; i < 68; i++)
        {
            Assert.Equal(apiObjs[i]!["apiObjectId"]!.GetValue<long>(), cliObjs[i]!["apiObjectId"]!.GetValue<long>());
            string? an = apiObjs[i]!["name"]?.GetValue<string>();
            Assert.Equal(string.IsNullOrEmpty(an) ? null : an, cliObjs[i]!["name"]?.GetValue<string>());
            Assert.Equal("PIX_API_OBJECT_TYPE_" + cliObjs[i]!["type"]!.GetValue<string>(), apiObjs[i]!["type"]!.GetValue<string>());
        }

        // Journal: same 4 entries.
        var (j, _) = Run("dump.journal", "--dump", dump, "--workspace", Ws());
        var apiJ = sections["journal"]!["items"]!.AsArray();
        Assert.Equal(4, apiJ.Count);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(apiJ[i]!["code"]!.GetValue<string>(), j["entries"]![i]!["category"]!.GetValue<string>());
            Assert.Equal(apiJ[i]!["message"]!.GetValue<string>(), j["entries"]![i]!["message"]!.GetValue<string>());
            Assert.Equal(apiJ[i]!["tickCount"]!.GetValue<long>(), j["entries"]![i]!["tickCount"]!.GetValue<long>());
        }

        // Absent driver-blob sections: the API fails with E_PIX_GPU_PLUGIN_NOT_FOUND, DxDmp lists nothing.
        foreach (var s in new[] { "queues", "pageFaults", "gpuStateTables" })
            Assert.Equal("0x8ABC0006", sections[s]!["error"]!["hresult"]!.GetValue<string>());
        Assert.Equal("0x8ABC0006", sections["shaderDebuggingData"]!["waves"]!["error"]!["hresult"]!.GetValue<string>());
        // Application blobs and DRED: the API itself does not separate absent from empty (count 0, DRED
        // 1.3 with no breadcrumbs and VA 0); DxDmp's content map says absent, which pix-cli reports.
        Assert.Equal(0, sections["applicationBlobs"]!["count"]!.GetValue<int>());
        Assert.Equal(0, api["dred"]!["breadcrumbNodes"]!["count"]!.GetValue<int>());
    }
}
