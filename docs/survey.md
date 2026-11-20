# Survey: PIX on Windows data surfaces (2026-11-19, PIX 2505.30)

## Official

- **`pixtool.exe`** (native, documented): launch/attach/take-capture/programmatic-capture,
  open/save/recapture-region, `save-event-list` (CSV, `--counters`, `--counter-groups`,
  `--queue-name`), `list-counters`, `save-high-frequency-counters`, `collect-occupancy` (no output),
  `save-screenshot`, `save-resource` (RTV index or depth only, by `--global-id` or `--marker`),
  `run-debug-layer`, `perform-single-playback`, `take-new-timing-capture`, `export-to-cpp`.
  Commands chain on one command line. `--help` exits 255.
  Doc: https://devblogs.microsoft.com/pix/pixtool
- **Timing captures are SQLite.** Load `PixStorage.dll` (entry `sqlite3_batchexpand_init`) into
  64-bit sqlite. Tables include `CaptureFacts`, `PixCpuExecution`, `PixCpuExecutionTimes`,
  `PixGpuExecution`, `PixCounterInfo`, `PixCounterGroup`, `PixCounters`. Described as examples,
  "not a supported API"; counter IDs differ between captures.
  Doc: https://devblogs.microsoft.com/pix/querying-the-pix-timing-capture-file-format/
- **Not relevant for reading files:** WinPixEventRuntime (instrumentation), programmatic capture
  (`PIXBeginCapture`), DxTimingCaptureLibrary (live ETW, MIT, github.com/microsoft/dxtimingcapturelibrary).
- **File formats** (from `CaptureDocumentIdentity.DetectCaptureFileType`, 2505.30): GPU captures
  start with the 4-byte tag `GFXA` (proprietary, **not** SQLite; opened by `GpuPlaybackEngineFactory`).
  Timing captures, instruction traces and GPU trace captures are SQLite (`StorageRef.QueryCaptureType`);
  older timing captures use tag `0x14129209`; ZIP containers are probed by type detectors.
  Not yet confirmed on a real `.wpix` fixture.

## Shipped but undocumented

- **`Microsoft.PIX.Automation.dll`** (.NET 8, no web documentation found). Public surface:
  `PixRuntime.GetForWindows()`, `Open<GpuCaptureDocument>`, `OpenConnection<PixWindowsConnection>`;
  `GpuCaptureDocument.StartAnalysis/GpuEventLists/EventListCounters/FetchEventCounters`;
  `PixConnection.TakeGPUCapture` (≤10 frames), timing capture start/stop; process list/attach/launch.
  It finds PIX through `HKLM\SOFTWARE\Microsoft\PIX\InstalledVersions`, loads `Microsoft.PIX.UI.dll`
  in its own `AssemblyLoadContext` and runs a hidden PIX WPF `Application` on a runner thread.
- **Smoke test result:** from an external `net8.0-windows` app (Automation copied locally, WPF
  framework referenced) `GetForWindows()` fails: `PixApiException: Failed to initialize PIX` ←
  `ResourceReferenceKeyNotFoundException: 'BooleanSettingTemplate'` in `Microsoft.PIX.SettingValue..cctor`.
  The resource lives in `Microsoft.PIX.UI.dll`. Root cause not yet found. No processes were left behind.

## P2 probe findings (2026-11-19, `tools/probes/pix-host-probe`)

Root cause of the smoke-test failure, and the working bootstrap:

1. **Automation's own hosted path is broken on 2505.30.** `PixRuntime.SetupHostedPix` loads
   `Microsoft.PIX.UI` into a private `PixLoadContext` and runs the bare `Microsoft.PIX.PIX`
   application in `AppMode.Headless`. Its startup (`SettingValue..cctor`) needs resources from
   `resources.xaml` / `settings.xaml`, which only the `PIXApp` subclass merges (in
   `InitializeComponent`). Result: `ResourceReferenceKeyNotFoundException('BooleanSettingTemplate')`.
2. **Working bootstrap:** load PIX assemblies from the install dir into the default load context,
   set `PIX.PixAppMode = Headless`, construct `PIXApp` on a dedicated STA thread, set
   `CommandLineArgs = ["HeadlessApi"]`, `PixOptions.DebugEnginePrompt = false`, and `Run()`.
   `PIX.Initialize()` sets `Automation.PixRuntime.ProcessRuntime`, after which the public
   `PixRuntime.GetForWindows()` returns a runtime bound to this in-process PIX. Startup ≈ 0.9 s.
3. **Headless layout crash:** creating any document raises `DocumentManager.ActiveDocumentChanged`;
   `LayoutManager` then applies a docking layout and `PixMainWindow.RemoveDockingManager` throws
   `NullReferenceException` (the hidden window never applied its template). Fix used by the probe:
   remove the `LayoutManager` handler from `ActiveDocumentChanged` (`--headless-fix detach-layout`).
   `Window.ApplyTemplate()` on the hidden window does **not** fix it.
4. **`GpuCaptureDocument.Open` deadlocks on early failure.** `SyncObject` takes its monitor in the
   caller's constructor; `Open` then calls `Dispatcher.Invoke` synchronously, and an error inside
   (e.g. missing file) calls `Signal()` on the PIX thread, which blocks on that monitor. Mitigation:
   always preflight with PIX's own `CaptureDocumentIdentity.TryCreateCaptureDocumentIdentity` on
   the PIX dispatcher (with a timeout) and call `Open` only when it succeeds. The success path
   signals from the request callback after `Invoke` returns, so it is expected to work (unverified
   until a fixture arrives).
5. **PIX writes exception text to `Console.Out`.** The host must reserve real stdout for its
   protocol and redirect `Console.Out` before PIX starts.
6. `PixRuntime.PixStoragePath` throws `NotImplementedException` on the in-process path.
7. **Single-argument hazard:** `PIX.OnStartup` reads the real process command line; with exactly one
   argument and a running PIX GUI it forwards the argument to the GUI (`LaunchMonitor`) and shuts
   down. The host never takes exactly one argument.
8. Headless PIX owns the PIX `LaunchMonitor` mutex while running and uses the user's real PIX state
   directory (`%LOCALAPPDATA%\Microsoft\PIX on Windows\3.1\3`) and `%TEMP%\PIX`; headless mode does
   not save session state.
9. Capture-free result with `detach-layout`: dispatcher ping, missing-file preflight
   (`E_FILE_NOT_FOUND`), `OpenConnection<PixWindowsConnection>("localhost")` +
   `ListRunningProcesses` (182 processes), clean `Shutdown()`, no leftover `WinPix*`/`pixtool` process.

Also observed: `pixtool --help` exits with code `-1` (0xFFFFFFFF), writes usage to stdout and
writes no log file.

## Fixture findings (2026-11-19, `fixtures/d3d12-fixture`)

**pixtool**
- Parses its own command line. Option values containing `=` or starting with `--` work only as
  `--opt="value"` (`--setenv=A=B` → "Unknown command '='"; `--command-line=--x` → unknown option).
  Quoted positionals with spaces work. `PixtoolRunner` builds the raw command line accordingly.
- `launch … take-capture --frames=1 save-capture x.wpix`: ~1.5 s for the fixture; pixtool ends the app.
- `save-event-list` CSV header: `Queue ID, Parent, Name, Global ID[, counters…]`. The first column
  is the **event index** (0-based; `Parent` refers to it, -1 = root), not a queue id. `Global ID`
  is filled only for GPU work items (dispatch, draw, clear, copy, barrier, signal, present). Names
  carry no API parameters. One queue per list (`--queue-name`).
- Counters need performance-logging permission: without it `save-event-list --counters=*` fails with
  `E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS` (fix: user in *Performance Log Users* + reboot, or
  admin). A failing command stops the chain (exit 7). `list-counters` works without permission.
- `save-resource --depth` writes a 16-bit gray *visualization* (clear 1.0 → 65535, 0.5 → 48192), not raw depth.
- pixtool does not delete or modify the file it opens (hash unchanged).

**Automation / L2 host**
- **Destructive:** Automation opens a capture path as an *untitled new capture*
  (`isUntitled = !IsSaved`, always true for opened paths) and PIX deletes that file when the document
  closes (`ReleaseTemporaryCaptureFileRef`). `AutomationDocument.Save` on an unopened document
  `File.Move`s the original. Observed: the fixture `.wpix` vanished after the first probe run. The
  probe now opens only a run-local copy and verifies the original's SHA-256 afterwards.
- With that, the P2 gate closed: preflight → `Open` (0.6–1.3 s) → `StartAnalysis` (0.7–18.6 s,
  high variance) → `GpuEventLists` → `Close`. Its 34 events match pixtool's CSV row for row (index, name).
- `WinPixServices.exe` is PIX's out-of-proc COM server (tracked temporary files, engine services).
  It stays alive while the host holds references and exits on its own afterwards; only the parent
  process can verify it is gone. pixtool does not start it.

**Timing capture (SQLite)**
- Confirmed SQLite; 114 tables. `PixStorage.dll` loads with `sqlite3_batchexpand_init` and registers
  eponymous virtual tables `PixCpuExecution(BeginTimestamp, EndTimestamp, Level, ThreadRowId, EventId, Color)`,
  `PixCpuExecutionTimes(Duration, Execution, Stall, EventId, BeginTimestamp, EndTimestamp)`,
  `PixCpuMarker(InfoId, Timestamp, ThreadId, Color)`,
  `PixGpuExecution(BeginTimestamp, EndTimestamp, Level, ApiCommandQueueId, EventId, Color)`,
  `PixCounters(CounterId, Timestamp, Value)`.
- Names: `PixEventInfo(Id, NameId, Count, GpuCount, MinCpuLevel, MinGpuLevel)` → `Strings(Id, Value)`;
  2147483647 means "never on that side". Queues: `ApiCommandQueue(NameId, …)` carries the D3D debug name.
- `CaptureFacts`: 1 start, 2 first reliable, 3 last event, 4 target PID (observed), 12 ticks/s
  (= 1e9, timestamps are ns), 24 stop. `Threads.ProcThreadId` packs `(pid << 32) | tid`.
- Fixture oracle matched: 5 CPU markers × 510, 4 GPU markers × 507 on `FixtureDirectQueue`, 6 GPU
  memory counters (MB).

**Job objects:** pixtool children (and their `conhost.exe`) live in a per-run job; conhost is ignored,
other descendants get a 10 s grace period, then the job kills them.

## Internal (probing targets)

- Architecture: `Microsoft.PIX.UI` / `Microsoft.PIX.Core` → `EngineRequest` / `EngineMultiRequest`
  (`BlobBuilder`/`BlobParser`, `PixOpcode`) → `WinPixEngineHost.exe`. Engine instances:
  `GpuPlaybackEngineInstance`, `TimingEngineInstance`, `TdrDumpEngineInstance`, `ShaderAnalysisEngineInstance`.
- `Microsoft.PIX.UI` has ~200 types in `Microsoft.PIX.Requests` (state, resources, pixel history,
  shaders, shader debugging, DXR, work graphs, TDR dumps, SysMon, timing export).
- `Microsoft.PIX.Core.DirectQueries` holds timing-capture readers (`Direct*Reader`, `*QueryInfo`).
- `Microsoft.PIX.Engine.Typedefs` holds the engine data structures (resource descs, pixel history
  records, shader tables, barriers, ...).
- About 260 view/panel types in `Microsoft.PIX.UI` define the GUI surface the matrix aims to cover.

## Difference from NSightAnalyzer

Nsight Graphics is a Qt app with no report SDK, so NSightAnalyzer injects a QGenericPlugin and
reads Qt item models. PIX is managed .NET: its request types can be called from our own (isolated)
process without injection or UI selection, and requests already take semantic arguments
(event Global ID, resource ID). The version-pinning and fail-closed discipline still applies.

## Game capture and PIX 2610.28 (2026-11-19)

- User capture `DLSSRR-OFF.wpix` / `DLSSRR-ON.wpix` (3.3 / 3.4 GB, DLSS Ray Reconstruction off/on)
  cannot be opened by 2505.30: `open-capture failed … (E_PIX_NEWER_FILE_VERSION)`. pix-cli now maps
  this to `capture.newer_than_host`.
- The GFXA header uint32 at offset 68 is `2` for 2505.30 captures and `3` for these; no PIX
  version string is stored in the file. `capture.info` reports it as `gpuFormatVersion` (empirical).
- [PIX 2610.28](https://devblogs.microsoft.com/pix/pix-2610-28/) (latest main release) announces a
  new GPU capture file format, and moves the **PIX API SDK** into the main release: native headers,
  `PixApi.lib`/`pixapi.dll`, C# extension assemblies, API documentation; capture documents, device
  connections, DirectX dump analysis, shader profiling; Python via pythonnet. It also ships
  `PixTimingCapturesMcp.exe` (MCP server for timing captures) and new pixtool timing options.
  It notes that migration can modify capture files, so run-local copies stay mandatory.
- Consequence: the admitted host must move to the exact build that wrote the user's captures, and
  the official PIX API must be surveyed before any further L2 probing (rule 1: reuse before probing).

## PIX 2610.28 admission (2026-11-19)

**Install.** The 2610.28 installer replaced 2505.30 (only `InstalledVersions\2610.28` remains).
All key binaries carry `1.0.2610.28001` / `WinPIX_release_2610.28001`. Changes that matter here:
- `Microsoft.PIX.Automation.dll` is **gone**; PIX now targets **net10.0** (`WinPix.runtimeconfig.json`).
  The 2505.30 L2 probe (`tools/probes/pix-host-probe`) is therefore pinned to 2505.30 and dropped
  from the solution. Its findings stay as history; the 2610.28 L2 path starts from the PIX API.
- New: `pixapi.dll`, `PixApiCsExt(.experimental).dll`, `include/PixApi*.h`, `lib/PixApi.lib`,
  `docs/pixapi.zip` (Doxygen), `skills/pix-timing-capture-analysis`, `Tools/DxDmp/agent-kit`,
  MCP servers `PixTimingCapturesMcp.exe` and `DxDmpMcp.exe`.
- 2505.30 was retired as an admitted host: no longer installed here, so no longer testable.

**pixtool.** Same 17 required commands plus `upgrade-gpu-capture <src> [--dest=<dst>]` (without
`--dest` it overwrites the source; pix-cli always passes `--dest`). New `open-capture` options:
`--disable-gpu-plugins`, `--enable-recreate-at-gpuva`, `--disable-application-specific-driver-state`,
`--force-set-application-specific-driver-state`. `take-new-timing-capture` gained `--circular`,
`--etl`, `--minimal-instrumentation` and others; the camelCase spellings still work.
Shell note: PowerShell 7 rewrites `--setenv="A=B"` before pixtool sees it; pass the whole
pixtool command line as one raw string (`Start-Process -ArgumentList '<raw>'`), as `PixtoolCommandLine` does.

**Capture format.** 2610.28 refuses every older GPU capture with
`E_PIX_UNSUPPORTED_FILE_VERSION_OLD_CAN_MIGRATE` ("use the Convert menu to migrate") — both the
2505.30 fixture and the user's game captures. `upgrade-gpu-capture --dest` migrates them
(game: 3.3 GB in ~20 s; the source SHA-256 was re-checked and is unchanged). Empirical header layouts:

| Writer | Header | uint32@68 | 2505.30 | 2610.28 |
|---|---|---|---|---|
| 2505.30 | `GFXA`@0 `GFXB`@8 | 2 | opens | needs migration |
| game captures (some build between) | `GFXA`@0 `GFXB`@8 | 3 | `E_PIX_NEWER_FILE_VERSION` | needs migration |
| 2610.28 | `GFXA`@0 `GFXB`@8 `GFXC`@20 | — | (not tried) | opens |

`capture.info` reports this as `gpuContainer` (layout, legacy field, observed behaviour on 2610.28),
labelled empirical. New error codes `capture.needs_migration`, `replay.device_removed`; new atom
`capture.upgrade` (writes only `--out`, works on a run-local copy).

**Fixture re-run.** Recaptured with 2610.28 (GPU 329 KB, timing 8.3 MB). All verified rows pass
unchanged: event list CSV format identical (34 rows, 11 Global IDs), `save-resource`/`save-screenshot`
PNGs 256×256, timing SQLite schema and `PixStorage.dll` virtual tables unchanged, fixture markers
match. The migrated 2505.30 capture also yields the same 34 events.

**Game capture (DLSSRR-OFF, migrated).** `gpu.events`: 20,980 events, 3,109 with a Global ID,
1,174 draws; first open + analysis ~75 s, cached repeat ~6 s (SHA-256 of 3.3 GB dominates).
`gpu.export-target` fails: replay hits `DXGI_ERROR_DEVICE_REMOVED` (0x887a0005) after ~51 s.
Capture device: RTX 5070 Ti, driver 32.00.0016.1742; analysis device: RTX 5080, driver
32.00.0016.1088 (older than the capture driver). The event list does not need a successful replay.

## PIX API SDK (2610.28, from headers, Doxygen and public metadata only)

- **Entry:** native `pixapi.dll` export `PixCreateFactory` → `IPixFactory`: `OpenGpuCaptureDocument`,
  `OpenTimingCaptureDocument`, `OpenConnectionDocument`, `OpenDxDumpFileDocument`,
  `OpenShaderProfilingDocument`, `CreatePixCaptureFileConverter`, `CreateCancellationToken`, `SetLogger`.
  IUnknown interfaces from the factory (no CoCreateInstance). Logger and notification callbacks
  arrive on non-COM-initialised internal threads, so sinks must be agile.
- **GPU capture:** the document gives static facts without replay (`GetFileInfo`, `GetQueues`,
  `GetD3D12Resources`, `GetD3D12ApiObjects`, `GetProgramState(event)`, `GetCapturedScreenshot`).
  `GetAnalysis` → `Connect` → `GetAdapters` → `StartAnalysis(PIX_ANALYSIS_PARAMS)` → analysis
  calls (timing, counters, occupancy, texture/buffer bytes, DrPix) → `StopAnalysis`/`Disconnect`.
  `OnIncompatibleDevice` / `PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES` exist (relevant to the
  device-removed replay above).
- **Converter:** `IPixCaptureFileConverter::GetGpuCaptureFileFormat` (`PRE2026` / `2026` = current)
  and `UpgradeGpuCaptureFile(src, dst)` — the official form of `capture.info`'s empirical layout.
- **Process model:** in-process DLL that spawns `WinPixServices` / `WinPixEngineHost`; rule 8 still
  requires our own bounded host process around it.
- **Bindings:** `PixApiCsExt.dll` targets **net10.0** (CsWin32 projections in `Microsoft.PIX`,
  helpers in `Microsoft.PIX.Extension.*`); `PixApiCsExt.experimental.dll` is a superset adding
  `Microsoft.PIX.Internal.*` (shader debugging traces, live debugging). Python via pythonnet
  (documented in `index.html`). pix-cli is net8.0, so the API host is a separate net10.0 process.
- **Identity:** `PIX_EVENT_INFO { Name, GpuId, EffectiveGpuIdIndex, Index, ParentIndex, Color,
  ApiCallData, CommandListId, MomentHandle }`, fields undocumented. Inferred: `GpuId` = Global ID,
  `Index` = per-queue event index. Must match pixtool's event list before any API event atom ships.
  Resources/views/events passed back must be PIX-created for the same analysis instance
  (`E_INVALIDARG` otherwise), so each atom re-resolves its keys (rule 5).
- **Gaps:** no pixel history, mesh/VS output, state or shader references, warnings/checklist,
  debug-layer messages, acceleration-structure contents, DXR invocations, Mods. `IPixD3DState`
  (viewports, scissors, root args) exists only for DX dumps. Some texture formats return `E_NOTIMPL`.
- **Also shipped:** `DxDmp.exe` (official DX dump CLI), `PixTimingCapturesMcp.exe` (MCP v0.1.0:
  cpu sampling/scheduling/timeline, gpu, io, memory, metrics; its `tc_migrate_capture` "can modify
  the original file"), `DxDmpMcp.exe` (needs ASP.NET Core 10, not installed), agent skills under
  `skills/` and `Tools/DxDmp/agent-kit`. No licence text for `pixapi` found besides `ThirdPartyNotices.txt`.
- Per-row coverage is in the capability matrix (Source `API`, `API (partial)`, `API-x`).

## PIX API host findings (2026-11-19, `tools/probes/pixapi-probe`, `src/PixApiHost`)

- `PixApiExtensions.PixCreateFactory<IPixFactory>()` works from an external net10.0 process once
  `SetDllDirectory(<pix dir>)` and an `AssemblyLoadContext.Resolving` handler for `PixApiCsExt.dll`
  are in place. The helper methods are generic over the requested interface (`riid`).
- Paths must be absolute: a relative path makes `GetGpuCaptureFileFormat` return `NO_FILE` and
  `OpenGpuCaptureDocument` fail with `0x8ABC000B`.
- `GetGpuCaptureFileFormat`: 2505.30 fixture → `PRE2026` (open fails `0x8ABC000F`), 2610.28 and
  migrated game captures → `2026`. This is the official form of `capture.info`'s layout guess.
- Opening is a static read: no replay, no `WinPixEngineHost`, and no leftover process. Fixture
  open 34 ms; DLSSRR-OFF open 1.7 s, all 20,980 events 0.18 s. The run-local copy and the original
  are byte-identical after close (no delete-on-close as with 2505.30 Automation).
- `GetQueues` returns an `IPixCollection` of `IPixGpuCaptureQueueInfo`. Besides GPU queues
  (graphics/compute/copy) every capture has a "CPU Timeline" queue (`PIX_QUEUE_TYPE_CPU`, id 17
  on both captures). **`GetEvent` on that queue crashed the process (0xC0000005) at index 69 of
  94,581 on DLSSRR-OFF**; the host refuses CPU queues (`queue.unsupported_by_adapter`).
- `PIX_EVENT_INFO` on GPU queues, compared with pixtool's CSV (`compare_pixtool.py`):
  `Index` = CSV first column, `ParentIndex` = Parent (0xFFFFFFFF = root), `GpuId` = Global ID
  (0xFFFFFFFF = none), `Name` = Name. Fixture 34/34, DLSSRR-OFF 20,980/20,980 (3,109 Global IDs),
  DLSSRR-ON 20,896/20,896 (3,240). The only differences are names with trailing spaces, which
  pixtool's CSV trims (the API keeps them) and names with commas, which the CSV quotes.
  `EffectiveGpuIdIndex` is set on markers (the index of the event whose Global ID stands for the
  marker); `CommandListId` groups events per command list (0 = queue-level calls).
- `ApiCallData` is XML: root element = API name, children = parameters in call order (`this`,
  arguments, `returnValue`), structs nested. Markers have none.
- `IPixGpuCaptureFileInfo` string pairs include "PIX Version" (the writer): the game captures were
  written by **PIX 2603.25** (`1.0.260325001-release`) on an RTX 5070 Ti, driver 32.00.0016.1742.
  They also include machine name, OS, CPU, process id and the application executable.
- The game captures have four queues: Graphics Queue 0, Copy Queue 0, Compute Queue 0, CPU Timeline.
  pixtool's event list covers only the default (graphics) queue.
- `GetD3D12Resources`: `PIX_RESOURCE_DESC` is a tagged union holding a *pointer* to
  `D3D12_RESOURCE_DESC2` (owned by the resource object); `D3D12_CLEAR_VALUE` is a union (colour vs
  depth-stencil by format); CsWin32 fixed buffers (`__float_4`) expose `Length` and an indexer.
  Fixture: 7 resources (the oracle's back buffer 0 is not listed), descriptions and clear values
  match. DLSSRR-OFF: 91,156 resources, first full read ~11 s through pix-cli (cached ~3 s).
- `GetD3D12ApiObjects` returned only `RESOURCE` and `HEAP` objects on both captures (fixture 7;
  game 91,156 + 250 heaps). Queues, PSOs, root signatures, descriptor heaps and fences are not in
  that collection, so G1.3 stays partial on this path.
- `GetProgramState(doc, ref PIX_EVENT_INFO)` works on the static document (no replay):
  `GetGpuProgramType` is null for markers and queue-level calls (pix-cli: `state.unavailable`);
  non-draw calls inside a command list report the state currently bound (e.g. the compute PSO
  after a dispatch, as the GUI does). `GetGpuProgram<IPixGenericPipeline>` gives the PSO
  (`GetGraphicsPipelineStateDesc` / `GetComputePipelineStateDesc`; input layout behind a pointer),
  `GetGlobalRootSignature` (+ `GetRootParameters` for 1.0, `GetRootParameters1` for 1.1),
  `GetShaders` and `GetResourceViews` (per view: type, desc, resource, bindings with stage,
  root parameter, space/register, range, heap index). View descs are unions selected by
  `ViewDimension`; the unselected members read as garbage and are dropped.
- Static-path gaps (2610.28): `IPixRootConstants::GetValue` returns E_INVALIDARG for every index;
  `IPixShader` entry point, target, size and hash are empty (id and stage are set); resource views
  at some non-draw events fail with E_FAIL. The values are reported as explicit error objects.
- Fixture draw (Global ID 6): PSO, root signature (CBV, SRV table, UAV table, 1 constant at b1),
  static sampler (point, clamp), SRV/RTV/DSV/VBV resources and registers all match the oracle.
  DLSSRR-OFF draw 347: PSO `CTT3/VolCloud/Nubis2Cloud`, 7 root parameters, 13 bound views, ~8 s
  end to end (copy + hash dominate).
- Resource history (G3.5): `IPixD3D12Resource::GetViews` → `IPixResourceView::GetBindings`
  lists binding kinds (API parameter with barrier/copy/backbuffer kind, program-bound with stage,
  root-parameter-bound), but `IPixResourceBinding::GetEvent` fills only `Name`, and that name is
  the innermost enclosing marker (the event's own name at top level); Index, GpuId,
  CommandListId and the rest are 0, through both the raw COM call and the extension, with or
  without a running analysis. Every view of a resource carries the same list (fixture RT: RTV and
  texture view 5 each; game scratch buffer: 382 views x 788). pix-cli therefore scans work items
  (`obj#<id>` in `ApiCallData`, plus views bound at draws/dispatches) and reconciles the result
  against that list by (kind, marker). Gaps: RTV/DSV clears name a descriptor (`res#N`), not the
  resource; `GetD3D12Resource` throws InvalidCastException for some bound CBVs (7,175 views on
  DLSSRR-OFF, counted as unknown). Game scan: 3,203 work items, 18 s (texture) to 76 s
  (scratch buffer with 788 uses).
- Counter catalog (G0.2): `IPixGpuCaptureAnalysis::GetGpuCounters` needs a started analysis
  but no counter permission. Fixture on the RTX 5080: 3,176 counters (ids 50004..103153, unique),
  30 groups covering all of them; names equal pixtool `list-counters` in order, which adds four
  timing columns (EOP/TOP start and duration) served by `CollectTiming` in the API.
  `GetDataType` returns 7 for every counter, not a documented `PIX_FORMAT_SPECIFIER_TYPE`
  combination; pix-cli reports it raw. Group descriptions are empty.
- **Overlapping analyses change results.** Three concurrent `StartAnalysis` sessions on the same
  machine returned catalogs of 22 (D3D groups only), 3,176 and 3,235 counters; the 3,235 variant
  adds 59 NVIDIA metrics (async copy engines, LTS/SYSLTS) and gives the shared counters different
  ids. Status notifications were identical in all cases ("Initializing NVIDIA plugin"), so the
  degraded result is not detectable from the session. Sequential sessions always returned the
  same 3,176. The host now holds a machine-wide named mutex (`Global\pix-cli-pix-analysis`)
  from `StartAnalysis` to `Disconnect`; 12/12 concurrent runs then returned 3,176. Counter ids
  are therefore only valid within one analysis session: resolve by name in the session that
  collects.

## Replay environment (2026-11-19)

- Analysis machine: RTX 5080. With driver 610.88 the DLSSRR-OFF replay failed with
  `DXGI_ERROR_DEVICE_REMOVED`; after updating to **617.42** (the capture's driver) pixtool's
  `save-resource` on draw 347 succeeds (~49 s, 256×256 RGBA16 cloud shadow map).
- PIX API analysis: `Connect(PIX_CONNECTION_DESC.CreateLocal(...))` → `GetAdapters` →
  `StartAnalysis(PIX_ANALYSIS_PARAMS, IPixGpuCaptureAnalysisNotifications, null)`. A managed class
  implementing the notifications interface works as the callback sink.
- PIX's own compatibility verdict arrives through `OnIncompatibleDevice` and makes `StartAnalysis`
  fail (`0x8ABC006F`) unless `PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES` is set. Observed messages:
  - driver differs: "This capture was created using different drivers (version 32.00.0016.1088). The
    analysis device's drivers (version 32.00.0016.1742) may be incompatible." (fixture taken on 610.88)
  - GPU differs: "This capture was created on a different GPU (NVIDIA GeForce RTX 5070 Ti, driver
    version 32.00.0016.1742). The analysis device's GPU (NVIDIA GeForce RTX 5080, …) may be
    incompatible." (DLSSRR-OFF; replay then works with the ignore flag, analysis start 13 s)
  - pixtool does not enforce this check (it replays anyway).
- `CollectTiming` fails with `0x8ABC0076` on this machine; the user is not in "Performance Log
  Users" and pixtool reports E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS "to collect timing data".
  The numeric mapping is unconfirmed until the permission is granted.
- The order of `E_PIX_*` names in `pixapi.dll` does not match their HRESULT values (0x8ABC006F =
  incompatible device is not entry 0x6F), so codes are never mapped by table position.
- Fixture re-captured on 617.42; the 610.88 captures are kept under `.local/fixtures/drv-610.88/` as
  the "different driver" oracle for `gpu.replay-check`.
- Shader code (`gpu.shader`, G2.6): on the static document every `GetNodes` call fails with
  `0x8ABC0024` and `IPixShader` entry point/target are empty. After `StartAnalysis` (a replay) the
  fixture's VS/PS/CS report `VSMain`/`vs_5_1`, `PSMain`/`ps_5_1`, `CSMain`/`cs_5_1`, and
  `SOURCE_CODE` returns one node (the HLSL file path) whose text equals `fixture.hlsl` (911 chars);
  `IL` and `ISA` raise `E_NOTIMPL` (0x80004001) for these FXC sm5.1 (DXBC) shaders. `GetHash`
  returns an empty array and `GetSize` 0 on both paths. DLSSRR-OFF draw 347 (replayed, 38 s): entry
  point/target empty, `SOURCE_CODE` fails with `0x8ABC0031` (inferred: no embedded source/PDB in the
  shipped shaders), `IL`/`ISA` `E_NOTIMPL`. `StartAnalysis` without
  `PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES` returns `0x8ABC006F` for a capture from another
  driver (fixture taken on 32.0.16.1088) or another GPU (game: RTX 5070 Ti, both on 32.0.16.1742);
  `gpu.shader` maps it to `replay.incompatible_device` and accepts `--ignore-incompatibilities true`.
- Resource contents: `GetTextureBytesFromResource(resource, &event, {BeforeEvent, SubresourceIndex,
  SampleIndex}, IID_IPixTextureSubresource)` returns the subresource bytes with its placed footprint
  (row pitch, rows); `GetBufferBytesFromResource` returns an `IPixBlob`. Fixture: RT after the clear
  is uniformly (25,51,76,255); after the draw the triangle shows checker × tint (255,127,64,255) on
  the clear colour; the checker texture and the compute UAV (i × 2) match. Each read starts its own
  analysis (~0.7–1.7 s on the fixture).
- Shader code needs a running analysis: on the static document `GetNodes` fails (0x8ABC0024) and
  entry point/target are empty; with analysis the fixture's VS/PS/CS report `VSMain`/`vs_5_1` etc.
  and the SOURCE node is fixture.hlsl verbatim. IL/ISA return E_NOTIMPL for these DXBC (sm5.1)
  shaders; the game draw returns 0x8ABC0031 for source (probably no embedded source/PDB; unconfirmed).

## L2 on PIX 2610.28 (2026-11-19, `tools/probes/pix-l2-probe`)

Feasibility probe: host PIX headless in an external net10.0-windows process, open a GPU capture
through PIX's own document path, start analysis and issue a GUI-only engine request.

- **Bootstrap needs no `Microsoft.PIX.Automation`.** Same as 2505.30 minus Automation:
  `PIX.PixAppMode = AppMode.Headless`, `new PIXApp()`, `CommandLineArgs = ["HeadlessApi"]`,
  `PixOptions.Instance.DebugEnginePrompt = false`, `Run()` on a dedicated STA thread (~1.2 s).
  PIX assemblies are referenced from the install directory at compile time only.
- The 2505.30 LayoutManager hazard is still present: one `Microsoft.PIX.Docking.LayoutManager`
  handler on `DocumentManager.ActiveDocumentChanged`; removing it lets documents open headless.
- **Open:** `PixMainWindow.OpenDocument(path, isUntitled: false, completion)` (the GUI's own path:
  `CaptureDocumentIdentity.TryCreateCaptureDocumentIdentity` → factory `CreateDocument` →
  `Initialize` → factory open request). If identity creation fails it shows an error and never
  calls the completion, so a host must preflight and bound the wait. With `isUntitled: false`
  the run-local copy survived close (the 2505.30 delete-on-close came from Automation's untitled
  path); the copy rule stays.
- **Analysis:** `GpuBaseDocument.StartAnalysis(permitTimingCollection: false, ignoreIncompatibilities: true)`;
  fixture 1.2 s, DLSSRR-OFF 10.8 s (RTX 5070 Ti capture on an RTX 5080).
- **Requests:** PIX's request classes are mostly private nested types, but they are thin:
  `EngineRequest<GpuBaseDocument>` + `RequestOpcode` + a `BlobBuilder` blob, enqueued on
  `doc.RequestProcessor` from the dispatcher; the response is `ResponseBlob` parsed with
  `BlobParser` into `Microsoft.PIX.Engine.TypeDefs` structs. The engine opcode table also holds
  `PIX_OP_API_GPU_CAPTURE_*`: the official PIX API and the GUI talk to the same engine.
- **Resource identity:** engine requests take the engine resource id, not the API object id.
  `PIX_OP_PREFETCH_ALL_RESOURCES` returns `PixGpuResourceDesc[]` with `Id` (engine) and `ApiRef`
  (API object id). One ApiRef can have several engine ids (fixture: 6 -> 1 and 12; game 5214 -> 3
  ids) with identical descriptions and identical pixel history.
- **Pixel history (G3.7)** via `PIX_OP_GET_PIXEL_HISTORY` (`PixOpGetPixelHistory`: engine id, x, y,
  z, mip, slice, sample) -> `PixelHistoryHeader` + `PixelModificationRecord[]` (mod type, Global
  ID, before/after raw value, stage, kill reason):
  - fixture `FixtureOffscreenRT` (128,128): RECREATION -> CLEAR GID 4 (25,51,76,255) -> DRAW GID 6
    (255,127,64,255); (5,5): RECREATION -> CLEAR only. Equals the fixture oracle.
  - DLSSRR-OFF `CloudShadow` (5214) (251,5): RECREATION -> DRAW GID 347, before
    `000C05F1005D0540`, after `000C05ED005C053C`, byte-identical to the official API's
    `GetTextureBytesFromResource` before/after draw 347; (128,128), which draw 347 leaves
    unchanged (2,763 texels change), has RECREATION only. Each request ~1.5 s on the game.
- Every run (2 fixture, 2 game) shut down cleanly: no `WinPix*` process left, game end to end
  ~43 s including a 3.3 GB copy.
- **Productised as `src/PixL2Host` + `gpu.pixel-history`.** One request per bounded process,
  request/response files (schema `pix-l2-host/0.1`), `--expect-build` checked against the build
  tag of `Microsoft.PIX.UI.dll`, `Microsoft.PIX.Core.dll` and `WinPixEngineHost.exe`
  (`Microsoft.PIX.Engine.Typedefs.dll` has no version resource and is recorded by SHA-256).
  The host needs culture data: with `InvariantGlobalization` PIX's `EventColor` type initializer
  throws at startup. Fixture end to end 3.6 s in the host, game ~51 s through pix-cli.
- Every pixtool chain that opens a capture now takes the same machine-wide analysis lock as the
  two hosts: with only the hosts gated, a pixtool replay in a parallel test still overlapped a
  PIX API analysis and the counter catalog came back as 3,235.
- **Batch A (L2), 2610.28.** All through PIX's own request objects or opcodes on the same host:
  - `PIX_OP_GET_SHADER_REFS` (no blob) → int count, per shader ulong id + `PixPipelineStage` +
    int n + `Microsoft.PIX.GpuId[n]` (`GpuId` is a 4-byte enum in Microsoft.PIX.Core, not in the
    typedefs assembly). Engine shader ids equal the PIX API's `IPixShader` ids.
  - `PIX_OP_GET_PSO_USAGE_HISTORY` is what 2610.28's "Pipeline State History" panel shows: PSO
    usage, not per-value state history. Ids that are not PSOs (root signature 11, 999) return empty.
  - `TitleWarningsGetRequest` is public; groups static/dynamic/sdk-layers/gpu-validation/
    warnings-analysis/driver-reported. GPU validation is cancelled by PIX (the GUI restarts the
    analysis for it), driver-reported is E_NOTIMPL on the NVIDIA plugin. SDK layers on DLSSRR-OFF
    took ~30 s and returned 4 debug-layer messages with per-instance text.
  - **After the SDK-layer request on the game capture, PIX's document close and app shutdown never
    finished.** The host now writes its response and exits; process exit releases the analysis
    lock (abandoned waits count as acquired) and the job object reaps PIX. Per-call cost dropped
    from 167 s (bounded teardown) to the request itself; fixture calls take 2.4–3.7 s.
  - Mesh: `VSInputMeshInfoRequest`'s blob (Global ID only) answers E_UNEXPECTED; `MeshRequest`'s
    form (Global ID + position semantic + index) works. `PIX_OP_VIEW_BUFFER` without page-table
    info returns the buffer bytes as the whole blob. `ShaderOutputRequest` works for VS; PS
    answers E_UNEXPECTED.


## pixtool G0.4–G0.7 (2026-11-19)

PIX 2610.28 (`WinPIX_release_2610.28001`), d3d12 fixture (`fixture-gpu.wpix`, 329,090 bytes,
SHA-256 `d4a4bc9d…`), RTX 5080, driver 32.0.16.1742. Every run left no `WinPixEngineHost` behind.
The game capture was not used for these rows.

- **`run-debug-layer` (G0.4, `gpu.debug-layer`).** pixtool's help says it "doesn't generate any
  output, although it does validate that playback succeeds". It sends `PIX_OP_GET_TITLE_WARNINGS`
  and exits 0 (~2 s). It prints no messages to stdout or the log. The log records one entry,
  `Replay: device has been removed. (0x-7785fff9 …)`: pixtool prints HRESULTs as signed hex, and
  this one is 0x887A0007 (DXGI_ERROR_DEVICE_RESET). Commands chained after it (`save-event-list`,
  `save-screenshot`) still succeed. The plain replay of the same capture logs no device removal.
  The atom reports pixtool's verdict (`passed`), `deviceRemovedLogged: true` and the entry as
  written. It does not explain the entry; that is the Skill's job. The PIX API route is closed:
  `StartAnalysis` with `PIX_ANALYSIS_ENABLE_DEBUG_LAYER` throws `NotImplementedException`.
  `WinPixEngineHost.exe` contains the D3D12 message ID strings, so the messages exist in the
  engine. Reading them is G1.5, which pixtool does not cover.
- **`recapture-region` (G0.5, `gpu.recapture`).** `--start=2 --end=8` (inclusive) wrote a
  266,745-byte GFXA/GFXB/GFXC capture in 0.7 s of engine time. Repeated runs give the same size
  but a different SHA-256. The log shows `Beginning recapture` / `Forcing device removal` /
  `Completed recapture`. PIX removes the device on purpose here (0x887A0005, twice).
  - The new capture has 72 events and 11 Global IDs, renumbered from 1. Its GPU work items are
    Dispatch, ResourceBarrier, ClearRTV, ClearDSV, DrawInstanced, ResourceBarrier,
    CopyResource, plus four Signals PIX adds. The `ComputePass` begin marker is gone (only its
    `EndEvent` is kept), and `PresentCopy` stays open to the end.
  - An unknown Global ID (`--end=99`) fails with `recapture-region failed for an unknown reason
    (error code: 0x8abc0023)` and exit code 99999. pix-cli resolves the range against
    `save-event-list` in the same chain, so it reports `event.not_found` with `maxGlobalId: 11`.
  - pixtool writes to a partial file next to `--out`, and pix-cli moves it into place only after
    the result is confirmed to be a GPU capture.
- **`export-to-cpp` (G0.6, `gpu.export-cpp`).** It opens the capture without starting an
  analysis (~0.4 s). Output: 44 files, 557,907 bytes, a `PixCapturePlayer` CMake project
  (`CMakeLists.txt`, `Main.cpp`, `CommandLists_000.cpp`, d3dx12 headers, `resources.bin`). It
  contains no absolute paths, so the staging directory can be moved to `--out`. pix-cli never
  passes `--use-winpixeventruntime` / `--use-agilitySdk`, because they accept third-party licenses.
  The project was not compiled.
- **`perform-single-playback --time-cpu` (G0.7, `gpu.replay-cpu-timing`).**
  - **Where the CSV goes.** pixtool's help says the CSV lands in "the Current Working Directory".
    That is the working directory of the playback engine, not pixtool's. Reading the engine
    process memory (its PEB) shows that `WinPixEngineHost.exe GpuPlayback com:…` starts in the
    PIX install directory (`C:\Program Files\Microsoft PIX\2610.28\`). Standard users can only
    read that directory (`BUILTIN\Users:(RX)`). So without elevation no CSV is written anywhere,
    pixtool exits 0, and the log shows only `Finished handling PIX_OP_PERFORM_SINGLE_PLAYBACK in
    0ms`. pix-cli reports this as `replay.cpu_timing_not_written`.
  - **Workaround.** With a user-writable copy of the same install, passed as `--pix-dir` (it is
    admitted because it is the same exact build), the engine starts in that copy and writes
    `<capture stem>_<yyyy-MM-dd_HH-mm-ss>_MethodTimes.csv`. pix-cli moves the file into the run
    directory.
  - **CSV format.** `MethodID,Time 0..Time N-1,Min,Max,Mean,Median`, one row per D3D12 method ID.
    The fixture has 27 rows, from `ID3D12GraphicsCommandList_Close` to
    `RecreateD3D12Resources`, including `ID3D12SharingContract_Present`. Values are in ms
    (`--measure-cycles` gives cycles: Close 39,431 vs 0.0105 ms).
  - **Options.** `--loop --loop-count=3` adds `Time 0..2`. `--time-cpu="true"` is rejected
    (`Unexpected option`).

## Capture cache and fixture incident (2026-11-19)

- **Capture cache.** Each GPU atom used to hash the caller's file, copy it and hash the copy (three
  full passes; ~8 s on 3.3 GB before any PIX work). Now the SHA-256 is cached per (path, length,
  last-write time) and the copy lives once per capture hash under `<workspace>/cache/captures/`,
  sealed with its (length, timestamp) after verification, leased exclusively per run (mutex per
  cache entry) and re-checked after the run; a copy PIX changed is discarded. Provenance shows
  `capture.sha256Source` and `captureCopy.origin/afterRun`. PIX API static opens and L2 runs left
  the copy unchanged in every observed run.
- **PIX holds the capture briefly after the L2 host exits** (fast exit, no PIX teardown): the next
  PIX API open reported `NO_FILE` until PIX's replay process released it, ~600 ms later. L2 atoms
  now resolve events through the PIX API before the L2 request, and wait (bounded, 30 s) until the
  copy opens without a writer afterwards (`l2Host.captureReleaseWaitMs`).
- **Fixture loss.** Removing a parallel agent's worktree with `git worktree remove --force`
  followed junctions the agent had created into the main checkout and deleted `.local/fixtures`.
  Restored: `fixture-gpu.wpix` and `game-2610/DLSSRR-OFF.wpix` from byte-identical copies
  (SHA-256 `d4a4bc9d…`, `d6ee521d…`); the original game captures from `files/dlssrr-pix.7z`;
  `game-2610/DLSSRR-ON.wpix` re-migrated (migration is not byte-deterministic: new SHA-256
  `d6bd42df…`, still 20,896 events); `fixture-timing.wpix` re-captured (10,526,720 bytes).
  **Lost:** the 2505.30 fixture captures (`pix-2505.30/`, the legacy-migration oracle; 2505.30 is
  no longer installed, so they cannot be re-made), `drv-610.88/`, and the agent's writable PIX
  copy for G0.7. Tests that need them skip by returning early (they count as passed). Prevention:
  `PIX_CLI_FIXTURES` lets worktrees use the main fixtures by absolute path; agents must not link
  `.local`, and junctions are removed before any worktree removal.

## Acquisition X1/X2/X4 (2026-11-19)

- pixtool has no process list; the PIX API connection document does (`OpenConnectionDocument`
  with a local `PIX_CONNECTION_DESC`, an `IPixConnectionNotifications` sink, `Connect`,
  `GetRunningProcesses` → `IPixProcessInfo` incl. `GetUnsupportedReason`). The same document also
  offers `LaunchProcess`, `AttachToProcess`, `TakeGpuCapture`, `Start/StopTimingCapture`,
  `GetMetrics` and device counter collection (System Monitor, O1).
- pixtool's per-command options are not in `--help`; its binary lists `launch --command-line=
  --working-directory= --setenv= --timing`, `take-capture --frames= --open`. Launch + 1-frame
  capture of the fixture: ~3 s; two captures + `save-all-captures`: PIX names them
  `yyyy_MM_dd__HH_mm_s.wpix`, `….1.wpix`.
- System Monitor (O1): `GetMetrics` returns machine strings (PIX version, OS, CPU, memory, machine
  name, developer mode) and per-GPU strings (GPU, driver, dedicated/shared memory, max feature
  level and shader model, ...). `GetCounterDescriptions`: 244 counters in 36 groups here (present
  data, GPU memory per adapter, GPU utilization, process memory, power, CPU frequency/C-states).
  `StartCounterCollection` fails with **0x8ABC0076**, exactly like `CollectTiming`: a second,
  independent path with the same code, consistent with the missing performance-logging permission.
  `PIX_GET_COUNTER_DATA_DESC` is a placeholder (`UINT foo`) and the C# API ships no result type for
  `GetCounterData`.


## Batch G (2026-11-19): performance inside a GPU capture

Atoms: `gpu.timing` (G5.1), `gpu.counter-values` (G0.1 counter columns), `gpu.occupancy` (G5.2),
`gpu.high-frequency-counters` (G5.3), `gpu.drpix` (G5.4). All official PIX API, one analysis session
per call under the `pix-cli-pix-analysis` lock. Fixture, RTX 5080, driver 617.42, PIX 2610.28.

- **0x8ABC0076 is proven to be PIX's "missing performance-logging permission".** PIX 2610.28's own
  error enum (`Microsoft.PIX.Engine.TypeDefs.PixErrorCode`, read in `.local/decomp`) gives
  `E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS = -1967390602` = 0x8ABC0076. The same enum names every
  other code seen here consistently with its observed meaning (0x8ABC000F old format can migrate,
  0x8ABC0024 analysis not running, 0x8ABC0031 PDB not loaded, 0x8ABC006F incompatible device,
  0x8ABC0009 GPU plugins not supported). At run time Dr. PIX returns the text itself as an experiment
  message: "E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS (0x8abc0076: The required user permissions to
  collect performance data are missing. ... Choose 'Run as Administrator' when running PIX, or add the
  user to the local Performance Log Users group and then reboot ...) - Failed to start ETW collection".
  pixtool `save-high-frequency-counters` prints the same name. Read-only token check: the process token
  has no enabled Performance Log Users (S-1-5-32-559) and Administrators is deny-only (not elevated).
  Not proven: that granting the group makes collection work (no system setting was changed).
  pix-cli maps it to `pix.counter_permission_missing` with `details.permissionEvidence`
  (HRESULT, PIX name, mapping source, token facts).
- **Gated (0x8ABC0076):** `CollectTiming` (with or without additional data sources),
  `IPixGpuCaptureOccupancy::CollectOccupancy`, `IPixGpuCaptureHighFrequencyCounters::CollectCounterData`
  (curated and user-defined sets), System Monitor `StartCounterCollection`, and the Dr. PIX experiments
  that time the frame (1x1 Viewport, ForceEarlyZ, ExecuteIndirect Minimal Command Count; per-experiment
  status, `RunExperiments` itself succeeds). Each fails within ~1-2 s of analysis start.
- **Not gated:** `IPixGpuCaptureCounters::CollectCounters` (the old note "counter columns need the
  permission" was wrong for this path and for pixtool `save-event-list --counters`). D3D pipeline
  statistics and NVIDIA counters both return values. `gpu.counter-values` equals pixtool's counter
  columns on all 34 fixture rows x 6 counters (PS/VS Invocations, IA Vertices/Primitives, CS
  Invocations, CTAs Completed): PS Invocations 8,192 (= the 128x128/2 triangle) and IA Vertices 3 at the
  draw, CS Invocations 64 at the dispatch. DLSSRR-OFF: all 3,109 Global IDs have values (collect 28 s,
  78 s end to end incl. 16 s lock wait and 12 s analysis start). Values are raw UINT64; `GetDataType` is 7.
- **Occupancy catalog** (no permission): 1 type "Wave Occupancy" (wave distribution percent of peak,
  max 100 slots); stages 7 VTG, 4 PS, 9 Async CS, 8 Sync CS; `IsSupportedInTimingPass` FALSE.
- **High-frequency counter catalog** (no permission): 140 counters, all provider
  `HighFrequencyCounters-5d71decb-…` with Nsight Perf SDK metric names as algorithm description, 89 with
  a maximum (100 for the % counters); 26 groups; 16 curated sets ("NVIDIA: Unit Throughputs", "Wave
  Distribution", ...), none timing-pass capable, combiner overlaid or stacked. Set and group members are
  listed under display names that differ from the catalog's ("NVIDIA: VRAM(%)" vs "VRAM Throughput(%)"),
  but their ids are catalog ids (194/194 member references resolve), so pix-cli reports both.
- **Plugin dependency:** occupancy and high-frequency catalogs come from the GPU plugin. With
  `PIX_ANALYSIS_FLAG_DISABLE_GPU_PLUGINS` on the RTX 5080, or on the AMD Radeon iGPU adapter, the first
  catalog call fails with 0x8ABC0009 `E_PIX_GPU_PLUGINS_NOT_SUPPORTED` → `feature.unsupported_by_adapter`.
  Dr. PIX still lists its 9 experiments there.
- **Dr. PIX:** 9 experiments, all `PIX_EXPERIMENT_SOURCE_PIX` (1x1 Viewport, ForceEarlyZ, ExecuteIndirect
  Minimal Command Count, NonUniformResourceIndex, DebugBreak, Quad Histogram, Vertex/Primitive
  Efficiency, Tight Resource Alignment, Bandwidth); no GPU-plugin experiments on RTX 5080, the AMD iGPU or
  DLSSRR-OFF. `RunExperiments(params, callback, progress, null)` returns a collection of
  `IPixGpuCaptureExperimentResult` (the callback fires too); the range is two PIX-created
  `PIX_EVENT_INFO`s (first/last event of one queue; the whole queue = index 0..n-1). Metrics are rows
  (group, name, value label, `PIX_VALUE`, depth): numeric values carry a format specifier (uint64 =
  0x00030040), many cells are strings ("96.97%"), result links are HTML (`pixnavlink:///4/<GID>`).
  Fixture: Quad Histogram 2,112 quads (64 x 1, 0 x 2, 64 x 3, 1,984 x 4 pixels = 8,192 pixels);
  Vertex/Primitive Efficiency 1 primitive, 1 draw, 0 culled; NonUniformResourceIndex lists GIDs 2 and 6
  ("Shader Model 6.0+ required": DXBC shaders); Tight Resource Alignment "No placed resources found:
  experiment skipped"; Bandwidth returns 0 for every utilization (unexplained; not an oracle).
  Range = the dispatch only: 0 quads, 0 primitives. DebugBreak is never run by the tests.
- Not done: G5.1 "overlap across queues" (one queue per call; the fixture has one GPU queue) and the
  pixtool `save-high-frequency-counters` wrapper (also gated; the API path covers catalog + selection).
