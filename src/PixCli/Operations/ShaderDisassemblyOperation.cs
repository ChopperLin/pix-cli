using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.13: PIX's shader viewer IL / ISA tabs for the shaders of one work item: IL disassembly (DXIL or
/// DXBC as PIX prints it) with its IL↔HLSL mappings, ISA per hardware stage where the analysis
/// adapter's GPU plugin provides it (GPU↔IL↔HLSL mappings), per-resource GPU instruction offsets,
/// compile options, compilation statistics, IL type and the shader / root-signature blobs. Full texts,
/// blobs and mappings are written to the run directory; stdout carries a bounded summary plus one paged
/// text (IL or one ISA) with the HLSL lines mapped to each line. L2, build-pinned. Replays.
/// </summary>
internal sealed class GpuShaderDisassemblyOperation : IOperation
{
    private static readonly string[] Texts = { "il", "isa", "none" };

    public OperationSpec Spec { get; } = new(
        "gpu.shader-disassembly",
        "Shader IL / ISA at one draw/dispatch: IL disassembly (DXIL/DXBC) and ISA where the analysis adapter's driver or GPU plugin provides it (--adapter-id), with IL/ISA-to-HLSL line mappings, resource uses per GPU instruction, compile options, compilation stats and IL type; one text paged by line, full texts/blobs/mappings written to the run directory. L2 (PIX internal requests, build-pinned). Replays.",
        "atom", "writesLocalArtifacts", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, DrawTarget.GlobalId, DrawTarget.ExpectName,
            new ParameterSpec("stage", "string", false, "Only the shader of this stage (vs, ps, cs, hs, ds, gs, as, ms, or PIX's stage name); needed for --text when the work item has several shaders."),
            new ParameterSpec("shader-id", "int", false, "Only this shader (gpu.shader-references / gpu.state shaders[].shaderId)."),
            new ParameterSpec("text", "string", false, "Text paged by line: il, isa or none.", "il"),
            new ParameterSpec("isa-index", "int", false, "Which ISA (hardware stage) entry --text isa pages.", "0"),
            Page.CursorParameter, Page.LimitParameter, GpuApi.QueueId,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuReplayCheckOperation.AdapterId,
            GpuPixtool.Timeout,
        },
        new[] { "G2.13" });

    private static readonly Dictionary<string, string> StageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vs"] = "VS", ["ps"] = "PS", ["cs"] = "CS", ["hs"] = "HS", ["ds"] = "DS", ["gs"] = "GS", ["as"] = "AS", ["ms"] = "MS",
    };

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_SHADER_REFS + PIX_OP_GET_SHADER_DATA + PIX_OP_GET_SHADER_IL_DISASSEMBLY (ShaderRecordRequest)");
        ulong? shaderId = GpuShaderReferencesOperation.Optional(context, "shader-id");
        string? stageArg = context.Args.Get("stage");
        string? stage = stageArg == null ? null : StageAliases.GetValueOrDefault(stageArg, stageArg.ToUpperInvariant());
        string text = (context.Args.Get("text") ?? "il").ToLowerInvariant();
        if (!Texts.Contains(text)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--text must be one of {string.Join(", ", Texts)}.");
        int isaIndex = context.GetInt("isa-index", 0, 0, 63);
        var page = Page.From(context);
        bool ignore = GpuL2.IgnoreIncompatibilities(context);

        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var ev = DrawTarget.Resolve(context, run, out uint gid);
        GpuL2.LabelEventSource(context);
        var request = new JsonObject { ["op"] = "gpu.shader-disassembly", ["globalId"] = gid, ["ignoreIncompatibilities"] = ignore };
        if (shaderId != null) request["shaderIds"] = new JsonArray(shaderId.Value);
        GpuL2.AdapterId(context, request);
        var data = GpuL2.Request(context, run, "shader-disassembly", request);

        var atGid = data["shadersAtGlobalId"]!.AsArray().Select(s => s!.AsObject()).ToList();
        var shaders = data["shaders"]!.AsArray().Select(s => s!.AsObject())
            .Where(s => stage == null || string.Equals(s["stage"]!.GetValue<string>(), stage, StringComparison.OrdinalIgnoreCase)).ToList();
        if (shaders.Count == 0)
            throw new PixCliException(ErrorCodes.ResourceNotFound,
                $"PIX's shader references list no {(shaderId != null ? "shader " + shaderId : stage != null ? stage + " shader" : "shader")} at Global ID {gid}.", null,
                new JsonObject { ["shadersAtGlobalId"] = new JsonArray(atGid.Select(s => (JsonNode)s.DeepClone()).ToArray()) });

        string dir = Path.Combine(run.RunDirectory, "shader-disassembly");
        Directory.CreateDirectory(dir);
        var summaries = new JsonArray();
        foreach (var s in shaders) summaries.Add(Summarize(s, dir));

        JsonObject? paged = null;
        string? textNote = null;
        if (text != "none")
        {
            if (shaders.Count != 1) textNote = "Several shaders at this work item: pass --stage or --shader-id to page one shader's text.";
            else paged = PageText(shaders[0], text, isaIndex, page, out textNote);
        }
        return new JsonObject
        {
            ["event"] = ev,
            ["shadersAtGlobalId"] = new JsonArray(atGid.Select(s => (JsonNode)s.DeepClone()).ToArray()),
            ["shaders"] = summaries,
            ["text"] = paged,
            ["textNote"] = textNote,
            ["artifactDirectory"] = Path.GetFullPath(dir),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "PIX's shader viewer facts for the original capture (no edits). il.text is PIX's IL disassembly (DXIL as LLVM IR or DXBC assembly); "
                + "isa.items[] lists the GPU disassemblies PIX returned for the analysis adapter (session.analysisAdapter; the text comes from its driver or GPU plugin, "
                + "PIX may report hardwareStage NONE for real ISA); isa.state: available | unsupported_by_adapter (PIX's placeholder text, pixMessage) | empty_from_adapter | none_from_adapter. "
                + "mappings.state and resourceUses.state: available | none_reported (PIX returned an empty list) | unavailable (PIX's mapping result failed); an empty list is never 'no uses'. "
                + "Mappings are PIX's: il.line and gpu.line are 0-based line numbers of the respective text as PIX reports them; text items use 1-based 'line'. "
                + "hlsl lines are 1-based source lines; lineStart 0 or a missing path means no source mapping (no PDB). Full texts, blobs and mappings are in artifactDirectory.",
        };
    }

    private static JsonObject Summarize(JsonObject s, string dir)
    {
        ulong id = s["shaderId"]!.GetValue<ulong>();
        string prefix = Path.Combine(dir, $"shader-{id}");
        var o = new JsonObject { ["shaderId"] = id, ["stage"] = s["stage"]!.DeepClone(), ["stageIndex"] = s["stageIndex"]?.DeepClone() };
        var d = s["data"]!.AsObject();
        string? ilType = null;
        if (d["state"]!.GetValue<string>() != "ok")
        {
            o["shaderData"] = d.DeepClone();
        }
        else
        {
            byte[] blob = Convert.FromBase64String(d["shaderBlob"]!.GetValue<string>());
            byte[] rs = Convert.FromBase64String(d["rootSignatureBlob"]!.GetValue<string>());
            var container = Container(blob);
            ilType = d["compileOptions"]!["ilType"]!.GetValue<string>();
            o["ilType"] = ilType;
            o["containerIlType"] = container["ilType"]!.DeepClone();
            o["compileOptions"] = d["compileOptions"]!.DeepClone();
            o["isFullPdb"] = d["isFullPdb"]!.DeepClone();
            string? stats = d["compilationStats"]?.GetValue<string>();
            o["compilationStats"] = stats == null ? null : Bounded(stats, prefix + ".stats.txt", 4000);
            o["shaderBlob"] = Blob(blob, prefix + (container["ilType"]?.GetValue<string>() == "DXIL" ? ".dxil" : ".dxbc"), container);
            o["rootSignatureBlob"] = Blob(rs, prefix + ".rootsig.bin", null);
            o["instructionSetHelpUrl"] = d["instructionSetHelpUrl"]?.DeepClone();
            o["hasWellKnownGpuDisassemblyFormat"] = d["hasWellKnownGpuDisassemblyFormat"]!.DeepClone();
            o["gpuInstructionMappingResult"] = d["instructionMappingResult"]!.DeepClone();
            var isa = d["isa"]!.AsArray();
            // 2610.28 on a non-participating driver (RTX 5080 fixture and game): one entry, stage NONE,
            // address 0, no mappings, text "GPU disassembly requires a participating driver".
            // AMD Radeon iGPU (driver 32.0.13031.8021, no GPU plugin loaded): the driver's own ISA text, also one
            // entry with stage NONE and address 0; for the mesh pipeline (modern fixture GID 17) the text is empty.
            bool single = isa.Count == 1 && isa[0]!["hardwareStage"]!.GetValue<string>() == "NONE" && isa[0]!["address"]!.GetValue<ulong>() == 0
                && isa[0]!["mappings"]!.AsArray().Count == 0;
            bool empty = isa.Count > 0 && isa.All(x => x!["text"]!.GetValue<string>().Trim().Length == 0);
            bool placeholder = single && !empty && !isa[0]!["text"]!.GetValue<string>().Trim().Contains('\n');
            bool mapped = d["instructionMappingResult"]!["hresult"]!.GetValue<string>() == "0x00000000";
            o["isa"] = new JsonObject
            {
                ["state"] = isa.Count == 0 ? "none_from_adapter" : empty ? "empty_from_adapter" : placeholder ? "unsupported_by_adapter" : "available",
                ["pixMessage"] = placeholder ? isa[0]!["text"]!.GetValue<string>().Trim() : null,
                ["items"] = new JsonArray(isa.Select((x, i) =>
                {
                    string t = x!["text"]!.GetValue<string>();
                    string path = $"{prefix}.isa{i}.txt";
                    File.WriteAllText(path, t, new UTF8Encoding(false));
                    var maps = x["mappings"]!.AsArray();
                    WriteJson($"{prefix}.isa{i}.mappings.json", maps);
                    return (JsonNode)new JsonObject
                    {
                        ["index"] = i,
                        ["hardwareStage"] = x["hardwareStage"]!.DeepClone(),
                        ["description"] = x["description"]!.DeepClone(),
                        ["address"] = x["address"]!.DeepClone(),
                        ["text"] = TextFacts(t, path),
                        ["mappings"] = MappingFacts(maps, $"{prefix}.isa{i}.mappings.json",
                            maps.Count > 0 ? "available" : mapped ? "none_reported" : "unavailable"),
                    };
                }).ToArray()),
            };
            var uses = d["resourceUses"]!.AsArray();
            o["resourceUses"] = new JsonObject
            {
                // PIX returns the list empty both when the shader uses no resources and when the adapter provides
                // no GPU instruction offsets (RTX 5080 placeholder, AMD iGPU without plugin): never read 0 as "none used".
                ["state"] = uses.Count > 0 ? "available" : "none_reported",
                ["total"] = uses.Count,
                ["items"] = new JsonArray(uses.Take(64).Select(u => (JsonNode)new JsonObject
                {
                    ["slotLabel"] = u!["slotLabel"]!.DeepClone(),
                    ["stage"] = u["stage"]!.DeepClone(),
                    ["binding"] = u["binding"]!.DeepClone(),
                    ["space"] = u["space"]!.DeepClone(),
                    ["index"] = u["index"]!.DeepClone(),
                    ["gpuInstructionOffsetCount"] = u["gpuInstructionOffsets"]!.AsArray().Count,
                    ["gpuInstructionOffsets"] = new JsonArray(u["gpuInstructionOffsets"]!.AsArray().Take(32).Select(v => v!.DeepClone()).ToArray()),
                }).ToArray()),
                ["truncated"] = uses.Count > 64,
            };
            if (uses.Count > 0) WriteJson(prefix + ".resource-uses.json", uses);
        }
        var il = s["il"]!.AsObject();
        if (il["state"]!.GetValue<string>() != "ok") o["il"] = il.DeepClone();
        else
        {
            string t = il["text"]!.GetValue<string>();
            File.WriteAllText(prefix + ".il.txt", t, new UTF8Encoding(false));
            var maps = il["mappings"]!.AsArray();
            WriteJson(prefix + ".il.mappings.json", maps);
            o["il"] = new JsonObject
            {
                ["state"] = "ok",
                ["ilType"] = ilType,
                ["text"] = TextFacts(t, prefix + ".il.txt"),
                ["mappingResult"] = il["mappingResult"]!.DeepClone(),
                ["mappings"] = MappingFacts(maps, prefix + ".il.mappings.json",
                    maps.Count > 0 ? "available" : il["mappingResult"]!["hresult"]!.GetValue<string>() == "0x00000000" ? "none_reported" : "unavailable"),
            };
        }
        return o;
    }

    /// <summary>One text paged by 1-based line, each line with the HLSL lines PIX maps to it.</summary>
    private static JsonObject? PageText(JsonObject s, string kind, int isaIndex, Page page, out string? note)
    {
        note = null;
        string text;
        JsonArray maps;
        string lineKey;
        if (kind == "il")
        {
            var il = s["il"]!.AsObject();
            if (il["state"]!.GetValue<string>() != "ok") { note = "PIX returned no IL disassembly (see shaders[].il)."; return null; }
            text = il["text"]!.GetValue<string>();
            maps = il["mappings"]!.AsArray();
            lineKey = "il";
        }
        else
        {
            var d = s["data"]!.AsObject();
            var isa = d["state"]!.GetValue<string>() == "ok" ? d["isa"]!.AsArray() : new JsonArray();
            if (isaIndex >= isa.Count) { note = $"No ISA entry {isaIndex}: the GPU plugin returned {isa.Count}."; return null; }
            text = isa[isaIndex]!["text"]!.GetValue<string>();
            maps = isa[isaIndex]!["mappings"]!.AsArray();
            lineKey = "gpu";
        }
        var byLine = new Dictionary<int, SortedSet<int>>();
        foreach (var m in maps)
        {
            int line = m![lineKey]!["line"]!.GetValue<int>();
            int hs = m["hlsl"]!["lineStart"]!.GetValue<int>(), he = m["hlsl"]!["lineEnd"]!.GetValue<int>();
            if (hs <= 0) continue;
            if (!byLine.TryGetValue(line, out var set)) byLine[line] = set = new SortedSet<int>();
            for (int h = hs; h <= Math.Max(hs, he) && h < hs + 256; h++) set.Add(h);
        }
        var lines = SplitLines(text);
        var o = new JsonObject { ["shaderId"] = s["shaderId"]!.DeepClone(), ["kind"] = kind };
        if (kind == "isa") o["isaIndex"] = isaIndex;
        var p = page.Apply(lines.Select((t, i) => (Text: t, Index: i)).ToList(), l => new JsonObject
        {
            ["line"] = l.Index + 1,
            ["text"] = l.Text,
            ["hlslLines"] = byLine.TryGetValue(l.Index, out var set) ? new JsonArray(set.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()) : null,
        }, "lines");
        foreach (var kv in p) o[kv.Key] = kv.Value?.DeepClone();
        return o;
    }

    private static List<string> SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static JsonObject TextFacts(string t, string path) => new()
    {
        ["lines"] = SplitLines(t).Count,
        ["chars"] = t.Length,
        ["sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t))),
        ["path"] = Path.GetFullPath(path),
    };

    private static JsonObject MappingFacts(JsonArray maps, string path, string state)
    {
        var hlsl = maps.Where(m => m!["hlsl"]!["lineStart"]!.GetValue<int>() > 0).ToList();
        return new JsonObject
        {
            ["state"] = state,
            ["count"] = maps.Count,
            ["withHlslLine"] = hlsl.Count,
            ["hlslFiles"] = new JsonArray(hlsl.Select(m => m!["hlsl"]!["path"]?.GetValue<string>()).Where(p => p != null).Distinct().OrderBy(p => p, StringComparer.Ordinal).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            ["withCallstack"] = maps.Count(m => m!["callstack"] != null),
            ["path"] = Path.GetFullPath(path),
        };
    }

    private static JsonObject Bounded(string text, string path, int max)
    {
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return new JsonObject
        {
            ["text"] = text.Length <= max ? text : text[..max],
            ["chars"] = text.Length,
            ["truncated"] = text.Length > max,
            ["path"] = Path.GetFullPath(path),
        };
    }

    private static JsonObject Blob(byte[] bytes, string path, JsonObject? container)
    {
        var o = new JsonObject { ["bytes"] = bytes.Length, ["sha256"] = bytes.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(bytes)) };
        if (bytes.Length > 0)
        {
            File.WriteAllBytes(path, bytes);
            o["path"] = Path.GetFullPath(path);
        }
        if (container != null) o["container"] = container;
        return o;
    }

    private static void WriteJson(string path, JsonNode node) =>
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), new UTF8Encoding(false));

    /// <summary>
    /// DXBC container (also used for DXIL): "DXBC", 16-byte digest, u16 major/minor, u32 size, u32 part count,
    /// u32 offsets[]; each part: fourcc + u32 size. IL type from the parts: DXIL (DXIL/ILDB) or DXBC (SHEX/SHDR).
    /// </summary>
    internal static JsonObject Container(byte[] b)
    {
        var o = new JsonObject();
        if (b.Length < 32 || Encoding.ASCII.GetString(b, 0, 4) != "DXBC")
        {
            o["format"] = b.Length == 0 ? "empty" : "unknown";
            o["ilType"] = null;
            return o;
        }
        uint size = BitConverter.ToUInt32(b, 24), count = BitConverter.ToUInt32(b, 28);
        var parts = new JsonArray();
        var names = new List<string>();
        for (uint i = 0; i < count && 32 + 4 * (i + 1) <= b.Length; i++)
        {
            uint off = BitConverter.ToUInt32(b, (int)(32 + 4 * i));
            if (off + 8 > b.Length) break;
            string fourcc = Encoding.ASCII.GetString(b, (int)off, 4);
            names.Add(fourcc);
            parts.Add(new JsonObject { ["fourcc"] = fourcc, ["bytes"] = BitConverter.ToUInt32(b, (int)off + 4) });
        }
        o["format"] = "dxbc-container";
        o["declaredBytes"] = size;
        o["parts"] = parts;
        o["ilType"] = names.Contains("DXIL") || names.Contains("ILDB") ? "DXIL" : names.Contains("SHEX") || names.Contains("SHDR") ? "DXBC" : null;
        return o;
    }
}
