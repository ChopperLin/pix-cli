# d3d12-modern-fixture: deterministic "modern D3D12" oracle app

A third small D3D12 app (batch K), separate from `d3d12-fixture` and `d3d12-rt-fixture` so their
oracles stay unchanged. One frame exercises, each in its own PIX marker: SM 6.6 bindless heap
indexing, a dynamically indexed descriptor table, ExecuteIndirect with a count buffer, two queues
with fences in both directions, enhanced barriers next to legacy `ResourceBarrier`, mesh +
amplification shaders, a geometry shader and tessellation. Every value below is fixed by the
source; the frame is the same every time except the frame-relative fence value V.

Requirements (all reported by `d3d12-modern-fixture.exe --caps` on this machine, RTX 5080, Windows
11 26100 in-box D3D12 runtime, no Agility SDK): shader model 6.6 (`highestShaderModel=0x66`),
resource binding tier 3, mesh shader tier 1 (`meshShaderTier=10`), enhanced barriers + `ID3D12Device10`.
Nothing the fixture asks for was refused by the GPU, driver or runtime. `--debug-layer` (or
`FIXTURE_DEBUG_LAYER=1`) runs with the D3D12 debug layer and prints its messages: none on this machine.

**Not included:** an out-of-range descriptor-heap index. Reading past a heap's descriptor count is
undefined behaviour on the GPU (it can fault or reset the device) and the machine is shared with other
agents' replays, so it was judged unsafe. The heap-index "edge" case that is included is a null SRV
(defined behaviour: samples zero).

## Build

All shaders are DXIL SM 6.6 (`modern.hlsl`, one `.cso` per entry point), compiled at build time by the
Windows SDK's `dxc.exe` (10.0.26100: dxcompiler 1.8.2502.11) with `-Zi -Qembed_debug -Od`, so every
shader carries its PDB and source.

```powershell
cmake -S fixtures/d3d12-modern-fixture -B .local/build/d3d12-modern-fixture -G "Visual Studio 17 2022" -A x64 `
      -DWINPIXEVENTRUNTIME_DIR=<repo>/.local/deps/winpixeventruntime   # optional GPU markers
cmake --build .local/build/d3d12-modern-fixture --config Release
```

## Capture

```powershell
$exe = ".\.local\build\d3d12-modern-fixture\Release\d3d12-modern-fixture.exe"
pix-cli acquire.gpu-capture --exe $exe --setenv "FIXTURE_SECONDS=40" --out .\.local\fixtures\modern\fixture-modern.wpix
```

2610.28 on this machine: 532,551 bytes, ~6 s. Tests read `modern/fixture-modern.wpix` from the fixture
directory (`PIX_CLI_FIXTURES` / `.local/fixtures`).

## Oracle

**Queues and frame** (PIX API queue ids on 2610.28: direct 1, compute 18, CPU timeline 17):

```
direct  [0] Signal(ModernFrameFence) GID 1        (previous frame's end-of-frame signal)
        [1] Signal(ModernFenceDirectToCompute, V) GID 2
compute [0] Wait(ModernFenceDirectToCompute, V)   GID 3
        AsyncComputePass  SetComputeRootSignature, 2 x SetComputeRootUnorderedAccessView, Dispatch(1,1,1) GID 4
        [8] Signal(ModernFenceComputeToDirect, V) GID 5
direct  [2] Wait(ModernFenceComputeToDirect, V)   GID 6
        Frame
          SetDescriptorHeaps (ModernResourceHeap, ModernSamplerHeap)
          Clear             ClearRenderTargetView ModernRT GID 7, ModernEnhancedTex GID 8
          EnhancedBarriers  Barrier GID 9 (3 groups: global, buffer x2, texture)
          OMSetRenderTargets, RSSetViewports, RSSetScissorRects, SetGraphicsRootSignature
          BindlessPass      DrawInstanced(6) GID 10 (A), 11 (B), 12 (C), 13 (D)
          IndirectPass      ExecuteIndirect GID 14 -> PIX expands: SetGraphicsRoot32BitConstants, DrawInstanced GID 15,
                            SetGraphicsRoot32BitConstants, DrawInstanced GID 16
          MeshPass          DispatchMesh(1,1,1) GID 17
          GeometryShaderPass DrawInstanced(1) POINTLIST GID 18
          TessellationPass  DrawInstanced(3) 3_CONTROL_POINT_PATCHLIST GID 19
          EnhancedRestore   Barrier GID 20 (texture SHADER_RESOURCE -> RENDER_TARGET)
          PresentCopy       ResourceBarrier GID 21, CopyResource GID 22, ResourceBarrier GID 23
        [59] Signal GID 24, [60] Present GID 25
```

Direct queue: 61 events (indices 0..60), compute queue: 9. V is the captured frame's sync value
(frame number, 1-based); the capture here has V = 2. The end-of-frame Signal (GID 24) names fence
obj#33, which is not in PIX's object table (PIX records its own fence there).

**Resources and objects** (API object ids of this capture): ModernIndirectArgs 10 (64-byte buffer),
ModernIndirectCount 11 (16 bytes), ModernEnhancedTex 15 (8x8 RGBA8, created with layout RENDER_TARGET
via `CreateCommittedResource3`, enhanced barriers only), ModernRT 17 (256x256 RGBA8, legacy states),
ModernRedTex 27 / ModernGreenTex 28 (1x1 RGBA8: 255,0,0,255 / 0,255,0,255), ModernGraphicsRootSignature
19, fences 3 / 4 / 12 (frame, direct-to-compute, compute-to-direct), ModernCommandSignature 30.

`ModernResourceHeap` (8 shader-visible CBV/SRV/UAV descriptors): 3 = ModernEnhancedTex, 5 = ModernRedTex,
6 = ModernGreenTex, every other slot (0, 1, 2, 4, 7) a null Texture2D SRV. `ModernSamplerHeap`:
0 = linear wrap, 1 = point clamp. Graphics root signature (v1.1, `CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED |
SAMPLER_HEAP_DIRECTLY_INDEXED`): [0] 8 x 32-bit constants at b0 (rect x0,y0,x1,y1, texIndex,
samplerIndex, 2 pad), [1] table { SRV t0..t7 } (pixel visibility). Compute root signature: [0] root UAV
u0 (args), [1] root UAV u1 (count).

**Draws and pixels** (ModernRT after GID 19; coordinates in render-target pixels, rectangles
half-open; everything else stays the clear colour 0,0,0,255):

| GID | Pass / draw | Covers | Expected RGBA8 | Sample pixel |
|---|---|---|---|---|
| 10 | A: `ResourceDescriptorHeap[3]` + `SamplerDescriptorHeap[1]` (index from a root constant) | [8,56) x [8,56) | 51,102,153,255 (ModernEnhancedTex clear 0.2,0.4,0.6,1) | (32,32) |
| 11 | B: `ResourceDescriptorHeap[NonUniformResourceIndex(5 + SV_PrimitiveID)]` | [72,120) x [8,56): triangle 0 (upper-left half) red, triangle 1 green | 255,0,0,255 / 0,255,0,255 | (76,12) / (116,52) |
| 12 | C: `ResourceDescriptorHeap[7]` = null SRV | [8,56) x [72,120) | 0,0,0,0 | (32,96) |
| 13 | D: `tableTextures[6]` (descriptor table, index from a root constant) | [72,120) x [72,120) | 0,255,0,255 | (96,96) |
| 15 | ExecuteIndirect command 0 (root constant 0) | [136,168) x [8,56) | 255,255,0,255 | (150,30) |
| 16 | ExecuteIndirect command 1 (root constant 1) | [176,208) x [8,56) | 0,255,255,255 | (190,30) |
| — | command 2 (constant 2, magenta) is in the buffer but not executed (count 2) | [216,248) x [8,56) | stays 0,0,0,255 | (230,30) |
| 17 | AS (2 threads) launches 2 mesh groups; MS group g: quad [8+64g, 56+64g) x [136,184) | 2 quads | g0 204,51,51,255; g1 51,204,51,255 | (32,160) / (96,160) |
| 18 | VS one point; GS `[instance(2)]`, instance i: quad [136+64i, 184+64i) x [136,184) | 2 quads | i0 153,51,204,255; i1 204,153,51,255 | (160,160) / (224,160) |
| 19 | VS 3 control points (136,248) (192,200) (248,248); HS factors 1; DS colour from patch constants | 1 triangle | 102,204,255,255 | (192,240) |

**ExecuteIndirect** (GID 14): `ModernCommandSignature` stride 20 = { CONSTANT root parameter 0, dest
offset 0, 1 value; DRAW }, MaxCommandCount 3, argument buffer ModernIndirectArgs offset 0, count buffer
ModernIndirectCount offset 0. The compute pass (GID 4, `CSIndirectArgs`, 4 threads) writes command k
(k = 0..2) = { k, 6, 1, 0, 0 } and count = 2.

**Fences**: direct GID 2 Signal(ModernFenceDirectToCompute, V) -> compute GID 3 Wait(same, V);
compute GID 5 Signal(ModernFenceComputeToDirect, V) -> direct GID 6 Wait(same, V). ModernFrameFence is
signalled on the direct queue and waited on by the CPU (no GPU wait).

**Barriers**: GID 9 `Barrier` groups: global (SYNC_NONE -> EXECUTE_INDIRECT, NO_ACCESS ->
INDIRECT_ARGUMENT); buffer x2 (ModernIndirectArgs, ModernIndirectCount: same sync/access, offset 0,
size UINT64_MAX); texture (ModernEnhancedTex: SYNC_RENDER_TARGET -> PIXEL_SHADING, ACCESS_RENDER_TARGET ->
SHADER_RESOURCE, LAYOUT_RENDER_TARGET -> SHADER_RESOURCE, all subresources). GID 20: the reverse texture
barrier. GIDs 21 / 23: legacy transitions ModernRT RENDER_TARGET <-> COPY_SOURCE and back buffer
PRESENT <-> COPY_DEST.

**Shader debugger coordinates** (all traced shaders are DXIL with source):

| Stage | GID | Invocation | Expected |
|---|---|---|---|
| VS | 10 | vertex 0 | o.pos = (-0.9375, 0.9375, 0, 1) (pixel 8,8) |
| PS | 10 | pixel (32,32) | heap index 3; sampled (0.2, 0.4, 0.6, 1) |
| CS | 4 (compute queue) | thread 1 | writes command 1 at byte 20 |
| AS | 17 | thread 1 | payload colour (0.2, 0.8, 0.2, 1) |
| MS | 17 | thread 5 (group 1, thread 1) | corner (120, 136) |
| GS | 18 | primitive 0, instance 1 | corners x 200 / 248, colour (0.8, 0.6, 0.2, 1) |
| HS | 19 | primitive 0, control point 1 | (192, 200) |
| DS | 19 | primitive 0 | colour (0.4, 0.8, 1.0, 1); PIX picks domain point (0, 0, 1) = (248, 248) |
