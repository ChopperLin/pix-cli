# PIX GUI parity capability matrix

## Purpose

This is the completion ledger for pix-cli. The goal is parity with what the PIX on Windows GUI
can show once a capture is open, delivered as Agent-facing semantic atoms. Each row is one fact
family, with the cheapest admissible source:

| Source tier | Meaning | Support status |
|---|---|---|
| **P** — `pixtool.exe` | Documented PIX CLI. Reuse; do not re-implement. | Official |
| **S** — Timing SQLite | Timing captures are SQLite; `PixStorage.dll` extension expands compressed tables. | Official description, explicitly "not a supported API" |
| **API** — PIX API SDK | `pixapi.dll` / `PixApiCsExt.dll` (net10.0), documented headers and Doxygen shipped with 2610.28 (`IPixFactory` → capture, timing, connection, DX dump, shader profiling documents). | Official, documented |
| **API-x** — PIX API experimental | `PixApiCsExt.experimental.dll` (`Microsoft.PIX.Internal.*`), e.g. shader debugging traces. | Shipped, marked experimental |
| **L2** — internal requests | Hosting `Microsoft.PIX.UI`/`Core` request types against `WinPixEngineHost.exe`, found by probing. Only for facts neither pixtool nor the PIX API exposes. | Unsupported, exact-build pinned |
| **W** — wrapper | Derived only from other atoms (join, filter, compare). Creates no new facts. | n/a |

Order of preference (rule 1): **P / S → API → API-x → L2.** PIX API candidates come from the
2610.28 headers (survey "PIX API SDK"); several `PIX_EVENT_INFO` fields are undocumented, so every
API atom must first match the pixtool oracle. L2 request names come from reflecting PIX 2505.30
and are leads only; the 2505.30 `Microsoft.PIX.Automation` facade no longer ships.

The row set follows the bottom-up [GUI inventory](gui-inventory.md) of 2610.28 (2026-11-19): every
view `PixViewFactory` registers was mapped to a row. Rows added by it start as `probe-lead`.

## Status vocabulary

Each row has exactly one status:

1. **not a target**: deliberately excluded from the denominator.
2. **unavailable**: an exact fixture/decoder audit proved the fact cannot be obtained.
3. **verified**: public atom plus real-fixture closure on an exact admitted PIX build.
4. **fixture-ready**: contract exists, no matching real fixture has closed it yet.
5. **probe-lead**: a concrete source (pixtool command or internal request type) is identified, no contract yet.
6. **pending**: no source selected yet.

## Identity keys (shared by every atom)

- `CaptureKey` = SHA-256 + byte length of the capture file + exact PIX build that decoded it.
- `GpuEventKey` = `CaptureKey` + queue + **event index** + event name, plus the PIX **Global ID**
  when the event is a GPU work item. Observed on 2505.30: markers and state-setting calls have no
  Global ID; the event index (pixtool CSV first column, Automation `EventListEntry.Id`) is shared by
  both paths, so the pixtool CSV is the oracle for L2 event atoms. Atoms re-verify the name; a
  marker name alone is never an identity (pixtool documents `--marker` as undefined across queues).
- `ResourceKey` = `CaptureKey` + API object ID (+ subresource where relevant).
- `TimingKey` = `CaptureKey` + table + row identity from SQLite; counter IDs are per capture and
  are never hardcoded. GPU-capture counter IDs (PIX API) are valid only within one analysis session
  (they changed between sessions on the same capture); resolve counters by name per session.

## Completion summary

| Layer | Families | Target | Verified |
|---|---:|---:|---:|
| X — acquisition | 5 | 5 | 4 |
| G0 — GPU capture, official slice | 9 | 9 | 8 |
| G1 — event structure | 9 | 9 | 5 |
| G2 — state at event | 14 | 14 | 8 |
| G3 — resources | 10 | 10 | 8 |
| G4 — geometry and shader execution | 7 | 7 | 5 |
| G5 — performance inside a GPU capture | 6 | 6 | 1 |
| G6 — ray tracing and work graphs | 5 | 5 | 4 |
| G7 — editing and visualizers | 3 | 2 | 0 |
| S — shader analysis document | 1 | 1 | 0 |
| T — timing capture | 39 | 38 | 12 |
| D — TDR/DRED dump | 10 | 10 | 0 |
| O — other documents and live tools | 4 | 1 | 1 |
| **Total** | **122** | **117** | **56** |

Before the GUI inventory the ledger read 56 / 63. "Verified, partial" rows count as verified; their
missing GUI fields are now separate rows (see [GUI inventory](gui-inventory.md), field-level gaps).
G0.5 and G0.7 have no GUI surface (pixtool extras) but stay counted.

Verified rows close against the deterministic `fixtures/d3d12-fixture` captures on PIX 2610.28
(re-captured with 2610.28; first closed on 2505.30, now retired). On the migrated game capture
`DLSSRR-OFF`, G0.1 also closes; G3.2 is blocked by a replay device-removed on this machine's
GPU/driver (see survey).

## X — acquisition (effectful; writes captures)

| ID | GUI surface | Fact / action | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| X1 | Connect / process list | Running D3D processes, attachability | API | `IPixConnectionDocument::GetRunningProcesses` → `IPixProcessInfo` (pixtool has no process list) | P0 | verified (`acquire.processes`: the running fixture app is listed at its pid, x64, unsupported reason NONE; 206 processes on this machine; no capture, no analysis) |
| X2 | Launch / GPU Capture | Launch or attach, take N-frame GPU capture | P | `launch <exe> [--command-line --working-directory --setenv]` / `attach <pid>`, `take-capture --frames=N`, `save-capture` | X1 | verified (`acquire.gpu-capture --out`: fixture app launched, 1-frame capture of 329,090 bytes with the oracle's 34 events and Global IDs 1–11; staged in the run directory, moved to --out, never overwrites) |
| X3 | Timing Capture | Take timing capture with options | P / API | `launch --timing` + `take-new-timing-capture --duration --file-io --virtual-alloc-events --heap-alloc-events --no-callstacks ...`; `StartTimingCapture`, `StopTimingCapture` | X1 | verified, launch path (`timing.capture`: fixture Release launched, 1.0 s / 1.5 s captures (10.3 MB) hold the CpuFrame/ComputePass markers; options become pixtool flags and reappear in PIX's Capture Options (`--callstacks false` → CaptureContextSwitchAndReadyThread:1, `--cpu-samples false` → no CaptureCpuSamples); runs under the analysis lock; writes only `--out`). Attaching to a running process needs X1 |
| X4 | Connection: captured-file list | Save all recent captures | P | `take-capture` × N then `save-all-captures <dir>` in one pixtool session | X2 | verified (`acquire.gpu-capture --captures 2 --out-dir`: two fixture captures, PIX's own file names) |
| X5 | Device D3D settings (read) | Current debug-layer, GBV, DRED and message break / mute settings on the device | L2 | `PIX_OP_GET_D3D_DEBUG_LAYER_SETTINGS`, `_DEVICE_SETTINGS`, `_DRED_SETTINGS`, `_MESSAGE_*` (writes are mutating and stay out) | X1 | probe-lead |

## G0 — GPU capture, official slice

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G0.1 | Events view (flat) | Event list with Global ID, name, queue, timing and selected counters | P / API | `save-event-list --counters --counter-groups --queue-name`; `IPixGpuCaptureQueueInfo::GetEvent` | P0 | verified (structure, `gpu.events`, both sources; API = pixtool row for row on fixture, DLSSRR-OFF 20,980 and DLSSRR-ON 20,896 events); counter columns verified without the performance-logging permission (`gpu.counter-values` via `CollectCounters` = pixtool `--counters` on all 34 fixture rows x 6 counters; PS Invocations 8,192 and IA Vertices 3 at the draw, CS Invocations 64 at the dispatch; NVIDIA counters too; DLSSRR-OFF all 3,109 Global IDs, collect 28 s) |
| G0.2 | Counters picker | Counter catalog for this capture and adapter | API / P | `IPixGpuCaptureAnalysis::GetGpuCounters` → `GetCounters` / `GetCounterGroups` (id, name, description, data type, groups); oracle: pixtool `list-counters` | P0 | verified (`gpu.counters`: fixture 3,176 counters equal pixtool's list in order minus its 4 timing columns; 30 groups; D3D pipeline statistics group = the 11 D3D12 fields; DLSSRR-OFF same catalog on this adapter; data type reads 7, undocumented) |
| G0.3 | Screenshot | Capture-time screenshot PNG | P | `save-screenshot` | P0 | verified (`gpu.screenshot`) |
| G0.4 | Debug layer replay | Replay validates under debug layer (pass/fail) | P / API (partial) | `run-debug-layer`; `PIX_ANALYSIS_ENABLE_DEBUG_LAYER` (no message API; `StartAnalysis` with it throws `NotImplementedException` on 2610.28) | P0 | verified (`gpu.debug-layer`: fixture verdict `passed` = pixtool exit 0 after the debug-layer request `PIX_OP_GET_TITLE_WARNINGS`; pass/fail only, pixtool prints no messages (`messages.state = unavailable`, see G1.5); the log's one device-removed entry, reason 0x887A0007, is returned verbatim) |
| G0.5 | Recapture region (pixtool only; no GUI surface) | New capture from a Global ID range | P | `recapture-region --start --end` | G0.1 | verified (`gpu.recapture`: fixture GID 2..8 → new 266,745-byte capture, 72 events / 11 GIDs; its work items minus PIX's Signals are the 7 range items in order; unknown GID → `event.not_found`, nothing written; existing `--out` refused without `--overwrite true`) |
| G0.6 | Export to C++ | Standalone C++ project | P | `export-to-cpp` | P0 | verified (`gpu.export-cpp`: fixture → 44 files, 557,907 bytes incl. `CMakeLists.txt`, paged file list; no replay; project not compiled; license-accepting options never passed) |
| G0.7 | Replay CPU timing (pixtool only; no GUI surface) | Per-API CPU record time during playback | P | `perform-single-playback --time-cpu` | P0 | verified with a user-writable engine directory (`gpu.replay-cpu-timing --pix-dir <writable copy of 2610.28>`: fixture 27 method ids × N playbacks, ms or cycles); on a standard install it is `replay.cpu_timing_not_written` (the engine writes its CSV into the read-only PIX install directory; pixtool still exits 0) |
| G0.8 | Capture info | Capture identity, adapter, OS, producer metadata | API | `IPixGpuCaptureFileInfo`, `GetApplicationDescription`, `IPixCaptureFileConverter::GetGpuCaptureFileFormat`; migration: pixtool `upgrade-gpu-capture` (`capture.upgrade`) | P2 | verified (`gpu.info`: format, writing PIX version, device, driver, app, queues; file identity via `capture.info`) |
| G0.9 | Screenshot planes | Primary / secondary / HDR / SDR planes and the Present event | API | `IPixGpuCaptureDocument::GetCapturedScreenshot` (`IPixCapturedScreenshot`) | G0.3 | probe-lead (static; low) |

## G1 — event structure

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G1.1 | Events view (tree) | Marker / command list / queue hierarchy with spans | API | `PIX_EVENT_INFO.Index/ParentIndex/CommandListId` per queue (fields undocumented; matched the pixtool oracle) | P2, G0.1 oracle | verified (`gpu.events --source api`: tree, all GPU queues, `commandListId`; CPU timeline queue refused, see survey) |
| G1.2 | Event details | Typed API call parameters | API | `PIX_EVENT_INFO.ApiCallData` (XML: function element, parameters in call order, nested structs) | G1.1 | verified (`gpu.event`: parameters parsed from the XML, raw kept) |
| G1.3 | API objects | Object inventory, names, types, details | API (partial) / L2 | `IPixGpuCaptureDocument::GetD3D12ApiObjects` returns only resources and heaps on 2610.28 (`gpu.objects`); full table: public `GetApiObjsRequest` (`PIX_OP_GET_API_OBJECTS`), details `PIX_OP_GET_API_OBJECT`, both without a replay | P2 | verified (`gpu.object-inventory`, L2, no replay: fixture 17 objects with main.cpp's names and the ids gpu.state uses (queue 1, device 2, fence 3, allocator 5, PSOs 10/12, root signature 11, SRV/UAV heap 13, 7 resources, 2 unnamed command lists); details = PIX's panel rows (queue Type DIRECT, root signature 4 parameters + point/clamp static sampler, PSO → root signature link 11); DLSSRR-OFF 92,675 objects in 15 types (3 queues, 52 allocators, 52 command lists, 305 graphics + 170 compute PSOs, 334 state objects, 322 root signatures, 15 descriptor heaps, 10 fences, ...), its 91,406 resources + heaps equal the PIX API's by id, type and name; ~3 s fixture, ~17 s game incl. copy. PIX omits non-shader-visible descriptor heaps (fixture RTV/DSV) and reports address/size 0 for every object) |
| G1.4 | Warnings (Checklist is internal-only) | Capture warnings and rule violations | L2 | `TitleWarningsGetRequest` (`PIX_OP_GET_TITLE_WARNINGS`) per `PixTitleWarningGroup`, PIX's own `TitleWarningsSerializer` | P2 | verified (`gpu.warnings --group static-analysis / dynamic-analysis / warnings-analysis`: fixture instances point at the oracle's objects — inefficient clear colour at Clear GID 4, split-barrier at barrier GID 7 on obj#6, structured buffer on compute PSO obj#12 at GID 2, root signature obj#11; `gpu-validation` is cancelled by PIX on this path (`l2.request_cancelled`), `driver-reported` is E_NOTIMPL on the RTX 5080 (`feature.unsupported_by_adapter`)) |
| G1.5 | Debug layer messages | Messages with event association | L2 | `TitleWarningsGetRequest` with `PIX_WARNING_GROUP_SDK_LAYERS` (debug-layer replay inside PIX) | G0.4, G1.1 | verified (`gpu.warnings --group sdk-layers`: fixture clean (0); DLSSRR-OFF 4 debug-layer messages, e.g. "Create sampler comparison func ignored" with 177 instances and per-instance message text, ~30 s request) |
| G1.6 | ExecuteIndirect arguments | Argument and count buffers of an ExecuteIndirect, decoded per command signature | W + L2 | G2.9 at stage `PIX_PIPELINE_STAGE_EXECUTEINDIRECT` (`PIX_BINDING_INDIRECT_ARGS/COUNT`) + G3.10 format + G3.4 bytes; flag `replay-argument-buffers` picks capture-time vs replay-time buffers | G2.9, G3.10 | probe-lead (replay; medium; needs an ExecuteIndirect fixture) |
| G1.7 | Timeline Signal/Wait arrows | Fence edges across and within queues: signaller, waiter, fence object, value | W | join `gpu.events` across queues with `gpu.event` `Signal` / `Wait` parameters; object identity via G1.3 (GUI: `PIX_OP_GET_API_OBJECT_REFS`) | G1.1, G1.2, G1.3 | probe-lead (static; low; needs a two-queue fixture) |
| G1.8 | Events: CPU timeline / scheduler contexts | ExecuteCommandLists, queue Signal/Wait, Present / swap order (`CB_TIMELINE_SWAP`, `KICKOFF`) | L2 | `PIX_OP_GET_EVENT_LIST` for `PIX_CONTEXT_TYPE_CPU` / `_SCHEDULER` (`PIX_OP_GET_AVAILABLE_ENGINE_CONTEXTS`); never the API's CPU queue `GetEvent` (rule 13) | G1.1 | probe-lead (static; medium) |
| G1.9 | Root signature as HLSL | HLSL text of root signatures / state objects | L2 | `RootSignatureToHlslRequest` (`PIX_OP_GET_ROOTSIGNATURE_HLSL`) | G1.3 | probe-lead (static; low) |

## G2 — state at an event

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G2.1 | Pipeline view / State | PSO, IA, RS, blend, depth-stencil, viewports, scissors | API (partial) / L2 | `GetProgramState` → `IPixGenericPipeline::GetPipelineState`; viewports/scissors/blend factor: DX dump `IPixD3DState` only, else `GpuD3DStateRequest` | G1.1 | verified, partial (`gpu.state` pipeline: PSO desc incl. blend, rasterizer, depth-stencil, RT/DSV formats, input layout; dynamic viewports/scissors/blend factor not on the static path → G2.11) |
| G2.2 | Pipeline: per-stage resources | Bound SRV/UAV/CBV/RTV/DSV per stage | API | `IPixGenericPipeline::GetResourceViews`, `GatherAccessedResources` | G2.1 | verified (`gpu.state` views: per-view type, desc, resource, stage/register/root parameter/heap index; fixture oracle, game draw; GUI's referenced / dynamic-index / invalid flags, states and accessed resources → G2.9, G2.10) |
| G2.3 | Root parameters | Root signature, root constants, root descriptors | API (partial) | `IPixRootSignature::GetDesc`, `IPixRootConstants`, `IPixRootParameterResourceBinding` | G2.1 | verified, partial (`gpu.state` root signature parameters and root bindings; root constant values return E_INVALIDARG on the static path → G2.12) |
| G2.4 | Descriptor heaps | Heap contents, descriptor fields | API (partial) / L2 | per-binding heap index: `IPixRootParameterResourceBinding::GetDescriptorHeapIndex` (official; `GetDescriptorHeap` answers 0x80070490 static and with analysis); heap list and contents at a Global ID: `PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS` / `PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT` (no replay) | G1.3 | verified (`gpu.descriptor-heaps`: fixture heap 13 at Draw GID 6 = main.cpp ([0] SRV → FixtureCheckerTex R8G8B8A8_UNORM 2D, [1] UAV → FixtureComputeOut 64 × 4 B) and = the PIX API's table bindings (SRV heap index 0 at GID 6, UAV index 1 at GID 2); DLSSRR-OFF: all 15 heaps parse exactly (12.7 M rows, sizes 3 … 1,000,000, e.g. `CreateUNIHeap_0_950272` → 950,272), at draw 347 heap 41652 agrees with all 5 SRV table bindings of the PIX API and heap 91740 with none (the sampler binding is not compared); PIX's list reports descriptorCount 0xFFFFFFFF (kept raw); RTV/DSV heaps are not in PIX's list) |
| G2.5 | Samplers | Sampler descriptions | API | `IPixSampler::GetSamplerDesc`, `IPixStaticSampler` | G2.2 | verified (`gpu.state` sampler and static sampler descriptions) |
| G2.6 | Shader views | Bound shaders: identity, DXIL/ISA disassembly, HLSL source, PDB status | API | `IPixGpuProgram::GetShaders` → `IPixShader` → `GetNodes(SOURCE_CODE/IL/ISA)` → `IPixShaderNode::GetCode`; needs a running analysis | G2.1 | verified, partial (`gpu.shader`: entry point, target and HLSL source equal the fixture's `fixture.hlsl` after StartAnalysis; IL/ISA return E_NOTIMPL for the fixture's DXBC and the game's shaders; game source 0x8ABC0031; hash/size empty; IL/ISA → G2.13, PDB status → G2.14) |
| G2.7 | Pipeline State History (PSO usage) | Where a state value was set | L2 | 2610.28's Pipeline State History is PSO usage: `PIX_OP_GET_PSO_USAGE_HISTORY` (PSO API ids → Global IDs) | G2.1 | verified (`gpu.pso-usage`: fixture triangle PSO 10 → Draw GID 6, compute PSO 12 → Dispatch GID 2; `--global-id` resolves the bound PSO via the PIX API; raw ids that are not PSOs return empty and are labelled unverified) |
| G2.8 | Shader references | Which events use a shader | L2 | `PIX_OP_GET_SHADER_REFS` (engine shader id = PIX API shader id, stage, Global IDs) | G2.6 | verified (`gpu.shader-references`: fixture VS 5 and PS 6 → Draw GID 6, CS 7 → Dispatch GID 2; blob fully accounted for) |
| G2.9 | Pipeline: per-stage resource flags | Per binding: bound / referenced / dynamically indexed / invalid descriptor, shader-side name, resource state or enhanced-barrier layout, root-signature source, out-of-bounds descriptor-heap accesses | L2 | `PIX_OP_GET_ACTIVE_RESOURCES_LIST` per `PixPipelineStageType` (`PixGpuResourceBindPoint`, `PixGpuResourceRecord`, `PixOutOfBoundsAccess[]`); parser in `src/PixL2Host/ActiveResources.cs` (used by G6.1, G6.4) | G2.2, G1.1 | probe-lead (replay; low) |
| G2.10 | Gather Accessed Resources (bindless) | Resources shaders actually accessed per event, incl. SM 6.6 heap indexing and dynamic indexing | API | `IPixGpuCaptureAnalysis::GatherAccessedResources` → `GetAccessedResources` (`PIX_RESOURCE_BINDLESS`); L2 fallback `PIX_OP_GATHER_ACCESSED_RESOURCES` + `PIX_BINDING_DESCRIPTOR_HEAP_DYNAMIC_RESOURCES` | G2.2 | probe-lead (replay + instrumentation, whole-capture pass; medium; needs a bindless fixture) |
| G2.11 | State view | Full D3D state at an event: viewports, scissors, blend factor, stencil ref, topology, IA / OM bindings, root arguments, modified / redundant flags against the previous Global ID | L2 | `GpuD3DStateRequest` (`PIX_OP_GET_D3D_STATE`) at the GID and the previous GID | G2.1 | probe-lead (replay; low–medium) |
| G2.12 | Root constants viewer | Root constant values per root parameter | L2 | `ViewRootConstantsRequest` (`PIX_OP_VIEW_ROOT_CONSTANTS`: GID, stage, root signature, parameter index) | G2.3 | probe-lead (static; low) |
| G2.13 | Shader viewer IL / ISA tabs | DXIL / DXBC IL disassembly, ISA per hardware stage, IL↔ISA↔HLSL mappings, compile options, stats, IL type, per-instruction resource uses | L2 | `ShaderILDisassemblyRequest` (`PIX_OP_GET_SHADER_IL_DISASSEMBLY`), `ShaderDataRequest` (`PIX_OP_GET_SHADER_DATA`); the API's `GetNodes(IL/ISA)` is E_NOTIMPL | G2.6 | probe-lead (replay; medium) |
| G2.14 | Shader Symbols | Per shader: PDB result, compiler version, PDB path, loaded-from path, load errors, full-PDB flag | L2 | `PIX_OP_GET_SHADER_PDB_INFO` (`ShaderPdbInfo`) | G2.6 | probe-lead (static; search paths change answers; low) |

## G3 — resources

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G3.1 | Resources table | Resource inventory and descriptions (format, dims, flags, heap) | API | `GetD3D12Resources` → `IPixD3D12Resource` (desc, clear value, heap info) | G1.3 | verified (`gpu.resources`: fixture oracle; game 91,156 resources) |
| G3.2 | Resource view (RTV/depth) | Render target or depth image at an event | P | `save-resource --global-id --rtv / --depth` | G0.1 | verified (`gpu.export-target`; fixture, and DLSSRR-OFF draw 347 on driver 617.42) |
| G3.3 | Resource view (texture) | Any texture subresource at an event | API | `GetTextureBytesFromResource(res, event, {Subresource, Sample, BeforeEvent})`; `E_NOTIMPL` for some formats | G3.1, G1.1 | verified (`gpu.resource`: texture subresource bytes + footprint after/before a work item; fixture RT, checker texture; game replay works with ignore-incompatibilities; BC footprints give rowPitch per row of 4×4 blocks, e.g. BC7 1024×1024: rowPitch 4096, numRows 256; `--png` covers RGBA8/BGRA8 and BC1–BC5/BC7, BC6H stays `png.unsupported_format`) |
| G3.4 | Buffer view | Buffer bytes with a typed format | API (partial) | `GetBufferBytesFromResource/View` (raw bytes; typed formatting is ours) | G3.1, G1.1 | verified, partial (`gpu.resource`: raw buffer bytes; fixture UAV = i*2; typed formatting is the caller's; engine formats → G3.10) |
| G3.5 | Resource history | Events that use a resource | API (partial) | Scan of every GPU work item: `ApiCallData` parameters naming `obj#<id>` + `GetProgramState` → `GetResourceViews` → resource; oracle: `IPixD3D12Resource::GetViews` → `GetBindings` (its `GetEvent` sets only the marker name on 2610.28) | G3.1, G1.1, G2.2 | verified, partial (`gpu.resource-history`: fixture all 7 resources equal main.cpp, PIX binding count reconciled; DLSSRR-OFF CloudCoverage_30 3/3, CloudShadow 15/15, scratch buffer 788/788 bindings over 3,203 work items; RTV/DSV clears name a descriptor and stay explicit unmatched candidates; read/write, states and barriers → G3.9) |
| G3.6 | Pixel inspector | Pixel value at a coordinate | W over API | decode G3.3 texture bytes at (x, y) | G3.3 | verified (`gpu.resource --pixel`: texel decode for common DXGI formats and BC1–BC7 (BC4/BC5 SNORM as floats in [-1, 1], BC6H as half floats, _SRGB not linearised); unsupported formats and typeless BC4/BC5/BC6H are explicit. BC7_UNORM_SRGB CloudCoverage_30 1024×1024 from DLSSRR-OFF draw 347 equals Pillow 12.1.1 for all 1,048,576 pixels (decode and PNG); random blocks equal Pillow for BC7 modes 0–7, BC1 (incl. punch-through), BC2, BC3, BC4, BC5; BC4/BC5 SNORM equal the float spec formula (≤ 1.2e-7); BC6H UF16/SF16 all 14 modes bit-exact against a spec reference that, with Pillow's two deviations switched on, equals Pillow) |
| G3.7 | Pixel history | Per-pixel modification records and kill reasons | L2 | `PIX_OP_GET_PIXEL_HISTORY` (`PixOpGetPixelHistory` → `PixelHistoryHeader` + `PixelModificationRecord[]`); engine id from `PIX_OP_PREFETCH_ALL_RESOURCES` (`PixGpuResourceDesc.ApiRef`) | G3.6 | verified (`gpu.pixel-history`, L2 via `src/PixL2Host`, pinned to 2610.28: fixture RT (128,128) recreation → Clear GID 4 (25,51,76,255) → Draw GID 6 (255,127,64,255), (5,5) clear only; DLSSRR-OFF CloudShadow (251,5) Draw 347 before/after byte-identical to the PIX API texture bytes; several engine ids per resource are checked for equal answers) |
| G3.8 | Resource / Heap Mappings | Heaps, placement, aliasing (no residency view in GPU captures) | API (partial) | `IPixD3D12Heap` (desc, placed resources), `IPixPlacedD3D12Resource::GetHeapId/GetHeapOffset`, `IPixCommittedD3D12Resource::GetHeapProperties`, `IPixReservedD3D12Resource` tiling, `IPixTileMappings` events/snapshots (what PIX's Heap/Resource Mappings views read); no `GpuMemoryResourceBindingsRequest` in 2610.28 | G3.1 | verified, partial (`gpu.heaps`, static: `fixtures/d3d12-heap-fixture` = its README (2 heaps 1 MiB / 256 KiB, A@0, B@0, C@65,536, D@262,144, same-offset {A,B}, proven overlaps A–B and B–C 65,536 B each, reserved texture 4 tiles 128×128, 3 mapped at frame start, UPDATE at GID 2 (0,1) → heap tile 2); fixture 7 committed (5 DEFAULT, 2 UPLOAD) = main.cpp; DLSSRR-OFF 250 heaps, 89,795 placed resources reconciled heap ↔ resource, 1,361 committed, 0 reserved, 0 proven overlaps, 4 s. Aliasing is a lower bound (texture allocation sizes are not in the API); residency unavailable on this path) |
| G3.9 | Resource History (engine) | Per event: read / write, binding slot, state or layout, decoded barrier (transition, aliasing, UAV, global, texture, buffer), state-incompatible flag, memcopy / destroy, full vs partial | L2 | `GpuResourceHistoryRequest` (`PIX_OP_GET_RESOURCE_HISTORY`, `PixGpuResourceReadWriteRecord[]`); oracle: the G3.5 scan | G3.5, G3.1 | probe-lead (replay; low–medium) |
| G3.10 | Buffer viewer formatting | Engine format for a bound buffer: cbuffer layout from reflection, vertex layout, structured views, ExecuteIndirect argument layout | L2 | `BufferFormattingRequest` (`PIX_OP_GET_BUFFER_FORMATTING`: resource, GID, slot) → format string, applied to G3.4 bytes | G3.4, G2.9 | probe-lead (replay; medium: format-string grammar) |

## G4 — geometry and shader execution

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G4.1 | Mesh viewer | VS input and output vertices | L2 | `PIX_OP_GET_MESH_INFO` (MeshRequest form) + `PIX_OP_VIEW_BUFFER`; VS output via `ShaderOutputRequest` | G2.1 | verified (`gpu.mesh`: fixture Draw GID 6 TRILIST, 3 vertices, stride 20, POSITION R32G32B32_FLOAT, positions and VS SV_Position/TEXCOORD equal main.cpp; one replay session for both) |
| G4.2 | Shader output | Per-stage outputs | L2 | `ShaderOutputRequest` (`PIX_OP_GET_SHADER_OUTPUT`): layout + raw vertices | G2.6 | verified, partial (`gpu.shader-output`: VS output equals the fixture oracle; PS output answers E_UNEXPECTED on this path) |
| G4.3 | Shader debugger | Bounded run-to-completion trace for one pixel/vertex/thread | L2 (API-x probed) | The 2610.28 GUI's capture debugger: `PIX_OP_GET_DXBC_SHADER_TRACE` (`GenerateShaderDxbcTraceRequest` blob) + `PIX_OP_GET_SHADER_DEBUG_CAN_STEP/STEP/INSTRUCTION_OFFSET/SOURCE_LINE/VARIABLES/CALLSTACK`. API-x `GenerateShaderDebuggingTrace` → `IPixShaderDebuggingData` works but its variables and code locations are E_NOTIMPL for DXBC shaders | G2.6, G3.7 | verified (`gpu.shader-debug`: fixture CS thread 5: `imul` writes r0.x = 10 = 5 × 2 (line 47), then `store_structured`, end at `ret`; PS (128,128): o0 = (1, 0.5, 0.25, 1) = orange, sampled texel white; VS vertex 1: o0 = (0, 0.5, 0.5, 1), o1 = (0.5, 0); uncovered pixel (5,5) and thread 100 → `debug.no_invocation`. DLSSRR-OFF draw 347 PS (251,5): 3,165 steps, o0 = UNORM16 (1340, 92, 1517, 12) = the pixel-history after-value; no PDB → `missing_pdb`. API-x path on DXIL shaders untested: no DXIL fixture. Open: the GUI sends only this DXBC-named request for captures, yet `PIX_OP_GET_GPU_SHADER_TRACE` exists; record the traced shader's IL type on a DXIL shader) |
| G4.4 | Debugger: Run to NaN/Inf (no exceptions view in 2610.28) | Shader exceptions (NaN, OOB, ...) | L2 | The debugger's Run to NaN/Inf (`PIX_OP_GET_SHADER_DEBUG_GO` with toNanInf) on each invocation's trace, then one step back. `ShaderExceptionLogRequest` / `HaltOnExceptionsRequest` no longer exist in 2610.28 (`PIX_OP_GET_SHADER_EXCEPTION_LOG` → E_NOT_SUPPORTED). API-x `IPixShaderWave::GetExceptionsHit` stays NONE for NaN/Inf invocations | G4.3 | verified, NaN/Inf only (`gpu.shader-exceptions`: fault variant `fixture-fault.hlsl` threads 7 (`sqrt` → 0x7FFFFFFF, line 52) and 9 (`div` → +Inf, line 56) found, the other 62 clean, values equal to the GPU's `FixtureComputeOut` bytes; fixture 64/64 clean, thread 64 `no_invocation`; 64 invocations in one replay, 3.5 s. no access-violation / out-of-bounds path found: the exception-log opcode is E_NOT_SUPPORTED and the API-x mask was NONE; an OOB fault was not tested) |
| G4.5 | Shader stats | Invocation counts, instruction stats | API (partial) | Counts: the "D3D: Pipeline Statistics" counter group via `IPixGpuCaptureCounters::CollectCounters` → `GetEventData` for one event (needs no performance-logging permission). Instruction stats: `IPixShaderProfilingLive::IsSupported` / `ProfilePipeline`. `ShaderTraceGetInvocationCountRequest` counts the invocations of one debug trace (1), not of a draw | G2.6 | verified, partial (`gpu.shader-stats`: Draw GID 6 VS 3, IA vertices 3, IA primitives 1, clipper 1/1, PS 8,192 = covered pixels of the render target after the draw (65,536 − 57,344 still clear); Dispatch GID 2 CS 64. Live profiling is unsupported by the RTX 5080 plugin ("The GPU plugin for the analysis adapter does not support live shader profiling") → `profiling.state = unsupported_by_adapter`; per-instruction samples need a supporting adapter) |
| G4.6 | Shader debugger: other stages | GS, HS, DS, MS, AS, RayGen and work-graph node traces | L2 | `GenerateShaderDxbcTraceRequest` with `ShaderDebuggingParameters` for those stages (primitive ID, GS instance, control point, thread IDs) | G4.3 | probe-lead (replay; low per stage; needs GS / tessellation and MS / AS fixtures) |
| G4.7 | Shader debugger: invocations, constants, breakpoints, run back | Wave / lane table, immediates and constant values, run to breakpoint, reverse stepping | L2 | `PIX_OP_GET_SHADER_DEBUG_INVOCATION_COLUMN_NAMES/DATA`, `_IMMEDIATES`, `_TOGGLE_BREAKPOINT`, `_OFFSETS_FROM_SOURCE_LOCATION`, `_GO` backwards | G4.3 | probe-lead (replay; low–medium) |

## G5 — performance inside a GPU capture

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G5.1 | Timeline (GPU capture) | Per-queue execution intervals and overlap | API | `CollectTiming` → `IPixGpuCaptureTiming::GetQueueData/GetEventData` | G1.1 | fixture-ready (`gpu.timing`, `--additional-data-sources`; `CollectTiming` returns 0x8ABC0076 = `E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS` (PIX's own enum and runtime message) → `pix.counter_permission_missing` with token evidence; success shape tested, values wait for the permission) |
| G5.2 | Occupancy | Occupancy per stage; `collect-occupancy` writes no output | API | `GetOccupancy` → `CollectOccupancy` → `GetPoints/GetEventPoints` | G5.1 | fixture-ready (`gpu.occupancy`: catalog verified on the fixture, RTX 5080: 1 type "Wave Occupancy" max 100 slots, 4 stages VTG/PS/Async CS/Sync CS, not supported in the timing pass; `CollectOccupancy` and the timing-pass path return 0x8ABC0076 → `pix.counter_permission_missing`; AMD iGPU or `disable-gpu-plugins` → `feature.unsupported_by_adapter` (0x8ABC0009)) |
| G5.3 | High frequency counters | Time-series counters | P / API | `save-high-frequency-counters`; `GetHighFrequencyCounters` → `CollectCounterData` | G0.2 | fixture-ready (`gpu.high-frequency-counters`: catalog verified on the fixture, RTX 5080: 140 counters (Nsight Perf SDK metrics, 89 with a maximum), 26 groups, 16 curated sets, none timing-pass capable; set members join the catalog by id; `CollectCounterData` and pixtool `save-high-frequency-counters` both refuse with `E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS`) |
| G5.4 | Vendor deep analysis | Vendor-plugin analysis blocks | API (partial) | `IPixGpuCaptureDrPix` experiments (`PIX_EXPERIMENT_SOURCE_GPU_PLUGIN`) | G1.1 | verified (`gpu.drpix`: 9 experiments, all source `pix`; the GPU plugin offers none on RTX 5080 or the AMD iGPU (absent, not an error). Fixture oracles: Quad Histogram 8,192 shaded pixels, Vertex/Primitive Efficiency 1 draw / 1 primitive / 0 culled, NonUniformResourceIndex lists GIDs 2 and 6, range scoping to the dispatch gives 0 quads. 1x1 Viewport, ForceEarlyZ, ExecuteIndirect Minimal Command Count return per-experiment `permission_missing` (0x8ABC0076, "Failed to start ETW collection"); DLSSRR-OFF lists the same 9) |
| G5.5 | LOD stats | Texture LOD usage | L2 | none in 2610.28: no `LodStatsRequest` or LOD view in Microsoft.PIX.UI/Core/Engine.Typedefs, no LOD opcode in `PixOpcode`, no "LodStats"/"LOD stats" string in any install DLL/EXE; only an unreferenced `PixApiResourceDesc` (ClampedCount/MinLODCount/MinLOD); no LOD fact in the PIX API headers | G3.1 | unavailable (audit on 2610.28; reopen if a later PIX build ships a LOD view) |
| G5.6 | Analysis power state | Available power states and the one used for timing | API | `IPixGpuCaptureAnalysis::GetPowerStates` / `SetPowerState` | G5.1 | probe-lead (replay; low) |

## G6 — ray tracing and work graphs (closed on `fixtures/d3d12-rt-fixture`)

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G6.1 | Acceleration structure view | TLAS/BLAS instances and geometry | L2 | `WinPixAccelerationStructureRequest` (`PIX_OP_VIEW_ACCELERATION_STRUCTURE`); bound AS from `PIX_OP_GET_ACTIVE_RESOURCES_LIST` per shader-record stage | G3.1 | verified (`gpu.acceleration-structure`: RT fixture DispatchRays GID 6 → bound TLAS `FixtureRtTlas`, 2 instances with the oracle transforms, InstanceID 10/20, mask 255, hit group 0/1, flags NONE/TRIANGLE_CULL_DISABLE; BLAS: 1 opaque triangle, vertices (-0.5,-0.5,0) (0,0.5,0) (0.5,-0.5,0), 2 instances; BLAS also at its build GID 2 by name; blob consumed exactly) |
| G6.2 | Shader table view | Shader records, root arguments | API | `IPixRaytracingPipeline::GetShaderTable` → `IPixShaderTable` / `IPixShaderRecord`, joined with the DispatchRays `ApiCallData` ranges | G2.6 | verified (`gpu.shader-tables`, no replay: RayGen, Miss, 2 × HitGroup with local root signature and root constants (1,0,0,1) / (0,1,0,1), backing `FixtureRtShaderTable`, callable absent; PIX's miss table runs to the buffer end, 6 records of which 1 is dispatched, labelled per record) |
| G6.3 | DXR invocations | DispatchRays invocation data | L2 | `WinPixDxrInvocationsRequest` (`PIX_OP_GET_DXR_INVOCATIONS`) | G6.2 | verified (`gpu.dxr-invocations`: 65,536 invocations, ClosestHit 4,096 = 2 × 2,048 hit pixels, Miss 61,440; ray (64,138) TCurrent 1.0, (192,138) 2.0, misses 100; full log to the run directory) |
| G6.4 | Work graphs | Node info | API (partial) / L2 | program type and global root signature: `IPixProgramState` (no `IPixStateObject` reachable); nodes: `PIX_OP_GET_ACTIVE_RESOURCES_LIST` tail + `ViewWorkGraphsNodeInfoRequest` | G2.1 | verified (`gpu.work-graph`: RT+WG fixture DispatchGraph GID 8, nodes WgEntry (index 0, entrypoint 0, record 4 bytes) and WgLeaf (index 1, not an entrypoint), 9 PIX info elements per node) |
| G6.5 | Work-graph node inputs | Node CPU input records and program bindings | L2 | `PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT`, `_MLIR_CPU_BINDING_DATA` | G6.4 | probe-lead (replay; medium) |

## G7 — editing and visualizers

| ID | GUI surface | Fact / action | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G7.1 | Shader / PSO edits (Mods) | Apply an edit and replay; mutating, needs a user decision | L2 | `DefineModRequest`, `ApplyModRequest` | G2.6 | pending |
| G7.2 | Custom visualizers | Interactive HLSL visualizers | — | — | — | not a target |
| G7.3 | Exports: BVH, all shaders, full PDB, whole-resource DDS | Artifact exports (effectful) | L2 | `PIX_OP_EXPORT_BVH`, `PIX_OP_SAVE_ALL_SHADERS`, full-PDB generation; DDS is ours over G3.3 | G3.3, G6.1, G2.6 | probe-lead (effectful; low) |

## S — shader analysis document

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| S1 | Shader Analysis document | Offline-compiled ISA by block, register pressure, instruction categories for a captured pipeline | API | `IPixShaderProfilingDocument` | G2.6 | probe-lead (effectful: compiler run, writes `.pixse`; medium) |

## T — timing capture

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| T0.1 | Capture details | Capture facts: start, first reliable, stop | S | `CaptureFacts` | P0 | verified (`timing.info`) |
| T0.2 | Process / thread / core lists | Inventory | S | process/thread tables; `ProcessInfoQueryInfo` | T0.1 | verified, partial (`timing.info`: counts only, `processCount`; no process or core list → T0.4) |
| T0.3 | Capture Details; capture health | Capture metadata (OS, CPU, GPU, machine, PIX version, stop time, options) and data quality (lost ETW events / buffers, dropped data per lane, truncation, messages) | S | `CaptureData`, `CaptureStats`, `DroppedData`, `TruncatedData`, `Messages`; oracle MCP `tc_query_capture_facts`, `tc_get_capture_manifest` | T0.1 | probe-lead (easy; lets atoms say incomplete instead of silently missing, rule 9) |
| T0.4 | Lane list (threads, cores) | All processes and threads with counts; cores with physical core and efficiency class; priorities and affinities over time | S | `Threads`, `Cores`, `PhysicalCores`, `ThreadPriorities`, `ThreadAffinities`; oracle `tc_query_threads` | T0.2 | probe-lead (easy) |
| T1.1 | Timeline: CPU markers | PIX CPU executions with nesting | S | `PixCpuExecution`, `PixCpuExecutionTimes` | T0.2 | verified (`timing.events`, `timing.executions`) |
| T1.2 | Timeline: GPU queues | GPU executions per API queue | S | `PixGpuExecution` | T0.1 | verified (`timing.events`, `timing.executions`) |
| T1.3 | Metrics / counter lanes | Counter catalog and values | S | `PixCounterInfo`, `PixCounterGroup`, `PixCounters` | T0.1 | verified (`timing.counters`; fixtures hold GPU-memory counters and 96 "CPU Delivered Performance" counters. Missing GUI fields: counter process, flags, min / max, the in-capture usage ↔ budget link (`Budgets`, `PixCounterBudget`); PIXReportCounter untested, no fixture calls it) |
| T1.4 | Thread lanes | Context switches, stalls, ready-thread | S | PixStorage virtual table `ContextSwitch` (undocumented; rowid = PIX MCP instanceId), `ReadyThread`, `PixThreadCallstack` | T0.2 | verified (`timing.context-switches`: fixture main thread 1,112 switches, thread 3888 3,922, core 16 11,181 equal PIX's own PixTimingCapturesMcp record for record, including ready info and switch stack ids for all 16,215; `--view threads` running/ready ns and wait reasons per thread; PDB-backed fixture main thread 1,404 also equal) |
| T1.5 | Sample tree | CPU samples with resolved callstacks | S + API | `CpuSample`, `PixThreadCallstack`, `Stacks`, `Images`/`Modules`/`FunctionInformation`/`SourceLine`; symbols: `IPixTimingCaptureDocument::ResolveSymbols` + `Save` on a run-local copy (`timing.resolve-symbols`, writes `--out`) | T0.2 | verified (`timing.samples`, `timing.sample-tree`, `timing.resolve-symbols`: fixture main thread 129 samples / 128 stacks = PIX MCP; PDB-backed fixture capture 335 samples, 8,732 frames equal MCP `tc_query_stacks` in address, module, function, source file and line (967 frames resolved); resolve-symbols writes 272 functions for d3d12-fixture.exe, input unchanged; symbol status per frame resolved / no-function-at-address / symbols-not-in-capture / no-pdb-identity / no-image) |
| T1.6 | File IO lane | File IO operations | S | PixStorage virtual table `FileEvents` (rowid = PIX MCP instanceId; no constraint may reach it), `FileInfo`, `Win32Device` | T0.2 | verified (`timing.file-io`: oracle capture of `fixtures/timing-oracle`: 11 devices; title ops E: 218, C: 2 equal PIX MCP record for record; the script's 36 rounds of write 65,536 @0, read 4,096 @8,192, read 512 @60,000 exact; PIX's overlap `parallelLevel` not exposed; missing GUI fields: flags, call stack, PIX event stack, file descriptions) |
| T1.7 | Memory pivot tables / allocation lists (the Memory view is internal-only) | VirtualAlloc / heap / PIX memory events | S | `MemoryAllocatorInfo`, PixStorage virtual table `CpuMemoryEvent` (rowid = PIX MCP instanceId) | T0.2 | verified, partial (`timing.memory`: oracle VirtualAlloc 86 and HeapAlloc 362 raw events equal PIX MCP; 37 × 1 MiB VirtualAlloc/VirtualFree and 36 × 12,345 / 777 B HeapAlloc/HeapFree = the script; not exposed: leak pairing (outstandingSize), PIX custom-allocator events (CustomAlloc n, no fixture), GPU residency/migration/demotion, memory-usage samples → T1.14, T1.15, T1.17) |
| T1.8 | API queue sublanes; GPU Work / GPU Executions / D3D API Markers tables | GPU work items (hardware queue, overlap level), ExecuteCommandLists executions (submit / begin / end, thread, frame token, command lists), API markers and their GPU work | S | `GpuWorkRange`, `ApiQueueExecution`, `ApiQueueExecutionCommandList`, `GpuExecutionRange`, `GpuApiMarkerRange`, `ApiMarkerGpuWorkMap`, `HardwareCommandQueue`, `HardwareAdapter`; oracle `tc_query_gpu_work*`, `tc_query_api_marker*` | T1.2 | probe-lead (medium: packed blobs must match the MCP oracle record for record; fixture has 534 executions) |
| T1.9 | Element details "Linked Items" | CPU PIX event / marker ↔ GPU execution correlation | S | `CpuGpuExecutionMap` (fixture 4,272), `PixGpuMarker.CpuMarkerId` | T1.1, T1.2, T1.10 | probe-lead (medium) |
| T1.10 | PIX Markers (CPU / GPU) tables; Top PIX markers | PIXSetMarker instances, names, counts, thread / queue | S | `PixMarkerInfo`, `PixCpuMarker`, `PixGpuMarker`; oracle `tc_query_pix_markers` | T0.2 | probe-lead (easy; fixture 5 names × 539) |
| T1.11 | VSync / monitor lane; Frame lane; custom data tables | Frame pacing: VSync timestamps per monitor; other PIX custom markers, executions, counters; GPU frame records | S | `CustomDataTypeInfo`, `CustomMarkerInfo`, `CustomMarker`, `CustomExecution(Info)`, `CustomCounter`, `GpuFrame`, `ApiQueueExecution.FrameToken` | T0.1 | probe-lead (easy for VSync, fixture 541 markers; `GpuFrame` looks Xbox-only) |
| T1.12 | "PIX Event Stack" column | Event attribution: the PIX event stack enclosing a sample, context switch, file op, allocation | S / W | `PixSampleEnclosingEvent` (virtual) or W over `timing.executions` levels | T1.1, T1.5 | probe-lead (medium; cross-check both paths) |
| T1.13 | Page fault markers | Page faults: type, address, page, thread, time | S | `PageFaults` | T0.2, X3 `--page-faults` | probe-lead (easy; needs a capture with page faults, the fixture has 0) |
| T1.14 | VirtualAlloc / HeapAlloc tables, Allocation Stack Tree, leak metric | Paired allocations (outstanding size, lifetime, unfreed / freed inside / outside a range), alloc and free call stacks, PIX event stack, heap names | S + W | `MemoryPairing` (fixture 57), `CpuMemoryEvent`, `PixThreadCallstack`, `HeapFacts`; oracle `tc_query_memory_events_in_allocator` (`outstandingSize`) | T1.7, T1.5 | probe-lead (medium) |
| T1.15 | Title Allocator / Custom Memory Allocations | PIX custom-allocator events | S + P | `CpuMemoryEvent` allocator 32 + n; X3 `--pix-alloc-events` | T1.14, X3 | probe-lead (medium; needs a fixture calling the PIX allocation-event API) |
| T1.16 | D3D API Object Memory / API Objects list | D3D objects in a timing capture: type, size, address, desc, create / free time, thread; per-thread API object events | S | `ApiObjects`, `ApiObjectNames`, `ApiObjectDevices`, `ThreadApiObjectEvent`; oracle `tc_query_api_object(s)` | T0.2 | probe-lead (easy; fixture 17 objects) |
| T1.17 | Residence lane, demotions, migrations, memory-usage lane | GPU residency operations, demoted allocations, migrations, periodic memory-usage samples | S | `ResidenceOperations`, `DemotedAllocations`, `AllocationMigrations`, `MemoryUsageSamples`, `MemorySnapshots` | T0.2 | probe-lead (easy; fixture has 1 residence op, the rest need a memory-pressure fixture) |
| T1.18 | DirectStorage lanes and tables | DirectStorage queues, batches, requests, hardware decompression, stalls | S | `DsQueue`, `DsBatch`, `DsRange`, `DsWorkBlock`, `DS14*`; MCP `DirectStorage14QueryTools` | T0.2 | probe-lead (hard: many tables, needs a DirectStorage title) |
| T1.19 | Video frame lane, Controller lane | Captured video frames; controller input events | S | `VideoFrames`, `InputDevice`, `InputDeviceStateChanged`, `InputMarkerRange` | X3 | probe-lead (medium; low value; PC availability of input unproven) |
| T2.1 | Range Summary (cross-section wrapper; Range Details is a set of event lists) | Aggregates over a time range | W | `timing.range` over timing.events, timing.context-switches, timing.samples, timing.file-io, timing.memory, timing.counters | T1.1–T1.7 | verified (`timing.range`: fixture events = timing.events, main-thread runningNs = timing.context-switches; oracle 1 s window: 10 rounds → 655,360 B written, 46,080 B read, 10 × 1 MiB VirtualAlloc; sections not captured report not-recorded) |
| T2.2 | Metrics view | Distributions and summaries | W | `timing.metrics` over timing.counters / timing.executions | T1.3 | verified (`timing.metrics`: CpuFrame 435 executions, sum/min/max = timing.events; counters by id or name; nearest-rank percentiles and histogram. PIX MCP's metric tree is empty in the standalone server, so the oracle is the atoms) |
| T2.3 | Comparison view | Two-capture comparison | W | `timing.compare` over timing.events / timing.counters / timing.metrics | T2.1 | verified (`timing.compare`: two halves of the fixture split CpuFrame 435 into left + right; fixture vs a 1.5 s `timing.capture` joins 9 events and counters by name (ids per capture); deltas only, no significance test; PIX's Comparison view shows N per side and a Welch p-value (`TwoRangeComparison`, MCP `tc_compare_metric` "welch-t"), still missing) |
| T2.4 | Budgets | User-defined budget profiles | — | — | — | not a target (user configuration, not a capture fact; the in-capture budget counter link belongs to T1.3) |
| T2.5 | Timeline "Calculate hot path" | Critical path of a PIX event instance: run blocks across threads with start / end reasons, readying events, contention | W or L2 | re-implement over `timing.context-switches` ready data; oracle PIX `HotPath` run in the L2 host | T1.1, T1.4 | probe-lead (hard: algorithm parity) |
| T2.6 | Pivot "Callee on Top", "Set Focus Function", "Expand hot region" | Bottom-up tree, butterfly (callers / callees of one function), grouping by core / thread, dominant path | W | over `timing.samples` stacks | T1.5 | probe-lead (easy–medium) |
| T2.7 | Element details "Function Sampling" | Function details: inclusive / exclusive counts and %, top callers and callees, threads, recursion, per-address and per-source-line samples | W | over `timing.samples` + symbols (`SourceLine` after resolve) | T1.5, T2.6 | probe-lead (medium) |
| T2.8 | Context Switches pivot, Context Switch Stack Tree, thread stalls | Wait analysis: stall intervals with wait reason and readying thread; tree of switch-out stacks | W | over `timing.context-switches` + symbols | T1.4, T1.5 | probe-lead (easy–medium) |
| T2.9 | Capture Summary "CPU Utilization %", "Thread core usage" | CPU utilisation per core (title / all processes), run time per thread × core | W | over `timing.context-switches`; oracle `QueryCpuUsageValues`, `QueryThreadsRunByCore` | T1.4 | probe-lead (easy) |
| T2.10 | Normalized Execution columns, CPU Normalization summary | Reference-core-equivalent execution, delivered-performance coverage, processor classes | S + W | `CaptureData` "ProcessorDeliveredPerformance", counter group "CPU Delivered Performance", `PhysicalCores`; formula in `Microsoft.PIX.Normalization` | T1.1, T1.3, T0.4 | probe-lead (hard: formula parity; must report partial coverage as PIX does) |
| T2.11 | PIX event pivot columns | Per event: inclusive vs exclusive duration / execution / stall, split by thread, process, API queue; parent path | W | over `timing.executions` levels + `PixEventInfoThreadMap` / `PixEventInfoApiQueueMap`; oracle `tc_query_consolidated_*_event_definitions` | T1.1, T1.2 | probe-lead (easy–medium) |
| T2.12 | Metrics view, non-event metric types | Derived series: memory usage, event rate, leak size per allocator, API-object memory, disk utilisation and bandwidth, counter rates | W / S | over T1.14, T1.16, T1.6, T1.3; oracle `tc_query_metric_value` | T1.6, T1.14, T1.16, T1.3 | probe-lead (medium) |
| T2.13 | Checklist (timing) | Rule results (PIX event depth; the rest are Xbox rules) | internal native | `P3SGetRuleDefinitions` / `AnalyzeRule` | T1.1 | probe-lead (easy; low value on PC; unsupported / version-pinned) |
| T2.14 | Bookmarks | Bookmarks stored in the capture (lane anchor, range, author, comment) | S (read) | `Bookmarks`; writes via MCP `BookmarkTools` are effectful and stay out | T0.2 | probe-lead (easy) |
| T2.15 | Timeline "Extract selected range" | New capture holding only a time range (effectful) | internal native | `P3SExtractCaptureEx` | T0.1 | probe-lead (medium; effectful) |
| T2.16 | Comparison "Sampled Functions" | Per-function sample deltas between two data sets | W | over T2.6 / T2.7 | T2.3, T2.7 | probe-lead (easy) |

## D — TDR / DRED dump

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
Split along the 2610.28 TDR document's views (`TDRDumpDocument`; the UI reads only the PIX API,
the `PIX_OP_GET_TDR_DUMP_*` opcodes are unused). All rows need one TDR fixture.

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| D1 | Summary | Error bucket, engine / hardware statuses, queue status, DRED info (version, device state, removed reason, breadcrumb and page-fault modes) | API | `IPixFactory::OpenDxDumpFileDocument` → `GetDeviceErrorBucket`, `GetHardwareStatuses`, `GetDeviceRemovedExtendedData` | P2 | probe-lead (no fixture) |
| D2 | Event List | Driver events and DRED auto-breadcrumbs: index, name, status, correlated resources and shaders | API | `IPixPostmortemEvent`, `IPixPostmortemD3D12ApiEvent` | D1 | probe-lead (no fixture) |
| D3 | Page Faults | Faulting GPU VA, type, access, queue; allocations near the fault; resource timeline | API | `IPixPostmortemPageFault` | D1 | probe-lead (no fixture) |
| D4 | Shader Waves + Autos | Waves and lanes: status, stage, shader hash, IP, location, exceptions; variables of a wave | API | `IPixShaderWave`, `IPixShaderLane`, `IPixShaderVariable` | D1 | probe-lead (no fixture) |
| D5 | Shaders | Shader list, resolution status, source / disassembly, offending locations (resolving PDBs depends on search paths) | API | `IPixShaderNode`, `IPixShaderDebuggingData` | D4 | probe-lead (no fixture) |
| D6 | Resources | Resource fields and resource event timeline (time, event type, size, GPU VA) | API | `IPixPostmortemD3D12Resource`, `IPixPostmortemResourceEvent` | D1 | probe-lead (no fixture) |
| D7 | D3D12 API Objects | Object tree | API | `IPixDxDumpFileDocument` objects | D1 | probe-lead (no fixture) |
| D8 | GPU State | Driver state tables with dynamic columns | API | `IPixGpuStateTable(Row)`, `GetD3DState` | D1 | probe-lead (no fixture) |
| D9 | File Details | File, application, device config (debug layer, GBV, DRED flags), driver dump options, caps, adapter, OS, CPU, memory | API | `IPixDxDumpFileDocument` | D1 | probe-lead (no fixture) |
| D10 | Application Blobs | Application-provided blobs | API | `IPixApplicationBlob` | D1 | probe-lead (no fixture) |

## O — other documents and live tools

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| O1 | System Monitor | Live counter streams | API | `IPixConnectionDocument::GetMetrics`, `GetCounterDescriptions` (`IPixSystemMonitorCounter/Group`), `StartCounterCollection` / `GetCounterData` (placeholder desc in 2610.28) | X1 | verified, partial (`system.monitor`: device metrics (OS, CPU, memory, per-GPU driver, VRAM, feature level, shader model) and the counter catalog — 244 counters in 36 groups on this machine; sampling: `StartCounterCollection` returns 0x8ABC0076, the same HRESULT as `CollectTiming`, so sampled values wait on the performance-logging permission like G5.1) |
| O2 | Vendor GPU trace capture | Vendor trace timeline/metrics | — | none in 2610.28: `PixViewFactory` keeps five `GpuTraceCapture*ViewName` constants but registers no view; the vendor DLLs are analysis plugins (G5.x) | — | not a target (no 2610.28 surface; reopen if a later build registers one) |
| O3 | Instruction trace / TTD | CPU instruction traces | — | — | — | not a target (no 2610.28 surface either: only unregistered view-name constants) |
| O4 | Remote / Xbox | Remote targets and Xbox-only views | — | — | — | not a target |
