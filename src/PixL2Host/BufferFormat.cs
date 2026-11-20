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
/// G3.10: PIX's buffer viewer format for the buffers bound at one work item. For each buffer bind
/// point of PIX's active resource list whose binding the GUI asks the engine about
/// (BufferViewerCtrl.UpdateInputFormat: CBV, VB, SRV, UAV, indirect arguments), PIX_OP_GET_BUFFER_FORMATTING
/// (BufferFormattingRequest: PixOpBufferFormat = engine resource id, Global ID, slot) answers the format
/// text, which PIX's own BufferFormatParser turns into the layout the viewer shows (constant-buffer
/// packing for CBVs, structured packing otherwise). The layout is flattened to leaf fields with bit
/// offsets, PIX basic types and display hints; the bytes themselves come from the PIX API (G3.4).
/// </summary>
internal static class BufferFormat
{
    private const int MaxLeaves = 4096;

    private static readonly HashSet<PixBufferBinding> EngineFormatted = new()
    {
        PixBufferBinding.PIX_BINDING_CONSTANT, PixBufferBinding.PIX_BINDING_VERTEX, PixBufferBinding.PIX_BINDING_SRV,
        PixBufferBinding.PIX_BINDING_UAV, PixBufferBinding.PIX_BINDING_INDIRECT_ARGS,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        bool analysis = request["startAnalysis"]?.GetValue<bool>() ?? false;
        string? stage = request["stage"]?.GetValue<string>();
        string? binding = request["binding"]?.GetValue<string>();
        uint? index = request["index"]?.GetValue<uint>();
        uint? space = request["space"]?.GetValue<uint>();
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: analysis);
        var all = ActiveResources.AcrossStages(session, gid, 16, out _);
        var items = new JsonArray();
        foreach (var (query, b) in all)
        {
            if (b.Desc.Type != PixGpuResourceType.PIX_GPU_RESOURCE_BUFFER) continue;
            string stageName = ActiveResources.Name(b.Slot.Stage.Type, "PIX_PIPELINE_STAGE_");
            string bindingName = ActiveResources.Name(b.Slot.Binding, "PIX_BINDING_");
            if (stage != null && !string.Equals(stage, stageName, StringComparison.OrdinalIgnoreCase)) continue;
            if (binding != null && !string.Equals(binding, bindingName, StringComparison.OrdinalIgnoreCase)) continue;
            if (index != null && b.Slot.Index != index) continue;
            if (space != null && b.Slot.Space != space) continue;
            var o = new JsonObject
            {
                ["query"] = query,
                ["stage"] = stageName,
                ["stageIndex"] = b.Slot.Stage.Index,
                ["binding"] = bindingName,
                ["space"] = b.Slot.Space,
                ["index"] = b.Slot.Index,
                ["slotLabel"] = GpuResourceManager.GetGpuPipelineSlotName(b.Slot),
                ["resource"] = new JsonObject
                {
                    ["apiObjectId"] = b.Desc.ApiRef,
                    ["engineResourceId"] = b.Desc.Id,
                    ["sizeBytes"] = b.Desc.SizeBytes,
                },
                // The view PIX's buffer viewer shows (Buffer Properties / Memory panel).
                ["view"] = new JsonObject
                {
                    ["offsetBytes"] = b.Desc.Buffer.OffsetBytes,
                    ["strideBytes"] = b.Desc.Buffer.Stride,
                    ["elementCount"] = b.Desc.Buffer.ElementCount,
                    ["formatX"] = b.Desc.FormatX,
                },
                ["bound"] = b.Record.Bound != 0,
                ["referenced"] = b.Record.Referenced != 0,
                ["shaderName"] = ActiveResources.Text(b.Record.ShaderName),
            };
            bool cbv = b.Slot.Binding == PixBufferBinding.PIX_BINDING_CONSTANT;
            o["packing"] = cbv ? "constant_buffer" : "structured_buffer";
            if (!EngineFormatted.Contains(b.Slot.Binding))
            {
                o["format"] = new JsonObject { ["state"] = "not_engine_formatted", ["note"] = "PIX's buffer viewer uses a built-in default for this binding, not the engine's formatting." };
                items.Add(o);
                continue;
            }
            var op = new PixOpBufferFormat { GpuResourceId = b.Desc.Id, GpuId = gid, Slot = b.Slot };
            var req = session.TrySend(PixOpcode.PIX_OP_GET_BUFFER_FORMATTING, new BlobBuilder().Append(op).ToBlob());
            if (req.Result.Failed)
            {
                o["format"] = new JsonObject { ["state"] = "failed", ["hresult"] = $"0x{req.Result.ErrorCode:X8}", ["error"] = req.Result.ErrorCodeName };
                items.Add(o);
                continue;
            }
            string text = BlobParser.BlobToUnicodeString(req.ResponseBlob ?? Array.Empty<byte>()) ?? "";
            var f = new JsonObject { ["state"] = string.IsNullOrWhiteSpace(text) ? "empty" : "ok", ["text"] = text };
            // PIX's own fallback when the shader has no reflection (e.g. /Qstrip_reflect): a comment plus a placeholder field.
            f["fromReflection"] = !text.Contains("Couldn't retrieve constant buffer format from shader reflection data", StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(text)) f["layout"] = Layout(text, cbv);
            o["format"] = f;
            items.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["analysisRunning"] = analysis,
            ["buffers"] = items,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>PIX's parser over the engine's text; leaves in declaration order with absolute bit offsets within one element.</summary>
    private static JsonObject Layout(string text, bool cbv)
    {
        var parser = new BufferFormatParser(null, cbv ? BufferFormatType.PackingMode.ConstantBuffer : BufferFormatType.PackingMode.StructuredBuffer);
        var d = parser.Parse(text);
        if (d.Error != null)
            return new JsonObject { ["state"] = "parse_error", ["error"] = d.Error.ErrorText };
        var leaves = new JsonArray();
        bool truncated = false;
        void Walk(BufferFormatType t, string path, long bit, (int Count, int Shift)? bitField)
        {
            if (leaves.Count >= MaxLeaves) { truncated = true; return; }
            if (t is BufferFormatPadType) return;
            if (t is BufferFormatIntrinsicType it && (it.MemberCount == 0 || bitField != null))
            {
                leaves.Add(new JsonObject
                {
                    ["path"] = path,
                    ["type"] = it.Name,
                    ["basicType"] = it.BasicType.ToString().Replace("HLSL_BASIC_TYPE_", ""),
                    ["display"] = it.DisplayHint.ToString().Replace("HLSL_DISPLAY_TYPE_", ""),
                    ["bitOffset"] = bit + (bitField?.Shift ?? 0),
                    ["bitSize"] = bitField?.Count ?? it.TotalBitSize,
                });
                return;
            }
            for (int i = 0; i < t.MemberCount; i++)
            {
                var m = t.GetMember(i);
                string name = t is BufferFormatArrayType ? $"{path}[{i}]"
                    : t is BufferFormatMatrixType mt ? (mt.RowCount == 1 && mt.MemberCount <= 4 ? $"{path}.{"xyzw"[i]}" : $"{path}[{i}]")
                    : string.IsNullOrEmpty(path) ? m.Name : $"{path}.{m.Name}";
                (int, int)? bf = m.BitField is { } x ? (x.BitCount, x.Shift) : null;
                Walk(m.Type, name, bit + t.GetBitOffset(i), bf);
            }
        }
        Walk(d.Type, "", 0, null);
        return new JsonObject
        {
            ["state"] = "ok",
            ["typeName"] = d.Type.Name,
            ["elementBytes"] = d.Type.TotalByteSize,
            ["alignedElementBytes"] = d.Type.AlignedByteSize,
            ["leafCount"] = leaves.Count,
            ["truncated"] = truncated,
            ["leaves"] = leaves,
        };
    }
}
