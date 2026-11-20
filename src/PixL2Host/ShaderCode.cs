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
/// G2.13: PIX's shader viewer at one work item, the two requests ShaderRecordRequest sends per
/// shader: PIX_OP_GET_SHADER_DATA (ShaderDataRequest: u64 shader id, u64 function id, u32 Global
/// ID, PixPipelineStage, i32 mod id, u32 internal-features flag) answers the ISA per hardware
/// stage with its GPU↔IL↔HLSL mappings, per-resource GPU instruction offsets, the shader and
/// root-signature blobs, compile options, the full-PDB flag and the compilation statistics text;
/// PIX_OP_GET_SHADER_IL_DISASSEMBLY (ShaderILDisassemblyRequest: u64 shader id, u32 Global ID)
/// answers the IL disassembly text with its IL↔HLSL mappings and per-mapping call stacks. Both are
/// parsed exactly as PIX's request classes do and must be consumed completely. The original
/// capture only (mod 0); the function id is 0 outside shader-table records (the GUI passes the
/// slot index there).
/// </summary>
internal static class ShaderCode
{
    private const int MaxMappings = 1_000_000;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        var wanted = (request["shaderIds"] as JsonArray)?.Select(v => v!.GetValue<ulong>()).ToHashSet();
        ulong functionId = request["functionId"]?.GetValue<ulong>() ?? 0;
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var refs = ShaderSymbols.ShaderRefs(session);
        var atGid = refs.Where(r => r.Value.Gids.Contains(gid)).OrderBy(r => r.Key).ToList();
        var shaders = new JsonArray();
        foreach (var (id, rf) in atGid)
        {
            if (wanted != null && !wanted.Contains(id)) continue;
            var o = new JsonObject { ["shaderId"] = id, ["stage"] = rf.Stage, ["stageIndex"] = rf.Raw.Index };
            o["data"] = ShaderData(session, id, functionId, gid, rf.Raw);
            o["il"] = IlDisassembly(session, id, gid);
            shaders.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["shadersAtGlobalId"] = new JsonArray(atGid.Select(r => (JsonNode)new JsonObject { ["shaderId"] = r.Key, ["stage"] = r.Value.Stage }).ToArray()),
            ["shaders"] = shaders,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    private static JsonObject Failure(RawEngineRequest req, string op)
    {
        var p = new BlobParser(req.ResponseBlob ?? Array.Empty<byte>());
        string text = p.BytesRemaining > 0 && p.ParseUnicodeString(out string s) ? s : null;
        return new JsonObject
        {
            ["state"] = req.Result.ErrorCode == unchecked((int)0x80004001) ? "unsupported_by_adapter" : "failed",
            ["opcode"] = op,
            ["hresult"] = $"0x{req.Result.ErrorCode:X8}",
            ["error"] = req.Result.ErrorCodeName,
            ["pixMessage"] = string.IsNullOrEmpty(text) ? null : text,
        };
    }

    private static JsonObject ShaderData(Session session, ulong shaderId, ulong functionId, uint gid, PixPipelineStage stage)
    {
        var blob = new BlobBuilder().Append(shaderId).Append(functionId).Append(gid).Append(stage).Append(0).Append(0u).ToBlob();
        var req = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DATA, blob);
        if (req.Result.Failed) return Failure(req, "PIX_OP_GET_SHADER_DATA");
        byte[] r = req.ResponseBlob ?? Array.Empty<byte>();
        var p = new BlobParser(r);
        HostException Bad(string what) => new("l2.unexpected_shape", $"Shader data ({r.Length} bytes) did not parse at the {what} (offset {p.Offset}).");
        if (!p.ParseUnicodeString(out string helpUrl)) throw Bad("instruction set help URL");
        if (!p.ParseStruct<uint>(out uint wellKnown)) throw Bad("well-known format flag");
        if (!p.ParseStruct<uint>(out uint mapHr)) throw Bad("instruction mapping result");
        if (!p.ParseStruct<uint>(out uint nIsa) || nIsa > 64) throw Bad("ISA count");
        var isa = new JsonArray();
        for (uint i = 0; i < nIsa; i++)
        {
            if (!p.ParseStruct<PixGpuShaderType>(out var hw)) throw Bad($"ISA {i} stage");
            if (!p.ParseUnicodeString(out string description) || !p.ParseUnicodeString(out string text)) throw Bad($"ISA {i} text");
            if (!p.ParseStruct<ulong>(out ulong address)) throw Bad($"ISA {i} address");
            if (!p.ParseStruct<uint>(out uint nMap) || nMap > MaxMappings) throw Bad($"ISA {i} mapping count");
            var maps = new JsonArray();
            for (uint j = 0; j < nMap; j++)
            {
                if (!p.ParseStruct<ShaderInstructionMapping>(out var m)) throw Bad($"ISA {i} mapping {j}");
                if (!p.ParseStruct<uint>(out uint nCs) || nCs > 4096) throw Bad($"ISA {i} mapping {j} call stack count");
                var cs = new JsonArray();
                for (uint k = 0; k < nCs; k++)
                {
                    if (!p.ParseStruct<ShaderInstructionHlslMapping>(out var h) || !p.ParseUnicodeString(out string sig) || !p.ParseStruct<ulong>(out ulong addr))
                        throw Bad($"ISA {i} mapping {j} call stack entry {k}");
                    cs.Add(new JsonObject { ["hlsl"] = Hlsl(h), ["function"] = sig, ["instructionAddress"] = addr });
                }
                var mj = Mapping(m);
                if (cs.Count > 0) mj["callstack"] = cs;
                maps.Add(mj);
            }
            isa.Add(new JsonObject
            {
                ["hardwareStage"] = hw.ToString().Replace("PIX_GPU_SHADER_", ""),
                ["description"] = description,
                ["address"] = address,
                ["text"] = text,
                ["mappings"] = maps,
            });
        }
        if (!p.ParseStruct<uint>(out uint nUses) || nUses > 1_000_000) throw Bad("resource use count");
        var uses = new JsonArray();
        for (uint i = 0; i < nUses; i++)
        {
            if (!p.ParseStruct<PixGpuResourceSlot>(out var slot)) throw Bad($"resource use {i} slot");
            if (!p.ParseStruct<uint>(out uint nOff) || nOff > MaxMappings) throw Bad($"resource use {i} offset count");
            var offs = new uint[nOff];
            if (nOff > 0 && !p.ParseStructArray(offs)) throw Bad($"resource use {i} offsets");
            uses.Add(new JsonObject
            {
                ["stage"] = ActiveResources.Name(slot.Stage.Type, "PIX_PIPELINE_STAGE_"),
                ["stageIndex"] = slot.Stage.Index,
                ["binding"] = ActiveResources.Name(slot.Binding, "PIX_BINDING_"),
                ["space"] = slot.Space,
                ["index"] = slot.Index,
                ["slotLabel"] = GpuResourceManager.GetGpuPipelineSlotName(slot),
                ["gpuInstructionOffsets"] = new JsonArray(offs.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            });
        }
        byte[] Bytes(string what)
        {
            if (!p.ParseStruct<uint>(out uint n) || n > p.BytesRemaining) throw Bad(what + " length");
            var b = new byte[n];
            if (n > 0 && !p.ReadByteArray(b)) throw Bad(what);
            return b;
        }
        byte[] shaderBlob = Bytes("shader blob"), rootSig = Bytes("root signature blob");
        if (!p.ParseStruct<ShaderILType>(out var il)) throw Bad("IL type");
        if (!p.ParseUnicodeString(out string target) || !p.ParseUnicodeString(out string entry) || !p.ParseUnicodeString(out string flags) || !p.ParseUnicodeString(out string hash))
            throw Bad("compile options");
        if (!p.ParseStruct<uint>(out uint nDef) || nDef > 65536) throw Bad("define count");
        var defines = new JsonArray();
        for (uint i = 0; i < nDef; i++)
        {
            if (!p.ParseUnicodeString(out string n) || !p.ParseUnicodeString(out string v)) throw Bad($"define {i}");
            defines.Add(new JsonObject { ["name"] = n, ["value"] = v });
        }
        if (!p.ParseStruct<uint>(out uint fullPdb)) throw Bad("full-PDB flag");
        if (!p.ParseUnicodeString(out string stats)) throw Bad("compilation statistics");
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Shader data for shader {shaderId} is {r.Length} bytes; {p.BytesRemaining} bytes remain after the parsed layout.");
        return new JsonObject
        {
            ["state"] = "ok",
            ["instructionSetHelpUrl"] = Empty(helpUrl),
            ["hasWellKnownGpuDisassemblyFormat"] = wellKnown != 0,
            ["instructionMappingResult"] = HrJson(unchecked((int)mapHr)),
            ["isa"] = isa,
            ["resourceUses"] = uses,
            ["shaderBlob"] = Convert.ToBase64String(shaderBlob),
            ["rootSignatureBlob"] = Convert.ToBase64String(rootSig),
            ["compileOptions"] = new JsonObject
            {
                ["ilType"] = il.ToString().Replace("SHADER_IL_TYPE_", ""),
                ["target"] = Empty(target),
                ["entryPoint"] = Empty(entry),
                ["flags"] = Empty(flags),
                ["semanticHash"] = Empty(hash),
                ["defines"] = defines,
            },
            ["isFullPdb"] = fullPdb != 0,
            ["compilationStats"] = Empty(stats),
            ["responseBytes"] = r.Length,
        };
    }

    private static JsonObject IlDisassembly(Session session, ulong shaderId, uint gid)
    {
        var req = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_IL_DISASSEMBLY, new BlobBuilder().Append(shaderId).Append(gid).ToBlob());
        if (req.Result.Failed) return Failure(req, "PIX_OP_GET_SHADER_IL_DISASSEMBLY");
        byte[] r = req.ResponseBlob ?? Array.Empty<byte>();
        var p = new BlobParser(r);
        HostException Bad(string what) => new("l2.unexpected_shape", $"IL disassembly ({r.Length} bytes) did not parse at the {what} (offset {p.Offset}).");
        if (!p.ParseUnicodeString(out string text)) throw Bad("text");
        if (!p.ParseStruct<uint>(out uint mapHr)) throw Bad("mapping result");
        if (!p.ParseStruct<uint>(out uint n) || n > MaxMappings) throw Bad("mapping count");
        var maps = new JsonArray();
        for (uint i = 0; i < n; i++)
        {
            if (!p.ParseStruct<ShaderInstructionMapping>(out var m)) throw Bad($"mapping {i}");
            if (!p.ParseStruct<uint>(out uint nCs) || nCs > 4096) throw Bad($"mapping {i} call stack count");
            var cs = new JsonArray();
            for (uint k = 0; k < nCs; k++)
            {
                if (!p.ParseStruct<ShaderInstructionMapping>(out var c)) throw Bad($"mapping {i} call stack entry {k}");
                cs.Add(Mapping(c));
            }
            var mj = Mapping(m);
            if (cs.Count > 0) mj["callstack"] = cs;
            maps.Add(mj);
        }
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"IL disassembly for shader {shaderId} is {r.Length} bytes; {p.BytesRemaining} bytes remain after the parsed layout.");
        return new JsonObject { ["state"] = "ok", ["text"] = text, ["mappingResult"] = HrJson(unchecked((int)mapHr)), ["mappings"] = maps, ["responseBytes"] = r.Length };
    }

    private static JsonObject Mapping(ShaderInstructionMapping m) => new()
    {
        ["gpu"] = new JsonObject { ["instructionOffset"] = m.GpuMap.InstructionOffset, ["line"] = m.GpuMap.LineNumber },
        ["il"] = new JsonObject { ["instructionOffset"] = m.IlMap.InstructionOffset, ["line"] = m.IlMap.LineNumber },
        ["hlsl"] = Hlsl(m.HlslMap),
        ["inlineSource"] = m.IsInlineSourceEntry != 0,
    };

    private static JsonObject Hlsl(ShaderInstructionHlslMapping h) => new()
    {
        ["fileId"] = h.SourceFileId,
        ["path"] = PathText(h.SourceFilePath),
        ["lineStart"] = h.LineNumberStart,
        ["lineEnd"] = h.LineNumberEnd,
        ["columnStart"] = h.ColumnStart,
        ["columnEnd"] = h.ColumnEnd,
    };

    private static string? PathText(PixPathContainer c)
    {
        if (c.Value == null) return null;
        int n = Array.IndexOf(c.Value, (ushort)0);
        if (n < 0) n = c.Value.Length;
        if (n == 0) return null;
        var chars = new char[n];
        for (int i = 0; i < n; i++) chars[i] = (char)c.Value[i];
        return new string(chars);
    }

    private static JsonObject HrJson(int hr) => new() { ["hresult"] = $"0x{hr:X8}", ["error"] = hr >= 0 ? null : new HResult(hr).ErrorCodeName };

    private static string? Empty(string s) => string.IsNullOrEmpty(s) ? null : s;
}
