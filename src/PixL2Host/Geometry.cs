using System;
using System.Buffers.Binary;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G4.1 / G4.2: geometry at one draw, through PIX's own public requests.
/// mesh-input: PIX_OP_GET_MESH_INFO in MeshRequest's form ( vertex buffers as engine ids, strides,
/// counts, position slot/offset/format, topology, index buffer) plus PIX_OP_VIEW_BUFFER for the
/// position and index buffers (response = buffer bytes when no page-table info is requested).
/// shader-output: ShaderOutputRequest (PIX_OP_GET_SHADER_OUTPUT) for one pipeline stage: PIX's
/// output layout (semantic, offset, size, data type) and raw vertices, decoded per element.
/// </summary>
internal static class Geometry
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject MeshInput(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var r = MeshInputCore(session, request);
        r["session"] = session.Steps.DeepClone();
        return r;
    }

    /// <summary>G4.1: VS input (mesh input) and VS output of one draw in one replay session.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Mesh(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var input = MeshInputCore(session, request);
        JsonNode vsOut;
        try { vsOut = ShaderOutputCore(session, request, "VS"); }
        catch (HostException ex) { vsOut = new JsonObject { ["error"] = ex.Code, ["message"] = ex.Message }; }
        return new JsonObject { ["input"] = input, ["vsOutput"] = vsOut, ["session"] = session.Steps.DeepClone() };
    }

    private static JsonObject MeshInputCore(Session session, JsonObject request)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        int maxVertices = request["maxVertices"]?.GetValue<int>() ?? 256;
        // MeshRequest's blob form (Global ID, position semantic name, semantic index); the shorter
        // VSInputMeshInfoRequest form (Global ID only) answers E_UNEXPECTED on 2610.28.
        string semanticName = request["positionSemantic"]?.GetValue<string>() ?? "";
        uint semanticIndex = request["positionSemanticIndex"]?.GetValue<uint>() ?? 0;
        var info = session.Send(PixOpcode.PIX_OP_GET_MESH_INFO, new BlobBuilder().Append(gid).AppendAsciiString(semanticName).Append(semanticIndex).ToBlob());
        if (!new BlobParser(info.ResponseBlob).ParseStruct<PixVsInputMeshInfo>(out var m)) throw new HostException("l2.unexpected_shape", "PIX_OP_GET_MESH_INFO response did not parse.");

        var buffers = new JsonArray();
        for (int i = 0; i < (m.VertexBuffers?.Length ?? 0); i++)
            if (m.VertexBuffers![i] != 0)
                buffers.Add(new JsonObject { ["slot"] = i, ["engineResourceId"] = m.VertexBuffers[i], ["stride"] = m.VertexBufferStrides[i] });
        string semantic = Encoding.ASCII.GetString(m.PositionSemanticName ?? Array.Empty<byte>()).TrimEnd('\0');
        var result = new JsonObject
        {
            ["globalId"] = gid,
            ["topology"] = Enum.IsDefined(typeof(PixPrimitiveType), m.Primitive) ? ((PixPrimitiveType)m.Primitive).ToString().Replace("PIX_PT_", "") : $"0x{m.Primitive:X}",
            ["vertexCount"] = m.VertexCount,
            ["indexCount"] = m.IndexCount,
            ["indexStride"] = m.IndexStride,
            ["indexBufferEngineId"] = m.IndexBuffer == 0 ? null : m.IndexBuffer,
            ["vertexBuffers"] = buffers,
            ["position"] = new JsonObject
            {
                ["semantic"] = semantic, ["semanticIndex"] = m.PositionSemanticIndex, ["slot"] = m.PositionSlot,
                ["offset"] = m.PositionOffset, ["format"] = FormatName(m.PositionFormat),
            },
            ["viewport"] = new JsonObject { ["width"] = m.ViewportW, ["height"] = m.ViewportH },
            ["renderTarget"] = new JsonObject { ["width"] = m.RenderTargetW, ["height"] = m.RenderTargetH },
        };

        if (m.PositionSlot >= 0 && m.PositionSlot < (m.VertexBuffers?.Length ?? 0) && m.VertexBuffers![m.PositionSlot] != 0)
        {
            byte[] vb = ViewBuffer(session, m.VertexBuffers[m.PositionSlot], gid, (uint)m.PositionSlot);
            uint stride = m.VertexBufferStrides[m.PositionSlot];
            result["positionBufferBytes"] = vb.Length;
            int comps = Components(m.PositionFormat);
            var positions = new JsonArray();
            if (comps > 0 && stride > 0)
            {
                long available = (vb.Length - m.PositionOffset) / stride + (((vb.Length - m.PositionOffset) % stride) >= comps * 4 ? 1 : 0);
                // Indexed draws: PIX's mesh info reports VertexCount 0 (DLSSRR-ON DrawIndexedInstanced GID 1800:
                // 1,920 indices, 15,336-byte position buffer). The positions are then the vertex buffer view's
                // vertices in buffer order, which indices[] select; that basis is stated, never an empty list.
                bool indexed = m.VertexCount == 0 && m.IndexCount > 0;
                long count = indexed ? available : Math.Min(available, m.VertexCount);
                for (long v = 0; v < count && v < maxVertices; v++)
                {
                    int o = (int)(m.PositionOffset + v * stride);
                    positions.Add(new JsonArray(Enumerable.Range(0, comps).Select(c => (JsonNode)JsonValue.Create((double)BinaryPrimitives.ReadSingleLittleEndian(vb.AsSpan(o + 4 * c)))!).ToArray()));
                }
                result["positions"] = new JsonObject
                {
                    ["total"] = count, ["returned"] = positions.Count, ["truncated"] = count > positions.Count,
                    ["basis"] = indexed
                        ? "indexed draw (PIX reports VertexCount 0): every vertex of the position buffer view, in buffer order; indices[] select them (BaseVertexLocation of the draw is not applied)"
                        : "PIX's VertexCount vertices from the start of the position buffer view",
                    ["items"] = positions,
                };
            }
            else
            {
                result["positions"] = new JsonObject { ["error"] = "decode.unsupported_format", ["format"] = FormatName(m.PositionFormat) };
            }
        }
        if (m.IndexBuffer != 0 && m.IndexStride is 2 or 4)
        {
            byte[] ib = ViewBuffer(session, m.IndexBuffer, gid, 0);
            long count = Math.Min(ib.Length / m.IndexStride, m.IndexCount);
            var idx = new JsonArray();
            long maxIndex = -1;
            for (long i = 0; i < count; i++)
            {
                long v = m.IndexStride == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(ib.AsSpan((int)(i * 2))) : (long)BinaryPrimitives.ReadUInt32LittleEndian(ib.AsSpan((int)(i * 4)));
                if (v > maxIndex) maxIndex = v;
                if (i < maxVertices * 3L) idx.Add(v);
            }
            result["indices"] = new JsonObject { ["total"] = count, ["returned"] = idx.Count, ["truncated"] = count > idx.Count, ["maxIndex"] = maxIndex < 0 ? null : maxIndex, ["items"] = idx };
        }
        return result;
    }

    private static byte[] ViewBuffer(Session session, ulong engineId, uint gid, uint slot)
    {
        var args = new PixOpViewBuffer { GpuResourceId = engineId, GpuId = gid, Slot = slot, ForceRefresh = 0 };
        var req = session.Send(PixOpcode.PIX_OP_VIEW_BUFFER, new BlobBuilder().Append(args).ToBlob());
        // PIX's (internal) BufferViewerRequests.ParseViewBufferRequest without page-table info:
        // the whole response blob is the buffer contents.
        return req.ResponseBlob ?? Array.Empty<byte>();
    }

    /// <summary>32-bit float position formats only; anything else is reported, not guessed.</summary>
    private static int Components(int dxgi) => (Microsoft.PIX.DXGI_FORMAT)dxgi switch
    {
        Microsoft.PIX.DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => 4,
        Microsoft.PIX.DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT => 3,
        Microsoft.PIX.DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT => 2,
        _ => 0,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject ShaderOutput(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        string stageName = request["stage"]?.GetValue<string>() ?? "VS";
        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var r = ShaderOutputCore(session, request, stageName);
        r["session"] = session.Steps.DeepClone();
        return r;
    }

    private static JsonObject ShaderOutputCore(Session session, JsonObject request, string stageName)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        if (!Enum.TryParse<PixPipelineStageType>("PIX_PIPELINE_STAGE_" + stageName, out var stageType))
            throw new HostException("host.usage", $"Unknown stage '{stageName}'.");
        int maxVertices = request["maxVertices"]?.GetValue<int>() ?? 256;
        var req = session.Run(new ShaderOutputRequest(session.Document, gid, new PixPipelineStage { Type = stageType, Index = 0 }, null), "ShaderOutputRequest " + stageName);
        if (req.PartialResponseResult.Failed)
            throw new HostException("l2.request_failed", $"ShaderOutputRequest {stageName}: {req.PartialResponseResult.ErrorCodeName} ({req.PartialResponseResult})");

        var outputs = new JsonArray();
        foreach (var so in req.Buffers)
        {
            var layout = so.OutputLayout ?? Array.Empty<ShaderOutputElementDesc>();
            var verts = new JsonArray();
            byte[] raw = so.RawVertices ?? Array.Empty<byte>();
            int count = so.Stride == 0 ? 0 : (int)Math.Min(so.VertexCount, raw.Length / so.Stride);
            for (int v = 0; v < count && v < maxVertices; v++)
            {
                var vo = new JsonObject();
                foreach (var e in layout)
                    vo[ElementKey(e, vo)] = Decode(raw.AsSpan((int)(v * so.Stride + e.Offset), (int)e.SizeInBytes), e.DataType);
                verts.Add(vo);
            }
            outputs.Add(new JsonObject
            {
                ["bufferType"] = so.Type.ToString().Replace("PIX_SHADER_OUTPUT_BUFFER_TYPE_", ""),
                ["index"] = so.Index,
                ["primitive"] = so.PrimitiveType.ToString().Replace("PIX_PT_", ""),
                ["verticesPerPrimitive"] = so.VertexCountPerPrimitive,
                ["verticesPerInstance"] = so.VertexCountPerInstance,
                ["stride"] = so.Stride,
                ["layout"] = new JsonArray(layout.Select(e => (JsonNode)new JsonObject
                {
                    ["semantic"] = e.Semantics, ["offset"] = e.Offset, ["sizeInBytes"] = e.SizeInBytes,
                    ["dataType"] = e.DataType.ToString().Replace("ELEMENT_TYPE_", "").ToLowerInvariant(),
                }).ToArray()),
                ["vertexCount"] = so.VertexCount,
                ["vertices"] = new JsonObject { ["total"] = count, ["returned"] = verts.Count, ["truncated"] = count > verts.Count, ["items"] = verts },
                ["viewport"] = new JsonObject { ["width"] = so.ViewportSize.X, ["height"] = so.ViewportSize.Y, ["left"] = so.ViewportTopLeft.X, ["top"] = so.ViewportTopLeft.Y },
                ["warning"] = so.Warning.ToString(),
                ["status"] = so.Status.Failed ? so.Status.ToString() : "ok",
            });
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["stage"] = stageName,
            ["outputs"] = outputs,
            ["debugInfo"] = req.DebugInfo,
        };
    }

    private static string ElementKey(ShaderOutputElementDesc e, JsonObject existing)
    {
        string k = string.IsNullOrEmpty(e.Semantics) ? $"@{e.Offset}" : e.Semantics;
        return existing.ContainsKey(k) ? $"{k}@{e.Offset}" : k;
    }

    private static JsonNode Decode(ReadOnlySpan<byte> b, ElementDataType t)
    {
        int size = t switch
        {
            ElementDataType.ELEMENT_TYPE_INT8 or ElementDataType.ELEMENT_TYPE_UINT8 => 1,
            ElementDataType.ELEMENT_TYPE_INT16 or ElementDataType.ELEMENT_TYPE_UINT16 => 2,
            ElementDataType.ELEMENT_TYPE_INT32 or ElementDataType.ELEMENT_TYPE_UINT32 or ElementDataType.ELEMENT_TYPE_FLOAT => 4,
            ElementDataType.ELEMENT_TYPE_INT64 or ElementDataType.ELEMENT_TYPE_UINT64 or ElementDataType.ELEMENT_TYPE_DOUBLE => 8,
            _ => 0,
        };
        if (size == 0 || b.Length % size != 0) return new JsonObject { ["rawHex"] = Convert.ToHexString(b), ["error"] = "decode.unsupported_type", ["dataType"] = t.ToString() };
        var arr = new JsonArray();
        for (int o = 0; o < b.Length; o += size)
        {
            var s = b.Slice(o, size);
            arr.Add(t switch
            {
                ElementDataType.ELEMENT_TYPE_FLOAT => Num(BinaryPrimitives.ReadSingleLittleEndian(s)),
                ElementDataType.ELEMENT_TYPE_DOUBLE => Num(BinaryPrimitives.ReadDoubleLittleEndian(s)),
                ElementDataType.ELEMENT_TYPE_INT8 => (JsonNode)(sbyte)s[0],
                ElementDataType.ELEMENT_TYPE_UINT8 => s[0],
                ElementDataType.ELEMENT_TYPE_INT16 => BinaryPrimitives.ReadInt16LittleEndian(s),
                ElementDataType.ELEMENT_TYPE_UINT16 => BinaryPrimitives.ReadUInt16LittleEndian(s),
                ElementDataType.ELEMENT_TYPE_INT32 => BinaryPrimitives.ReadInt32LittleEndian(s),
                ElementDataType.ELEMENT_TYPE_UINT32 => BinaryPrimitives.ReadUInt32LittleEndian(s),
                ElementDataType.ELEMENT_TYPE_INT64 => BinaryPrimitives.ReadInt64LittleEndian(s),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(s),
            });
        }
        return arr;
    }

    private static JsonNode Num(double d) => double.IsFinite(d) ? JsonValue.Create(d)! : JsonValue.Create(d.ToString("R"))!;

    private static string FormatName(int dxgi) =>
        Enum.IsDefined(typeof(Microsoft.PIX.DXGI_FORMAT), dxgi) ? ((Microsoft.PIX.DXGI_FORMAT)dxgi).ToString() : $"DXGI_FORMAT_{dxgi}";
}
