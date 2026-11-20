using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G2.8: which GPU work items use each shader (PIX_OP_GET_SHADER_REFS, the first step of PIX's
/// ShaderReferencesRequest). Response: int count, then per shader: ulong engine shader id,
/// PixPipelineStage, int n, GpuId[n] (Microsoft.PIX.GpuId, a 4-byte enum). No request blob.
/// The engine shader id is the shader id the PIX API reports (gpu.state shaders[].shaderId).
/// </summary>
internal static class ShaderReferences
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        if (Unsafe.SizeOf<GpuId>() != 4)
            throw new HostException("l2.unexpected_shape", $"Microsoft.PIX.GpuId is {Unsafe.SizeOf<GpuId>()} bytes; this host parses 4.");
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var req = session.Send(PixOpcode.PIX_OP_GET_SHADER_REFS, Array.Empty<byte>());
        byte[] blob = req.ResponseBlob ?? Array.Empty<byte>();
        var p = new BlobParser(blob);
        if (!p.ParseStruct<int>(out int n) || n < 0) throw new HostException("l2.unexpected_shape", "Shader reference list has no count.");
        long consumed = 4;
        var shaders = new JsonArray();
        for (int i = 0; i < n; i++)
        {
            if (!p.ParseStruct<ulong>(out ulong id) || !p.ParseStruct<PixPipelineStage>(out var stage) || !p.ParseStruct<int>(out int m) || m < 0)
                throw new HostException("l2.unexpected_shape", $"Shader reference {i} did not parse.");
            var ids = new GpuId[m];
            if (m > 0 && !p.ParseStructArray(ids)) throw new HostException("l2.unexpected_shape", $"Global IDs of shader reference {i} did not parse.");
            consumed += 8 + Unsafe.SizeOf<PixPipelineStage>() + 4 + 4L * m;
            shaders.Add(new JsonObject
            {
                ["shaderId"] = id,
                ["stage"] = stage.Type.ToString().Replace("PIX_PIPELINE_STAGE_", ""),
                ["stageIndex"] = stage.Index,
                ["globalIds"] = new JsonArray(ids.Select(g => (JsonNode)JsonValue.Create((uint)(int)g)!).ToArray()),
            });
        }
        if (consumed != blob.Length)
            throw new HostException("l2.unexpected_shape", $"Shader reference blob is {blob.Length} bytes; the parsed layout accounts for {consumed}.");
        return new JsonObject
        {
            ["shaderCount"] = n,
            ["shaders"] = shaders,
            ["session"] = session.Steps.DeepClone(),
        };
    }
}
