# pix-cli

Agent-facing fact retrieval CLI for PIX on Windows captures. The goal is parity with what the PIX
GUI shows, delivered as semantic atoms with one versioned JSON result per call.

Data paths, cheapest first: documented `pixtool.exe`, timing-capture SQLite (`PixStorage.dll`),
the official PIX API SDK (2610.28+), then PIX's own engine requests hosted headless in a
separate process (`pix-l2-host`; unsupported, exact-build pinned, labelled `pix-l2`). Admitted host: PIX on Windows **2610.28**
(`WinPIX_release_2610.28001`) only. GPU captures from older PIX builds must first be migrated
with `capture.upgrade`.

```powershell
dotnet build .\PixCli.slnx -c Release
.\src\PixCli\bin\Release\net8.0-windows\pix-cli.exe doctor --pretty
dotnet test .\tests\PixCli.Tests -c Release
```

Operations (no arguments returns the directory; `describe <op>` gives the full contract):

| Operation | Source | What it returns |
|---|---|---|
| `capabilities`, `describe`, `doctor`, `version` | cli | directory, contracts, environment checks, build identity |
| `capture.info` | cli | capture identity: path, size, SHA-256, container kind and (empirical) GPU header layout |
| `capture.upgrade` | pixtool | migrate an older GPU capture into a new file (`--out`); never modifies the input |
| `acquire.processes` | PIX API | processes as PIX sees them: pid, exe, architecture, PIX's unsupported reason |
| `acquire.gpu-capture` | pixtool | launch an exe (or attach) and take GPU captures to --out / --out-dir (effectful) |
| `acquire.launch-capture` | PIX API | launch an exe (e.g. a game), wait until it is capturable, then capture after `--delay-seconds` when someone presses `--capture-key F11`, or each time `--trigger-file` appears; terminates the target (effectful) |
| `system.monitor` | PIX API | System Monitor on this machine: device metrics, counter catalog, sampling attempt (reported verbatim) |
| `gpu.info` | PIX API | capture metadata without replay: format, writing PIX version, device, driver, application, queues |
| `gpu.events` | PIX API (default) / pixtool | event tree (index, parent, name, Global ID, depth, command list), filters, paging; counters need `--source pixtool` (or use `gpu.counter-values`) |
| `gpu.event` | PIX API | one event by index or Global ID: marker path and typed API call parameters |
| `gpu.state` | PIX API | pipeline state at a draw/dispatch: PSO description, root signature, shaders, bound views with registers and resources |
| `gpu.replay-check` | PIX API | checks analysis startup and reports PIX's compatibility verdict, capture GPU and driver, available adapters and startup time |
| `gpu.timing` | PIX API | per-event GPU timing from a replay (needs performance-logging permission; without it `pix.counter_permission_missing`) |
| `gpu.counters` | PIX API | GPU counter catalog on the analysis adapter: id, name, description, data type, groups (starts an analysis; collects nothing) |
| `gpu.counter-values` | PIX API | per-event values of named GPU counters (D3D pipeline statistics and vendor counters) on one queue; equals pixtool's counter columns |
| `gpu.occupancy` | PIX API | occupancy types and stages; with collection (needs performance-logging permission) the (time, slots) points per type/stage, whole replay or one event |
| `gpu.high-frequency-counters` | PIX API | high-frequency counter catalog, groups and curated sets; with collection (needs performance-logging permission) time-series samples |
| `gpu.drpix` | PIX API | Dr. PIX experiments (name, category, help, source) and their results over an event range: status, typed metrics, messages |
| `gpu.shader` | PIX API (replays by default) | shader code at a draw/dispatch per stage: entry point, target, HLSL source / IL / ISA where PIX provides it |
| `gpu.resource` | PIX API | contents of a texture subresource or buffer after/before one work item: raw bytes + footprint, `--pixel` values (incl. BC1–BC7), PNG (RGBA8/BGRA8, BC1–BC5/BC7 as stored; other decodable formats through `gpu.texture-render`'s recorded default mapping); a `.texture.json` sidecar lets the texture atoms reuse the bytes |
| `gpu.resource-batch` | PIX API | several (Global ID, resource, subresource, before/after) reads in one replay session (one StartAnalysis instead of one per read): per read the same bytes, footprint and `.texture.json` sidecar as `gpu.resource`, optional texel values (`--pixel`, per-read view format for TYPELESS); a read PIX refuses stays on its item |
| `gpu.resource-history` | PIX API | work items that use one resource: barriers/copies naming it (with states), draws/dispatches binding it (view, stage, register), reconciled against PIX's binding list; no replay |
| `gpu.texture-stats` | wrapper (PIX API bytes or a saved artifact) | exact statistics of a texture subresource or regions: per channel and derived series (mean/max/min/sum/luma709), NaN/Inf/zero/denormal counts, min/max with coordinates, mean, stddev, nearest-rank percentiles, threshold counts, top-N texels; `--interpret-as` for TYPELESS; `--exclude-at-least` drops sentinel texels; `--pixel` returns texel values from an artifact |
| `gpu.texture-render` | wrapper | display PNG of any decodable format (float/HDR, UNORM16, R32, depth, integer, BC) with a recorded mapping (channels, exposure, linear range or Reinhard, sRGB, turbo/gray for one channel, NaN/Inf colours) |
| `gpu.texture-compare` | wrapper | two subresources (two events, two resources or two captures): per-channel abs/relative difference statistics, differing texels, bounding box, 8-connected regions, top texels, diff PNG; mismatched size/format refused |
| `gpu.orientation` | wrapper | how a render target is stored relative to the screen, measured: texture (replay read or artifact) vs capture screenshot on a common luminance grid in four orientations (Spearman / log-Pearson), best orientation with margin and the matching `--origin`; inconclusive when no orientation stands out. The texture atoms take `--origin screen` (asserted by the caller, never inferred) |
| `gpu.marker-work` | wrapper (PIX API) | GPU work PIX recorded under a marker by call kind (shader work vs barriers, copies, clears, ...), barrier entries by type; list markers holding work but no shader work |
| `gpu.cpu-timeline` | PIX L2 (no replay) | engine contexts, CPU Timeline events (ExecuteCommandLists, device calls), submissions across queues in capture order (ECL, Signal, Wait, Present with parameters), scheduler timeline where PIX has one |
| `gpu.pixel-history` | PIX L2 (internal request, build-pinned) | pixel history of texels: each recreation/clear/draw/copy/resolve with Global ID and event, decoded before/after value, stage, kill reason |
| `gpu.pixel-history-batch` | PIX L2 | `gpu.pixel-history` for several textures (own texels and subresource each) in one host process and one analysis session; per-item results and errors, per-item timings |
| `gpu.pixel-trace` | wrapper (PIX L2) | one texel walked upstream in one analysis session: per node the pixel history before the reading work item, contributors (passed and changed the bytes after the last frame-start / clear / copy / resolve) with event and PSO, their SRV / UAV inputs, same-size referenced SRV textures followed as child texels (`--follow-scaled` for other sizes, labelled; `--skip-name-contains`); bounded by node count and depth |
| `gpu.frame-outline` | wrapper (PIX API, no replay) | one queue grouped into segments: consecutive work items with the same marker path and the same bound output views (RTV / DSV / UAV); per segment Global ID range, call counts, output resources (name, format, size), pipeline states; scan cached per capture and queue |
| `gpu.shader-references` | PIX L2 | every shader with stage and the work items (Global IDs, events) that use it |
| `gpu.pso-usage` | PIX L2 | pipeline state history: the work items that use a PSO (from a draw's Global ID or PSO ids) |
| `gpu.warnings` | PIX L2 | PIX warnings per group (static/dynamic analysis, sdk-layers = debug layer messages, warnings-analysis, ...) with instance tables |
| `gpu.mesh` | PIX L2 | mesh at a draw: VS input (topology, buffers, positions, indices with max index; indexed draws list the position buffer's vertices with that basis stated) and VS output vertices |
| `gpu.shader-output` | PIX L2 | one pipeline stage's output at a draw (VS, MS): layout and decoded vertices; stages PIX refuses (GS/HS/DS, PS/AS) are `feature.unsupported_by_pix` |
| `gpu.shader-debug` | PIX L2 | shader debugger for one pixel / vertex / compute, mesh or amplification thread / GS primitive+instance / HS control point / DS primitive: steps to completion (bounded, paged) with instruction offset, source line and changed registers, final IL registers, HLSL variables, call stack, IL type (DXIL / DXBC); trace/container/PDB written to the run directory |
| `gpu.shader-debug-batch` | PIX L2 | `gpu.shader-debug` for several invocations of one draw/dispatch in one analysis session; per item its own trace files and full steps artifact (`gpu.shader-debug --steps-artifact` pages any steps artifact without a replay) |
| `gpu.accessed-resources` | PIX API | resources the shaders of one work item actually accessed (Gather Accessed Resources), incl. SM 6.6 heap indexing with heap index |
| `gpu.indirect-args` | wrapper | ExecuteIndirect: command signature, count buffer value, decoded commands (executed or not), checked against PIX's expansion |
| `gpu.fence-edges` | wrapper | fence Signal → Wait edges across and within GPU queues, with fence names and values; unmatched waits and signals |
| `gpu.match` | wrapper (PIX API, no replay) | two captures of one app paired: events (markers, work items) by exact name and tree position, named resources by name (+ desc), PSOs by co-binding (+ unique name); per-pair evidence, only-a / only-b / ambiguous sets, marker-tree diff |
| `gpu.buffer-compare` | wrapper (no PIX process) | two buffer artifacts element by element (float / uint / int / half x1-4, stride, offsets, tolerance): counts, per-component differences, differing ranges and elements (paged); `.buffer.json` sidecars give identity |
| `gpu.shader-exceptions` | PIX L2 | NaN/Inf results per invocation (PIX's Run to NaN/Inf) for many pixels / vertices / threads in one replay: producing instruction, source line and values; stops on a DXBC comparison mask (0xFFFFFFFF) are marked `all_ones_mask` |
| `gpu.shader-debugger` | PIX L2 | debugger panes for one invocation in one trace: invocation table, run to breakpoints (source lines on DXIL traces, instruction offsets), HLSL variables / changed registers per stop, reverse steps and run back; Immediates reported unsupported (2610.28) |
| `gpu.shader-disassembly` | PIX L2 | shader IL (DXIL / DXBC) at a work item with IL↔HLSL line mappings, ISA where the analysis adapter's driver or GPU plugin provides it (`--adapter-id`; the AMD iGPU driver does, the RTX 5080 does not), compile options, IL type, blobs; one text paged by line, full texts in the run directory |
| `gpu.buffer-format` | PIX L2 + PIX API | buffer viewer formats of the bound buffers (cbuffer layout, structured element, vertex layout) parsed into leaf fields; `--decode` decodes one buffer's bytes (G3.4) |
| `gpu.shader-stats` | PIX API | invocation counts at a draw/dispatch (D3D pipeline statistics) and live shader profiling where the GPU plugin supports it |
| `gpu.resources` | PIX API | resources: id, name, D3D12_RESOURCE_DESC2, initial state, clear value, heap placement |
| `gpu.objects` | PIX API | API objects exposed by the PIX API (resources, heaps) with per-type counts |
| `gpu.object-inventory` | PIX L2 (no replay) | every API object PIX recorded (queues, allocators, command lists, PSOs, root signatures, descriptor heaps, fences, heaps, resources, device) with per-type counts; `--api-object-id` adds PIX's object details; resources/heaps cross-checked against the PIX API |
| `gpu.descriptor-heaps` | PIX L2 + PIX API (no replay) | descriptor heaps PIX lists; with `--global-id` and `--heap-id`, the heap's descriptors at that work item (kind, resource, view fields), paged, cross-checked against the PIX API's table bindings |
| `gpu.heaps` | PIX API (no replay) | heaps and memory placement: heap descs, placed resources with offsets (reconciled both ways), committed by heap type, reserved tiling and tile mappings, proven aliasing; residency reported unavailable |
| `gpu.shader-tables` | PIX API | shader tables of a DispatchRays: call ranges, records with export name, identifier, local root signature and decoded root arguments; no replay |
| `gpu.acceleration-structure` | PIX L2 | acceleration structure at a DispatchRays or AS build: instances (transform, id, mask, hit group, flags), BLAS geometries with decoded vertices/indices |
| `gpu.dxr-invocations` | PIX L2 | DXR invocations of a DispatchRays: totals, counts per shader kind, per-ray entries (index, origin, direction, TMin, TCurrent, flags), filtered and paged |
| `gpu.work-graph` | PIX API + L2 | work graph at a DispatchGraph: program type and global root signature (API), nodes with PIX's node info (L2) |
| `gpu.screenshot` | pixtool | capture-time screenshot PNG |
| `gpu.export-target` | pixtool | render target / depth visualization at one Global ID as PNG |
| `gpu.debug-layer` | pixtool | replay with the D3D12 debug layer: pass/fail verdict plus notable replay log entries (paged); pixtool gives no messages |
| `gpu.recapture` | pixtool | new capture of a Global ID range (`--start`/`--end`, inclusive) written to `--out`; effectful, never overwrites without `--overwrite true` |
| `gpu.export-cpp` | pixtool | captured frame as a standalone C++ project in a new `--out` directory; effectful; paged file list and totals |
| `gpu.replay-cpu-timing` | pixtool | per-API CPU record time during playback (per playback + min/max/mean/median); needs a user-writable PIX engine directory (elevated, or `--pix-dir` on a writable copy of the exact build) |
| `timing.info` | timing SQLite | capture facts, target process, PIX event threads, API queues |
| `timing.events` | timing SQLite | per PIX event: CPU/GPU count, total/avg/min/max ns, execution vs stall |
| `timing.executions` | timing SQLite | individual executions of one event |
| `timing.counters` | timing SQLite | counter catalog and samples |
| `timing.context-switches` | timing SQLite | thread lanes: switches of a thread or core (wait reason, priorities, readying thread, switch stack ids); `--view threads` running/ready time per thread |
| `timing.samples` | timing SQLite | CPU samples of a thread or process with stack ids; `--stacks true` decodes and symbolises (per-frame symbol status) |
| `timing.sample-tree` | timing SQLite | sample tree: top-down call tree, or per-function / per-module self and inclusive samples |
| `timing.resolve-symbols` | PIX API | resolve callstack symbols on a run-local copy and write the symbolised capture to `--out` (effectful) |
| `timing.file-io` | timing SQLite | file I/O lane: devices, operations, per-file totals |
| `timing.memory` | timing SQLite | CPU allocators (incl. PIX custom allocators, "Title Allocator n") and raw alloc/free events |
| `timing.page-faults` | timing SQLite | page-fault markers: each fault (thread, type, instruction and page address) or counts per thread and type |
| `timing.gpu-residency` | timing SQLite | residence operations (MakeResident / Evict / PageIn / PageOut per API object), demotions, migrations, memory-usage samples; `not-stored` families explicit |
| `timing.directstorage` | timing SQLite | DirectStorage queues, files, status arrays, queue-side and processing-side operations (file I/O, CPU / GPU decompression), activity summary |
| `timing.health` | timing SQLite | Capture Details (OS, CPU, GPU, PIX version, options) and data health: lost ETW events, dropped data per family and lane, messages; complete/incomplete verdict |
| `timing.inventory` | timing SQLite | processes, threads (all counts, priority and affinity history), cores (physical core, efficiency class) |
| `timing.markers` | timing SQLite | PIX marker names and CPU / GPU marker instances (sub-type Standard / GpuBegin / GpuEnd) |
| `timing.gpu-work` | timing SQLite | API queues, ExecuteCommandLists executions with command lists, GPU work items, D3D API markers and their GPU work |
| `timing.cpu-gpu-links` | timing SQLite | each GPU PIX event execution with its CPU begin / end markers (thread, CPU time, latency) |
| `timing.custom-data` | timing SQLite | custom data lanes (VSync per monitor), custom executions, GPU frame records |
| `timing.api-objects` | timing SQLite | D3D12 objects: type, names, lifetime, size, GPU VA, resource / heap / descriptor-heap fields |
| `timing.capture` | pixtool | launch an app and take a timing capture with options (effectful: starts `--exe`, writes `--out`) |
| `timing.range` | wrapper | range details: events, thread lanes, samples, file I/O, allocations, counters of one window |
| `timing.metrics` | wrapper | count/min/max/mean/percentiles/histogram of a counter or a PIX event's durations |
| `timing.compare` | wrapper | two captures or two windows side by side: PIX events and counters by name |

Exit codes: 0 success, 1 operation failure, 2 usage error. GPU atoms never open the caller's
file: they copy it into a run directory first (PIX may delete files it opens).

Example:

```powershell
pix-cli gpu.events --capture C:\caps\frame.wpix --has-global-id true --limit 50
pix-cli gpu.export-target --capture C:\caps\frame.wpix --global-id 6 --target rtv0
pix-cli timing.events --capture C:\caps\timing.wpix --sort gpu-total --limit 10
```

Build the hosts with the .NET 10 SDK. For a portable install, set `$env:PixInstallDir` and `$env:PIX_CLI_PIX_DIR` to the same 2610.28 installation, then run the SDK's `dotnet.exe build PixCli.slnx -c Release`. The CLI and test runner use the x64 .NET 8 runtime.

### Investigate an existing GPU capture

Run `gpu.frame-overview` for queue counts and candidate event keys, then `gpu.frame-outline --queue-id Q --from-global-id A --to-global-id B` for window-local bindings. Exact outlines cache finished blocks. Use `gpu.shader-index` in the same window to group shader stages and PSOs. Use `gpu.resources --width W --height H --format F` for anonymous resources and `gpu.resource-edges --api-object-id ID` for static bindings and copy references. Root DWORDs come from `gpu.root-constants --global-id G`. Use `gpu.shader-access` to inspect static DXIL accesses and `gpu.export-targets` or `gpu.frame-report` to export several images in one chain. [Frame investigation workflow](.agents/skills/pix-gpu-frame/SKILL.md)

Offline PIX tools use a private Windows desktop. Each offline tool job and its descendants share a CPU ceiling of 25% of machine capacity at below-normal priority. Set `PIX_CLI_BACKGROUND_CPU_PERCENT` to 1–99 to adjust the ceiling, or 100 for normal scheduling on a dedicated benchmarking machine. Wall times and CPU-limited replay measurements depend on this setting. GPU and memory use are separate. The CLI keeps its normal JSON output and the active desktop retains keyboard focus. Live capture operations that launch or attach to an application use the interactive desktop. The six tests that open fixture windows or use F11 require `PIX_CLI_INTERACTIVE_TESTS=1` on a dedicated test machine. Ordinary test runs list them as skipped. For corpus regression, run `scripts/verify-gpu-workflow.ps1 -Capture FILE -Targets "6:depth,6:rtv0" -ComparePixels` with event IDs from that capture. The script saves the individual receipts and compares batch exports with independent serial replays. Set `PIX_CLI_REQUIRE_FIXTURES=1` in a release job with a test filter for the rows being admitted. Missing prerequisites then fail the selected tests. `doctor --capture <file>` checks host startup and opens a protected copy with both product hosts.

To investigate an image mismatch without a new replay, run `scripts/compare-target-pixels.ps1 -Left A.png -Right B.png` on existing pixtool exports. It reports the changed pixel count and inclusive bounds at the PNG's decoded bit depth. For a resource-recreation failure involving serialized raytracing structures, the [DXR driver identifier probe](tools/probes/dxr-driver-identifier/README.md) checks the identifiers against a specific adapter and driver.

### Verify replay on the capture machine

Use `fixture-gpu.wpix` and `fixture-rt.wpix` captured on that machine with the same GPU and driver. After building Release, run the following from the repository root with both files in `.local/fixtures`.

```powershell
$env:PIX_CLI_FIXTURES = (Resolve-Path .local/fixtures).Path
$env:PIX_CLI_RT_FIXTURES = $env:PIX_CLI_FIXTURES
$env:PIX_CLI_REQUIRE_FIXTURES = '1'
dotnet test tests/PixCli.Tests/bin/Release/net8.0-windows/PixCli.Tests.dll --filter 'Category=LocalReplay'
```

The tests replay known events with default analysis settings. They check color and depth samples against the fixture scene, export both targets, verify the error for an unbound slot and read the expected ray hit and miss colors. Missing fixtures fail this run. For another capture, verify its own event and target with `gpu.resource` or `gpu.export-targets` and inspect the per-target result.

Global options: `--pretty`, `--detail`, `--help`, `--workspace <dir>` (default
`PIX_CLI_WORKSPACE` or `%LOCALAPPDATA%\pix-cli`), `--pix-dir <dir>` (default `PIX_CLI_PIX_DIR`
or the newest admitted registered install).

The product L2 host runs build-pinned operations such as `gpu.root-constants`. The lower-level probe is available for development:

```powershell
dotnet build .\tools\probes\pix-host-probe -c Release -o .\.local\build\pix-host-probe
.\.local\build\pix-host-probe\pix-host-probe.exe --list-processes true
.\.local\build\pix-host-probe\pix-host-probe.exe --capture C:\path\game.wpix --max-events 50
```

Docs: [survey](docs/survey.md) · [capability matrix](docs/capability-matrix.md) ·
[roadmap](docs/roadmap.md) · [engineering rules](AGENTS.md).

Captures, run outputs and decompiled PIX code stay under `.local/` and never enter Git.
