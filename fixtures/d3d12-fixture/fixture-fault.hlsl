// pix-cli D3D12 fixture shaders. Every value here is part of the oracle in README.md.

cbuffer FixtureConstants : register(b0)
{
    float4 tint;    // (1.0, 0.5, 0.25, 1.0)
    float4 offset;  // (0, 0, 0, 0)
};

Texture2D<float4> checker : register(t0);
SamplerState pointClamp : register(s0);

struct VSIn
{
    float3 pos : POSITION;
    float2 uv : TEXCOORD0;
};

struct VSOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

VSOut VSMain(VSIn input)
{
    VSOut o;
    o.pos = float4(input.pos + offset.xyz, 1.0);
    o.uv = input.uv;
    return o;
}

float4 PSMain(VSOut input) : SV_Target
{
    return checker.Sample(pointClamp, input.uv) * tint;
}

RWStructuredBuffer<uint> computeOut : register(u0);

cbuffer ComputeConstants : register(b1)
{
    uint multiplier; // 2
};

[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    // Fault variant (pix-cli batch D): zero == 0 at run time (multiplier == 2).
    // Thread 7 writes sqrt(-1) (NaN), thread 9 writes 1/0 (+Inf), every other thread i*2.
    float zero = (float)(multiplier - 2);
    [branch] if (id.x == 7)
    {
        computeOut[id.x] = asuint(sqrt(zero - 1.0));
    }
    else if (id.x == 9)
    {
        computeOut[id.x] = asuint(1.0 / zero);
    }
    else
    {
        computeOut[id.x] = id.x * multiplier;
    }
}
