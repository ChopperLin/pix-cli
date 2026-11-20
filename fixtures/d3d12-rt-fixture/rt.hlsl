// pix-cli DXR fixture shaders (lib_6_3, compiled at build time with dxc). Every value here is
// part of the oracle in README.md.

RaytracingAccelerationStructure scene : register(t0);
RWTexture2D<float4> output : register(u0);

// Local root signature of the hit group: 4 x 32-bit constants (the hit record's root arguments).
cbuffer HitConstants : register(b0, space1)
{
    float4 hitColor; // record 0: (1,0,0,1), record 1: (0,1,0,1)
};

struct Payload
{
    float4 color;
};

[shader("raygeneration")]
void RayGen()
{
    uint2 p = DispatchRaysIndex().xy;
    float2 dims = (float2)DispatchRaysDimensions().xy;
    float2 ndc = ((float2)p + 0.5) / dims * 2.0 - 1.0;

    // Orthographic rays along +z from z = -1, one per pixel.
    RayDesc ray;
    ray.Origin = float3(ndc.x, -ndc.y, -1.0);
    ray.Direction = float3(0.0, 0.0, 1.0);
    ray.TMin = 0.0;
    ray.TMax = 100.0;

    Payload payload;
    payload.color = float4(0.0, 0.0, 0.0, 0.0);
    // Hit group index = InstanceContributionToHitGroupIndex + 0 + 1 * GeometryIndex; miss index 0.
    TraceRay(scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, payload);
    output[p] = payload.color;
}

[shader("miss")]
void Miss(inout Payload payload)
{
    payload.color = float4(0.0, 0.0, 1.0, 1.0);
}

[shader("closesthit")]
void ClosestHit(inout Payload payload, in BuiltInTriangleIntersectionAttributes attr)
{
    payload.color = hitColor;
}
