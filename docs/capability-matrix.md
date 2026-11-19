# PIX GUI parity capability matrix

## Purpose

This is the completion ledger for pix-cli. The goal is parity with what the PIX on Windows GUI
can show once a capture is open, delivered as Agent-facing semantic atoms. Each row is one fact
family, with the cheapest admissible source:

| Source tier | Meaning | Support status |
|---|---|---|
| **P** — `pixtool.exe` | Documented PIX CLI. Reuse; do not re-implement. | Official |
| **S** — Timing SQLite | Timing captures are SQLite; `PixStorage.dll` extension expands compressed tables. | Official description, explicitly "not a supported API" |
| **A** — `Microsoft.PIX.Automation` | Shipped, undocumented .NET facade (event list, counters, capture). Failed to initialize from an external .NET 8 host on 2505.30 (see survey). | Unofficial, version-pinned |
| **L2** — internal requests | Hosting `Microsoft.PIX.UI`/`Core` request types (`Microsoft.PIX.Requests.*`) against `WinPixEngineHost.exe`, found by probing. | Unsupported, exact-build pinned |
| **W** — wrapper | Derived only from other atoms (join, filter, compare). Creates no new facts. | n/a |

The candidate internal request names come from reflecting PIX 2505.30. They are probing
leads, not verified contracts.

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
  are never hardcoded.

## Completion summary

| Layer | Families | Target | Verified |
|---|---:|---:|---:|
| X — acquisition | 4 | 4 | 0 |
| G0 — GPU capture, official slice | 8 | 8 | 2 |
| G1 — event structure | 5 | 5 | 0 |
| G2 — state at event | 8 | 8 | 0 |
| G3 — resources | 8 | 8 | 1 |
| G4 — geometry and shader execution | 5 | 5 | 0 |
| G5 — performance inside a GPU capture | 5 | 5 | 0 |
| G6 — ray tracing and work graphs | 4 | 4 | 0 |
| G7 — editing and visualizers | 2 | 1 | 0 |
| T — timing capture | 13 | 12 | 5 |
| D — TDR/DRED dump | 1 | 1 | 0 |
| O — other documents and live tools | 4 | 2 | 0 |
| **Total** | **67** | **63** | **8** |

Verified rows close against the deterministic `fixtures/d3d12-fixture` captures on PIX 2505.30.
A real game capture is the next closure fixture for the same rows.

## X — acquisition (effectful; writes captures)

| ID | GUI surface | Fact / action | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| X1 | Connect / process list | Running D3D processes, attachability | P / A | `pixtool attach`; `PixWindowsConnection.ListRunningProcesses` | P0 | probe-lead |
| X2 | Launch / GPU Capture | Launch or attach, take N-frame GPU capture | P | `launch`, `attach`, `take-capture --frames`, `programmatic-capture`, `save-capture` | X1 | probe-lead |
| X3 | Timing Capture | Take timing capture with options | P | `take-new-timing-capture --duration ...` | X1 | probe-lead |
| X4 | Captures panel | Save all recent captures | P | `save-all-captures` | X2 | probe-lead |

## G0 — GPU capture, official slice

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G0.1 | Events view (flat) | Event list with Global ID, name, queue, timing and selected counters | P | `save-event-list --counters --counter-groups --queue-name` | P0 | verified (structure, `gpu.events`); counter columns fixture-ready (needs counter permission) |
| G0.2 | Counters picker | Counter catalog for this capture and adapter | P | `list-counters` | P0 | probe-lead |
| G0.3 | Screenshot | Capture-time screenshot PNG | P | `save-screenshot` | P0 | verified (`gpu.screenshot`) |
| G0.4 | Debug layer replay | Replay validates under debug layer (pass/fail) | P | `run-debug-layer` | P0 | probe-lead |
| G0.5 | Recapture region | New capture from a Global ID range | P | `recapture-region --start --end` | G0.1 | probe-lead |
| G0.6 | Export to C++ | Standalone C++ project | P | `export-to-cpp` | P0 | probe-lead |
| G0.7 | Replay CPU timing | Per-API CPU record time during playback | P | `perform-single-playback --time-cpu` | P0 | probe-lead |
| G0.8 | Capture info | Capture identity, adapter, OS, producer metadata | L2 | `OpenGpuCaptureFileRequest`, `AdapterInfo`, `FileDetailsView` | P2 | probe-lead (file identity via `capture.info`; adapter/OS metadata pending) |

## G1 — event structure

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G1.1 | Events view (tree) | Marker / command list / queue hierarchy with spans | L2 | `GetEventListMultiColumnRequest`, `EventTreeDisplayViewModel` | P2, G0.1 oracle | probe-lead |
| G1.2 | Event details | Typed API call parameters | L2 | `EventDetailsView` data source | G1.1 | probe-lead |
| G1.3 | API objects | Object inventory, names, types, details | L2 | `GetApiObjsRequest`, `ApiObjDetailsPanel` | P2 | probe-lead |
| G1.4 | Warnings / Checklist | Capture warnings and rule violations | L2 | `TitleWarningsGetRequest`, `ChecklistGetRuleDefinitionsRequest` | P2 | probe-lead |
| G1.5 | Debug layer messages | Messages with event association | L2 | `D3DDebugMessagesControlViewModel` source | G0.4, G1.1 | probe-lead |

## G2 — state at an event

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G2.1 | Pipeline view / State | PSO, IA, RS, blend, depth-stencil, viewports, scissors | L2 | `GpuStateRequest`, `GpuD3DStateRequest` | G1.1 | probe-lead |
| G2.2 | Pipeline: per-stage resources | Bound SRV/UAV/CBV/RTV/DSV per stage | L2 | `ActiveResourceListRequest` | G2.1 | probe-lead |
| G2.3 | Root parameters | Root signature, root constants, root descriptors | L2 | `ViewRootConstantsRequest`, `ViewRootDescriptorRangeRequest` | G2.1 | probe-lead |
| G2.4 | Descriptor heaps | Heap contents, descriptor fields | L2 | `DescriptorFieldsRequest`, `HeapDescriptorFieldsRequest` | G1.3 | probe-lead |
| G2.5 | Samplers | Sampler descriptions | L2 | `SamplerRequest` | G2.2 | probe-lead |
| G2.6 | Shader views | Bound shaders: identity, DXIL/ISA disassembly, HLSL source, PDB status | L2 | `ShaderDataRequest`, `ShaderDisassemblyRequest`, `ShaderILDisassemblyRequest`, `ShaderPdbInfoRequest`, `GetPdbRequest` | G2.1 | probe-lead |
| G2.7 | State history | Where a state value was set | L2 | `GpuStateHistoryRequest` | G2.1 | probe-lead |
| G2.8 | Shader references | Which events use a shader | L2 | `ShaderReferencesRequest` | G2.6 | probe-lead |

## G3 — resources

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G3.1 | Resources table | Resource inventory and descriptions (format, dims, flags, heap) | L2 | `GpuMemoryResourcesRequest`, `GpuResourceTableView` | G1.3 | probe-lead |
| G3.2 | Resource view (RTV/depth) | Render target or depth image at an event | P | `save-resource --global-id --rtv / --depth` | G0.1 | verified (`gpu.export-target`) |
| G3.3 | Resource view (texture) | Any texture subresource at an event | L2 | `PixOpViewTexture` path | G3.1, G1.1 | probe-lead |
| G3.4 | Buffer view | Buffer bytes with a typed format | L2 | `BufferFormattingRequest`, `RawMemoryRequest`, `PixDataElementRequest` | G3.1, G1.1 | probe-lead |
| G3.5 | Resource history | Read/write events per resource | L2 | `GpuResourceHistoryRequest` | G3.1, G1.1 | probe-lead |
| G3.6 | Pixel inspector | Pixel value at a coordinate | L2 | `PixelInfo` path | G3.3 | probe-lead |
| G3.7 | Pixel history | Per-pixel modification records and kill reasons | L2 | `PixelAddressRequest`, `PixOpGetPixelHistory` | G3.6 | probe-lead |
| G3.8 | Memory / heaps timeline | Heaps, placement, aliasing, residency | L2 | `GpuMemoryResourceBindingsRequest`, `HeapListItem` | G3.1 | probe-lead |

## G4 — geometry and shader execution

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G4.1 | Mesh viewer | VS input and output vertices | L2 | `MeshRequest`, `VSInputMeshInfoRequest` | G2.1 | probe-lead |
| G4.2 | Shader output | Per-stage outputs | L2 | `ShaderOutputRequest` | G2.6 | probe-lead |
| G4.3 | Shader debugger | Bounded run-to-completion trace for one pixel/vertex/thread | L2 | `ShaderDebugging*Request` | G2.6, G3.7 | probe-lead |
| G4.4 | Detect exceptions | Shader exceptions (NaN, OOB, ...) | L2 | `ShaderExceptionLogRequest`, `HaltOnExceptionsRequest` | G2.6 | probe-lead |
| G4.5 | Shader stats | Invocation counts, instruction stats | L2 | `ShaderTraceGetInvocationCountRequest`, `ShaderTraceGetStatsRequest` | G2.6 | probe-lead |

## G5 — performance inside a GPU capture

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G5.1 | Timeline (GPU capture) | Per-queue execution intervals and overlap | L2 | `CBTimelineRequest` | G1.1 | probe-lead |
| G5.2 | Occupancy | Occupancy per stage; `collect-occupancy` writes no output | L2 | `PixOccupancyStage` path | G5.1 | probe-lead |
| G5.3 | High frequency counters | Time-series counters | P | `save-high-frequency-counters` | G0.2 | probe-lead |
| G5.4 | Vendor deep analysis | Vendor-plugin analysis blocks | L2 | `DeepAnalysisRequest` | G1.1 | probe-lead |
| G5.5 | LOD stats | Texture LOD usage | L2 | `LodStatsRequest` | G3.1 | probe-lead |

## G6 — ray tracing and work graphs (needs an RT / work graph fixture)

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G6.1 | Acceleration structure view | TLAS/BLAS instances and geometry | L2 | `AccelerationStructureRequest`, `WinPixAccelerationStructureRequest` | G3.1 | probe-lead |
| G6.2 | Shader table view | Shader records, root arguments | L2 | `ViewShaderTableRequest`, `ShaderRecordRequest` | G2.6 | probe-lead |
| G6.3 | DXR invocations | DispatchRays invocation data | L2 | `WinPixDxrInvocationsRequest` | G6.2 | probe-lead |
| G6.4 | Work graphs | Node info | L2 | `ViewWorkGraphsNodeInfoRequest` | G2.1 | probe-lead |

## G7 — editing and visualizers

| ID | GUI surface | Fact / action | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| G7.1 | Shader / PSO edits (Mods) | Apply an edit and replay; mutating, needs a user decision | L2 | `DefineModRequest`, `ApplyModRequest` | G2.6 | pending |
| G7.2 | Custom visualizers | Interactive HLSL visualizers | — | — | — | not a target |

## T — timing capture

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| T0.1 | Capture details | Capture facts: start, first reliable, stop | S | `CaptureFacts` | P0 | verified (`timing.info`) |
| T0.2 | Process / thread / core lists | Inventory | S | process/thread tables; `ProcessInfoQueryInfo` | T0.1 | verified (`timing.info`) |
| T1.1 | Timeline: CPU markers | PIX CPU executions with nesting | S | `PixCpuExecution`, `PixCpuExecutionTimes` | T0.2 | verified (`timing.events`, `timing.executions`) |
| T1.2 | Timeline: GPU queues | GPU executions per API queue | S | `PixGpuExecution` | T0.1 | verified (`timing.events`, `timing.executions`) |
| T1.3 | Metrics / counter lanes | Counter catalog and values | S | `PixCounterInfo`, `PixCounterGroup`, `PixCounters` | T0.1 | verified (`timing.counters`; fixture has GPU-memory counters only) |
| T1.4 | Thread lanes | Context switches, stalls, ready-thread | S / L2 | `ThreadContextSwitchQueryInfo` | T0.2 | probe-lead |
| T1.5 | Sample tree | CPU samples with resolved callstacks | S + L2 symbols | `CallstackFragmentReader`, `SymbolHandling` | T0.2 | probe-lead |
| T1.6 | File IO lane | File IO operations | S / L2 | `DirectFileIOReader` | T0.2 | probe-lead |
| T1.7 | Memory view | VirtualAlloc / heap / PIX memory events | S / L2 | `NewTimingCaptureMemoryView` source | T0.2 | probe-lead |
| T2.1 | Range details | Aggregates over a time range | W | wrapper over T1.x | T1.1–T1.3 | pending |
| T2.2 | Metrics view | Distributions and summaries | W | wrapper over T1.3 | T1.3 | pending |
| T2.3 | Comparison view | Two-capture comparison | W | wrapper | T2.1 | pending |
| T2.4 | Budgets | User-defined budgets | — | — | — | not a target |

## D — TDR / DRED dump

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| D1 | TDR dump document | Summary, adapters, breadcrumbs, segments, immediates | L2 | `TDRDumpRequests`, `TDRDump*ViewModel` | P2 | pending (no fixture) |

## O — other documents and live tools

| ID | GUI surface | Fact | Source | Candidate entry | Depends on | Status |
|---|---|---|---|---|---|---|
| O1 | System Monitor | Live counter streams | L2 | `SysMonGetCountersRequest`, `StreamingCounterRequest` | X1 | pending |
| O2 | Vendor GPU trace capture | Vendor trace timeline/metrics | L2 | `GpuTraceCapture*ViewModel` | P2 | pending |
| O3 | Instruction trace / TTD | CPU instruction traces | — | — | — | not a target |
| O4 | Remote / Xbox | Remote targets and Xbox-only views | — | — | — | not a target |
