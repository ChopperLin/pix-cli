# d3d12-fixture: deterministic oracle app

A tiny D3D12 app that renders the same frame every time, so every capture of it has exact
expected answers. Source is committed; builds and captures stay under `.local/`.

## Build

```powershell
pwsh scripts/get-winpixeventruntime.ps1          # optional: CPU + GPU PIX markers (accepts its license)
cmake -S fixtures/d3d12-fixture -B .local/build/d3d12-fixture -G "Visual Studio 17 2022" -A x64
cmake --build .local/build/d3d12-fixture --config Release
```

## Capture

pixtool parses its own command line: values with `=` or a leading `--` must be quoted as
`--opt="value"`, so the app also reads `FIXTURE_FRAMES` / `FIXTURE_SECONDS` from the environment
(and `FIXTURE_DEBUG_LAYER=1` = `--debug-layer`, used for the timing Checklist's failing-rule fixture).
PowerShell 7 rewrites `--setenv="A=B"` before pixtool sees it, so pass the whole command line as
one raw string:

```powershell
$px = "C:\Program Files\Microsoft PIX\2610.28\pixtool.exe"
$exe = ".\.local\build\d3d12-fixture\Release\d3d12-fixture.exe"
# GPU capture (2610.28: ~329 KB, ~4 s)
Start-Process $px -NoNewWindow -Wait -ArgumentList "launch $exe --setenv=`"FIXTURE_SECONDS=40`" take-capture --frames=1 save-capture .\.local\fixtures\fixture-gpu.wpix"
# Timing capture (2610.28: ~8 MB, ~6 s)
Start-Process $px -NoNewWindow -Wait -ArgumentList "launch $exe --timing --setenv=`"FIXTURE_SECONDS=15`" take-new-timing-capture .\.local\fixtures\fixture-timing.wpix --duration=3000"
```

The 2505.30 captures of the same app are kept under `.local/fixtures/pix-2505.30/`; the suite
migrates the GPU one with `capture.upgrade` and checks that it yields the same 34 events.

## Oracle

**Frame structure** (GPU markers; one queue `FixtureDirectQueue`):

```
Frame
  ComputePass     SetComputeRootSignature, SetPipelineState, SetComputeRootDescriptorTable,
                  SetComputeRoot32BitConstant, Dispatch(1,1,1) [GID 2], ResourceBarrier(UAV) [GID 3]
  OffscreenPass   ClearRenderTargetView [GID 4], ClearDepthStencilView [GID 5], OM/RS/root/IA setup,
                  DrawInstanced(3,1,0,0) [GID 6]
  PresentCopy     ResourceBarrier [7], CopyResource [8], ResourceBarrier [9]
Signal [1] ... Signal [10], Present [11]
```

pixtool event list: 34 rows (indices 0..33), 11 with a Global ID.

**CPU markers** (WinPixEventRuntime): `CpuFrame` (level 0) containing `RecordComputePass`,
`RecordOffscreenPass`, `RecordPresentCopy`, `Present` (level 1).

**Resources** (debug names): `FixtureOffscreenRT` 256×256 R8G8B8A8_UNORM, `FixtureDepth` 256×256
D32_FLOAT, `FixtureCheckerTex` 64×64 R8G8B8A8_UNORM, `FixtureTriangleVB` (3 × float3+float2),
`FixtureConstants` (256 B), `FixtureComputeOut` (64 × uint, structured UAV),
`FixtureBackBuffer0/1`, heaps `FixtureRtvHeap`/`FixtureDsvHeap`/`FixtureSrvUavHeap`,
`FixtureRootSignature`, `FixtureTrianglePSO`, `FixtureComputePSO`.

**Values**

| Fact | Expected |
|---|---|
| Clear colour of `FixtureOffscreenRT` | (0.1, 0.2, 0.3, 1.0) → RGBA8 (25–26, 51, 76–77, 255) |
| Depth clear / triangle depth | 1.0 / 0.5 |
| Triangle vertices (pos, uv) | (-0.5,-0.5,0.5 \| 0,1), (0,0.5,0.5 \| 0.5,0), (0.5,-0.5,0.5 \| 1,1) |
| `FixtureConstants` | tint (1.0, 0.5, 0.25, 1.0), offset (0,0,0,0) |
| Checker texel (x, y) | white (255,255,255,255) if (x/8 + y/8) even, else blue (0,0,255,255) |
| Shaded pixel | checker × tint: orange (255,127,64,255) or navy (0,0,64,255) |
| `FixtureComputeOut[i]` after Dispatch | i × 2, i in [0, 64) (root constant `multiplier` = 2) |
| Sampler | point, clamp (static, s0) |
| Rasterizer / depth | cull none, depth LESS, write all |

Unorm rounding may differ by 1 from exact arithmetic (observed 25 for 0.1×255 = 25.5); compare with ±1.

## Fault variant (NaN / Inf, shader exceptions)

`fixture-fault.hlsl` differs from `fixture.hlsl` only in `CSMain`: with `zero = multiplier - 2`
(0 at run time), thread 7 stores `asuint(sqrt(zero - 1))` and thread 9 stores `asuint(1 / zero)`.
The app compiles `fixture.hlsl` from its own directory at start-up, so no rebuild is needed: copy
the built `Release` directory, replace its `fixture.hlsl` with `fixture-fault.hlsl` (same name),
and capture as above into `.local/fixtures/fixture-fault.wpix` (or point `PIX_CLI_FAULT_FIXTURE`
at the capture). Hold the `Global\pix-cli-pix-analysis` mutex while capturing when other replays
may run.

| Fact | Expected |
|---|---|
| `FixtureComputeOut[7]` / `[9]` after Dispatch | 0x7FFFFFFF (NaN) / 0x7F800000 (+Inf) on the RTX 5080; every other i: i × 2 |
| Source lines (1-based) | `sqrt` line 52, `1 / zero` line 56 |
| Everything else | as the main fixture (same frame, 34 events, 11 Global IDs) |
