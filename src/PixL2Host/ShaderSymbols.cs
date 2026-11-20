using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.14: PIX's Shader Symbols view. PIX_OP_GET_SHADER_PDB_INFO (u32 n, u64[n] engine shader ids
/// = PIX API shader ids) answers one partial response per shader, parsed exactly as
/// ShaderBaseMultiRequest.GetShaderPdbInfos: shader id, compiler version, PDB HRESULT, original PDB
/// path, loaded-from path, load errors (file, HRESULT), source ids with their line tables, compile
/// options (IL type, target, entry, flags, semantic hash, defines, front/back-end compiler, via
/// DXIL). Source ids resolve to file names through PIX_OP_GET_SHADER_SOURCE_NAME_AND_TEXT (one
/// partial response per source: u64 id, path, text; only the path, length and line count are kept).
/// With request.pdbSearchPath PIX first runs PIX_OP_UPDATE_SHADER_PDB_SEARCH_PATH, as the GUI's
/// Resolve does; without it the answer is what PIX resolves on its own (embedded or recorded paths).
/// </summary>
internal static class ShaderSymbols
{
    private const int MaxShaders = 4096;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        string? searchPath = request["pdbSearchPath"]?.GetValue<string>();
        // PIX_OP_GET_SHADER_REFS answers E_PIX_ANALYSIS_NOT_RUNNING without a replay (fixture, 2610.28).
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? true;
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);

        var ids = (request["shaderIds"] as JsonArray)?.Select(v => v!.GetValue<ulong>()).Distinct().ToList();
        var refs = ShaderRefs(session);
        uint? atGid = request["globalId"]?.GetValue<uint>();
        if (atGid != null) ids = refs.Where(r => r.Value.Gids.Contains(atGid.Value)).Select(r => r.Key).OrderBy(i => i).ToList();
        ids ??= refs.Keys.OrderBy(i => i).ToList();
        if (ids.Count > MaxShaders) throw new HostException("host.usage", $"At most {MaxShaders} shaders per request.");

        JsonObject? search = null;
        if (searchPath != null)
        {
            var blob = new BlobBuilder().Append(0UL);
            blob.AppendUnicodeString(searchPath);
            blob.Append(0u);
            var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_UPDATE_SHADER_PDB_SEARCH_PATH, blob.ToBlob()), "PIX_OP_UPDATE_SHADER_PDB_SEARCH_PATH");
            var last = r.Chunks.LastOrDefault(c => c.Length > 0) ?? Array.Empty<byte>();
            var p = new BlobParser(last);
            search = new JsonObject { ["path"] = searchPath, ["responseBytes"] = last.Length };
            if (p.ParseStruct<int>(out int newResolved) && p.ParseStruct<int>(out int totalResolved) && p.ParseStruct<int>(out int totalUnresolved))
            {
                search["newlyResolved"] = newResolved;
                search["totalResolved"] = totalResolved;
                search["totalUnresolved"] = totalUnresolved;
            }
        }

        var shaders = new List<JsonObject>();
        if (ids.Count > 0)
        {
            var blob = new BlobBuilder().Append(ids.Count);
            foreach (var id in ids) blob.Append(id);
            var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_SHADER_PDB_INFO, blob.ToBlob()), "PIX_OP_GET_SHADER_PDB_INFO");
            // Partial responses carry one shader each; the final response is empty.
            foreach (var chunk in r.Chunks.Take(Math.Max(0, r.Chunks.Count - 1)))
                shaders.Add(Parse(chunk, refs));
            if (r.Chunks.Count > 0 && r.Chunks[^1].Length != 0)
                throw new HostException("l2.unexpected_shape", $"PIX_OP_GET_SHADER_PDB_INFO final response is {r.Chunks[^1].Length} bytes; expected none.");
        }

        var sourceIds = shaders.SelectMany(s => s["sources"]!.AsArray().Select(x => x!["sourceId"]!.GetValue<ulong>())).Distinct().OrderBy(x => x).ToList();
        var names = SourceNames(session, sourceIds);
        foreach (var s in shaders)
            foreach (var src in s["sources"]!.AsArray())
                if (names.TryGetValue(src!["sourceId"]!.GetValue<ulong>(), out var n)) src["file"] = n.DeepClone();

        return new JsonObject
        {
            ["requestedShaderIds"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            ["shaderRefCount"] = refs.Count,
            ["pdbSearch"] = search,
            ["shaders"] = new JsonArray(shaders.Cast<JsonNode>().ToArray()),
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>PIX_OP_GET_SHADER_REFS: shader id → (stage, Global ID count), the list PIX's Shader Sources view starts from.</summary>
    internal static Dictionary<ulong, (string Stage, int Uses, uint[] Gids, PixPipelineStage Raw)> ShaderRefs(Session session)
    {
        var req = session.Send(PixOpcode.PIX_OP_GET_SHADER_REFS, Array.Empty<byte>());
        var p = new BlobParser(req.ResponseBlob ?? Array.Empty<byte>());
        if (!p.ParseStruct<int>(out int n) || n < 0) throw new HostException("l2.unexpected_shape", "Shader reference list has no count.");
        var map = new Dictionary<ulong, (string, int, uint[], PixPipelineStage)>();
        for (int i = 0; i < n; i++)
        {
            if (!p.ParseStruct<ulong>(out ulong id) || !p.ParseStruct<PixPipelineStage>(out var stage) || !p.ParseStruct<int>(out int m) || m < 0)
                throw new HostException("l2.unexpected_shape", $"Shader reference {i} did not parse.");
            var gids = new GpuId[m];
            if (m > 0 && !p.ParseStructArray(gids)) throw new HostException("l2.unexpected_shape", $"Global IDs of shader reference {i} did not parse.");
            map[id] = (ActiveResources.Name(stage.Type, "PIX_PIPELINE_STAGE_"), m, gids.Select(g => (uint)(int)g).ToArray(), stage);
        }
        return map;
    }

    private static JsonObject Parse(byte[] chunk, Dictionary<ulong, (string Stage, int Uses, uint[] Gids, PixPipelineStage Raw)> refs)
    {
        var p = new BlobParser(chunk);
        HostException Bad(string what) => new("l2.unexpected_shape", $"Shader PDB info ({chunk.Length} bytes) did not parse at the {what} (offset {p.Offset}).");
        if (!p.ParseStruct<ulong>(out ulong id)) throw Bad("shader id");
        if (!p.ParseUnicodeString(out string compiler)) throw Bad("compiler version");
        if (!p.ParseStruct<int>(out int pdbHr)) throw Bad("PDB result");
        if (!p.ParseUnicodeString(out string originalPath)) throw Bad("original PDB path");
        if (!p.ParseUnicodeString(out string loadedPath)) throw Bad("loaded PDB path");
        if (!p.ParseStruct<uint>(out uint errCount)) throw Bad("load error count");
        var errors = new JsonArray();
        for (uint i = 0; i < errCount; i++)
        {
            if (!p.ParseUnicodeString(out string file) || !p.ParseStruct<int>(out int hr)) throw Bad($"load error {i}");
            errors.Add(new JsonObject { ["file"] = file, ["hresult"] = Hex(hr), ["error"] = new HResult(hr).ErrorCodeName });
        }
        if (!p.ParseStruct<uint>(out uint srcCount)) throw Bad("source count");
        var srcIds = new ulong[srcCount];
        if (srcCount > 0 && !p.ParseStructArray(srcIds)) throw Bad("source ids");
        var sources = new JsonArray();
        for (uint i = 0; i < srcCount; i++)
        {
            if (!p.ParseStruct<uint>(out uint lineCount)) throw Bad($"line count of source {i}");
            var lines = new int[lineCount];
            if (lineCount > 0 && !p.ParseStructArray(lines)) throw Bad($"lines of source {i}");
            sources.Add(new JsonObject { ["sourceId"] = srcIds[i], ["correspondingLineCount"] = lineCount });
        }
        if (!p.ParseStruct<ShaderILType>(out var il)) throw Bad("IL type");
        if (!p.ParseUnicodeString(out string target) || !p.ParseUnicodeString(out string entry) || !p.ParseUnicodeString(out string flags) || !p.ParseUnicodeString(out string semanticHash))
            throw Bad("compile options");
        if (!p.ParseStruct<uint>(out uint defCount)) throw Bad("define count");
        var defines = new JsonArray();
        for (uint i = 0; i < defCount; i++)
        {
            if (!p.ParseUnicodeString(out string name) || !p.ParseUnicodeString(out string value)) throw Bad($"define {i}");
            defines.Add(new JsonObject { ["name"] = name, ["value"] = value });
        }
        if (!p.ParseStruct<FrontEndCompiler>(out var fe) || !p.ParseStruct<int>(out int be) || !p.ParseStruct<uint>(out uint viaDxil)) throw Bad("compiler kinds");
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Shader PDB info for shader {id} is {chunk.Length} bytes; {p.BytesRemaining} bytes remain after the parsed layout.");
        var pdb = new HResult(pdbHr);
        return new JsonObject
        {
            ["shaderId"] = id,
            ["stage"] = refs.TryGetValue(id, out var rf) ? rf.Stage : null,
            ["globalIdUseCount"] = refs.TryGetValue(id, out var rf2) ? rf2.Uses : null,
            ["pdb"] = new JsonObject
            {
                ["status"] = pdb.Succeeded ? "loaded" : "not_loaded",
                ["hresult"] = Hex(pdbHr),
                ["error"] = pdb.Succeeded ? null : pdb.ErrorCodeName,
                ["originalPath"] = Empty(originalPath),
                ["loadedFromPath"] = Empty(loadedPath),
                ["loadErrors"] = errors,
            },
            ["compilerVersion"] = Empty(compiler),
            ["sources"] = sources,
            ["compileOptions"] = new JsonObject
            {
                ["ilType"] = il.ToString().Replace("SHADER_IL_TYPE_", ""),
                ["target"] = Empty(target),
                ["entryPoint"] = Empty(entry),
                ["flags"] = Empty(flags),
                ["semanticHash"] = Empty(semanticHash),
                ["defines"] = defines,
                ["frontEndCompiler"] = fe.ToString(),
                ["backEndCompiler"] = be switch { 0 => "SC_BACKEND_DEFAULT", 1 => "SC_BACKEND_FORCE_NEWBE", 2 => "SC_BACKEND_DISABLE_NEWBE", 3 => "SC_BACKEND_TRY_NEWBE", _ => be.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                ["viaDxil"] = viaDxil != 0,
            },
        };
    }

    private static Dictionary<ulong, JsonObject> SourceNames(Session session, List<ulong> sourceIds)
    {
        var map = new Dictionary<ulong, JsonObject>();
        if (sourceIds.Count == 0) return map;
        var blob = new BlobBuilder().Append(sourceIds.Count);
        foreach (var id in sourceIds) blob.Append(id);
        var r = session.Run(new ChunkedEngineRequest(session.Document, PixOpcode.PIX_OP_GET_SHADER_SOURCE_NAME_AND_TEXT, blob.ToBlob()), "PIX_OP_GET_SHADER_SOURCE_NAME_AND_TEXT");
        foreach (var chunk in r.Chunks.Take(Math.Max(0, r.Chunks.Count - 1)))
        {
            var p = new BlobParser(chunk);
            if (!p.ParseStruct<ulong>(out ulong id) || !p.ParseUnicodeString(out string path) || !p.ParseUnicodeString(out string text) || p.BytesRemaining != 0)
                throw new HostException("l2.unexpected_shape", $"Shader source name and text ({chunk.Length} bytes) did not parse.");
            map[id] = new JsonObject
            {
                ["path"] = path,
                ["textLength"] = text.Length,
                ["lineCount"] = text.Length == 0 ? 0 : text.Count(ch => ch == '\n') + (text[^1] == '\n' ? 0 : 1),
                // SHA-256 of the UTF-8 text with line endings normalised to LF.
                ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")))),
            };
        }
        return map;
    }

    private static string Hex(int hr) => $"0x{hr:X8}";
    private static string? Empty(string s) => string.IsNullOrEmpty(s) ? null : s;
}
