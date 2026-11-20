# d3d12-rt-fixture: deterministic DXR (and work graph) oracle app

A second small D3D12 app, separate from `d3d12-fixture` so that fixture's oracle (34 events,
Global IDs 1–11) stays unchanged. It renders the same ray traced frame every time; with
`FIXTURE_WORK_GRAPH=1` it also dispatches a two-node work graph. Source is committed; builds and
captures stay under `.local/`.

Requirements: DXR tier 1.0+ (RTX 5080 here: tier 1.2), and for the work graph pass work graphs
tier 1.0 in the D3D12 runtime. The Windows 11 26100 in-box runtime reports tier 1.0 on this
machine, so no Agility SDK is used or redistributed. `d3d12-rt-fixture.exe --caps` prints both tiers.

## Build

The DXIL libraries are compiled at build time with the Windows SDK's `dxc.exe`
(10.0.26100: dxcompiler 1.8.2502.11; `-T lib_6_3` for DXR, `-T lib_6_8` for the work graph;
`-Zi -Qembed_debug -Od`). Override with `-DDXC_EXECUTABLE=<path>`.

```powershell
cmake -S fixtures/d3d12-rt-fixture -B .local/build/d3d12-rt-fixture -G "Visual Studio 17 2022" -A x64 `
      -DWINPIXEVENTRUNTIME_DIR=<repo>/.local/deps/winpixeventruntime   # optional GPU markers
cmake --build .local/build/d3d12-rt-fixture --config Release
```

## Capture

```powershell
$exe = ".\.local\build\d3d12-rt-fixture\Release\d3d12-rt-fixture.exe"
pix-cli acquire.gpu-capture --exe $exe --setenv "FIXTURE_SECONDS=40" --out .\.local\fixtures\fixture-rt.wpix
pix-cli acquire.gpu-capture --exe $exe --setenv "FIXTURE_SECONDS=40;FIXTURE_WORK_GRAPH=1" --out .\.local\fixtures\fixture-rt-wg.wpix
```

2610.28 on this machine: both captures 328,978 bytes, ~3 s each. Tests read them from
`PIX_CLI_RT_FIXTURES` (a directory), else from the regular fixture directory.

## Oracle

**Frame structure** (GPU markers; one queue `FixtureRtDirectQueue`):

```
Frame
  BuildPass       BuildRaytracingAccelerationStructure(BLAS) [GID 2], ResourceBarrier(UAV) [3],
                  BuildRaytracingAccelerationStructure(TLAS) [GID 4], ResourceBarrier(UAV) [5]
  SetDescriptorHeaps
  RayPass         SetComputeRootSignature, SetComputeRootDescriptorTable, SetComputeRootShaderResourceView,
                  SetPipelineState1, DispatchRays(256,256,1) [GID 6]
  PresentCopy     ResourceBarrier [7], CopyResource [8], ResourceBarrier [9]
Signal [1] ... Signal [10], Present [11]
```

pixtool / PIX API event list: 25 rows (indices 0..24), 11 with a Global ID; DispatchRays is index 14.
With `FIXTURE_WORK_GRAPH=1` a `WorkGraphPass` follows `RayPass`: SetComputeRootSignature,
SetComputeRootUnorderedAccessView, SetProgram [GID 7], DispatchGraph [GID 8], ResourceBarrier [9];
`PresentCopy` becomes 10–12, Signal 13, Present 14 (31 events, index of DispatchGraph 19).

**Geometry and acceleration structures**

| Fact | Expected |
|---|---|
| `FixtureRtVertexBuffer` | 3 × float3: (-0.5,-0.5,0), (0,0.5,0), (0.5,-0.5,0) |
| `FixtureRtIndexBuffer` | R16_UINT 0, 1, 2 (+1 padding index) |
| BLAS `FixtureRtBlas` | 1 triangle geometry, OPAQUE, PREFER_FAST_TRACE |
| TLAS `FixtureRtTlas` | 2 instances of the BLAS, mask 0xFF |
| Instance 0 | transform rows (0.5,0,0,-0.5), (0,0.5,0,0), (0,0,0.5,0); InstanceID 10; hit group contribution 0; flags NONE |
| Instance 1 | transform rows (0.5,0,0,0.5), (0,0.5,0,0), (0,0,0.5,1); InstanceID 20; hit group contribution 1; flags TRIANGLE_CULL_DISABLE |

PIX's acceleration structure view reports the built BLAS as 3 vertices with no index buffer
(index format UNKNOWN, index count 0): it shows the geometry it decoded from the build, not the
build inputs. AS buffer sizes (prebuild info; 2,560 / 2,304 bytes here) are driver-specific.

**Raytracing pipeline** (`FixtureRtStateObject`, DXIL library `rt.hlsl`): exports `RayGen`, `Miss`,
`ClosestHit`; hit group `HitGroup` (triangles, closest hit only); payload 16 bytes, attributes 8,
max recursion 1. Global root signature `FixtureRtGlobalRootSignature`: [0] table { UAV u0 }, [1]
root SRV t0 (TLAS). Local root signature `FixtureRtHitLocalRootSignature` (hit group only): [0]
4 × 32-bit constants at b0, space1.

**Shader table** `FixtureRtShaderTable` (256-byte upload buffer; identifiers are 32 bytes and
driver-specific):

| Range (DispatchRays) | Offset | Size / stride | Record |
|---|---|---|---|
| Ray generation | 0 | 32 | `RayGen`, no root arguments |
| Miss | 64 | 32 / 32 | `Miss`, no root arguments |
| Hit group | 128 | 128 / 64 | record 0: `HitGroup`, constants (1,0,0,1); record 1: `HitGroup`, constants (0,1,0,1) |
| Callable | — | 0 | none |

**Rays and output** `FixtureRtOutput` (256×256 R8G8B8A8_UNORM UAV, copied to the back buffer):
one orthographic ray per pixel, origin ((x+0.5)/128−1, 1−(y+0.5)/128, −1), direction (0,0,1),
TMin 0, TMax 100, ray flags 0. Hit group index = InstanceContributionToHitGroupIndex.

| Fact | Expected |
|---|---|
| Hit on instance 0 | red (255,0,0,255), TCurrent 1.0; e.g. pixel (64,138), (64,100) |
| Hit on instance 1 | green (0,255,0,255), TCurrent 2.0; e.g. pixel (192,138) |
| Miss | blue (0,0,255,255), TCurrent 100; e.g. (128,128), (5,5), (64,160) |
| Pixel counts after DispatchRays | red 2,048 (x 32–95, y 97–159), green 2,048 (x 160–223, y 97–159), blue 61,440 |
| DXR invocations | 65,536: ClosestHit 4,096, Miss 61,440 (PIX logs no ray generation entries) |

**Work graph** (`FIXTURE_WORK_GRAPH=1`; `FixtureWgStateObject`, program `FixtureWorkGraph`, DXIL
library `wg.hlsl`, global root signature `FixtureWgRootSignature` = root UAV u0):

| Node | Index | Launch | Notes |
|---|---|---|---|
| `WgEntry` | 0 | broadcasting, grid (1,1,1), 4 threads | entrypoint 0, input record `{ uint base }` (4 bytes), base = 100 |
| `WgLeaf` | 1 | thread | not an entrypoint; record `{ uint index; uint value; }` |

`FixtureWgOut` (4 × uint) after DispatchGraph: 100, 110, 120, 130.
