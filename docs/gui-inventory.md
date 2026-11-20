# PIX 2610.28 GUI inventory (bottom-up)

Date: 2026-11-19. Build: PIX 2610.28 (`WinPIX_release_2610.28001`).

The capability matrix was first written top-down from what PIX is known to do. This inventory goes
the other way: it enumerates what the 2610.28 GUI actually registers and maps every user-visible
surface onto a matrix row, so the matrix's denominator is the real GUI and not our guess of it.

## Method

- Static reading only: no PIX, pixtool, capture or replay was started.
- Sources: decompiled `Microsoft.PIX.UI` (C# and BAML-as-XAML, strings resolved from its resources),
  `Microsoft.PIX.Core`, `Microsoft.PIX.Engine.Typedefs`, `Microsoft.PIX.TimingCaptures`,
  `PixTimingCapturesMcp`, and the PIX API headers in the install `include/` folder. The decompiled
  code stays under `.local/decomp` (rule 14); this file cites only class, request, opcode, table and
  string names.
- Ground truth for "which views exist": `Microsoft.PIX.PixViewFactory` registers every dockable view
  (owning document factory, title, `IsInternalOnly`). Only five document factories exist: GPU capture,
  shader analysis, TDR dump, PC connection and timing capture.
- Each surface (pane, tab, lane, sublane, pivot preset, detail panel, command, dialog) was mapped to a
  matrix row or marked new. For rows already `verified`, the GUI's fields were compared with the
  atom's output.
- Spot-checked afterwards: the opcodes named below exist in `PixOpcode` (e.g.
  `PIX_OP_GET_ACTIVE_RESOURCES_LIST` = 1014, `PIX_OP_GET_D3D_STATE` = 1018,
  `PIX_OP_GET_RESOURCE_HISTORY` = 1023, `PIX_OP_VIEW_ROOT_CONSTANTS` = 1037,
  `PIX_OP_GET_SHADER_IL_DISASSEMBLY` = 1099); `src/` calls neither `GatherAccessedResources` nor
  `GetAccessedResources`; `fixture-timing-full.wpix` holds `MemoryPairing` 57, `CpuGpuExecutionMap`
  4,272 and `ApiQueueExecution` 534 rows; `timing.info` outputs only `processCount`.

Raw per-surface tables (117 GPU-side and 155 timing surfaces) are in
`.local/inventory/gui-gpu.md` and `.local/inventory/gui-timing.md`.

## Result

| Area | Surfaces | Covered | Partial | Not in matrix | Other |
|---|---:|---:|---:|---:|---|
| GPU capture, shader analysis, TDR dump, shell | 117 | 34 | 34 | 17 + 15 new | 8 shell chrome or out of scope |
| Timing capture | 155 | 16 | 50 | 79 (13 Xbox-only or internal) | 10 UI-only / budgets |

Consequences for the matrix (applied 2026-11-19):

- **55 new rows**: 20 GPU-side (G0.9, G1.6–G1.9, G2.9–G2.14, G3.9–G3.10, G4.6–G4.7, G5.6, G6.5,
  G7.3, S1, X5), 26 timing (T0.3–T0.4, T1.8–T1.19, T2.5–T2.16), and D1 split into D1–D10 along the
  TDR document's views. All new rows have a named source, so they start as `probe-lead`.
- **O2 → not a target**: 2610.28 has no vendor GPU-trace document. `PixViewFactory` keeps five
  `GpuTraceCapture*ViewName` constants but registers none; the vendor DLLs are analysis plugins
  (counters, occupancy, Dr. PIX), already covered by G5.x. The only similarly named class,
  `GpuTraceDebugEngineAdapter`, belongs to the shader debugger.
- **T0.2 → verified, partial**: `timing.info` has no process or core list (now T0.4).
- **Relabelled GUI surfaces**: G1.4 (Checklist is internal-only; the public view is Warnings), G2.7
  (Pipeline State History = PSO usage), G3.8 (Resource / Heap Mappings; no residency view), G4.4 (the
  debugger's Run to NaN/Inf; there is no exceptions view), X4 (the connection's captured-file list),
  T1.7 (the Memory view is internal-only; the public surfaces are memory pivot tables and allocation
  lists), T2.1 (Range Details is a set of event lists; aggregation is Range Summary).
- **No GUI surface, kept as pixtool extras**: G0.5 (recapture region) and G0.7 (replay CPU timing).
  They stay verified and counted, but they are not GUI parity.

Matrix after the inventory: 122 rows, 117 targets, 56 verified (was 56 / 63).

## Suspected gaps: verdicts

| Suspected gap | Verdict | New / affected rows |
|---|---|---|
| Accessed resources under bindless (SM 6.6 heap indexing, dynamic indexing) | Confirmed; official API `GatherAccessedResources` / `GetAccessedResources` | G2.10 |
| Per-binding flags: referenced, dynamically indexed, invalid descriptor, resource state / enhanced-barrier layout, out-of-bounds heap access | Confirmed; `PIX_OP_GET_ACTIVE_RESOURCES_LIST`, parser already in `src/PixL2Host/ActiveResources.cs` | G2.9 |
| Resource states and barriers per event | Confirmed; `PIX_OP_GET_RESOURCE_HISTORY` (`PixBarrier`, state-incompatible flag) | G3.9 |
| ExecuteIndirect argument decoding | Confirmed; "ExecuteIndirect Args" stage + `PIX_OP_GET_BUFFER_FORMATTING` | G1.6, G3.10 |
| Cross-queue fence edges | Confirmed; built from API-call parameters, a wrapper is enough | G1.7 |
| Dynamic viewport / scissor / blend factor / stencil ref | Confirmed; `PIX_OP_GET_D3D_STATE`, also gives modified / redundant flags | G2.11 |
| Root constant values | Confirmed; `PIX_OP_VIEW_ROOT_CONSTANTS`, static | G2.12 |
| IL / ISA disassembly | Confirmed; GUI uses `PIX_OP_GET_SHADER_IL_DISASSEMBLY` and `PIX_OP_GET_SHADER_DATA`, not the API path that returns E_NOTIMPL | G2.13 |
| Shader debugger on DXIL | **Open.** The GUI's capture debugger sends only `GenerateShaderDxbcTraceRequest` (`IsDxbcBased` is true for captures), so no separate path appears, but `PIX_OP_GET_GPU_SHADER_TRACE` and `PIX_OP_API_GPU_CAPTURE_CREATE_SHADER_DEBUG_TRACE` exist. Settle it by tracing a DXIL shader and recording its IL type | G4.3, G4.6 |
| Debugger stages beyond VS/PS/CS; breakpoints, invocation table, constants | Confirmed | G4.6, G4.7 |
| PS output | GUI shows it when the engine offers a `PIX_BINDING_SHADER_OUTPUT` for PS; probably adapter-dependent. Check G2.9's bindings before calling E_UNEXPECTED a bug | G4.2 |
| Mesh / amplification output | Partly: path exists, nothing verified, needs an MS/AS fixture | G4.2, G4.6 |
| Present / swapchain | Partly: no swapchain view; present order lives in the scheduler context and screenshot planes | G1.8, G0.9 |
| Bundles, VRS view, sampler-feedback view | Refuted: no dedicated surface (VRS is a warning banner) | — |
| Event attribution (PIX event enclosing a sample / switch / file op) | Confirmed | T1.12 |
| Call graph, callee-on-top, function details | Confirmed; pix-cli builds top-down trees only | T2.6, T2.7 |
| Wait analysis | Raw facts covered by T1.4; stall rollups and critical path missing | T2.8, T2.5 |
| GPU work, ExecuteCommandLists and CPU↔GPU link in timing captures | Confirmed | T1.8, T1.9 |
| VSync / frame pacing | Confirmed (custom data "MonitorLane"/"VSync") | T1.11 |
| Per-core CPU usage | Confirmed | T2.9 |
| Leak pairing and allocation call stacks | Confirmed; data already in SQLite (`MemoryPairing`) | T1.14 |
| PIXReportCounter | Path covered by T1.3 but untested; per-process attribution dropped | T1.3 |
| Fibers, ETW custom providers, PC hardware PMC | Refuted (PMC is Xbox-only) | — |
| Budgets | User budget profiles stay out; the in-capture usage ↔ budget counter link belongs to T1.3 | T1.3 |

## Field-level gaps in rows already verified

The new rows above absorb most of these; listed so a "verified" label is read correctly.

- G2.1 `gpu.state`: no dynamic state, no modified / redundant flags → G2.11.
- G2.2 `gpu.state` views: no referenced / dynamic-index / invalid flags, no resource state, no
  accessed resources → G2.9, G2.10.
- G2.3: no root constant values → G2.12.
- G2.6 `gpu.shader`: no IL, ISA, mappings, compile options, stats, IL type, PDB status → G2.13, G2.14.
- G3.1 `gpu.resources`: no estimated size, stride / element count.
- G3.4: raw bytes only, no engine format → G3.10.
- G3.5 `gpu.resource-history`: no read/write, state, decoded barrier → G3.9.
- G4.2: no scissor, RT count; GS / DS / MS / AS output unverified.
- G4.3 `gpu.shader-debug`: VS / PS / CS only; no breakpoints, invocations, constants → G4.6, G4.7.
- G0.3: primary screenshot only → G0.9. G1.3: no root-signature HLSL → G1.9. G6.4: no node inputs → G6.5.
- T1.3: drops counter process, flags, min / max, budget link. T1.6: no flags, call stack, PIX event
  stack, overlap level. T2.3: no N per side or significance (PIX shows a Welch p-value).
