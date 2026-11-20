// pix-cli "modern" fixture shaders (DXIL, SM 6.6). Every entry point is compiled separately
// with dxc -Zi -Qembed_debug -Od (see CMakeLists.txt); README.md lists the expected values.
// Positions are given in render-target pixels (256 x 256) and converted to NDC here, so each
// pass covers an exact, pixel-aligned rectangle.

float4 PixelToNdc(float2 p) { return float4(p.x / 128.0 - 1.0, 1.0 - p.y / 128.0, 0.0, 1.0); }

// Corner c (0..5) of the two triangles of rect (x0, y0, x1, y1): triangle 0 = (x0,y0) (x1,y0) (x0,y1),
// triangle 1 = (x1,y0) (x1,y1) (x0,y1). Triangle 0 is the upper-left half (above the diagonal).
float2 RectCorner(uint4 r, uint c)
{
    const uint2 k[6] = { uint2(0, 0), uint2(1, 0), uint2(0, 1), uint2(1, 0), uint2(1, 1), uint2(0, 1) };
    uint2 s = k[c % 6];
    return float2(s.x ? r.z : r.x, s.y ? r.w : r.y);
}

struct ColorOut
{
    float4 pos : SV_Position;
    nointerpolation float4 color : COLOR0;
};

// Shared pixel shader of the indirect, mesh, geometry and tessellation passes.
float4 PSColor(ColorOut i) : SV_Target
{
    return i.color;
}

// ---- BindlessPass: SM 6.6 ResourceDescriptorHeap / SamplerDescriptorHeap ----

struct BindlessConstants
{
    uint4 rect;        // pixels
    uint texIndex;     // CBV/SRV/UAV heap index (base index for the non-uniform draw)
    uint samplerIndex; // sampler heap index
    uint pad0;
    uint pad1;
};
ConstantBuffer<BindlessConstants> g : register(b0);

struct RectOut
{
    float4 pos : SV_Position;
};

RectOut VSRect(uint v : SV_VertexID)
{
    RectOut o;
    o.pos = PixelToNdc(RectCorner(g.rect, v));
    return o;
}

// Dynamic heap index from a constant (uniform across the draw).
float4 PSBindless(RectOut i) : SV_Target
{
    Texture2D<float4> t = ResourceDescriptorHeap[g.texIndex];
    SamplerState s = SamplerDescriptorHeap[g.samplerIndex];
    return t.SampleLevel(s, float2(0.5, 0.5), 0);
}

// Non-uniform heap index: texIndex + SV_PrimitiveID (triangle 0 / 1 read different textures).
float4 PSBindlessNonUniform(RectOut i, uint prim : SV_PrimitiveID) : SV_Target
{
    Texture2D<float4> t = ResourceDescriptorHeap[NonUniformResourceIndex(g.texIndex + prim)];
    SamplerState s = SamplerDescriptorHeap[g.samplerIndex];
    return t.SampleLevel(s, float2(0.5, 0.5), 0);
}

// Dynamically indexed descriptor table (root parameter 1: SRV t0..t7 = heap slots 0..7).
Texture2D<float4> tableTextures[8] : register(t0);

float4 PSDynamicTable(RectOut i) : SV_Target
{
    SamplerState s = SamplerDescriptorHeap[g.samplerIndex];
    return tableTextures[g.texIndex].SampleLevel(s, float2(0.5, 0.5), 0);
}

// ---- IndirectPass: ExecuteIndirect with a root constant + draw arguments per command ----

struct IndirectConstants
{
    uint colorIndex; // set by the command signature's root constant argument
};
ConstantBuffer<IndirectConstants> ic : register(b0);

ColorOut VSIndirect(uint v : SV_VertexID)
{
    const float4 colors[3] = { float4(1, 1, 0, 1), float4(0, 1, 1, 1), float4(1, 0, 1, 1) };
    uint k = ic.colorIndex;
    uint4 r = uint4(136 + 40 * k, 8, 168 + 40 * k, 56);
    ColorOut o;
    o.pos = PixelToNdc(RectCorner(r, v));
    o.color = colors[k % 3];
    return o;
}

// ---- AsyncComputePass (compute queue): writes the ExecuteIndirect arguments and count ----

RWByteAddressBuffer indirectArgs : register(u0);
RWByteAddressBuffer indirectCount : register(u1);

[numthreads(4, 1, 1)]
void CSIndirectArgs(uint3 t : SV_DispatchThreadID)
{
    if (t.x < 3)
    {
        uint base = t.x * 20;                        // command stride 20 bytes
        indirectArgs.Store(base, t.x);               // root constant: colorIndex
        indirectArgs.Store4(base + 4, uint4(6, 1, 0, 0)); // VertexCountPerInstance, InstanceCount, StartVertex, StartInstance
    }
    else
    {
        indirectCount.Store(0, 2);                   // 2 of the 3 commands execute
    }
}

// ---- MeshPass: amplification + mesh shader ----

struct MeshPayload
{
    float4 color[2];
};
groupshared MeshPayload sharedPayload;

[numthreads(2, 1, 1)]
void ASMain(uint gi : SV_GroupIndex)
{
    sharedPayload.color[gi] = gi == 0 ? float4(0.8, 0.2, 0.2, 1) : float4(0.2, 0.8, 0.2, 1);
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(2, 1, 1, sharedPayload);
}

[outputtopology("triangle")]
[numthreads(4, 1, 1)]
void MSMain(uint gi : SV_GroupIndex, uint3 gid : SV_GroupID, in payload MeshPayload p,
            out vertices ColorOut verts[4], out indices uint3 tris[2])
{
    SetMeshOutputCounts(4, 2);
    uint g0 = gid.x;
    float x0 = 8 + 64 * g0, x1 = 56 + 64 * g0;
    float2 corner = float2((gi & 1) ? x1 : x0, (gi & 2) ? 184 : 136);
    verts[gi].pos = PixelToNdc(corner);
    verts[gi].color = p.color[g0];
    if (gi < 2)
        tris[gi] = gi == 0 ? uint3(0, 1, 2) : uint3(1, 3, 2);
}

// ---- GeometryShaderPass: one point, GS with two instances, each emits one quad ----

struct PointOut
{
    float4 pos : SV_Position;
};

PointOut VSPoint(uint v : SV_VertexID)
{
    PointOut o;
    o.pos = float4(0, 0, 0, 1);
    return o;
}

[maxvertexcount(4)]
[instance(2)]
void GSMain(point PointOut p[1], uint inst : SV_GSInstanceID, inout TriangleStream<ColorOut> s)
{
    float x0 = 136 + 64 * inst, x1 = 184 + 64 * inst;
    float4 color = inst == 0 ? float4(0.6, 0.2, 0.8, 1) : float4(0.8, 0.6, 0.2, 1);
    const float2 c[4] = { float2(x0, 136), float2(x1, 136), float2(x0, 184), float2(x1, 184) };
    for (uint i = 0; i < 4; ++i)
    {
        ColorOut o;
        o.pos = PixelToNdc(c[i]);
        o.color = color;
        s.Append(o);
    }
}

// ---- TessellationPass: one 3-control-point patch, tessellation factors 1 ----

struct ControlPoint
{
    float2 pixel : PIXEL;
};

ControlPoint VSPatch(uint v : SV_VertexID)
{
    const float2 p[3] = { float2(136, 248), float2(192, 200), float2(248, 248) };
    ControlPoint o;
    o.pixel = p[v % 3];
    return o;
}

struct PatchConstants
{
    float edges[3] : SV_TessFactor;
    float inside : SV_InsideTessFactor;
    float4 color : COLOR0;
};

PatchConstants HSConstants(InputPatch<ControlPoint, 3> patch, uint pid : SV_PrimitiveID)
{
    PatchConstants c;
    c.edges[0] = 1;
    c.edges[1] = 1;
    c.edges[2] = 1;
    c.inside = 1;
    c.color = float4(0.4, 0.8, 1.0, 1);
    return c;
}

[domain("tri")]
[partitioning("integer")]
[outputtopology("triangle_cw")]
[outputcontrolpoints(3)]
[patchconstantfunc("HSConstants")]
ControlPoint HSMain(InputPatch<ControlPoint, 3> patch, uint cp : SV_OutputControlPointID)
{
    return patch[cp];
}

[domain("tri")]
ColorOut DSMain(PatchConstants c, float3 bary : SV_DomainLocation, const OutputPatch<ControlPoint, 3> patch)
{
    float2 p = patch[0].pixel * bary.x + patch[1].pixel * bary.y + patch[2].pixel * bary.z;
    ColorOut o;
    o.pos = PixelToNdc(p);
    o.color = c.color;
    return o;
}
