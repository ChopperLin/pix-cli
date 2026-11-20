using System.Globalization;

namespace PixCli.Timing;

/// <summary>Public D3D12 / DXGI enumeration names (d3d12.h, dxgiformat.h), for raw values a timing capture stores.</summary>
public static class D3D12Names
{
    private static readonly string[] Formats =
    {
        "UNKNOWN", "R32G32B32A32_TYPELESS", "R32G32B32A32_FLOAT", "R32G32B32A32_UINT", "R32G32B32A32_SINT", "R32G32B32_TYPELESS",
        "R32G32B32_FLOAT", "R32G32B32_UINT", "R32G32B32_SINT", "R16G16B16A16_TYPELESS", "R16G16B16A16_FLOAT", "R16G16B16A16_UNORM",
        "R16G16B16A16_UINT", "R16G16B16A16_SNORM", "R16G16B16A16_SINT", "R32G32_TYPELESS", "R32G32_FLOAT", "R32G32_UINT", "R32G32_SINT",
        "R32G8X24_TYPELESS", "D32_FLOAT_S8X24_UINT", "R32_FLOAT_X8X24_TYPELESS", "X32_TYPELESS_G8X24_UINT", "R10G10B10A2_TYPELESS",
        "R10G10B10A2_UNORM", "R10G10B10A2_UINT", "R11G11B10_FLOAT", "R8G8B8A8_TYPELESS", "R8G8B8A8_UNORM", "R8G8B8A8_UNORM_SRGB",
        "R8G8B8A8_UINT", "R8G8B8A8_SNORM", "R8G8B8A8_SINT", "R16G16_TYPELESS", "R16G16_FLOAT", "R16G16_UNORM", "R16G16_UINT",
        "R16G16_SNORM", "R16G16_SINT", "R32_TYPELESS", "D32_FLOAT", "R32_FLOAT", "R32_UINT", "R32_SINT", "R24G8_TYPELESS",
        "D24_UNORM_S8_UINT", "R24_UNORM_X8_TYPELESS", "X24_TYPELESS_G8_UINT", "R8G8_TYPELESS", "R8G8_UNORM", "R8G8_UINT", "R8G8_SNORM",
        "R8G8_SINT", "R16_TYPELESS", "R16_FLOAT", "D16_UNORM", "R16_UNORM", "R16_UINT", "R16_SNORM", "R16_SINT", "R8_TYPELESS",
        "R8_UNORM", "R8_UINT", "R8_SNORM", "R8_SINT", "A8_UNORM", "R1_UNORM", "R9G9B9E5_SHAREDEXP", "R8G8_B8G8_UNORM",
        "G8R8_G8B8_UNORM", "BC1_TYPELESS", "BC1_UNORM", "BC1_UNORM_SRGB", "BC2_TYPELESS", "BC2_UNORM", "BC2_UNORM_SRGB",
        "BC3_TYPELESS", "BC3_UNORM", "BC3_UNORM_SRGB", "BC4_TYPELESS", "BC4_UNORM", "BC4_SNORM", "BC5_TYPELESS", "BC5_UNORM",
        "BC5_SNORM", "B5G6R5_UNORM", "B5G5R5A1_UNORM", "B8G8R8A8_UNORM", "B8G8R8X8_UNORM", "R10G10B10_XR_BIAS_A2_UNORM",
        "B8G8R8A8_TYPELESS", "B8G8R8A8_UNORM_SRGB", "B8G8R8X8_TYPELESS", "B8G8R8X8_UNORM_SRGB", "BC6H_TYPELESS", "BC6H_UF16",
        "BC6H_SF16", "BC7_TYPELESS", "BC7_UNORM", "BC7_UNORM_SRGB", "AYUV", "Y410", "Y416", "NV12", "P010", "P016", "420_OPAQUE",
        "YUY2", "Y210", "Y216", "NV11", "AI44", "IA44", "P8", "A8P8", "B4G4R4A4_UNORM",
    };

    private static readonly Dictionary<long, string> FormatsHigh = new()
    {
        [130] = "P208", [131] = "V208", [132] = "V408",
        [189] = "SAMPLER_FEEDBACK_MIN_MIP_OPAQUE", [190] = "SAMPLER_FEEDBACK_MIP_REGION_USED_OPAQUE", [191] = "A4B4G4R4_UNORM",
    };

    /// <summary>"DXGI_FORMAT_R8G8B8A8_UNORM", as PIX prints it; null for values outside the public enumeration.</summary>
    public static string? Format(long v) =>
        v >= 0 && v < Formats.Length ? "DXGI_FORMAT_" + Formats[v] : FormatsHigh.TryGetValue(v, out var n) ? "DXGI_FORMAT_" + n : null;

    /// <summary>PIX's ApiObjectQueryType, the ApiObjects.ObjectType column.</summary>
    public static string? ObjectType(long v) => v switch
    {
        0 => "Resource", 1 => "Heap", 2 => "PipelineState", 3 => "StateObject", 4 => "CommandAllocator", 5 => "DescriptorHeap", 6 => "MetaCommand", _ => null,
    };

    /// <summary>The type text PIX's ApiObject display name uses ("Command Allocator 1").</summary>
    public static string? ObjectTypeText(long v) => v switch
    {
        0 => "Resource", 1 => "Heap", 2 => "Pipeline State", 3 => "State Object", 4 => "Command Allocator", 5 => "Descriptor Heap", 6 => "Meta Command", _ => null,
    };

    /// <summary>PIX's ApiObjectResourceInfoType.</summary>
    public static string? ResourceKind(long v) => v switch { 0 => "Committed", 1 => "Placed", 2 => "Reserved", _ => null };

    public static string? Dimension(long v) => v switch
    {
        0 => "UNKNOWN", 1 => "BUFFER", 2 => "TEXTURE1D", 3 => "TEXTURE2D", 4 => "TEXTURE3D", _ => null,
    };

    public static string? Layout(long v) => v switch
    {
        0 => "UNKNOWN", 1 => "ROW_MAJOR", 2 => "64KB_UNDEFINED_SWIZZLE", 3 => "64KB_STANDARD_SWIZZLE", _ => null,
    };

    public static string? HeapType(long v) => v switch
    {
        1 => "DEFAULT", 2 => "UPLOAD", 3 => "READBACK", 4 => "CUSTOM", 5 => "GPU_UPLOAD", _ => null,
    };

    public static string? CommandListType(long v) => v switch
    {
        0 => "DIRECT", 1 => "BUNDLE", 2 => "COMPUTE", 3 => "COPY", 4 => "VIDEO_DECODE", 5 => "VIDEO_PROCESS", 6 => "VIDEO_ENCODE", _ => null,
    };

    public static string? DescriptorHeapType(long v) => v switch
    {
        0 => "CBV_SRV_UAV", 1 => "SAMPLER", 2 => "RTV", 3 => "DSV", _ => null,
    };

    private static readonly (long Bit, string Name)[] ResourceFlagBits =
    {
        (0x1, "ALLOW_RENDER_TARGET"), (0x2, "ALLOW_DEPTH_STENCIL"), (0x4, "ALLOW_UNORDERED_ACCESS"), (0x8, "DENY_SHADER_RESOURCE"),
        (0x10, "ALLOW_CROSS_ADAPTER"), (0x20, "ALLOW_SIMULTANEOUS_ACCESS"), (0x40, "VIDEO_DECODE_REFERENCE_ONLY"),
        (0x80, "VIDEO_ENCODE_REFERENCE_ONLY"), (0x100, "RAYTRACING_ACCELERATION_STRUCTURE"),
    };

    private static readonly (long Bit, string Name)[] HeapFlagBits =
    {
        (0x1, "SHARED"), (0x4, "DENY_BUFFERS"), (0x8, "ALLOW_DISPLAY"), (0x20, "SHARED_CROSS_ADAPTER"), (0x40, "DENY_RT_DS_TEXTURES"),
        (0x80, "DENY_NON_RT_DS_TEXTURES"), (0x100, "HARDWARE_PROTECTED"), (0x200, "ALLOW_WRITE_WATCH"), (0x400, "ALLOW_SHADER_ATOMICS"),
        (0x800, "CREATE_NOT_RESIDENT"), (0x1000, "CREATE_NOT_ZEROED"), (0x2000, "TOOLS_USE_MANUAL_WRITE_TRACKING"),
    };

    public static List<string> ResourceFlags(long v) => Bits(v, ResourceFlagBits);
    public static List<string> HeapFlags(long v) => Bits(v, HeapFlagBits);

    private static List<string> Bits(long v, (long Bit, string Name)[] table)
    {
        var l = table.Where(b => (v & b.Bit) != 0).Select(b => b.Name).ToList();
        long rest = v & ~table.Aggregate(0L, (a, b) => a | b.Bit);
        if (rest != 0) l.Add("0x" + rest.ToString("x", CultureInfo.InvariantCulture));
        return l;
    }
}
