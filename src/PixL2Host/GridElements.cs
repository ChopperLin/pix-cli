using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// Engine request with an explicit opcode and blob that keeps every response chunk. PIX's grid
/// requests (PixDataElementRequest) receive their elements as partial responses followed by a
/// final one; each chunk is its own [int count, elements...] list.
/// </summary>
internal sealed class ChunkedEngineRequest : EngineRequest<GpuBaseDocument>
{
    public List<byte[]> Chunks { get; } = new();

    public ChunkedEngineRequest(GpuBaseDocument doc, PixOpcode opcode, byte[] blob) : base(doc, false)
    {
        RequestOpcode = opcode;
        RequestBlob = blob;
    }

    protected override HResult OnPartialResponse()
    {
        Chunks.Add(ResponseBlob ?? Array.Empty<byte>());
        return HResult.S_OK;
    }

    protected override void OnResponse() => Chunks.Add(ResponseBlob ?? Array.Empty<byte>());
}

/// <summary>
/// Exact parser for PIX's data-element grids (the rows of the API object details and descriptor
/// heap views): uint level, name, typed value, PixNavLink. The name encoding differs per request
/// (ASCII for API object details, UTF-16 for descriptor heap content). Fails closed: an unknown
/// value type or a chunk that is not consumed exactly is l2.unexpected_shape.
/// </summary>
internal static class GridElements
{
    /// <param name="SetState">PixDataElement.setState (state grids only): the value was written at this work item.</param>
    /// <param name="IsHardwareValue">PixDataElement.isHardwareValue (state grids only; the GUI shows it bold).</param>
    public sealed record Element(uint Level, string Name, JsonNode? Value, string ValueType, PixNavLink Link, bool SetState = false, bool IsHardwareValue = false);

    /// <param name="stateFlags">true for PIX's default PixDataElementRequest layout (D3D state, root constants): two uint flags, setState and isHardwareValue, precede the navigation link.</param>
    public static List<Element> Parse(IReadOnlyList<byte[]> chunks, bool unicodeNames, string what, out JsonObject shape, bool stateFlags = false)
    {
        var all = new List<Element>();
        var chunkSizes = new JsonArray();
        int linkSize = System.Runtime.InteropServices.Marshal.SizeOf<PixNavLink>();
        for (int c = 0; c < chunks.Count; c++)
        {
            byte[] blob = chunks[c];
            chunkSizes.Add(blob.Length);
            if (blob.Length == 0) continue; // a final response without elements
            var p = new BlobParser(blob);
            if (!p.ParseStruct<int>(out int n) || n < 0) throw Shape(what, c, blob, "no element count");
            for (int i = 0; i < n; i++)
            {
                if (!p.ParseStruct<uint>(out uint level)) throw Shape(what, c, blob, $"element {i}: no level");
                string name;
                bool ok = unicodeNames ? p.ParseUnicodeString(out name) : p.ParseAsciiString(out name);
                if (!ok) throw Shape(what, c, blob, $"element {i}: no name");
                var (value, type) = Value(p, what, c, blob, i);
                uint setState = 0, hardware = 0;
                if (stateFlags && (!p.ParseStruct<uint>(out setState) || !p.ParseStruct<uint>(out hardware)))
                    throw Shape(what, c, blob, $"element {i}: no state flags");
                if (p.BytesRemaining < linkSize || !p.ParseStruct<PixNavLink>(out var link)) throw Shape(what, c, blob, $"element {i}: no navigation link");
                all.Add(new Element(level, name, value, type, link, setState != 0, hardware != 0));
            }
            if (p.BytesRemaining != 0) throw Shape(what, c, blob, $"{p.BytesRemaining} bytes left after {n} elements");
        }
        shape = new JsonObject { ["chunks"] = chunks.Count, ["chunkBytes"] = chunkSizes, ["elements"] = all.Count };
        return all;
    }

    private static (JsonNode? Value, string Type) Value(BlobParser p, string what, int chunk, byte[] blob, int i)
    {
        if (!p.ParseStruct<ElementDataType>(out var t)) throw Shape(what, chunk, blob, $"element {i}: no value type");
        switch (t)
        {
            case ElementDataType.ELEMENT_TYPE_INT8:
            case ElementDataType.ELEMENT_TYPE_UINT8: return Need(p.ParseStruct<byte>(out byte b), b, "uint8");
            case ElementDataType.ELEMENT_TYPE_INT16: return Need(p.ParseStruct<short>(out short s), s, "int16");
            case ElementDataType.ELEMENT_TYPE_UINT16: return Need(p.ParseStruct<ushort>(out ushort us), us, "uint16");
            case ElementDataType.ELEMENT_TYPE_INT32: return Need(p.ParseStruct<int>(out int x), x, "int32");
            case ElementDataType.ELEMENT_TYPE_UINT32: return Need(p.ParseStruct<uint>(out uint u), u, "uint32");
            case ElementDataType.ELEMENT_TYPE_INT64: return Need(p.ParseStruct<long>(out long l), l, "int64");
            case ElementDataType.ELEMENT_TYPE_UINT64: return Need(p.ParseStruct<ulong>(out ulong ul), ul, "uint64");
            // Non-finite values stay distinct from null: they are reported as their text ("NaN", "Infinity").
            case ElementDataType.ELEMENT_TYPE_FLOAT: return Need<JsonNode>(p.ParseStruct<float>(out float f), float.IsFinite(f) ? JsonValue.Create(f) : JsonValue.Create(f.ToString(System.Globalization.CultureInfo.InvariantCulture)), "float");
            case ElementDataType.ELEMENT_TYPE_DOUBLE: return Need<JsonNode>(p.ParseStruct<double>(out double d), double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString(System.Globalization.CultureInfo.InvariantCulture)), "double");
            case ElementDataType.ELEMENT_TYPE_BOOL: return Need(p.ParseStruct<byte>(out byte bo), bo != 0, "bool");
            case ElementDataType.ELEMENT_TYPE_ASCII: return p.ParseAsciiString(out string a) ? (a, "string") : throw Shape(what, chunk, blob, $"element {i}: no ascii value");
            case ElementDataType.ELEMENT_TYPE_UNICODE: return p.ParseUnicodeString(out string w) ? (w, "string") : throw Shape(what, chunk, blob, $"element {i}: no unicode value");
            case ElementDataType.ELEMENT_TYPE_NULL: return (null, "null");
            default: throw Shape(what, chunk, blob, $"element {i}: value type {t} ({(int)t}) is not parsed by this host");
        }

        (JsonNode?, string) Need<T>(bool ok, T v, string type) =>
            ok ? (v as JsonNode ?? JsonValue.Create(v), type) : throw Shape(what, chunk, blob, $"element {i}: truncated {type} value");
    }

    private static HostException Shape(string what, int chunk, byte[] blob, string why) =>
        new("l2.unexpected_shape", $"{what}: chunk {chunk} ({blob.Length} bytes) did not parse: {why}.",
            new JsonObject { ["chunk"] = chunk, ["bytes"] = blob.Length, ["head"] = Convert.ToHexString(blob, 0, Math.Min(blob.Length, 96)) });

    public static JsonObject ToJson(Element e)
    {
        var o = new JsonObject { ["level"] = e.Level, ["name"] = e.Name, ["value"] = e.Value?.DeepClone(), ["valueType"] = e.ValueType };
        if (e.Link.ViewId != PIX_VIEW_ID.PIX_VIEW_NONE) o["link"] = NavTarget(e.Link);
        return o;
    }

    /// <summary>PixNavLinkParameters is a union selected by the view id: report the member that view implies.</summary>
    public static JsonObject NavTarget(PixNavLink link)
    {
        var p = link.Parameters;
        var o = new JsonObject { ["view"] = link.ViewId.ToString().Replace("PIX_VIEW_", "") };
        switch (link.ViewId)
        {
            case PIX_VIEW_ID.PIX_VIEW_EVENT_LIST_BY_GLOBAL_ID:
                o["globalId"] = p.GlobalId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_OBJECT_TABLE:
                o["apiObjectId"] = p.ApiObjectId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_OBJECT_TABLE_WITH_SUBRESOURCE_INDEX:
                o["apiObjectId"] = p.ApiObjectIdSubresourceIndex.ApiObjectId;
                o["subresource"] = p.ApiObjectIdSubresourceIndex.SubresourceIndex;
                break;
            case PIX_VIEW_ID.PIX_VIEW_DESCRIPTOR_HEAP_TABLE_VIEW:
                o["apiObjectId"] = p.ApiObjectIdIndexInHeap.ApiObjectId;
                o["indexInHeap"] = p.ApiObjectIdIndexInHeap.IndexInHeap;
                break;
            case PIX_VIEW_ID.PIX_VIEW_PSO_TABLE:
                o["psoApiObjectId"] = p.PsoApiObjectId;
                break;
            case PIX_VIEW_ID.PIX_VIEW_RESOURCE_BROWSER:
            case PIX_VIEW_ID.PIX_VIEW_RESOURCE_TABLE:
                o["engineResourceId"] = p.GpuResourceId;
                break;
            default:
                o["unmappedParameter"] = p.ApiObjectId;
                break;
        }
        return o;
    }
}
