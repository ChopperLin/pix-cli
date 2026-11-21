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

## Batch D (2026-11-19): shader debugging, exceptions, stats

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080, driver 32.0.16.1742. Fixture `fixture-gpu.wpix`
(329,090 bytes), fault variant `fixture-fault.wpix` (329,090 bytes, SHA-256 `2ee60bcf…`, see
`fixtures/d3d12-fixture/README.md`), and one DLSSRR-OFF run. Probes: `tools/probes/pixapi-x-probe`
(experimental PIX API) and the L2 host. Every run held `Global\pix-cli-pix-analysis`.

- **Experimental PIX API (API-x).** `PixApiCsExt.experimental.dll` repeats every type of
  `PixApiCsExt.dll` under the same names, so one project cannot reference both without aliases. The
  probe references only the experimental one. `GetAnalysisExperimental` (IID `8F35278F-…`) →
  `GenerateShaderDebuggingTrace(event, stage, PIX_SHADER_PARAMS)` takes 34–123 ms on the fixture.
  - It returns one wave. The wave reports capabilities NONE, coordinates "CS invocation 0" (for
    every thread), status STOPPED, exceptions NONE and IP 0. Its lane 0 is ACTIVE with the requested
    params. The shader is id 7, `CSMain`, `cs_5_1`.
  - The IL nodes are one node named "DXBC" (FXC disassembly, byte offsets per instruction).
  - Wave and lane `GetVariables`, `GetInstructionPointerLocation`, `GetOffendingCodeLocations` and
    the SOURCE and ISA nodes all raise E_NOTIMPL (0x80004001) for these DXBC shaders.
  - In the fault variant the NaN and Inf threads also report exceptions NONE.
  - The DLSSRR-OFF draw-347 pixel shader is DXBC too (container chunk `SHEX`), so the API-x path is
    untested on DXIL.
- **L2 capture debugger.** The GUI's `GpuTraceDebugEngineAdapter.StartSession` always sends
  `GenerateShaderDxbcTraceRequest` (`PIX_OP_GET_DXBC_SHADER_TRACE`).
  - Request blob: three qwords, `GpuId<<32 | PixPipelineStageType`, `a<<32 | b`, `c<<32`. For VS,
    a/b are the vertex and instance id. For PS, a/b are x/y and c is the primitive id. For CS, a/b/c
    are the dispatch thread id.
  - Response: three length-prefixed byte arrays: trace, DXBC container, PDB. Sizes: fixture CS
    164 / 14,708 / 13,824 bytes; game PS 181,812 / 13,464 / 0.
  - The trace becomes the engine's current debug session, which `PIX_OP_GET_SHADER_DEBUG_*` reads and
    moves. Blob layouts are those of `ShaderDebugEngineAdapter`.
  - Positions name the next instruction. `INSTRUCTION_OFFSET` is the byte offset printed in the DXBC
    disassembly (0xFC = 252). `SOURCE_LINE` is 1-based, and 0 when there is no PDB.
  - `VARIABLES` (autos, "hex") returns one lane: a pre-order tree of name/type/location/child count,
    then per-lane value text and a NaN/Inf flag. Components never written read `<unavailable>`.
  - PIX's NaN/Inf flag reinterprets integer registers as floats, so `0xfffffffe` and `0xffffffff`
    masks are flagged.
  - `CAN_STEP` returns (forward, back). `STEP` (0 = IL, StepIn) advances one instruction. Stepping
    ends at the last instruction (`ret`); PIX never steps past it.
  - Fixture CS thread 5: `imul` writes r0.x = 0xa, then `store_structured`, then end. That is two
    steps; `GET_SHADER_TRACE_STATS`' `NumTraceSteps` read 3, and the struct's shader type read 0.
  - PS (128,128): r0 = (1,1,1,1) sampled, o0 = (1, 0.5, 0.25, 1), uv = 0.50390625. HLSL autos show
    `<PSMain return value>` and `input.uv`.
  - VS vertex 1: o0 = (0, 0.5, 0.5, 1), o1 = (0.5, 0).
  - The trace's invocation count is 1, and its invocation table has one row (Invocation, Stage).
  - An uncovered pixel (5,5) or thread 100 of a 64-thread dispatch gets
    `E_PIX_SHADER_DEBUG_NO_INVOCATION_RECORDS` (0x8ABC0048), with no error text.
  - `PIX_OP_GET_SHADER_DISASSEMBLY` (GPU ISA) answers E_NOT_SUPPORTED on this plugin.
    `MAP_INSTRUCTION_OFFSET_TO_IL_DISASM_LINE` returns -1.
  - DLSSRR-OFF draw 347 PS (251,5), with no PDB:
    - Costs: open 4.7 s, analysis 13 s, trace 5.5 s, then 3,165 steps in 52.8 s (≈17 ms per step,
      including the per-step variables). 105 s end to end, including the 3.3 GB copy.
    - Output: o0 = (0x3ca77f70, 0x3ab8b26f, 0x3cbdaa7f, 0x393b4493) = UNORM16 (1340, 92, 1517, 12).
      That is the pixel history's after-value `000C05ED005C053C` for that texel.
    - Without a PDB, HLSL autos are empty and `CALLSTACK` fails (E_FAIL). pix-cli reports
      `missing_pdb` instead.
- **Exceptions (G4.4).** `ShaderExceptionLogRequest` and `HaltOnExceptionsRequest` are not in
  2610.28's UI or Core. The opcodes `PIX_OP_GET_SHADER_EXCEPTION_LOG` (1189) and
  `PIX_OP_DEVICE_HALT_ON_EXCEPTIONS` (1192) remain in the enum.
  - 1189 with no blob answers E_NOT_SUPPORTED (0x80070032). 1192 was not sent, because it changes
    device behaviour.
  - What the GUI offers is the debugger's Run to NaN/Inf: `GET_SHADER_DEBUG_GO` (forward=1,
    toNanInf=1) after `RESET`. If `CAN_STEP` still allows forward, PIX stopped; one StepBackIn (3)
    gives the producing instruction.
  - Fault variant: thread 7 stops at 0x140 after `sqrt` (offset 300, line 52) with r0.y = 0x7FFFFFFF.
    Thread 9 stops after `div` (offset 420, line 56) with r0.x = 0x7F800000. The GPU's
    `FixtureComputeOut` holds exactly these values at [7] and [9] (`gpu.resource`).
  - The other 62 threads run to the end. All 64 invocations took 3.5 s in one session.
  - A first variant (`div r0.x, r0.x, r0.x` with r0.x = 0) gave 0x3F800000 (1.0) on both the GPU and
    PIX's emulation. Run to NaN/Inf still stopped right after that `div`.
- **Stats (G4.5).**
  - **Pipeline statistics.** The "D3D: Pipeline Statistics" group (id 4 in that session) has 11
    counters: CS/DS/GS/HS/PS/VS Invocations, Clipper Primitives In/Out, GS Primitives, IA Primitives,
    IA Vertices. `CollectCounters` over them takes 14–24 ms and works without the
    performance-logging permission.
  - **Values.** Draw GID 6: VS 3, IA vertices 3, IA primitives 1, clipper 1/1, PS 8,192. The render
    target after the draw has 8,192 non-clear pixels (4,096 orange, 4,096 navy). Dispatch GID 2:
    CS 64.
  - **Vendor counters.** The six "NVIDIA: Shader: Instruction Execution (by Shader Type)" counters
    all read 0 at the draw. That is not interpretable, so it is not shipped.
  - **Live profiling.** `IPixShaderProfilingLive::IsSupported` returns false with "The GPU plugin
    for the analysis adapter does not support live shader profiling".
- **Cost.** L2 shader calls on the fixture do 3.4–3.7 s of host work: headless start 1.2 s, open
  0.5–0.9 s, analysis 1.2–1.7 s, then the requests in milliseconds. Some runs took a further
  ~12 s between the response and process exit, as did `gpu.mesh` in the same period; this was not
  investigated.

## Batch C (2026-11-19)

G1.3 full object inventory, G2.4 descriptor heaps, G3.8 heaps/memory, G5.5 LOD stats. PIX 2610.28
(`WinPIX_release_2610.28001`), RTX 5080, driver 32.0.16.1742. Fixtures: `fixture-gpu.wpix`, a new
`fixtures/d3d12-heap-fixture` capture (`heap-fixture-gpu.wpix`, 327,821 bytes, SHA-256 `792e4d3b…`,
left in `.local/ws-agentC/fixtures/`; copy it into `.local/fixtures/` to enable its test), and
DLSSRR-OFF. Every run left no `WinPix*` process behind.

- **L2 without a replay.** `Session.Open(..., startAnalysis: false)` opens the document and waits
  for `CaptureDocument.IsOpenRequestComplete` (nothing else waits for the engine's open request
  when no analysis starts). PIX's API-object and descriptor-heap requests answer without an
  analysis (their GUI classes set `RequiresAnalysisRunning = false`). The analysis lock is still
  taken. Session: fixture ~1.9 s, DLSSRR-OFF ~5.5–7 s (open 4.3–5.8 s).
- **dxdiag under a no-analysis host.** PIX starts `dxdiag.exe` (and a `WinPixEngineHost.exe`) as
  descendants of the host. Without an analysis, dxdiag outlives the host by ~15 s and holds the
  inherited stdio pipes, so the CLI's bounded runner waited: a 2.8 s host run took 16–21 s end to
  end. The host now ends its own `dxdiag.exe` / `WinPixEngineHost.exe` descendants (started after
  it) right after writing the response, only for no-analysis sessions: 2.8 s end to end. Sessions
  with an analysis did not show the delay and are unchanged.
- **`PIX_OP_GET_API_OBJECTS`** (public `GetApiObjsRequest`): `uint count`, per object
  `ApiObjType` (int), UTF-16 name, `ApiObjInfo` {ulong id, ulong address, uint size; 24 bytes with
  Pack 8}, and for resources `ApiObjInfoResource` {width, height, depthOrArraySize, mipLevels} +
  UTF-16 dimension ("Buffer", "Image (2D)"). The blob is consumed exactly: fixture 1,248 bytes / 17
  objects, DLSSRR-OFF 11,951,866 bytes / 92,675 objects (request 186 ms). Address and size are 0 for
  every object on both captures (passed through raw). Fixture: the RTV and DSV descriptor heaps,
  `FixtureBackBuffer0` and the released `FixtureCheckerUpload` are absent; the two command lists
  (4, 17) have no name although main.cpp names one. DLSSRR-OFF by type: RESOURCE 91,156,
  DXR_STATE_OBJECT 334, ROOT_SIGNATURE 322, GFX_PIPELINE_STATE 305, HEAP 250,
  COMPUTE_PIPELINE_STATE 170, COMMAND_ALLOCATOR 52, COMMAND_LIST 52, DESCRIPTOR_HEAP 15, FENCE 10,
  COMMAND_QUEUE 3 (1 "Graphics CommandQueue", 5 "Copy Queue", 92000 "Compute Queue 1"),
  COMMAND_SIGNATURE 3, DEVICE 1, QUERY_HEAP 1, SHARED_OBJECT 1. Its resources and heaps equal the PIX
  API's `GetD3D12ApiObjects` (91,406) by id, type and name.
- **`PIX_OP_GET_API_OBJECT`** (blob: ulong object id): a data-element grid (`int count`, per row
  uint level, ASCII name, typed value, `PixNavLink`), one chunk. Values arrive as display strings
  (e.g. `Type = DIRECT`, `MaxLOD = FLT_MAX`); links point to API objects (`obj#11`) or engine
  resources (`res#5` = shader). Fixture PSO 10: 165 rows / 10,320 bytes; root signature 60 rows;
  queue 5 rows. `PixDataElementRequest` grids arrive as partial responses plus a final one; the host
  collects every chunk and requires each to be consumed exactly. `ELEMENT_TYPE_NULLABLE_UINT64`
  (not handled by PIX's own `BlobParser.ParseElement`) fails closed; it was not observed.
- **Descriptor heaps.** `PIX_OP_GET_AVAILABLE_DESCRIPTOR_HEAPS` (no blob): `uint count`, per heap
  UTF-16 label (`obj#13 (FixtureSrvUavHeap)`), ulong id, uint descriptor count, which is 0xFFFFFFFF
  for every heap on both captures. Only shader-visible heaps are listed (fixture: 13 only).
  `PIX_OP_GET_DESCRIPTOR_HEAP_CONTENT` with `PixOpHeapContent` {uint GlobalId, ulong ApiObjectId}
  (16 bytes): a grid with UTF-16 names, one chunk per heap even at 5,784,155 rows; one level-0 row
  per descriptor named `<index> - <kind>` (SRV, UAV, CBV, Sampler, Acceleration Structure,
  Uninitialized), value = engine resource (`res#N`), followed by its fields (Format, ViewDimension,
  Desc…, `pResource` linking the API object). Rows are numbered 0..n-1 in order. DLSSRR-OFF at draw
  347: 15 heaps, 12.7 M rows in all, content of all 15 in 32 s (8.6–14.8 s per 950,272-descriptor
  heap); row counts equal the sizes the app put in the names (`CreateUNIHeap_0_950272`).
- **PIX API side of G2.4.** `IPixD3D12DescriptorHeap` is in the headers but not projected by
  PixApiCsExt; pix-api-host declares it with the header's GUID. It is never reached:
  `GetDescriptorHeap` answers 0x80070490 for every binding (fixture draw and dispatch), both on the
  static document and with a running analysis. `GetDescriptorHeapIndex` is set for descriptor-table
  bindings (fixture SRV 0, UAV 1; DLSSRR-OFF draw 347 SRVs 2344–2346 …). `gpu.descriptor-heaps`
  compares each such binding's resource with the heap's descriptor at that index: fixture 1/1 at
  GID 6 and GID 2; DLSSRR-OFF draw 347 heap 41652 5/5, heap 91740 0/5 (samplers are not compared).
- **Heaps and memory (G3.8), PIX API static.** DLSSRR-OFF: 250 heaps (most 32 MiB DEFAULT,
  alignment 65,536), 89,795 placed resources, identical from the heap side (`GetPlacedResource`)
  and the resource side (`GetHeapId`/`GetHeapOffset`), 1,361 committed (DEFAULT 1,342, UPLOAD 16,
  READBACK 3), 0 reserved; request 2.1 s (open 1.7 s). Placement is tight: 87,127 placed offsets are
  not 64 KiB-aligned (heap 1679 `D3D12MABufferSuballocationPool`: 2,904 buffers packed at 128–256 B
  granularity); no buffer extends past its heap. No two resources share an offset and no certain
  byte ranges overlap. Every heap has exactly one tile map event (INITIAL_MAPPINGS at
  `RecreateD3D12Resources`, index 1506) with 512 tiles and none mapped.
  Heap fixture: both directions agree; same-offset group {AliasA, AliasB}; proven overlaps A–B and
  B–C of 65,536 bytes; D none. Reserved texture: 4 tiles, 128×128 shape, 1 standard mip, no packed
  mips; events INITIAL_MAPPINGS (3 tiles mapped: the app maps (0,1) every frame, so the captured
  frame starts with it) and UPDATE at `UpdateTileMappings` (index 1, GID 2): region start (0,1), 1
  tile, heap range start offset 2. Snapshot tiles name the other side of the mapping (heap side:
  resource 5 with its coordinate; resource side: heap 4); `IPixTileMappingsMappedTile::GetHeapOffset`
  reads 0, 1, 2 for heap tiles 0, 1, 2 (tile units, observed).
- **Aliasing** is reported only where exact facts prove it: same heap offset, or intersecting byte
  ranges where a buffer certainly occupies [offset, offset + Width) and a texture only its first
  byte. The PIX API has no allocation size, so overlaps of texture tails are not detected.
- **Residency:** the PIX API GPU-capture document exposes no MakeResident/Evict state, and no L2
  GPU-capture request for it exists in 2610.28 (`GpuMemoryResourceBindingsRequest` is gone); the
  residency lanes in the UI belong to timing captures.
- **G5.5 LOD stats: unavailable on 2610.28.** No `LodStatsRequest` or LOD view type in
  Microsoft.PIX.UI / Core / Engine.Typedefs; no LOD opcode in `PixOpcode` (1000–1193, 3000–3148,
  3300); no "LodStats" / "LOD stats" / "LodUsage" string (ASCII or UTF-16) in any DLL/EXE of the
  install; no LOD string in the UI's string literals or XAML. The only trace is
  `Microsoft.PIX.Engine.TypeDefs.PixApiResourceDesc` (ResourceId, SizeBytes, …, ClampedCount,
  MinLODCount, MinLOD), which no request in the UI references.

## Batch E (2026-11-19): timing-capture track (T1.4–T1.7, T2.1–T2.3, X3)

**Shipped timing surface on 2610.28.** `IPixTimingCaptureDocument` has only `ResolveSymbols`,
`Save`, `SaveAs`, `GetPixStoragePath`, `GetCapturePath`, `Close`: every fact is read through the
timing SQLite path. `PixTimingCapturesMcp.exe` (stdio JSON-RPC, one line per message) answers
`tc_query_*` tools through native `P3SQuery*` exports of `PixStorage.dll`; pix-cli does not call it
but uses it as the oracle (`tools/probes/timing-mcp-oracle`, always on a run-local copy). Observed:
its default visible process is the title process only; large results spill to
`%LOCALAPPDATA%\PIX\mcp\responses` unless `tc_set_response_options destination=inline`; its metric
tree (`tc_list_metric_groups`, `tc_search_metrics`) is empty in the standalone server.

**PixStorage virtual tables beyond the blog's five** (`pragma module_list`):
`ContextSwitch(Core, Timestamp, FromProcThreadId, ToProcThreadId, ReadyThreadId, FromThreadPriority, ToThreadPriority, FromThreadWaitReason)`,
`PixThreadCallstack(OSThreadId, Timestamp, StackId)`,
`PixSampleEnclosingEvent(Timestamp, Level, EventId, IsDeepest, BeginTimestamp, EndTimestamp; hidden ProcThreadId, StartTime, EndTime)`,
`CpuMemoryEvent(OSProcessId, AllocatorId, Timestamp, BaseAddress, Size, Flags, OSThreadId, IsFree)`,
`FileEvents(BeginTimestamp, EndTimestamp, DeviceId, FileId, ProcThreadId, Offset, Size, TypeId, Type, Flags0, Flags1, Status)`.
Their rowid equals the MCP `instanceId` (context switches, file operations, memory events).
- **Constraint push-down is unsafe:** `select count(*) from FileEvents where DeviceId=2` returns
  2,826,304 rows on the oracle capture (true: 54,352). Timestamp, thread, core and process
  constraints on the other tables returned correct counts, but pix-cli writes every virtual-table
  filter as `+Column` so SQLite evaluates it. Full scans are cheap (205,322 switches + 97,765 file
  events in ~0.1 s).
- `FileEvents.Type` text calls TypeId 2 `unknown`; MCP decodes 0 Create, 2 Close, 4 Read, 5 Write.

**Context switches (T1.4).** Wait reasons are KWAIT_REASON values; ready info is `ReadyThread`
(`ReadyingThreadRowId` → `Threads`; AdjustReason 0 None, 1 Unwait, 2 Boost). Stack ids, matched
against MCP `tc_query_context_switch_details`: `toStackId` = `PixThreadCallstack(to tid, switch
time)`; `fromStackId` = the stack at the outgoing thread's *next* switch-in (PIX applies this to
the idle thread 0 too, across cores); `readyingStackId` = the readying thread's stack at the ready
time. Fixture (`fixture-timing.wpix`): main thread (pid 31176, tid 47032) 1,112 switches
(`Threads.ContextSwitchCount` counts both directions: 556 in + 556 out), thread 3888 3,922, core 16
11,181; all equal MCP including 16,215 detail records. 147,201 switches in the capture
(= `Cores.ContextSwitchCount` sum and the MCP manifest). `CaptureContextSwitchAndReadyThread` is 2
with callstacks and 1 with `--no-callstacks`.

**Samples and stacks (T1.5).** `CpuSample(Core, Timestamp, ProcThreadId)` (fixture 9,346 rows =
`Threads.SampleCount` sum); a sample's stack is `PixThreadCallstack(tid, sample time)` (main thread
128 of 129, = MCP). 110 (tid, timestamp) pairs of the PDB fixture carry two stacks; PIX takes the
first (lowest rowid). Without `--stacks-for-all-processes` only the title process has sample stacks
(fixture: title 167 of 170 samples, other processes 0 of 8,794; the idle thread's tid 0 matches
200 of its 382 samples to stacks recorded under tid 0). `Stacks.Addresses` is little-endian uint64 per frame, leaf
first, kernel frames before user frames (= MCP `kernelFrames + userFrames`). `Images` holds
per-process load address/size/lifetime, kernel images under OSProcessId 0; `PELoadAddress` is
stored as signed int64 (negative for kernel addresses). An image without a CodeView record has no
`Modules` row (Release fixture exe; kernel images without `--merge-kernel-images`, not tried).
Timer interval: `ProfileSourceConfig.NewInterval` 10,000 (100 ns units) = 1 ms.
- **ResolveSymbols** (PIX API host op `timing.resolve-symbols`, `src/PixApiHost/TimingSymbols.cs`):
  opens the run-local copy, resolves (82 ms), `Save()` writes `FunctionInformation`, `SymbolStrings`,
  `SourceFile`, `SourceLine` into the copy (27,582,464 → 27,668,480 bytes; no -wal left). With an
  empty search path PIX still found the fixture PDB at the absolute path recorded in `Modules`
  (272 functions, 1,554 source lines); system DLLs (67 modules) stay `pdb-not-found` without a
  symbol path. Status text: "Loading cached symbols... (1/7)", "Loading uncached symbols... (3/7)",
  "Processing uncached symbols... (4/7)".
- Matched MCP `tc_query_stacks` on the symbolised copy: main thread 335 samples, 8,732 frames;
  addresses, modules, functions (MCP prints `module!function`, `module!<unknown>`), source files
  and lines equal; 967 frames resolved (`wmain` → `Fixture::RenderFrame` in main.cpp).

**File I/O (T1.6)** and **memory (T1.7)** need capture options; the fixture timing capture has
neither (`state: not-recorded`, never an empty list). Oracle: `fixtures/timing-oracle/timing_oracle.py`
under pixtool. Title-process file operations on E: 218 and C: 2 equal MCP
`tc_query_file_ops_on_io_device` record for record (instanceId, times, file, offset, size, type,
flags, NTSTATUS); 36 complete rounds: write 65,536 @0, read 4,096 @8,192, read 512 @60,000, all
on thread "OracleWorker"; a pid 4 (System) write of 65,536 B to the same file appears only under
`--process all`. MCP's `parallelLevel` is not a FileEvents column. Memory: allocators
`MemoryAllocatorInfo` (procAllocatorId = pid << 32 | allocatorId; 0 VirtualAlloc, 1 HeapAlloc,
2 XMemAlloc, 3 Kernel Pool, 32+n CustomAlloc n); raw events VirtualAlloc 86, HeapAlloc 362 equal
MCP `tc_query_raw_memory_events_in_allocator`; 37 × 1 MiB VirtualAlloc/VirtualFree, 36 × 12,345 and
777-byte HeapAlloc/HeapFree. For HeapAlloc `Flags` holds the heap handle (MCP decodes it as MEM_*
flags, which is meaningless); pix-cli decodes flags for VirtualAlloc only. `--pix-alloc-events`
added nothing to Capture Options.

**Wrappers (T2.1–T2.3)** call the public atoms through `OperationCatalog` with explicit arguments
(`TimingCompose`) and record each call in provenance. `timing.events`, `timing.executions` and
`timing.counters` now also accept `--begin-ns/--end-ns` (default behaviour unchanged).

**Captures taken** (under `.local/ws-agentE/fixtures`, analysis lock held; `<ws>` = `E:\Code\pix-cli\.local\ws-agentE`):
```text
cmake -S fixtures/d3d12-fixture -B <ws>/build/d3d12-fixture -G "Visual Studio 17 2022" -A x64 -DWINPIXEVENTRUNTIME_DIR=E:/Code/pix-cli/.local/deps/winpixeventruntime
cmake --build <ws>/build/d3d12-fixture --config RelWithDebInfo
pixtool launch "<ws>\build\d3d12-fixture\RelWithDebInfo\d3d12-fixture.exe" --timing --setenv="FIXTURE_SECONDS=15" take-new-timing-capture "<ws>\fixtures\fixture-timing-full.wpix" --duration=3000 --file-io --virtual-alloc-events --heap-alloc-events --pix-alloc-events
pixtool launch "C:\Python313\python.exe" --command-line="-I <repo>\fixtures\timing-oracle\timing_oracle.py <ws>\fixtures\oracle-io 10" --timing take-new-timing-capture "<ws>\fixtures\oracle-timing.wpix" --duration=3000 --file-io --virtual-alloc-events --heap-alloc-events
pix-cli timing.capture --exe .local\build\d3d12-fixture\Release\d3d12-fixture.exe --env FIXTURE_SECONDS=15 --out <ws>\fixtures\x3-fixture.wpix --duration-ms 1500
```
`fixture-timing-full.wpix` 27,582,464 B (sha256 ef74b772…), `oracle-timing.wpix` 18,522,112 B
(c6ec98b9…), `x3-fixture.wpix` 10,317,824 B (7ab7088a…). Tests read them from `PIX_CLI_TIMING_FIXTURES`
and skip when it is unset.

**Timings** (fixture, warm): context switches of a thread 45 ms, sample tree 90 ms, `timing.range`
0.8 s (~15 atom calls), `timing.compare --section counters` 2.4 s (fixture 102 counters vs the X3 capture),
`timing.resolve-symbols` 0.8 s end to end, `timing.capture` 5.1 s for a 1.5 s capture.


## Batch J1 (2026-11-19): timing data atoms (T0.2–T0.4, T1.8–T1.11, T1.16)

**Second oracle: P3S.** The MCP server has no tool for ExecuteCommandLists executions, command
lists, CPU ↔ GPU links, custom data, GPU frames or dropped-data counts.
`tools/probes/timing-p3s-oracle` calls PIX's own `Microsoft.PIX.Storage.Query` (the layer the GUI and
the MCP server use, over `P3SQuery*` exports of `PixStorage.dll`) on a run-local copy. Its structs are
embedded NoPIA types inside `Microsoft.PIX.TimingCaptures.dll` (`TypeIdentifier` 583B1E2B…), so the
probe calls everything by reflection. `compare_j1.py` runs every atom against MCP and P3S; all
checks equal on `fixture-timing.wpix`, `fixture-timing-full.wpix` and `oracle-timing.wpix`.
Quirk: `QueryThreads(processId 0)` and MCP `tc_query_threads` without `processId` return only
pid 0's idle thread, so the oracle asks per process.

**Packed range blobs** (little-endian; sizes = P3S `CaptureFacts.*Size`). Record i of range row r
has instance id `r * 5000 + i` (`MaxRange*` = 5000 for every family). This equals the PixCpuMarker
and PixGpuExecution rowids and the MCP / P3S ids:
- `PixCpuMarkerRange.Markers`, 21 B: InfoId u64, Timestamp i64, Color u32, SubType u8
  (0 Standard, 1 GpuBegin, 2 GpuEnd). The PixCpuMarker virtual table drops SubType.
- `GpuApiMarkerRange.ApiMarkers`, 16 B: NameId u64, Timestamp i64. API markers are the D3D12 calls
  (BeginEvent, Dispatch, ResourceBarrier, Present, …).
- `GpuWorkRange.Work`, 36 B: ExecutionId u64, CommandListIndex u32, ApiMarkerId u64, Begin i64,
  End i64. There is no Count column. The row gives the hardware queue, API queue and overlap level.
  `ApiMarkerGpuWorkMap` is empty: the work → marker link lives in the record.
- `ApiQueueExecutionCommandList.CommandLists`, 32 B: Begin i64, End i64, Index u32,
  ParallelLevel u32, NameId u64. Index = the work items' CommandListIndex. It is a per-capture
  sequence (181, 183, … in the fixture), not the position in the ExecuteCommandLists call. PIX's
  `QueryCommandListApiMarkers` = min / max ApiMarkerId of the list's work (534 / 534).
- `ApiCommandQueue.ProcessId` is a `Processes` row id. A queue without work stores NULL counts,
  which MCP prints as 0.

**Markers and links.** The fixture calls no PIXSetMarker. Every CPU marker is PIX's CPU-side record
of a GPU PIX event (`PIXBeginEvent/EndEvent(cl, …)`): GpuBegin carries the event name and GpuEnd the
matched name. An unpaired end is called "$END GPU EVENT" (colour #FFFF0000). `PixMarkerInfo.CpuCount`
(= MCP count) counts the begins only. `CpuGpuExecutionMap` maps both the begin and the end marker to
the GPU execution (`PixGpuExecution` rowid). Fixture: 3,672 links = 1,836 GPU executions × 2
(459 frames × 4 events). The 8 unlinked markers are the last frame's 4 begins (after capture stop)
and 4 "$END GPU EVENT". First frame's CPU begin marker → GPU begin: 2.0 ms in `fixture-timing`, 8.3 ms
in the full capture.

**Health.** `CaptureStats` checkpoints are cumulative. `DroppedData.Type` is 3 ContextSwitch,
7 CpuSample, 8 FileData: sums per type equal `P3SQueryDroppedDataCounts` on all three captures.
`LaneId` is an OS tid for most rows. No other type was seen. `TruncatedData` (fixture: rows
(1, 1), (2, 0)) is never read by PIX's managed code and is reported raw. CaptureFacts id 5 =
processorCount. The blob-size facts are ambiguous by value and stay unnamed.

**Custom data and frames.** One `CustomDataTypeInfo` per monitor: name "Monitor #{}1" (the GUI
drops "{}"), sub-name = the adapter, type definition `MonitorLane`, marker "VSync". The fixture
has 461 VSyncs, about 6.94 ms apart on this machine. `GpuFrame` holds only an all-NULL placeholder
row (Id 0, which `ApiQueueExecution.FrameToken = 0` references), and `QueryGpuFramesStored` is
false. pix-cli reports `not-stored`, never an empty list.

**API objects.** `ApiObjects.ObjectType` = PIX's ApiObjectQueryType (0 Resource, 1 Heap,
2 PipelineState, 3 StateObject, 4 CommandAllocator, 5 DescriptorHeap, 6 MetaCommand). `Type` is the
command-list type for allocators and the descriptor-heap type for heaps. Lifetime follows PIX's
ApiObject: end = free time, else capture stop with hasEndTime false. The fixture's 17 objects are
resources, PSOs, command allocators and the shader-visible SRV/UAV heap. These have no row: the
RTV / DSV heaps, root signature, fence, device, queue, command list and the init-time staging
upload buffer. The `CpuPageProperty` column equals the heap type's resolved CPU page property
(1 for DEFAULT, 2 for UPLOAD) and is reported raw. `ThreadApiObjectEvent` is empty in every
fixture.

## Batch J2 (2026-11-19): timing analysis views (T1.12, T1.14, T2.6–T2.9, T2.11)

**Oracle: PIX's own native queries.** `PixStorage.dll` exports the `P3S*` query API the timing GUI
and PIX's MCP server sit on (`Microsoft.PIX.Storage.Query` in Microsoft.PIX.TimingCaptures).
`tools/probes/timing-p3s-oracle/p3s_oracle.py` calls them with ctypes on a run-local copy
(`P3SOpenStorage`, `Writable = 0`); `compare_p3s.py` compares pix-cli with them value by value.
pix-cli never calls these exports (internal, undocumented): product facts still come from the
timing SQLite path, and every analysis view is either an exact PIX fact or a labelled pix-cli
derivation checked against the GUI's own query. Calls used: `P3SQueryCoreThreadRuns` (Capture
Summary CPU Utilization % and Thread core usage), `P3SAnalyzeMemoryAllocations` (memory pivot
pairing), `P3SQueryMemoryEventsInAllocatorEx` (outstandingSize), `P3SQueryCpuMemoryLeakSizeRange`,
`P3SQueryAggregateStackSamples`, `P3SQueryAggregateContextSwitchStacks`,
`P3SQueryExecutionsInThread`, `P3SQueryPixEvent{Duration,ScheduledTime,StalledTime}Range`,
`P3SQueryPixCpuConsolidatedEvent{ScheduledTime,Stall}Range`. Struct layouts and calling convention
come from the decompiled P/Invoke declarations (kept under `.local/decomp`). Large structs passed
by value to callbacks are pointers on x64. `P3SQueryCpuUsageRange` aggregates the sampled CpuUsage
metric series (avg over ~100 ms buckets), not the Capture Summary number.

**T1.12 event attribution.** GUI rule (`PixEventStackCache`): per level from 0, the execution with
the greatest begin ≤ t whose end ≥ t (both inclusive); stop at the first level without one.
PixStorage's `PixSampleEnclosingEvent` virtual table (hidden constraints ProcThreadId, StartTime,
EndTime; one row per sample × level, `IsDeepest`) is PIX's own attribution of samples: equal for all
129 fixture and 335 PDB-fixture main-thread samples. `PixCpuExecution.Level` is 0-based.

**T1.14 pairing.** HeapAlloc pairs a free with the open allocation at the same base. VirtualAlloc
works on page ranges: only MEM_COMMIT events allocate; a commit owns the bytes no live piece owns and
splits live pieces at its boundaries; a MEM_DECOMMIT / MEM_RELEASE frees every live piece it overlaps
(splitting partly covered ones). PIX returns allocations whose alloc lies in the range and frees
from anywhere. `outstandingSize` = bytes of the alloc event never freed in the whole capture
(window-independent). `MemoryPairing` (57 rows) is a subset, not the pairing. `HeapFacts`
(`HeapFactId` 1 HeapTags, 2 HeapMemState, 3 HeapXMemFlags) is empty in all fixtures.

**Two stacks at one (thread, time).** The PDB fixture has 110 such `PixThreadCallstack` keys (one
kernel + user, one user only). PIX's per-item MCP queries take the first; its GUI aggregations
(`P3SQueryAggregateStackSamples`, `…ContextSwitchStacks`) file the item under stack 0. The analysis
views default to the GUI behaviour (`--ambiguous-stacks none`) and count them; `first` gives the
timing.samples / timing.context-switches answer.

**T2.9 run accounting** (`P3SQueryCoreThreadRuns`, equal for every core and thread on three
captures): a switch in the window ends the run of the previous switch's incoming thread; the first
switch's leading run goes to the last earlier switch's incoming thread, else to
`Cores.StartingThreadId`; the run open at the window end counts up to the end except for the idle
thread. Usage % = run / window × 100; thread usage = run / run of all threads incl. idle.

**T2.11.** `PixCpuExecutionTimes` sums equal PIX's scheduled / stalled ranges (inclusive). Its
hidden `CpuExecutionRowId` reads 0; rows join `PixCpuExecution` on (EventId, begin, end). Exclusive
values follow the pivot rule (inclusive minus direct children at level + 1 overlapping the parent).
PIX's GUI computes exclusive stall from context switches (stall credited where the switch-in
falls); pix-cli subtracts the children's `PixCpuExecutionTimes` stall instead (not separately
proven equal). `ApiCommandQueue.ProcessId` is a `Processes` row id, not an OS pid.

**Not covered:** PIX event stack of file I/O (no fixture has file I/O on a thread with PIX events),
performance / efficiency % and normalized execution (T2.10), Xbox-only allocators.

## Batch T (2026-11-19): critical path, CPU normalisation, comparison significance (T2.5, T2.10, T2.3, T2.16)

All three PIX features are managed code in `Microsoft.PIX.TimingCaptures` (read in `.local/decomp`). pix-cli
re-implements them over its timing SQLite atoms and proves them against PIX's own code on run-local copies;
pix-cli never calls PIX for them.

**Oracles.** `tools/probes/timing-p3s-oracle` gained parameterised sections: `hotpath:<ptid>:<start>:<end>` runs
PIX's `Microsoft.PIX.HotPath.TryCalculatePath` (what `AnalyzeCriticalPathRequest` runs for the timeline's
"Calculate hot path", with the selected event's thread, start and end) through reflection, and
`thread-switches`, `core-switches`, `core-at` expose the native queries it uses. PIX's MCP server answers
`tc_query_metric_value` (metric type `PixEventNormalizedExecution`) and `tc_compare_metric` ("welch-t").
**Correction to batch E:** the MCP metric tree is not empty in the standalone server, it loads
asynchronously after `tc_open_capture`; `tc_search_metrics` returns it after about a second (the oracle
scripts poll). It lists PixEventDuration, PixGpuEventDuration, PixCounter, CpuUsage, CpuMemoryUsage /
EventRate / LeakSize, Win32DeviceUtilization / Bandwidth; the normalized-execution metric is not listed but
resolves by event name. Scripts: `compare_hotpath.py` (P3S), `compare_normalization.py`,
`compare_significance.py` (MCP).

**Native query semantics** (matched with the oracle): `QueryContextSwitchesInCore` / `…InThread` return
switches with start ≤ t ≤ end. `QueryCoreForThreadAtTime(thread, t)` is decided by the thread's first switch
at or after t (switch-out: its core; switch-in: not running, 0xFFFFFFFF); with no later switch, by its last
switch before t (switch-in: its core). The running interval is (switch-in, switch-out]. "Previous switch only"
agreed on 1,005 random probes but failed on the oracle capture, whose switch stream has lost switch-ins
(two switch-outs of one thread in a row): PIX trusts the next switch.

**T2.5 critical path** (`timing.hot-path`, `src/PixCli/Timing/HotPath.cs`). A line-by-line port: per-core run
blocks from the window's switches (synthetic first / last blocks at the edges), a backtracking DFS from the
thread's last block to its first (readied blocks continue on the readying thread's block that contains the
ready time; else the thread's previous block and the previous same-process block on the same core), then
gap filling (≥ 30 µs) with contention blocks (equal or higher priority thread on the core) or the readying
thread. Failures are PIX's: E_NOTIMPL when the thread does not run at both window edges. Input: a CPU
execution (`--execution`, the PixCpuExecution rowid, now also in `timing.executions` as `executionRowId`) or
an explicit (thread, begin, end). Parity, block for block (thread, core, times, start / end reason, clipped,
switch-in / switch-out / readied / contending switch ids, readying event): fixture 450 inputs / 57,151 blocks, full capture 450 / 54,917, oracle capture 300 / 58,945, X3 capture 450 / 59,611 (1,650 inputs, 592 of them PIX E_NOTIMPL failures, also equal; earlier runs added 1,025 inputs / 161,695 blocks). The oracle capture first showed one difference, which fixed the core-at rule above. Inputs: CPU event executions plus random windows anchored inside run intervals of random threads of
random processes (paths up to hundreds of blocks with contention and readies) and arbitrary windows (mostly
E_NOTIMPL, also equal). Only possible difference: PIX sorts a thread's blocks with an unstable sort; the port
sorts stably (equal keys only for the idle thread, which never enters a path). CpuFrame paths on the fixture
are short (the main thread waits on the GPU fence, readied by no thread: `uncoveredNs`).

**T2.10 CPU normalisation** (`timing.normalization`, `src/PixCli/Timing/CpuNormalization.cs`).
`Microsoft.PIX.Normalization`: model = frequency-relative for homogeneous cores (max
`PhysicalCores.EfficiencyClass` = 0), Windows RelativePerformance for heterogeneous AMD / Intel, else
unsupported / not identified; Windows build ≥ 15063 from CaptureData "OS Build" / "OS"; nominal MHz per
logical processor from CaptureData "ProcessorDeliveredPerformance" (JSON, Version 1, source
KernelProcessorPowerRundown); reference = the highest efficiency class's maximum nominal MHz (4300 MHz,
class 0, 32 LPs on every fixture: AMD Ryzen 9 9950X3D). Delivered performance: system-process (pid 0)
counters "CPU n Delivered Performance" (ValueSemantics=PrecedingWindowAverage, %) paired by timestamp with
"CPU n Delivered Performance Window" (PrecedingWindowLength, µs); 215 points per LP on the fixture (about
every 15 ms); "CPU n Relative Performance" is read only by the heterogeneous model. A point covers
[max(previous point, end − window), end] at delivered % / 100 × nominal. Per execution: run intervals of the
thread inside the execution (PIX's `TryBuildThreadRunIntervals` over the thread's switches between the first
execution start and the last end, then intersected; PIX's per-event stall path when switches are
inconsistent); normalized = Σ per LP of covered ns × performance / reference, scaled to the LP's whole run
time; unavailable when any LP has < 95 % coverage (`incomplete-performance-coverage`, coverage still reported
as the GUI does), no covered time (`performance-data-unavailable`), unknown LP, no execution time, or a
capture-level reason. The metric's membership is "execution begins in the window" (the reliable range holds
436 CpuFrames, timing.executions' fully-inside rule 435). Normalized can exceed scheduled (boost above
nominal: ratio up to 1.18). Parity with `tc_query_metric_value`: aggregates (count, sum, min, max, average)
over the reliable range and the whole capture for every CPU event, and every execution's own value
(query [begin, begin]): fixture 5 events × 460 executions, full capture 5 × 539, X3 capture 5 × 289 (6,440
executions, 30 aggregates), all equal, including 3 fixture CpuFrames PIX leaves out (1 incomplete coverage,
2 before the first delivered-performance point); the oracle capture has no CPU PIX events (summary only).
PIX reads points in 60 s chunks with one neighbour each side; summing chunk-clipped
intervals equals reading the series whole, and every fixture is shorter than 60 s.

**T2.3 significance** (`timing.compare`, additive). Ported `StatisticalTests.WelchPValue` (Welch t,
Welch–Satterthwaite df, PIX's closed-form Student approximation) with MCP `TwoRangeComparison` guards
(null p and a note under 2 samples per side; 0 / 1 for constant sides) and `RunningStat` (Welford, n − 1).
Samples follow PIX's metric membership: execution durations beginning in the window (CPU and GPU, all
queues) and counter samples with timestamp in the window; rows also appear for events whose executions only
begin in a window (`presence: begins-only`). `smallSample` = PIX's Comparison view warning icon
(0 < N ≤ 20, `SmallCountVisibilityConverter`). The GUI's own row p-value (`StatsTreeNode.Compare`) uses the
same formula with a sum-of-squares variance and no guards, and emphasises p < 0.05 / < 0.001. Parity with
`tc_compare_metric` for every uniquely named PixEventDuration, PixGpuEventDuration and PixCounter metric
(left / right count, mean, stdDev, min, max, delta, percent change, p-value, note) on 9 window pairs per
capture (halves of the reliable range, random pairs down to 2 ms): 1,480 metric comparisons on 36 window pairs, all equal.

**T2.16.** PIX 2610.28 has a "Sampled Functions" comparison string but its Comparison view only builds the
Metrics and Budgets items (`NewTimingCaptureComparisonViewModel`), so there is no PIX result. `timing.compare
--section functions` is a labelled pix-cli derivation joining `timing.sample-tree --view functions` of both
sides (exclusive, inclusive, share of samples with a stack).

**T2.12 (not done).** The derived series (CpuMemoryUsage per allocator: one value per event, 292 HeapAlloc
values on the oracle capture; CpuMemoryEventRate, Win32DeviceUtilization / Bandwidth and CpuUsage: 30 values
over 3 s, about 100 ms buckets) come from native `P3SQuery*` range queries; their bucket rules are not
established. (Done in batch Q.)

## Batch Q (2026-11-19): derived metric series, checklist, bookmarks, range extraction (T2.12–T2.15, T1.19)

**Where the rules live.** The managed query layer (`Microsoft.PIX.Storage.Query.QueryValuesInCounter` /
`QueryCounterRange`) only dispatches by `QueryMetricType` to native `P3SQuery<type>Values` / `P3SQuery<type>Range`
exports of PixStorage.dll; the bucketing is native. It was read from the shipped PixStorage.dll (2610.28, sha256
344f88e3…) with Ghidra through REA (decompiler output only, nothing kept in the repo) and confirmed by calling the
exports on run-local copies (`p3s_oracle.py metric`). pix-cli recomputes every series from its timing SQLite facts
(`timing.metric-series`, `src/PixCli/Timing/MetricSeries.cs`); pix-cli never calls the exports. Window aggregate
(`P3SQuery*Range`, = MCP `tc_query_metric_value`) = count / min / max / sum / avg of the points timed inside the window.
- **100 ms grid** (`CpuMemoryEventRate`, `CpuUsage`; native helper at 0x1800f0ed8): first point = start rounded up to
  a multiple of 100 ms, last = end rounded down, count = (last − first) / 100 ms + 1; the point at t covers
  [t, t + 99,999,999] and may reach past the window end.
- **Event rate**: allocation events (frees not counted) in the bucket × 10 per second.
- **CPU usage** (dispatched through `P3SIterateMetricValues` type 4; rule established by matching): busy ns / 1e6 per
  bucket. The time between two consecutive switches of the core is busy when the earlier switch's incoming thread or
  the later switch's outgoing thread is counted (title: a thread of the pid; all processes: any thread but the idle
  thread 0); before the core's first switch: its `Cores.StartingThreadId` thread or the first switch's outgoing
  thread; after its last switch: the incoming thread, to the open end. This differs from `P3SQueryCoreThreadRuns`
  (T2.9) only where the switch stream lost events (fixture core 16 at 800 ms: 29.43 % vs 27.71 %).
- **Drive utilisation / bandwidth** (`VisitWin32DeviceDataPoints`): 1 ms slots from floor(start / 1 ms) to
  ceil(end / 1 ms); every read or write (`FileIORange` op type 4 / 5) marks the slots from floor(begin) to
  ceil(end): utilisation sets 100, bandwidth adds (int)(size × 1e9 / duration) bytes per second (int32 slots; a
  zero-length op adds 0). A point at every slot index divisible by 100 averages the slots since the previous point
  (so the point at t covers t − 99 ms … t, the first one fewer slots: 95 on the oracle capture, 54.7368 % = 52 / 95);
  bandwidth / 1e6 = MB/s. The first point can be timed before the window start (start 100.889 ms → point at 100 ms);
  `P3SQueryWin32DeviceUsageRange` leaves it out (319 random windows, 0 differences).
- **Memory usage**: one point per event of the allocator in the window: live bytes after the event over the whole
  capture, i.e. the T1.14 pairing (VirtualAlloc commits only; a release of a reservation frees the commits inside it:
  20,480 → 4,096 on the oracle capture). `MemoryEventRanges.CommitData` is only the raw event blob (37 B per event:
  time, base, size, flags, tid, isFree) and `StartingCommitSize` the running usage at the row start.
- **Unfreed allocations** (`CpuMemoryLeakSize`): one point per allocation event in the window with its
  `outstandingSize`; the aggregate counts only points above 0 (full capture HeapAlloc 59 / 304,534 B = J2). Native
  quirk, not reproduced: the Values call reports a count of all events of the overlapping storage rows and leaves the
  surplus entries zeroed (an oracle must use the count written, not the count needed).
- **D3D API object memory** (`ApiObjectMemoryUsage`, Graphics Memory "D3D API Resources and Heaps"): at every
  `ApiObjects` create / free in the window, the bytes covered by the union of the live objects'
  [BaseAddress, BaseAddress + AllocationSize) ranges (every object type with both; an upload buffer placed inside a
  default buffer's range adds only 4 KiB, an allocator inside nothing); a point equal to the previous point of the window
  is not emitted (fixture: 14 points for 16 sized objects, last 1,280,000 B). No fixture frees an API object.
- **Counter rates** (`FUN_1800ed118`): `PixCounterRateSeconds` = value / seconds since the previous sample of the same
  stored `PixCounterRange` row (5000 samples, rowid / 5000); the previous time restarts at 0 for each row, so a window's
  first sample inside a row is divided by its own timestamp, and a row's very first sample takes the second sample's
  rate (0 when the row holds one sample). `PixCounterRateSclks` divides by the GpuFrequency capture fact, absent on PC:
  PIX returns +inf for every sample (`unavailable`). PIX's Metrics tree builds no rate metric on PC; the exports exist.
- `TitleMemoryUsage` reads `MemoryUsageSamples` (Xbox title memory samples): no PC fixture has a row (`not-stored`).

Parity (`compare_metric_series.py`): every catalog series (memory × 3 per allocator, device × 2, CPU usage per core for
the title and all processes, API object memory) plus 8 counter rates, on 9 windows each (reliable, whole capture,
6 seeded random windows from 0.5 ms with arbitrary ns edges, one aligned second): fixture 73 series / 8,406 points,
full 101 / 221,879, oracle 100 / 11,875, X3 73 / 7,408 — 347 series, 3,123 window checks, 249,568 points equal in time,
value and source id, every aggregate = `P3SQuery*Range`, and 472 aggregates also = MCP `tc_query_metric_value`.
MCP cannot check CPU usage: it resolves `CPU n` by name only and picks another process's series (zeros).

**T2.13 Checklist.** `Query.GetRuleDefinitions` / `AnalyzeRule` (P3SGetRuleDefinitions / P3SRunRule) open the capture
by path; no PIXApp, document or replay. 2610.28 has two built-in PC rules: 4 "PIX event depth within limits" (PIX Events,
High) and 5 "D3D12 APIs Unobstructed" (General, High: D3D12 debug layer or WinPixGpuCapturer in the title). pix-cli runs
them in pix-l2-host (`timing.checklist`, L2: internal and build-pinned; PixStorage.dll and Microsoft.PIX.TimingCaptures.dll
are now pinned files of the L2 host; like `timing.resolve-symbols` these storage calls start no PIX analysis and take no
analysis lock). The fixtures: rule 4 Passed, rule 5 NoData on all four; a new capture of the
fixture with the debug layer (`FIXTURE_DEBUG_LAYER=1`, `.local/fixtures/timing-q/fixture-debug-layer.wpix`, taken with
`timing.capture`) fails rule 5 with one InformationInstance "Detected d3d12SDKLayers.dll in target process.".
`compare_checklist.py` calls the native exports directly (ctypes): 5 captures, definitions, results and instances
equal, copies unchanged. The GUI state follows `NewTimingCaptureChecklistManager` (NoData or failed call → disabled).
Rule-extension DLLs are not loaded.

**T2.14 Bookmarks.** Table `Bookmarks(Id, LocationEnum, LocationId, StartTimestamp, EndTimestamp,
StartViewportTimestamp, EndViewportTimestamp, Author, Comment)`; `LocationEnum` = `BookmarkLocationType` (1 cpu_core …
14 residence_operation, the MCP's names); cpu_thread ids are procThreadIds (MCP doc). PIX stores Author and Comment with
a trailing NUL. PIX's effective viewport (`ManagedBookmarkInfo`): the stored viewport when it overlaps the range, else
the range. Fixture preparation (one-off, effectful, `prepare_bookmarks.py`): a byte copy of fixture-timing.wpix,
`.local/fixtures/timing-q/fixture-bookmarks.wpix` (sha256 901e7a97…), with six bookmarks written by PIX's MCP
`pix_set_bookmark` (cpu_thread, cpu_core, api_queue, custom_data, metrics_view with swapped ends, memory_usage with
Unicode and a newline), one author / comment update (id kept) and one range change (id 3 deleted, new id 7); the
source hash was unchanged. `timing.bookmarks` (read only) equals MCP `pix_get_bookmarks` field for field on it and
reports `empty` on the unbookmarked fixture (`compare_bookmarks.py`). MCP writes viewport = range, so the
non-overlapping viewport branch has no fixture.

**T2.15 Extract selected range.** `StorageRef.ExtractCapture(source, target, start, end, progress)` =
P3SExtractCaptureEx, run in pix-l2-host on a run-local copy into the run directory; pix-cli checks the result and moves
it to `--out` (`timing.extract-range`, effectful). Timestamps keep the input's timebase; the output's reliable start and
stop are the range. Kept, per family (`extract_families.py`): context switches, CPU samples, thread callstacks (stack
ids renumbered, addresses equal) and custom markers (VSync) by timestamp in [b, e]; file operations that begin in
[b, e], whole; CPU / GPU PIX executions overlapping [b, e], whole (a CpuFrame straddling the end keeps its end, so the
last event time can exceed the stop); PixCounters in range plus one neighbour sample each side per counter; each
allocator's memory events from the start of the stored block (`MemoryEventRanges` row, up to 5000 events) holding b up
to e (the oracle capture's single block: from the capture start; full capture HeapAlloc from 759.97 ms for b = 1 s), plus
some later frees (observed up to +324 ms; that rule is not established); PIX event ids renumbered.
`compare_extract.py` runs the extraction on 5 windows per capture and checks the atoms on the output (--range all)
against the input over the window (context switches and samples of the busiest title thread, counter 1, executions of
every event, file I/O, memory events) plus the SQLite family check: fixture 110, oracle 80, full 125, X3 110 checks on
20 windows (0.5 s to 1.5 s, random edges), all equal; the input hash never changed and only --out was written.

**T1.19 Video frames / controller input on PC.** pixtool `take-new-timing-capture` / `launch` / `attach` have no
video, screenshot, controller or input flag (help text; no such string in pixtool.exe); the PIX API's
`PIX_TIMING_CAPTURE_OPTIONS` has none either. Video: PIX's GUI (Capture options "Video", window or monitor source,
off by default) sends `PIX_TIMING_CAPTURE_OPTION_PART_TYPE_VIDEO` (`NewTimingCaptureOptionalArgBuilder`) and
WinPixTimingCapturer.dll records frames with Windows.Graphics.Capture, so a GUI capture can hold `VideoFrames`; no path
pix-cli can drive sets it. Controller: `CaptureInputData` is never sent to the engine (telemetry only), the option-part
enum has no input member, and WinPixTimingCapturer.dll has no input / DLI / GameInput / XInput strings; the
`InputDevice*` tables are written only by shared PixStorage decoder code (`DecodeInputEventRecord`, Xbox origin). Every
fixture has empty `VideoFrames`, `InputDevice`, `InputDeviceStateChanged`, `InputMarkerRange`.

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
- After merging batch G the counter catalog test failed once more (22 counters): capture
  *acquisition* chains (`launch … take-capture`, `launch --timing … take-new-timing-capture`) ran
  outside the analysis lock. The pixtool runner now gates every chain containing open-capture,
  launch, launch-app, attach, take-capture, take-new-timing-capture or programmatic-capture;
  three consecutive full runs then passed (167/167).

## Batch F (2026-11-19): ray tracing and work graphs (G6.1–G6.4)

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080, driver 32.0.16.1742, Windows 11 26100.

- **Fixture.** `fixtures/d3d12-rt-fixture` is a second app, so the `d3d12-fixture` oracle is
  unchanged. Its DXIL comes from the Windows SDK's dxc (10.0.26100, dxcompiler 1.8.2502.11;
  `lib_6_3`, `lib_6_8`). The in-box D3D12 runtime (10.0.26100.9278) reports raytracing tier 1.2
  and work graphs tier 1.0 with no Agility SDK, so none was used or accepted. PIX ships its own
  Agility SDK copies for replay (`AgilitySDK` 1.620.1, `AgilitySDK_Preview` 1.722.0), and the
  NuGet cache holds Microsoft.Direct3D.D3D12 1.616.0. Neither is used.
- **Captures.** Both were taken with `acquire.gpu-capture` and are 328,978 bytes:
  - `fixture-rt.wpix`: SHA-256 `5dcc4435…`.
  - `fixture-rt-wg.wpix` (`FIXTURE_WORK_GRAPH=1`): SHA-256 `d32b7b16…`.
  - pixtool's `save-event-list` and the PIX API event list are equal (index, name, Global ID,
    parent): 25 events with 11 Global IDs, and 31 with 14.
  - `gpu.resource` on `FixtureRtOutput` after DispatchRays (GID 6) gives 2,048 red, 2,048 green
    and 61,440 blue texels, as the oracle predicts. `FixtureWgOut` after DispatchGraph (GID 8)
    reads 100, 110, 120, 130. PIX replays both DXR and work graphs on this machine.
- **`gpu.state` at DispatchRays** fails with `state.unavailable`. The program type is
  `D3D12_PROGRAM_TYPE_RAYTRACING_PIPELINE`, and `GetGpuProgram<IPixGenericPipeline>` throws
  E_NOINTERFACE. Raytracing state goes through `IPixRaytracingPipeline` (`gpu.shader-tables`).
- **Shader tables, PIX API (G6.2).** All of this works on the static document, with no replay.
  - The ray generation table has 1 record, but its raw bytes are 256: from the start address to
    the end of the buffer.
  - The miss table has 6 records and 192 bytes. PIX cuts the rest of the buffer into 32-byte
    slots and names each slot by matching its identifier: slots 2 and 4 come back as
    `HitGroup`. The call's range is 1 record.
  - The hit group table has 2 records in 128 bytes. Each record carries the export name
    `HitGroup` and the local root signature `FixtureRtHitLocalRootSignature`.
  - `GetShaderTable(CALLABLE)` returns E_FAIL when the call's callable range is null.
    `GetLocalRootSignature` returns E_FAIL on records without one, and pix-cli reports that as
    absent.
  - `GetShaders` on the raytracing and work graph programs lists 0 shaders on the static
    document.
  - So pix-cli cuts the records at the DispatchRays stride (from `ApiCallData`) and marks the
    records past the call's range. It decodes root arguments by the local root signature:
    record 0 is (1,0,0,1) and record 1 is (0,1,0,1).
- **State objects are not reachable through the PIX API.** `GetD3D12ApiObjects` returns only
  RESOURCE objects (12 on the work graph capture). The work graph program does not
  QueryInterface to `IPixStateObject`, so `IPixStateObject::GetDesc` stays out of reach. G6.4's
  API part is program type and global root signature only.
- **Active resource list (L2, `PIX_OP_GET_ACTIVE_RESOURCES_LIST`).**
  - At stage NONE PIX lists the shader table bindings, the global root signature and state
    object, and the per-record shaders. The table bindings are RAYGEN_SHADER_RECORD 256 bytes,
    MISS 192 and HIT_GROUP 128, the same sizes as the API.
  - The TLAS appears only when querying stage RAYGEN_SHADER_RECORD/0, as binding SRV of type
    ACCELERATION_STRUCTURE.
  - At a build the destination is BUILD_DST under stage NONE.
  - The blob tails (raytracing record counts, out-of-bounds list, work graph nodes) are present,
    and every blob is consumed exactly.
  - Each API AS buffer has two engine ids: TLAS 8 → 6 (AS) and 8 (BUFFER); BLAS 9 → 2 (AS) and
    5 (BUFFER). The AS view uses the AS-typed id that is bound at the work item.
- **AS view (G6.1).** These come from `WinPixAccelerationStructureRequest` with PIX's public
  class, parsed in the layout of the GUI's hierarchy tree. The TLAS response contains its BLAS.
  - TLAS at GID 6: 2 instances and 1 BLAS.
  - The BLAS geometry is 3 R32G32B32 vertices with no index buffer: index format UNKNOWN, count
    0, although the build used R16 indices 0,1,2. The geometry blob is 36 bytes.
    `sizeInVideoMemory` is 2,560, equal to the BLAS buffer size.
  - Viewing the BLAS itself gives 1 instance. `--before true` at the BLAS build returns the same
    BLAS. Inferred, not verified: PIX recreates it from the previous frame's build.
  - The CLAS, clustered BLAS, OMM and partition sections are parsed, but no fixture has them.
- **DXR invocations (G6.3).** One request returns 65,536 entries in 3,407,880 bytes
  (8 + 52 × n). PIX logs no ray generation entries. The log order is the GPU's: two replays of
  the same capture gave different blob hashes. pix-cli therefore orders by DispatchRaysIndex
  (z, y, x) and keeps PIX's position as `logPosition`.
- **Work graph nodes (G6.4).**
  - The node list is the tail of the active resource list:
    - `WgEntry`: index 0, entrypoint 0.
    - `WgLeaf`: index 1, entrypoint 0xFFFFFFFF.
  - `ViewWorkGraphsNodeInfoRequest` (stage DISPATCHGRAPH_NODE_SHADER/node index) returns 9 data
    elements per node: Name, ArrayIndex, ShaderName, NodeLocalRootArgumentsTableIndex,
    EntrypointIndex, EntrypointRecordSizeInBytes (4 for `WgEntry`, 0xFFFFFFFF otherwise) and
    EntrypointRecordAlignmentInBytes.
  - PIX titles both nodes' root element "Node 0 Info". pix-cli keeps that text verbatim.
- **Cost.** Each L2 call: headless start ~1.2 s, open 0.25–1.0 s, analysis start 1.1–1.5 s. Lock
  waits of up to 18 s came from parallel agents. Every run reported no leftover processes.
- **Not wrapped.**
  - `PIX_OP_EXPORT_BVH` / `PIX_OP_OPEN_BVH` (they write files or start a viewer).
  - TLAS edit patches (`AccelerationStructureRequest`). This request mutates replay state and
    has no GUI caller in 2610.28.
  - `PIX_OP_VIEW_SHADER_TABLE`: the PIX API already exposes the records (rule 1), so it is not
    cross-checked against the GUI's shader table view.
  - `PIX_OP_VIEW_DISPATCHGRAPH_NODE_CPU_INPUT` (DispatchGraph CPU input records).

## Batch M (2026-11-20): texture analysis, marker work, CPU timeline (G3.11–G3.13, G1.10, G1.8)

Motivated by the DLSSRR-ON case (a float texture decoded and summarised by hand; NGX work invisible
to replay). All on PIX 2610.28, workspace `.local/ws`.

- **Game textures are stored TYPELESS.** `GetTextureBytesFromResource` reports the resource format
  (`_DLSSRRSpecularHitNoisy` → `R16G16B16A16_TYPELESS`, `_GBuffer2` → `R16G16B16A16_TYPELESS`, depth →
  `R32_TYPELESS` / `R32G8X24_TYPELESS`). The texture atoms refuse typeless bytes
  (`decode.typeless_format`) and take `--interpret-as <view format>` (same bytes per texel enforced);
  the resource names carry Unity's view format, the views are in `gpu.state` / `gpu.bindings`.
- **Read once, reduce many times.** `gpu.resource` and the texture atoms write a `.texture.json`
  sidecar (capture key, PIX build, queue, event, resource, subresource, before/after, footprint,
  analysis flags, SHA-256) next to each `.bin`; `--artifact` reuses it (SHA-256 re-checked).
  DLSSRR-ON 1080p RGBA16F: replay read 25–30 s, every later reduction 0.7 s.
- **Hand numbers reproduced** (`gpu.texture-stats`, obj 60532 after Dispatch 2832): "zero" in the
  findings = all of R, G, B exactly 0 (653,575 texels, 31.519 %); "mean lum" = mean(r,g,b) (0.0170887,
  equal to `math.fsum`; Rec.709 luma would be 0.01165); "pixels > 1.0" = mean(r,g,b) > 1.0 (3,570;
  max(r,g,b) > 1.0 would be 9,261). Wall / floor regions 31.0 % / 431 and 25.0 % / 611. No NaN, Inf
  or half denormal.
- **Replay is not bit-reproducible here.** Two replay reads of 60532 after 2832 (same build, same
  machine, same flags) differ in 33,608 texels (1.6 %, `gpu.texture-compare`), max abs difference
  4.9e-4 in B, 6.1e-5 in R/G, alpha identical: differences of 1 half-float ULP class, spread over
  15,837 small regions. Compare replay reads with a tolerance, or compare artifacts of one read.
- **Cross-capture compare** works on equal-size, equal-format subresources found by name and marker
  path: `_GBuffer2` after the GBufferDecalNormalResolvePass dispatch (OFF GID 1805, ON GID 1957)
  differs in 92.8 % of texels with median abs differences 4.7e-4 / 6.0e-4 / 2.6e-3: the two captures
  are different frames, so an all-frame difference is expected and is reported, not interpreted.
- **NGX evaluate in the event list.** Event 19253 is named `<deprecated - use pix3.h instead>
  nv.ngx.dlssd.Evaluate` (NGX emits the marker through the old PIX marker API; a name filter must use
  `contains`). Its subtree: 85 `ResourceBarrier` calls carrying 86 barrier entries (82 UAV, 4
  TRANSITION; batch I's "86 ResourceBarrier" counted entries, or included the one `OMSetBlendFactor`),
  2 `ClearUnorderedAccessViewUint`, 2 `CopyBufferRegion`, 0 shader work. Multi-entry barrier calls
  list each entry as `<pBarriers><Element>…</Element></pBarriers>`.
- **CPU timeline (G1.8).** `PIX_OP_GET_EVENT_LIST` on the CPU Timeline context (17) answers for every
  static column without a replay and without crashing (unlike the API's CPU-queue `GetEvent`): Name,
  Item, Parent, Global ID, Command List ID, Color, Api Call Data (XML, as on GPU queues) and Moment.
  The CPU context holds device calls and `ExecuteCommandLists` (fixture 33 events, game 94,683, of
  which 91,230 `SetAnsiName`); queue `Signal` / `Wait` / `Present` are queue-level events (command
  list id 0) of the GPU queues. **Moment** is one capture-order sequence over all contexts
  (monotonic within every context on both captures), so it orders ECL against Signal / Wait / Present
  across queues. GPU context ids equal PIX API queue ids (1, 18, 19); every GPU row is re-verified
  against the PIX API event (index, name, Global ID).
- **No scheduler context on these PC captures.** `PIX_OP_GET_AVAILABLE_ENGINE_CONTEXTS` lists only
  graphics / compute / copy / CPU contexts, and `CBTimelineRequest` (command-buffer timeline, the
  GUI's "CPU Updates" lane) returns 0 entries with and without a running analysis on the fixture and
  DLSSRR-ON; the lane is therefore absent (reported as `schedulerContext: absent`, not as empty).
  Kickoff / swap parsing follows PIX's own `CBTimelineRequest` and is unexercised.

## Batch L (2026-11-19): shader IL / ISA, DXIL debugging, debugger panes, buffer formats

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080; fixture `fixture-gpu.wpix` and DLSSRR-ON.

- **Shader viewer (G2.13).** `PIX_OP_GET_SHADER_DATA` takes u64 shader id, **u64** function id
  (a u32 here answers E_UNEXPECTED), u32 Global ID, `PixPipelineStage`, i32 mod id, u32
  internal-features flag; `PIX_OP_GET_SHADER_IL_DISASSEMBLY` takes u64 shader id + u32 Global
  ID. Both parse exactly as `ShaderDataRequest` / `ShaderILDisassemblyRequest`. No ISA on this
  adapter: one entry with stage NONE, address 0 and the text "GPU disassembly requires a
  participating driver"; the GPU mapping result is E_PIX_INLINE_SOURCE_NOT_SUPPORTED on the
  fixture. DXBC IL carries `#line` directives and no mapping records; DXIL IL (LLVM IR with
  `!pix-dxil-inst-num` and `; line:N` comments) carries IL↔HLSL mapping records whose IL line is
  0-based.
- **DXIL debugging (G4.3).** The GUI's only capture path, `PIX_OP_GET_DXBC_SHADER_TRACE`, also
  traces DXIL: the returned shader is a DXIL container, registers are SSA values (`%N`) with
  values "decimal (0xhex)", instruction offsets are PIX's DXIL instruction numbers, and with a
  PDB the HLSL variables and call stack work. `PIX_OP_GET_GPU_SHADER_TRACE` answers
  E_PIX_SHADER_DEBUG_NO_GPU_DEBUG on fixture and game. The experimental API's
  `GenerateShaderDebuggingTrace` on a DXIL VS behaves as on DXBC (IL text only; variables and
  locations E_NOTIMPL). Probed with a temporary host op and `tools/probes/pixapi-x-probe` on a
  run-local copy.
- **Debugger panes (G4.7).** `_OFFSETS_FROM_SOURCE_LOCATION` takes the GUI's 0-based editor line
  (1-based line − 1) with the source file id and path; it resolves on DXIL traces and answers
  E_FAIL on the DXBC fixture for every line, id (also 0) and path tried. `_TOGGLE_BREAKPOINT` on
  instruction offsets and `_GO` forward / backward work on both. `_IMMEDIATES` answers
  E_NOT_SUPPORTED for every expression (registers, HLSL names, arithmetic) on both IL types.
  The invocation table lists one row per traced invocation (Invocation, Stage[, Entry Function]).
- **Buffer formats (G3.10).** `PIX_OP_GET_BUFFER_FORMATTING` answers without a replay; the text is
  HLSL-like (`// cbuffer Name (N bytes)`, fields, `pad N;`) and PIX's public `BufferFormatParser`
  (null type scope, constant-buffer or structured packing as the GUI picks) parses it. The bind
  point's `PixGpuBufferDesc` carries the view offset, stride and element count the viewer shows.
  Shaders without reflection get PIX's fallback comment and `float data;`; the game's DXIL
  ShadowPass CBVs come back as unnamed cbuffers holding only padding.

## Batch N (2026-11-20): second adapter (AMD Radeon iGPU), null SRV, OOB

PIX 2610.28, fixtures `fixture-gpu.wpix` and `modern/fixture-modern.wpix` (both captured on the
RTX 5080), replayed on the machine's AMD Radeon(TM) Graphics iGPU (`PCI\VEN_1002&DEV_13C0`, RDNA2
GFX10_3, driver 32.0.13031.8021) with `--adapter-id` and `ignore-incompatibilities` (PIX's verdict:
"created on a different GPU"). No device removal or reset on either fixture.

- **Adapter ids are LUIDs.** The PIX API's adapter id (`gpu.replay-check` adapters[].id) equals the
  GUI's `AdapterListEntry.Luid` and `PIX_ANALYSIS_PARAMS.Adapter`; it changes across reboots, so tests
  resolve it by name. L2 now takes `--adapter-id` (`gpu.shader-disassembly`): the host does what the
  GUI's adapter selector does: `EnsureAnalysisConnectedAsync(AnalysisDevice)` (PIX lists the
  adapters and picks the capture's), then `SetAnalysisAdapter`, then `StartAnalysis` (which reuses the
  connection and logs "Starting analysis on ... (luid N)"). An id PIX does not list fails closed
  (`adapter.not_found` → `usage.invalid_argument`). Every L2 session now reports
  `session.analysisAdapter` and PIX's Output-view plugin lines (`pixLogPluginLines`, bounded).
- **No GPU plugin on the iGPU.** PIX's log on that adapter: "Loading GPU plugin...", "[Plugin][AMD][Info]
  Loaded DLL from ...GPUPerfAPICounters-x64.dll", "[Plugin][AMD][Error] Location of registry variable
  with GPU driver version was not found.", "PpiAmdRadeonPlugin-x64.dll does not support this adapter",
  "No GPU plugin loaded." On the RTX 5080: "GPU plugin loaded. Name: NVIDIA ... GUID
  5d71decb-e7d6-4d35-a282-533b7812ca7a". The plugin's own strings also require Adrenalin 26.9.2 or
  newer for live shader profiling and list APU device ids only for Phoenix2 (gfx1103) and Gorgon
  Point2 (gfx1152). Not tried: installing a different AMD driver (a system change).
- **G2.13 ISA comes from the AMD driver, not the plugin.** `PIX_OP_GET_SHADER_DATA` returns real
  GFX10_3 ISA (header with D3D12 shader hash, API PSO hash, driver pipeline hash; `asic`, `type`,
  sgpr/vgpr counts, wave size, instructions with encodings), still one entry with stage NONE and
  address 0, `hasWellKnownGpuDisassemblyFormat` false, no help URL. ISA is per pipeline: VS and HS of
  the tessellation draw both return the merged hardware HS, DS returns the NGG hardware GS; the mesh
  pipeline (GID 17) returns an empty text. GPU↔IL mappings fail with E_PIX_INLINE_SOURCE_NOT_SUPPORTED
  (0x8ABC0033) on DXBC and on DXIL with embedded PDB, and the per-resource GPU instruction offsets
  list is empty on every shader tried, so both are unavailable on both adapters of this machine.
- **G4.5 / G5.2 / G5.4 on the iGPU.** Live profiling: `IsSupported` false with "The GPU plugin for the
  analysis adapter could not be loaded: This feature is unavailable because a GPU Plugin wasn't
  found for the current GPU." (RTX 5080: "does not support live shader profiling"). Occupancy:
  0x8ABC0009 at `GetOccupancyTypes` (RTX 5080: catalog fine, `CollectOccupancy` 0x8ABC0076, the
  permission, not worked around). Dr. PIX: the same 9 PIX experiments, none from a plugin; Quad
  Histogram equals the RTX 5080 result (2,112 quads), 1x1 Viewport 0x8ABC0076. D3D pipeline
  statistics work there and differ in one counter: GS Invocations 1 at the VS+PS draw (RTX 5080: 0).
- **G2.9 null SRV is never invalid in PIX.** The GUI's invalid mark is `GpuPipelineResource.IsInvalid =
  Hr.Failed` (the binding record's HRESULT; `ShowInvalid` filters on it). For `ResourceDescriptorHeap[7]`
  (a null Texture2D SRV) the record is S_OK without and after `PIX_OP_GATHER_ACCESSED_RESOURCES`, with
  no API object and engine resource res#17, the one placeholder PIX gives every null slot (0, 1, 2, 4,
  7) of ModernResourceHeap. PIX's warning ids have no null-descriptor warning; the modern capture has 0
  dynamic-analysis warnings. Reading a null descriptor is defined D3D12 behaviour (zeros), so there is
  nothing for PIX to flag.
- **G2.9 out-of-bounds stays untested (no TDR-safe variant).** PIX's out-of-bounds records come from
  its access-tracking instrumentation (DXC `lib/DxilPIXPasses/DxilShaderAccessTracking.cpp`): an index
  at or past the tracked limit makes PIX write the instruction ordinal to record 0 of its own tracking
  UAV, but the shader's real descriptor fetch keeps the original index (nothing is clamped). For heap
  indexing the limit is the tracking region, i.e. the heap's size, so any index PIX would report reads
  past the heap, into memory whose contents the driver decides. Root-signature
  tables are compared against the declared range (`numSlots`), so a range overrun that stays inside an
  initialized heap would be caught. That relies on the driver reading table descriptors in place,
  though: RS 1.1 static descriptors let a driver copy or prefetch only the declared range. All of these
  are spec-undefined, can fault, and were not added to the fixture.

## Batch P (2026-11-20): page faults, PIX custom allocators, GPU residency, DirectStorage (T1.13, T1.15, T1.17, T1.18)

New fixtures `fixtures/timing-memory-fixture` (modes pagefaults, pixalloc, residency, pressure) and
`fixtures/directstorage-fixture` (DirectStorage 1.2.4 / 1.3.0 / 1.4.0-preview2); scripts and capture commands in
their READMEs, captures under `.local/fixtures/timing-p` (tests: `PIX_CLI_TIMING_P_FIXTURES`, default the
`timing-p` folder next to `PIX_CLI_TIMING_FIXTURES`). Every capture went through `timing.capture` (analysis lock).
Oracle: `tools/probes/timing-p3s-oracle` gained sections `pagefaults`, `residency`, `ds14`; `compare_p.py` compares
the new atoms with P3S and PIX's MCP server record for record (all equal on 8 captures).

**Page faults (T1.13).** `PageFaults(Id, ProcThreadId, FaultType, Timestamp, FaultingAddress, FaultedPageAddress)`,
plain table, only with `CapturePageFaults:2`. `FaultType` = PIX's PageFaultQueryType (0 Transition, 1 DemandZero,
2 CopyOnWrite, 3 GuardPage, 4 HardPageFault); `FaultingAddress` is the faulting instruction (inside the fixture
exe), `FaultedPageAddress` the data page. Only title-process faults were recorded (8,170 = P3S over every thread).
Kernel semantics seen: retouching VirtualUnlock-trimmed pages and first reads of a mapped section page are
Transition; writes to a FILE_MAP_COPY view are CopyOnWrite; PAGE_GUARD pages fault as Transition (GuardPage only
for thread-stack guards); fresh private pages are resolved in clusters (256 written pages → 46 DemandZero, the
cluster size varies between runs, a pagefile section's pages are not clustered: 64 → 64). MCP has no page-fault tool.

**PIX custom allocators (T1.15).** `PIXRecordMemoryAllocationEvent(id, base, size, metadata)` /
`PIXRecordMemoryFreeEvent` (WinPixEventRuntime 1.0.240308001, `pix3_win.h`) land in `CpuMemoryEvent` with
AllocatorId 32 + id ("CustomAlloc id"; GUI pivot "Title Allocator {id} Memory"), `Flags` = metadata, rows equal MCP
tc_query_raw_memory_events_in_allocator; pairing by base (`timing.allocations`) = P3SAnalyzeMemoryAllocations.
`--pix-alloc-events` (now an X3 switch) adds nothing to Capture Options, so presence is shown by CustomAlloc rows
in `MemoryAllocatorInfo` and absence is `unknown`; `timing.memory` / `timing.allocations` / `timing.event-stacks`
now accept captures that hold only custom-allocator events.

**GPU residency (T1.17).** P3S `Query{ResidenceOperations,DemotedAllocations,AllocationMigrations,MemoryUsageSamples}Stored`
were true exactly when the table had rows. On PC only the D3D12 runtime's MakeResident of each command allocator is
stored (`ObjectType` 4, residency count 1; object fields `UniqueIdWithinType` / pid from `ApiObjects`): the explicit
Evict / MakeResident / EnqueueMakeResident / SetResidencyPriority rounds (8 objects, 16 rounds) and a run 2 GiB over the
RTX 5080's 15,209 MiB local budget (270 × 64 MiB referenced every round, usage 17,295 MiB) stored nothing in any of
the five tables. The capture dialog has no residency option. Demotions / migrations / usage samples / snapshots
(`GameUsed`, `PhysicalPageUsed`: Xbox title memory) are `not-stored`; their row decoding is unverified.

**DirectStorage (T1.18).** All three runtime versions write the `DS14*` family; `DsQueue` / `DsBatch` / `DsRange` /
`DsWorkBlock` stay empty (P3S QueryDsQueueInfos: none). `DS14Queue.ProcessId` / `DS14File.ProcessId` are `Processes`
row ids. Operations are packed per queue like batch J1's ranges (instance id = row × 5000 + i), little-endian, a union
keyed by the type byte:
- `DS14QueueRange.Operations`, 97 B: ProcThreadId u64 @8, Timestamp i64 @16, type u8 @96 (PIX's DS14QueueOpMarkerType
  1..9); EnqueueRequest: RequestId @24, FileId @32, Offset @40, SourceSize u32 @80, UncompressedSize u32 @84, source /
  destination type / compression u8 @92-94; status ops: StatusArrayHandle @24, StatusIndex u32 @32, HRESULT @36
  (StatusCompleted); signal ops: FenceHandle @24, FenceValue @32; EnqueueBatch: fence @24/@32, NumRequests @40;
  set-event ops: EventHandle @24. Bytes 0-7 and 48-79 were zero in every record (batch correlation, cancellation
  tag, name, flags: P3S reports them 0 too).
- `DS14ProcessingRange.Operations`, 59 B: RequestId @0, ProcThreadId @8 (DirectStorage's worker), begin @16, end @24,
  type u8 @58 (DS14ProcessingOpMarkerType 1..13); FileIO: FileId @32, Offset @40; data stages: SourceSize @48,
  UncompressedSize @52, compression @56, destination @57; RequestCompleted: HRESULT @32.
GDeflate requests to a GPU buffer show GpuUpload + GpuDecompress (hardware decompression); memory destinations show
CpuDecompress (copy out of staging). Requests cancelled before Submit complete with 0x800703E3 and no
`DS14CancelledRequest` row; names, paths, status arrays and `DS14QueueHardware` were never stored.
`DS14ActivitySummary` (no PIX query reads it) is a telemetry snapshot: `TotalBytesRead` = whole rounds × the file
queue's 5,509,256 B, timestamped after the capture stop.

## Batch O (2026-11-20): device settings, screenshot planes, root-signature HLSL, power states, work-graph inputs, exports, Shader Analysis

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 32.0.16.1742, fixtures `fixture-gpu`,
`fixture-rt(-wg)`, `modern/fixture-modern`. The game capture was not used (no row needed it, and the
replays were paused for part of the batch).

- **X5 `acquire.d3d-settings`** (official): `IPixConnectionDocument::GetD3DSettings` →
  `IPixD3DSettings::GetDebugLayerSetting / GetDeviceSetting / GetDredSetting` for every documented id
  (10 / 9 / 5). Each answer carries PIX's value type and API constraint; PIX types DRED
  `PAGE_FAULTS` as APP_OPTION. No setter is called. Message break / mute have no SDK getter. The
  GUI reads them with `PIX_OP_GET_D3D_MESSAGE_BREAK_SETTINGS / _MUTE_SETTINGS` through the PIX API
  connection document cast to `IPixEngineRequest` (`ConnectionDocument.CreateEngineFromConnectionDocument`);
  a probe doing the same from a host answered `SetResponseCallback` with E_NOINTERFACE (with and
  without `Connect`, with the callback implementing IPixEngineResponse, -Response2, -Notification
  and -WindowService). Reported as `not_implemented`; the probe was not kept as product code.
- **G0.9 `gpu.screenshot-planes`** (official): `GetCapturedScreenshot` → 256×256 B8G8R8A8_UNORM,
  pitch 1,024. 2610.28's `GoldImageRequest` fills only `GoldImageType.Primary` from the same call
  and sets `PresentGpuId = GpuId.Invalid`, so the GUI never shows secondary / HDR / SDR planes and
  "Go to Present Event" is always disabled. The atom reports them as `unavailable` with that basis.
- **G1.9 `gpu.root-signature-hlsl`** (L2): `PIX_OP_GET_ROOTSIGNATURE_HLSL`, blob u64 API object id +
  `PixRootSigHlslFormat` (DEFINE / STATEOBJECT), answer one UTF-16 string, no replay needed.
  Root signatures resolve from the PIX API program state (PSOs) or the global root signature of
  `gpu.raytracing-state` / `gpu.work-graph-state` (`program-state` throws an invalid cast at a
  DispatchRays).
- **G5.6 `gpu.power-states`** (official): both `IPixGpuCaptureAnalysis::GetPowerStates` and the
  connection's per-adapter `GetPowerStates` return id 0 "Stable Power State" ("Uses D3D12's
  SetStablePowerState() API during playback") and id 1 "Default State" for the RTX 5080, the AMD
  iGPU and WARP. `PIX_POWER_STATE_ID_DEFAULT = 0`, so **every PIX analysis pix-cli starts runs
  under SetStablePowerState** unless a caller sets id 1. `SetPowerState(1)` returned S_OK.
- **G6.5 `gpu.work-graph-inputs`** (L2): bind points from `PIX_OP_GET_ACTIVE_RESOURCES_LIST`
  (default stage); for `PIX_BINDING_DISPATCHGRAPH_NODE_CPU_INPUT` / `_MLIR_PROGRAM_CPU_BINDING`
  the buffer viewer's opcodes with blob u32 Global ID + `PixGpuResourceSlot`; the answer is the raw
  bytes (no page-table header). Fixture: 4 bytes = 100.
- **G7.3**: `gpu.export-dds` is ours over G3.3 (all subresources in one API session, DX10 DDS).
  PIX's exports, probed in the L2 host: `PIX_OP_EXPORT_BVH` (blob u32 Global ID; the GUI's
  `BvhExportRequest`) → E_NOINTERFACE at the DispatchRays and at the TLAS build, also after a
  `WinPixAccelerationStructureRequest` view of the bound TLAS. `PIX_OP_SAVE_ALL_SHADERS` → without
  analysis E_PIX_ANALYSIS_NOT_RUNNING; with analysis PIX cancels it within 150 ms, raw or through
  its own `SaveAllShadersRequest`; nothing in the 2610.28 UI constructs that request. "Generate Full
  PDB": `DebuggerCommands.GenerateFullPdbWithoutEnc` never sends `PIX_OP_GENERATE_FULL_PDB`; the GUI
  prepends a comment to the shader's compiler options and applies a Mod (`ApplyModRequest`), i.e. a
  shader edit (G7.1, out of scope); the fixtures' shaders already carry full PDBs.
- **S1 `gpu.shader-analysis`** (official): `OpenShaderProfilingDocument` → `GetAdapters` lists 157
  offline-compiler adapters (AMD 154 in 22 families via `Adrenalin 26.10.1 - 32.0.21045.16010`,
  Intel BMG / LNL / PTL); NVIDIA offers none. `PixShaderProfilingPipelineDesc.Create(type, PSO)`
  plus `CompilePipelineState` with zero source shaders compiles the PSO's DXIL with the backend only
  (all 157 succeeded for the modern fixture's `ModernBindlessPso`). Static result: blocks with
  predecessors / successors / live-in / live-out, ISA text with offset, size and register counts,
  registers and allocation per register type (VGPR / SGPR on RDNA), the adapter's instruction
  category and type catalogs. `IPixShaderProfilingStaticInstruction` has no category or type id.
  The DXBC main fixture was not compiled (its shaders are SM 5.1).

### Flaky `CounterValuesFixtureTests.ApiValuesEqualPixtoolAndOracle`: GPU driver resets

Evidence (this machine, 2026-11-20 UTC):

- 18 loop runs (06:19–06:22) with a 50 ms process monitor: 3 failed. Two failure modes, both
  inside a burst of 7 `nvlddmkm` event 153 ("Error occurred on GPUID: 100"):
  (a) pixtool `save-event-list --counters`: "Replay: device has been removed (0x-7785fffa)" =
  DXGI_ERROR_DEVICE_HUNG 0x887A0006 during "Collecting 3 samples" (the NVIDIA-plugin counter), then
  `E_PIX_API_PLAYBACK_FAILED`; (b) pixtool: "GPU Plugin initialization failed: 0x81dd0100 ...
  unsupported by Perfworks", plugin disabled, exit 0, the `CTAs Completed` column silently
  missing, so the test saw `pixtool <null>, api 0`. Every burst in the window fell inside a run of
  this test; two runs that overlapped a burst still passed after 16–24 s instead of 4 s.
- In the failing windows no other PIX process existed (no pixtool, host, WinPixEngineHost or
  fixture app of any agent): the analysis lock held. The only overlap seen anywhere was a previous
  host's replay engine still exiting (< 250 ms) when the next engine started; run 6 hung with a
  0.9 s gap, so that is not the cause. L2 hosts' engines exited with their host within the 50 ms
  poll.
- Values: across 47 earlier API and 40 pixtool runs of this fixture, the five D3D pipeline
  statistics never varied except one API run at 03:25:02 that overlapped a burst and returned ok
  with CS Invocations 0 at the 64-thread Dispatch and nulls at a ResourceBarrier. `CTAs Completed`
  (NVIDIA hardware counter) never varied at draws / dispatches; at event 0 (a Signal, no work of
  its own) pixtool read 1 once (agent N, 06:33:08) and 0 37 times. The fixture-launching test
  `ProcessListShowsTheRunningFixture` ran `d3d12-fixture.exe` (rendering for 20 s) without the
  analysis lock, i.e. GPU work of ours could overlap another agent's counter replay.
- Later targeted runs (07:08–07:10, 20 s apart): pass / fail / pass; the failure overlapped 7
  nvlddmkm 153 events and one Application-log `LiveKernelEvent 141` (GPU timeout) and now surfaces
  as `replay.gpu_reset`. A plain analysis with no counters (`gpu.power-states`, 07:03:37) also
  overlapped a burst and a LiveKernelEvent 141 at 07:03:40. WER holds 37 `WinPixEngineHost.exe` APPCRASH reports (0xc0000005) from 00:19 to 06:59; the three checked
  against the process monitor (06:34, 06:41, 06:55) each coincided with a pixtool GpuPlayback engine exiting.
- nvlddmkm 153: 15 events in the 30 days before, 224+ on 2026-11-19/20, all during pix-cli test
  batches. Bursts also occur during replays that complete correctly.

Root cause: a GPU driver fault (engine reset / LiveKernelEvent 141) on this RTX 5080 / 617.42
machine while PIX replays, with PIX's NVIDIA Perfworks counter collection the most frequent
victim; the lock was not violated. Analyses always run under SetStablePowerState (G5.6). pix-cli's
share: an unlocked fixture app in one test (now holds the lock) and silent loss of data.
Changes: pixtool and host failures that overlap driver error events become `replay.gpu_reset`
(details: PIX's removal reason decoded from the signed hex, the driver events in the run window);
any host run that overlaps driver events carries warning `gpu.driver_errors_during_run`; a counter
requested by exact name and missing from pixtool's CSV is `counter.not_collected` with PIX's
plugin-failure line. The test fails with those precise states (no retry) and compares
`CTAs Completed` exactly only at draws / dispatches (presence elsewhere).

## Batch R (2026-11-20): TDR / DX dump document (D1–D10)

PIX 2610.28 (`WinPIX_release_2610.28001`). Static reads only: no replay, no analysis lock.

**Sources.** PIX 2610.28 ships `DxDmp.exe` (file version 1.0.2610.28001, a .NET apphost with
`DxDmp.dll`, `DxDmp.Core.dll`, `DxDmp.Core.Pix.dll`, all the same build), a documented CLI with one
command per PIX-UI dump section, `--output json`, `--full`, `--offset/--limit`, and an agent kit in
`Tools\DxDmp\agent-kit` (skill + knowledge base; read for semantics, not copied). Per rule 1 it is
the product source, a new official tier **DX** (provenance `source: dxdmp`, `provenance.dxdmp` with
the four files' versions; any other build fails closed with `host.not_admitted`, a missing file with
`dxdmp.missing`). The PIX API document (`IPixFactory::OpenDxDumpFileDocument` →
`IPixDxDumpFileDocument`, headers `PixApiDxDumpFile*.h`, C# `PixApiExtensionsDxDumpFile`) is the
independent oracle: pix-api-host request `dxdump.document` (same host conventions: one request per
process, absolute path, `--expect-build`). DxDmp itself loads pixapi.dll / WinPixEngineHostDll.dll
in-process (its error path prints native stack frames of both to stderr), so the two share PIX's
parser; their JSON / object shapes are produced separately. Neither started a `WinPixEngineHost`
process; every DxDmp run took 110–310 ms.

**Fixture.** `.local/fixtures/dxdmp/WinPixEngineHost-2026-11-20-07-18-48.dxdmp`, 9,592 B, SHA-256
321a6b4f…73619: a WER `D3DDeviceErrorDxDmp` written when a PIX replay of `fixtures/d3d12-fixture` hung
on the RTX 5080 (driver 32.0.16.1742). The header starts `mDpG` + u32 1 (empirical; `capture.info` now
reports kind `dx-dump`, and dump atoms refuse other kinds). Every atom copies the dump into its run
directory, re-hashes the copy after DxDmp ran (`provenance.dumpCopy.unchangedAfterRun`) and checks the
caller's file; the fixture hash was unchanged after all runs.

**What each section showed** (atoms `dump.*`, paged where DxDmp lists):

- **Summary (D1, `dump.summary`)**: crash type `hang`, bucket "Device Hang (TDR)",
  `D3D12_DEVICE_ERROR_DEVICE_HUNG`, application "PIX" 0.0.0.0, adapter RTX 5080 / 0x10DE / 0x2C02,
  fidelity "NoOverhead overhead, NotSupported driver -- Minimal dump", driver blob `absent` (hResult
  0x80070057, UMD / KMD blob 0 B). Brief and detailed text equal the API's `GetBriefSummary` /
  `GetDetailedSummary`; bucket, error code, GUID, version and creation time equal the API.
  `documentationLink` is "" in DxDmp and a null pointer in the API: reported null.
- **Content map**: DRED absent, Page Faults absent, Shader Waves absent, Resources "12 resources",
  API Objects "68 objects", Queues / Events **unknown** (present false), GPU State absent, GPU Status
  absent, Application Blobs absent, D3D12 Journal "4 entries".
- **Journal (`dump.journal`)**: 4 entries (2× 0xC000000D "Escape", 2× 0x80070002
  "D3DShaderCacheRegistration: Registry Error", thread 41156); DxDmp calls the code `category`; equal
  to the API's `GetD3DJournalEntries` (code, message, thread, tick count).
- **Resources (D6, `dump.resources`)**: 12, in the same order as the API resource collection, with
  equal names, GPU VA, size, dimension and format. Named: FixtureConstants (256 B buffer),
  FixtureOffscreenRT, FixtureBackBuffer1, FixtureTriangleVB (60 B), FixtureCheckerTex (64×64 RGBA8 in
  the API desc), FixtureDepth (D32_FLOAT), FixtureComputeOut, all names from main.cpp; 5 unnamed
  buffers (PIX replay internals). Textures carry VA 0 and size 0 in both sources (reported
  `addressRange: absent`, not 0); DxDmp's `state` is "" for all (reported null). `--address
  0x925A010` resolves to FixtureConstants; DxDmp then sets `isFaultingResource: true` on the match
  although nothing faulted (false in the unfiltered list), so the flag means "covers the queried
  address" there and the atom says so. No resource events: the API's `GetEvents` returns an empty
  collection for every resource and DxDmp has no event field, so the "resource event timeline" half of
  D6 has neither content nor a DxDmp path.
- **API objects (D7, `dump.api-objects`)**: 68 = API; ids 0–67 equal the API's `GetApiObjectId`,
  types equal (`COMMAND_QUEUE` ↔ `PIX_API_OBJECT_TYPE_COMMAND_QUEUE`). Fixture names: FixtureAllocator,
  FixtureTrianglePSO / FixtureComputePSO (STATE_OBJECT), FixtureRootSignature, FixtureFence plus the 7
  resources. Absent under main.cpp names because the replay creates its own objects: FixtureDevice
  ("PIX D3D12 Replay Device"), FixtureDirectQueue ("PIX D3D12 Replay Queue", plus a compute replay
  queue), FixtureCommandList, the three descriptor heaps, FixtureBackBuffer0, FixtureCheckerUpload.
- **File details (D9, `dump.file-details`)**: file metadata, application, device config (Flags
  1073742080 = 0x40000100: `SHADER_INSTRUMENTATION_ENABLED` plus bit 0x40000000, which SDK 10.0.26100
  does not name; no debug layer, GBV or DRED flags; SDK version 620; 1 experimental feature), driver
  config NO_OVERHEAD (0x1), feature caps (supported by OS, tier `notSupported` = API
  `D3D12_DUMP_FILE_DRIVER_TIER_NOT_SUPPORTED`), adapter (driver "32.0.16.1742" = the API's u64
  9007199255791310 read as four 16-bit fields; budgets equal), OS 10.0.26100 Workstation, CPU (Ryzen
  9 9950X3D, 16 / 32), memory (DDR5 4800). DxDmp omits fields the API has: OS update build revision
  (9457), CPU vendor / family strings, adapter preemption granularities.
- **Absent sections**: `dump.page-faults`, `dump.waves`, `dump.blobs`, `dump.dred`, `dump.gpu-state`
  (tables and status), `dump.shader` → `state: absent`, items / total null. `dump.queues` and
  `dump.events` → `unknown`. `dump.blobs --out-dir` writes nothing and does not create the directory.

**Absent vs empty (rule 9).** DxDmp answers `{"items": [], "totalCount": 0}` for page-faults, waves,
queues, events and blobs whether the section is absent, unknown or truly empty; `summary` prints
`waveCount: 0`, `faultingWaveCount: 0` for the absent waves and `queueCount: null` for unknown queues;
`events --queue 5` answers `[]` for a queue that does not exist; `shader` and `shader-fault-locations`
print a plain sentence ("No shader wave data is available…") with exit 0 even under `--output json`.
pix-cli classifies every section from the summary content map (`DumpSection`): `absent`
(availability "absent"), `parse_failed` ("parse-failed", the agent kit's corrupt-driver-blob case),
`present` / `empty` (present, using DxDmp's unfiltered count; a filtered query never turns a present
section into empty), `unknown` (anything else, including "unknown" with an empty list; a non-empty
list overrides it with warning `dump.content_map_disagrees`). Only present and empty sections carry
totals and items; the others keep DxDmp's empty answer as `dxdmpReturned` evidence. A content-map
count that differs from DxDmp's total is warning `dump.count_mismatch`. DxDmp's "(unnamed)"
placeholder becomes name null (the API returns null for some unnamed objects and "" for others); the
shown text stays in `nameAsShown`. The PIX API is not a better presence oracle: driver-blob sections
fail with 0x8ABC0006 (PixErrorCode `E_PIX_GPU_PLUGIN_NOT_FOUND`: queues, page faults, GPU state
tables, waves; shader debugging capabilities NONE), but application blobs return an empty collection
and DRED returns version `D3D12_DRED_VERSION_1_3` with 0 breadcrumb nodes and page-fault VA 0, i.e.
absent looks like empty there. A truncated file fails `capture.invalid` with `E_PIX_DUMP_TRUNCATED`
(0x8ABC0062); 0x8ABC0063 is `E_PIX_DUMP_CORRUPT`.

**Identity.** Every result carries `dumpKey` (SHA-256, bytes, PIX build, DxDmp file version). API
objects are keyed by DxDmp's id (= API object id). DxDmp gives a resource no object id; a resource is
(dumpKey, list index, name). The API's resource collection reports ids such as 2328465095024 that do
not match the API-object collection's ids (56–67) for the same names, so no join by id was made.

**Open gaps.** D2–D5, D8 and D10 are `fixture-ready`: their atoms exist and their absent / unknown
path is verified, but this dump has no content for them. A rich dump needs a driver that implements
D3D12 dump collection (tier 1 / 2, MEDIUM / HIGH overhead or individual content options) or DRED
enabled before the hang (DRED is runtime data, independent of the driver tier); this RTX 5080 driver
reports tier NotSupported. Not offered by DxDmp and so not in the atoms: wave lanes and variables (D4
autos), resource event timelines and allocations near a fault (D3 / D6), per-queue hardware statuses
beyond what `queues` prints (shape unknown: no queue in the fixture). The PIX API exposes those
(`IPixShaderWave::GetLanes / GetVariables`, `IPixPostmortemResourceEvent`,
`IPixPostmortemQueueInfo::GetHardwareStatus`) and is the next tier once a rich fixture shows DxDmp
lacks them. DxDmp's queues, events, waves, page-faults, gpu-state and shader JSON is passed through
unchanged until a fixture shows its shape.


## Batch S (2026-11-20): driver faults as inconclusive tests; power-state A/B (stopped by the user)

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 617.42 (32.0.16.1742), fixtures
`fixture-gpu`, `fixture-rt`.

### Test outcome for GPU driver faults

xUnit 2.9 has no dynamic skip, so the test assembly runs on `GpuFaultAwareTestFramework`
(`tests/PixCli.Tests/GpuFaultInconclusive.cs`): the stock xUnit runners, except that every test
case gets its own ledger and message bus (the mechanism Xunit.SkippableFact uses per test case).
Every pix-cli call of a test goes through `PixRun.Run`, which records the envelope and the call's
UTC window. A failed test becomes **skipped** with reason `inconclusive: GPU driver fault: ...`
only when one of its own pix-cli results carries `gpu.driver_errors_during_run` (warning) or
`replay.gpu_reset` (error) with `gpuDriverEvents.state = present` and at least one event inside
that call's window (3 s slack; pix-cli queries 2 s around the PIX process). The reason names the
operation, code, provider, event id and time; the result output holds the evidence JSON, the
original failure message and stack. A failure without such evidence stays failed, evidence outside
the window does not count, nothing is retried, and a passing test with evidence stays passed.
`PerfTestSupport.DataWithoutGpuDriverErrors` keeps refusing to compare values from a run with
driver errors; that refusal is now reported as inconclusive. The summary counts them as Skipped.

Product fixes found while doing this (all hit during the A/B below):

- `ApiHostRunner` put one `gpuDriverEvents` node under both `details.invocation` and `details`; the
  second parent threw `InvalidOperationException`, so **every** evidenced host failure surfaced as
  `internal.error` ("The node already has a parent") instead of `replay.gpu_reset` (11 runs).
- Mid-fault the NVIDIA GPU plugin fails to initialise inside StartAnalysis, so a valid counter is
  `counter.not_found` ("No GPU counter named 'CTAs Completed'", 4 runs) and occupancy is
  `feature.unsupported_by_adapter` (3 runs); a PIX call can fail with `api.call_failed`
  0x887A0006 (DXGI_ERROR_DEVICE_HUNG). With driver events in the run window these, too, are now
  `replay.gpu_reset` (PIX's own error kept in `details.hostError`); without events the host code
  stands.
- Failure envelopes now keep the warnings gathered before the failure (`gpu.driver_errors_during_run`
  was dropped when a later step threw, e.g. `counter.not_collected`).

### `--power-state <id>` on replay atoms

Every atom that takes `--analysis-flags` (all API-host analyses except `gpu.power-states`, which
keeps `--set-power-state`) takes `--power-state <id>`: the host calls
`IPixGpuCaptureAnalysis::SetPowerState(id)` right after `StartAnalysis` (official PIX API;
effectful, session only), reports it as `provenance.apiHost.analysisPowerState` (id, HRESULT) and
`provenance.powerState`, and fails the request (`replay.power_state_failed`, or
`replay.device_removed` for a DXGI removal HRESULT) instead of running at a state the caller did
not ask for. The default is unchanged (PIX's start state, id 0). Limits: the SDK has no way to set
a power state before `StartAnalysis`, so StartAnalysis's own initial playback (and the GPU plugin
initialisation inside it) always runs at id 0; pixtool has no power-state option, so
`gpu.recapture` (pixtool `recapture-region`) and L2-host atoms could not be put under id 1.
Manipulation check (nvidia-smi, 100 ms, 2 occupancy runs each): graphics clock under id 0 dipped to
2,287 MHz, under id 1 it stayed at 2,632–2,707 MHz (memory 15,001 MHz and P0 in both).

### A/B: power state 0 vs 1 (incomplete: stopped by the user)

Method (`tools/probes/power-state-ab/run-ab.ps1`, `analyze-ab.ps1`): three API-host replays that
had faulted before, `gpu.counter-values` on `fixture-gpu` and on `fixture-rt` (six counters incl.
NVIDIA `CTAs Completed`) and `gpu.occupancy` (collect) on `fixture-rt`; condition ps0 = no option
(PIX's start state 0, Stable Power State), ps1 = `--power-state 1` (Default State). One pix-cli
process per run, sequential under the analysis lock, the two conditions shuffled inside each pair,
2 s pause. Each event-log entry is attributed to the run whose [start, next start) holds it: System
`nvlddmkm` (153), `Display` 4101, Application `LiveKernelEvent` P1 141 (WER logs each twice;
counted once per Report Id) and `Application Error` 1000 for WinPixEngineHost. A run is
"faulted" with at least one such entry. Block 1 (12:58–13:16 UTC) ran 40 rounds; block 2
(seed 777, from 13:18 UTC) was **stopped by the user after 6 rounds** (repeated black screens:
the driver resets are visible to the user, who did not agree to them). The run in flight at the
stop (block 2, round 7) logged 4 nvlddmkm 153 at 13:21:01.9 and is unrecorded.

| Operation | ps0 faulted runs | ps1 faulted runs | nvlddmkm 153 ps0 / ps1 | LKE 141 ps0 / ps1 | failed runs ps0 / ps1 | Fisher p |
|---|---|---|---|---|---|---|
| counter-values fixture-gpu | 2/46 | 10/46 | 13 / 51 | 1 / 4 | 2 / 9 | 0.027 |
| counter-values fixture-rt | 5/46 | 5/46 | 27 / 25 | 2 / 4 | 2 / 5 | 1.0 |
| occupancy fixture-rt | 6/46 | 1/46 | 28 / 7 | 4 / 2 | 4 / 0 | 0.11 |
| all | 13/138 (9.4%) | 16/138 (11.6%) | 68 / 83 | 7 / 10 | 8 / 14 | 0.70 |

No `Display` 4101 and no WinPixEngineHost crash (no Application Error 1000, no new CrashDumps
file) in any run; no wrong counter value at the fixture oracle (PS 8,192 / CS 64) in an ok run;
no PIX process was ever left behind. WER wrote **no new** `WinPixEngineHost-*.dxdmp` during
the batch (the only one remains `WinPixEngineHost-2026-11-20-07-18-48.dxdmp`); the TDRs left
`LiveKernelReports\WATCHDOG` reports instead. Whole session (12:55 UTC on, incl. the clock check
and the in-flight run): 163 nvlddmkm 153 events, 18 distinct LiveKernelEvent 141 reports.

Phase: in every faulted run the first driver event came 2.6–4.3 s after the call started, while a
clean run takes 1.2–2.1 s in total and StartAnalysis 0.7–1.5 s, i.e. the GPU hung within about the
first 2 s (Windows' TDR delay) of the run. 8 faulted runs show StartAnalysis itself lasting
2.9–8.4 s (in 2 of them, both ps1, `SetPowerState(1)` then returned DXGI_ERROR_DEVICE_HUNG) and 7
more lost the GPU plugin, which initialises inside StartAnalysis: those 15 of 29 faults happened
**before** id 1 could be applied.

Verdict: inconclusive, leaning no. Pooled, the fault rate under id 1 is not lower (16/138 vs
13/138, p = 0.70); the two significant-looking per-operation differences point in opposite
directions (counters on fixture-gpu worse under id 1, occupancy better) and do not survive a
three-way correction. The A/B also cannot test the hypothesis for the dominant fault phase,
because StartAnalysis always replays at id 0 and most faults fall in or right after it. No
default was changed.

## Batch U (2026-11-20): an Agent on a real game capture (DLSSRR-ON / -OFF)

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 617.42, captures
`game-2610/DLSSRR-ON.wpix` and `DLSSRR-OFF.wpix` (RTX 5070 Ti, so every replay used
`--analysis-flags ignore-incompatibilities`), workspace `.local/ws`. The Agent used only pix-cli
operations: 150 calls, 22 replays of the game (6 `gpu.resource-batch`, 4 `gpu.pixel-history`, 2
`gpu.shader-exceptions`, 2 `gpu.mesh`, one each of `gpu.shader-disassembly`, `gpu.shader-debug`,
`gpu.pso-usage`, `gpu.shader-references`, `gpu.warnings`, `gpu.indirect-args`,
`gpu.acceleration-structure`, `gpu.dxr-invocations`); everything else had a static path. No
`gpu.driver_errors_during_run`, no `replay.gpu_reset`, no new `WinPixEngineHost-*.dxdmp`. No counter,
occupancy, high-frequency-counter, Dr. PIX, recapture or power-state work was run. One hand step (a
float4 diff of two light buffers) shows a gap (U9). Case write-up: `.local/dlssrr-case/` (not in Git).

### Case facts established with pix-cli

- **Render targets are stored bottom-up.** Texture row y is screen row 1079 − y (1080p). Batch I's
  "wall" and "floor" boxes were screen boxes applied unflipped to texture coordinates, so its "floor"
  numbers describe the upper wall; the claim that the floor's pink is in RR's specular input is withdrawn.
- **Fireflies.** `gpu.pixel-history` works on compute-written UAV textures: the speckle texel 899,495 of
  `_ReflectionTracedBuffer` is written by Dispatch 2782 (`RaytracingDeferred`), which copies
  `_RTGbufferSceneColor` from DispatchRays 2779 (5.50, 2.72, 5.38; hit distance 10.4). OFF traces as many
  (wall region: 1,514 texels with mean > 1 vs ON 1,311); OFF's ReflectionResolve 2698 + TemporalAccumulation
  2704 leave 37 (one firefly 7.69 → ~1.0 → ~0.1); ON's PrepareDLSSRRGuideBuffers (2823) keeps 1,246 for RR:
  its only clamp is [0, 65504] (`gpu.shader-disassembly`), and `gpu.shader-debug` thread (970,250) shows it
  copying a traced neighbour's firefly into an untraced texel. The deferred lighting draw composites the same
  unfiltered reflection into RR's colour input (OFF binds `_ReflectionDenoisedBuffer` at that slot).
- **Floor pink** is a frame difference, not RR: the carpet has no RT reflection in either capture; OFF's
  lighting draw 2732 adds pink (0.058, 0.017, 0.056), ON's 2849 blue (0.011, 0.012, 0.034); their 17,568-byte
  light buffers differ in 297 of 1,098 float4s, and ON's previous frame (frame-start contents) was pink there.
- **RR's output is not replayed:** `_DLSSRRTarget_3840x2160` is byte-identical before and after
  `nv.ngx.dlssd.Evaluate` in replay (`gpu.texture-compare`); OFF's DLSS-SR is the same.

### Game validation of fixture-closed rows

Each row's cell now carries a "DLSSRR-ON (batch U)" clause. Agreed with another atom: G0.9 (= pixtool
screenshot, 4K), G1.2 (= resource history), G1.4 (instances resolve to events), G1.6 (= PIX's expansion and
the DispatchRays width), G1.7 (= G1.8's per-queue counts), G2.1 / G2.7 / G2.8 (PSO 92181 and CS 1846 → GID
2823 only), G2.3 (root signature = shader declarations and `gpu.bindings`), G4.2, G6.1 (TLAS = bound SRV),
G6.2 (records = `gpu.bindings` stage counts), G6.3 (ClosestHit + Miss = launch width minus 15). Wrong on the
game, now fixed or marked: **G4.1** (indexed draws listed no positions: PIX's mesh info has VertexCount 0;
fixed, basis stated, `maxIndex` added) and **G4.4** (every DXBC invocation stopped at a comparison mask
0xFFFFFFFF that PIX flags as NaN; now `hitKind all_ones_mask`, status "verified, partial"). Open
disagreements: G2.5 sampler MinLOD / MaxLOD (PIX API 0 / 0 vs heap view −FLT_MAX / FLT_MAX), G2.3 root CBVs
and G6.2 table buffers that live in heaps (PIX API InvalidCastException and a garbage size; L2 names the heap).

### Fixes made in this batch

- `gpu.resource-batch` (PIX API host `gpu.resource-bytes-batch`): up to 32 (Global ID, resource,
  subresource, before/after[, view format]) reads in one analysis session; per read the bytes, footprint and
  `.texture.json` sidecar of `gpu.resource`, optional `--pixel` values; a read PIX refuses stays on its item, a
  device removal stops the batch. Game: 7 RGBA16F 1080p reads in 29 s (StartAnalysis 12.5 s, 1.4 s for the
  first read, ~30 ms for each next one) where `gpu.resource` takes ~30 s per read; this batch read 41
  subresources in 6 replays instead of 41. Tests: `ResourceBatchReadsEqualSingleReadsInOneSession` (fixture,
  4 reads incl. a buffer = `gpu.resource` oracle values), `ResourceBatchReadSpecIsStrict`.
- `gpu.texture-stats --exclude-at-least t` (sentinel filter, excluded count reported) and `--pixel` (decoded
  texel values from an artifact). Test: `ExcludeAtLeastDropsSentinelTexelsAndPixelValuesAreRaw`.
- `gpu.mesh`: indexed draws list the position buffer's vertices with the basis stated, `indices.maxIndex`
  (game 1800: 1,278 vertices, maxIndex 1,277). No fixture has an indexed draw.
- `gpu.shader-exceptions`: `hitKind` (`all_ones_mask` / `float_nan_or_inf`) and
  `counts.nanOrInfAllOnesMask`. Game 2823: 2 of 2 marked; fixture-fault's two hits stay
  `float_nan_or_inf` (`FaultVariantNanAndInfThreadsAreFound`).

### Gap list (ranked by severity for bug localisation)

| # | What the Agent needed | What it did instead | Cost | Severity | Smallest fix |
|---|---|---|---|---|---|
| U1 | Map screen / screenshot regions to texture coordinates | Rendered the colour target, saw it upside down, flipped by hand; batch I had silently used unflipped boxes | one wrong conclusion carried for a whole batch | high | done (batch W): `gpu.orientation` measures a target against the screenshot (DLSSRR-ON `_CameraColorAttachment` flip_y 0.77, margin 0.50); `--origin screen` on texture-stats / -render / -compare, `gpu.resource` / `-batch --pixel`, pixel-history (-batch), only when asserted. Was: `--origin screen` (flip y) on texture-stats / -render / -compare / `--pixel` / pixel-history, plus a check of render-target orientation against the screenshot (both are in pix-cli) |
| U2 | Know that work is missing from replay (NGX evaluate) before trusting replay reads | Found the RR target by bindings of the next draw, then compared before/after bytes | 3 calls, 1 replay | high | done (batch V): `gpu.marker-work` flags no_shader_work / no_gpu_work, hasDrawOrDispatch, recorded non-work calls, vendor-extension calls in the subtree and (`--cpu-timeline true`) in the CPU Timeline, the legacy-marker prefix split off; 19253 = no_shader_work, 0 extension calls recorded. Still open: the replay-read warning after such a marker |
| U3 | Many resources / events per replay | One `gpu.resource` per read (~30 s and one StartAnalysis each) | 41 reads would have been 41 replays | high (TDR exposure) | done (batch W): `gpu.pixel-history-batch` and `gpu.shader-debug-batch` (pix-l2-host `gpu.l2-batch`: one open + StartAnalysis, per-item results and errors); `gpu.bindings` mostly needs no replay; d3d-state not batched. Was: done: `gpu.resource-batch`. Still open for L2 atoms: one PIX open + StartAnalysis per `gpu.pixel-history` / `gpu.bindings` / `gpu.shader-debug` call (25–45 s each); a multi-resource pixel-history and an L2 request batch are next |
| U4 | Match passes and resources between two captures (ON vs OFF) | Matched by marker names, PSO names and resource names by hand (object ids differ: 63638 vs 66580) | ~20 calls | high | done (batch V): `gpu.match --a --b` (events by name + tree position, resources by name + desc, PSOs by co-binding + unique name; evidence, only-a / only-b / ambiguous) |
| U5 | Which buffer a root CBV / shader table really is | Got InvalidCastException + a garbage size (PIX API) or a heap id (L2) | dead end | medium | done (batch W): heap-backed views and shader tables report the heap, the offset (GetBufferLocationOffset / DispatchRays start address / 2^64 - wrapped size) and the covering placed resource from gpu.heaps; wrapped sizes are null with the raw value. Was: report `heap_backed` with the heap id instead of an error; resolve to the placed resource when the GPU VA offset is known; fix `gpu.bindings` sizeBytes (2^64 − offset) |
| U6 | NaN/Inf in a DXBC shader | Every invocation stopped at a comparison mask | 168 s for 16 invocations, all false | medium | done: marked `all_ones_mask`. Next: skip-and-continue past masks (bounded) |
| U7 | VS input of an indexed draw | Positions total 0 | 1 replay | medium | done (batch W): the draw's parameters from ApiCallData; PIX's index bytes are already the draw's range (StartIndexLocation applied by PIX, checked against a PIX API read); positions = BaseVertexLocation + [minIndex, maxIndex]. Was: done: buffer-order positions + maxIndex. Next: apply BaseVertexLocation / StartIndexLocation from the draw's parameters |
| U8 | Statistics without sentinel texels; a texel's value from an artifact | 1×1 regions; sentinel 65,024 dominated means | minutes | medium | done: `--exclude-at-least`, `--pixel` |
| U9 | Compare two buffers (light data ON vs OFF) | Read both with `gpu.resource-batch`, diffed float4s in Python | 2 replays + hand code | medium | done (batch V): `gpu.buffer-compare` over two artifacts with an element format, stride and offsets; `.buffer.json` sidecars for buffer reads |
| U10 | Resource usages in a Global ID range | Paged all 373 usages of `_CameraColorAttachment` | 2 × 13 s | medium | done (batch V): `gpu.resource-history --from-global-id / --to-global-id` |
| U11 | Which compute thread wrote a texel (to debug it) | Pixel history names the dispatch but not the thread; ExecuteIndirect over a compacted list hides the mapping | not done | medium | none in PIX; proposal: debug the dispatch's threads whose output address matches (needs a UAV-write trace PIX does not offer) |
| U12 | All steps of one shader-debug trace | The CLI pages steps, each page re-runs the trace; the full list is only in the host response file | 46 s per page | low | done (batch W): every trace writes `stepsArtifact`; `gpu.shader-debug --steps-artifact` pages it without a replay. Was: write the full step list as a run artifact and page from it |
| U13 | Bounded acceleration-structure output | `gpu.acceleration-structure` returned all 902 BLAS (889 KB) | — | low | done (batch V): `--max-bottom-level` / `--bottom-level-cursor`; game run pending (replays) |
| U14 | Subtree of a marker; marker-tree diff of two captures | Paged the whole event list (42 calls, 6 s) and walked it in Python | 6 s | low | done (batch V): `gpu.events --subtree <index> [--subtree-depth]`; marker-tree diff = `gpu.match --view marker-tree` |
| U15 | Engine gone when the CLI returns | `WinPixEngineHost.exe` was still listed right after 5 of 13 L2 replays; gone within ~5 s | none observed | low | done (batch W): bounded wait (15 s, then end) for the host's own WinPixEngineHost.exe children, in provenance as `engineTeardown` (no lingering engine seen in batch W). Was: bounded wait for the engine's exit in the L2 host teardown (rule 8) |
| U16 | Sampler LOD range | PIX API and heap view disagree | — | low | done (batch V): `gpu.descriptor-heaps` crossCheck lists both sources per sampler field with agreement |
| U17 | Descriptor-heap cross-check on a two-heap binding set | `crossCheck.agreeing 0 of 20`: SRV/UAV indices of the other heap counted as disagreeing | — | low | done (batch V): other-heap-type and out-of-range bindings counted as notApplicable |
| U18 | Warnings that point to CPU Timeline rows | Links stay text (`#93240 (CPU Timeline)`) | — | low | done (batch V): `gpu.warnings --resolve-cpu-links` (cached / true / false) attaches the CPU Timeline row |
| U19 | Pipeline view of a DispatchRays | `gpu.state` → `state.unavailable` | — | low | done (batch V): recovery action naming `gpu.shader-tables` / `gpu.bindings` / `gpu.acceleration-structure` |

## Batch V (2026-11-20): static / wrapper gaps from batch U (U2, U4, U9, U10, U13, U14, U16–U19)

PIX 2610.28 (`WinPIX_release_2610.28001`), workspace `.local/ws-agentV` (deleted afterwards), captures
`game-2610/DLSSRR-ON.wpix` / `DLSSRR-OFF.wpix` and the fixtures. **No replay of any kind**: only PIX API
static document reads (event lists, resources, program state, descriptor-heap bindings) and L2 requests
PIX answers without an analysis (`gpu.descriptor-heaps`, `gpu.cpu-timeline`, both `startAnalysis: false`),
under the usual `pix-cli-pix-analysis` lock. Another agent was the sole GPU user.

### Added

- **`gpu.events --subtree <index> [--subtree-depth n]`** (U14): the root and its descendants in event
  order, depth-bounded relative to the root, paged, combined with the other filters; `subtree` reports the
  root, the subtree's event and work-item counts. DLSSRR-ON 19253 (`nv.ngx.dlssd.Evaluate`): 91 events,
  89 work items, in one call instead of paging the 20,896-event list.
- **`gpu.match --a <capture> --b <capture>`** (U4, U14; wrapper over the PIX API, no replay). Views
  `summary`, `events`, `work-items`, `resources`, `psos`, `marker-tree`; filters `--status`,
  `--name-contains`, `--a-id` / `--b-id`; paged. Rules (each pair carries its rule as evidence):
  - events (markers and work items = events with children or a Global ID; state calls are not
    matched) top-down under paired parents by exact name: once on each side → `unique_name`; n times on
    each side → `ordinal_equal_count`, but only when every k-th pair follows the same number of uniquely
    named siblings on both sides; different counts → every candidate `ambiguous` (candidates listed);
    absent on the other side → `only-a` / `only-b`; descendants inherit (`parent_only_in_a`,
    `parent_ambiguous`, ...).
  - resources by exact debug name (unique on both sides), else name + `D3D12_RESOURCE_DESC` unique within
    the name on both sides (`name_and_desc`), else ambiguous; unnamed resources counted, not matched.
  - PSOs from a new static PIX API host request `gpu.work-item-pipelines` (GetProgramState → generic
    pipeline → pipeline state at every shader work item, cached per capture; the PIX API has no PSO
    inventory): `co_bound` when every paired work item binding psoA binds psoB and vice versa and the
    names are equal; co-bound with another name or several partners → ambiguous; the remaining PSOs pair
    by a name unique on both sides.
  - marker-tree diff: markers by full marker path, counts per side, `both` / `only-a` / `only-b`;
    the summary lists the outermost one-sided paths.
  DLSSRR-ON (A) vs -OFF (B), cold workspace 36 s (two capture copies 3.3 s each, three static host
  requests per side), then 0.2–2.7 s per view:
  | Oracle (batch U) | gpu.match |
  |---|---|
  | DispatchRays ON 2779 ↔ OFF 2654 | paired, `unique_name` under paired ExecuteIndirect 17679 ↔ 17709 |
  | `_ReflectionTracedBuffer` obj 63638 ↔ 66580 | paired, `unique_name`, desc equal |
  | RaytracingDeferred 2782 / 2806 ↔ 2657 / 2681, DeferredLighting 2849 ↔ 2732 | paired (unique_name / ordinal_equal_count) |
  | OFF-only Reflection Denoising pipeline | marker tree only-b: `… / ExecuteRenderGraph / Reflection Denoising` (also `DLSS`, `_ReflectionCamera`) |
  | ON-only "DLSS RR Prepare Guide Buffers" | only-a (with `DLSS_RR`, `Render GI Shadowmap`, `GPUCulling_MainLightGIShadow_4353`, `PlayerEndOfFrame`); 2823 and PSO 92181 only-a |
  Totals: events 1,917 paired / 389 only-a / 192 only-b / 2,721 ambiguous (work items 1,570 / 376 / 170 /
  2,663: mostly batched draws whose counts differ between the frames); markers 347 / 13 / 22 / 58;
  marker paths 281 both (10 with different counts), 11 only-a, 21 only-b; resources 74,143 paired,
  33,003 ambiguous (e.g. 6,376 `Sprite-Mesh-VB`), 325 / 214 one-sided; PSOs 332 paired, 282 ambiguous,
  14 / 14 one-sided (500 / 474 PSOs bound at shader work items; 2 work items per side without a generic
  pipeline: the DispatchRays and one other).
- **`gpu.resource-history --from-global-id / --to-global-id`** (U10): inclusive bound on the listed usages;
  `globalIdRange` gives in-range and total counts; the reconciliation stays over the whole resource.
  `_CameraColorAttachment_1920x1080_R16G16B16A16_SFloat_Tex2D` (63623): 373 usages (= batch U), 66 in
  2800..3100, in one call (14 s, the host scan is unchanged).
- **`gpu.acceleration-structure --max-bottom-level` (default 32) / `--bottom-level-cursor`** (U13): pages
  `bottomLevel` like `instances` (exact total, items keep PIX's BLAS index that `instances[].blasIndex`
  refers to, `nextCursor`). The atom replays, so the game check (902 BLAS) is left to the GPU agent;
  paging is unit-tested (`BottomLevelPagesLikeInstances`).
- **`gpu.buffer-compare --a-artifact --b-artifact --format <float|uint|int|half>[2-4]`** (U9; wrapper,
  starts no PIX process): `--stride`, `--offset`, `--b-offset`, `--count`, `--abs-tolerance` (float formats;
  default exact per-component bits); element counts per side, differing / equal, only-in-A / only-in-B,
  trailing bytes, padding differences, per-component differing counts and max |a−b|, differing index
  ranges, paged differences with both values (NaN / Inf as strings). `gpu.resource` and
  `gpu.resource-batch` now write a `.buffer.json` identity sidecar (capture, event, resource, before/after,
  SHA-256) for buffer reads; a sidecar is verified, a file without one has identity `unknown`. Oracle on the
  batch U artifacts (no sidecar; no new replay): ON obj 1534 after 2849 vs OFF obj 185 after 2732 →
  **297 of 1,098 float4s differ** (= batch U's hand diff), 58 ranges, element 0 = (70.1, 98.6, 220.1,
  220.1) vs (2000, 146.5, 617.8, 2000).
- **`gpu.marker-work`** (U2): per marker `hasDrawOrDispatch`, `flags` (`no_gpu_work`, `no_shader_work`,
  `vendor_extension_calls_recorded`), `recordedNonWorkCalls` / names (leaf calls without a Global ID),
  `vendorExtensionCallsRecorded` / names (call names starting with NvAPI, NGX, AGS, AmdExt, INTC, ...),
  `markerName` with PIX's `<deprecated - use pix3.h instead>` prefix split off (PIX shows it for markers not
  written in the pix3.h format), and with `--index … --cpu-timeline true` the same vendor scan over PIX's
  CPU Timeline (frame-wide; L2 static, cached). DLSSRR-ON 19253: `no_shader_work`, 85 barriers, 2
  ClearUnorderedAccessViewUint (3100, 3101), 2 CopyBufferRegion, 1 non-work call (OMSetBlendFactor), 0
  vendor extension calls in the event list and in all 94,683 CPU Timeline events (the CPU context holds
  only D3D12 device / queue calls: SetAnsiName, ModifyDescriptors, Create*, ExecuteCommandLists, ...).
  **PIX records nothing of NGX's work except the legacy-format marker and the barriers / clears / copies
  NGX issued through the title's command list**; the list mode finds 16 outermost no-shader-work markers
  (`DLSS_RR` 19249 among Setup / Clear / Readback passes), so the flag is a fact to combine, not a verdict.
- **`gpu.descriptor-heaps` cross-check** (U16, U17): the requested heap is classified from its rows
  (`sampler` / `cbv_srv_uav` / `unknown`); bindings of the other heap type or with an index beyond the
  heap's rows are `notApplicable` (not disagreements); indices not probed are `notProbed`. Sampler bindings
  are compared field by field with both sources kept (`pixApi` = GetSamplerDesc, which the PIX API host now
  returns per sampler binding; `descriptorHeapView` = PIX's heap row; enum prefixes stripped, numbers at the
  heap view's 6-digit precision, FLT_MAX). DLSSRR-ON 2823: heap 41319 → sampler heap, 20 SRV/UAV bindings
  not applicable (batch U: "0 of 20 agreeing"), sampler index 5: 8 fields agree, **MinLOD 0 vs
  -3.40282e+38f and MaxLOD 0 vs FLT_MAX** disagree (both reported, neither preferred); heap 41320 →
  cbv_srv_uav, 20 of 20 agree, the sampler not applicable. `gpu.state`'s note says its LOD values are the
  PIX API's.
- **`gpu.warnings --resolve-cpu-links cached|true|false`** (U18): cells linking to a CPU Timeline row
  (`EVENT_LIST_BY_QUEUE_ID`, cpu engine context; PIX's `queueId` there is the row index) get
  `cpuTimelineEvent` (index, name, parent, Global ID, Moment, parsed API call) from `gpu.cpu-timeline`'s
  cached static answer (`cached`, default: only if this workspace has it; `true`: run it; `false`: off),
  with `cpuTimelineLinks` counts (resolved / notCpuContext / notFound). Unit-tested; the warnings atom
  replays, so the game run was not repeated. Checked against the data instead: DLSSRR-ON's batch U links
  #93240 / 93242 / 93244 / 93245 are ExecuteCommandLists rows (1, 1, 1 and 39 command lists) in the CPU
  Timeline this batch cached.
- **`gpu.state` on a DispatchRays / DispatchGraph** (U19): `state.unavailable` keeps PIX's message and
  carries a recovery action naming `gpu.shader-tables`, `gpu.bindings`, `gpu.acceleration-structure`
  (resp. `gpu.work-graph`) with the Global ID. DLSSRR-ON 2779: "PIX reports program type
  D3D12_PROGRAM_TYPE_RAYTRACING_PIPELINE … but no generic pipeline" + that recovery.
- Provenance: a second capture's run-local copy is recorded under its own key (`captureCopyB`), so
  `gpu.match` and `gpu.texture-compare` no longer overwrite side A's copy record.

### Tests (no replay)

`BatchVPureTests` (11: subtree, range filter, bottom-level paging, buffer comparison incl. tolerance,
padding, size mismatch and sidecar verification, legacy marker / vendor names, heap cross-check incl. the
2823 shape, state recovery, CPU Timeline link resolution, event / resource / PSO pairing and marker-tree
diff) and `BatchVFixtureTests` (5: `gpu.events --subtree`, resource-history range, marker-work flags,
`gpu.match` RT fixture vs its work-graph variant, PSO pairing fixture-gpu vs fixture-fault), plus the
touched static tests (`DescriptorHeapsMatchFixture`, `MarkerWorkCountsFixtureWork`,
`CpuTimelineMatchesFixtureSubmissions`, `StateAtDrawMatchesFixtureOracle`, `ResourceHistoryFixtureTests`,
...): 29 / 29 pass.

### Left for the GPU agent (needs a replay)

- U13 on the game: `gpu.acceleration-structure --global-id 2779 --max-bottom-level 32` on DLSSRR-ON
  (expect `bottomLevel.total` 902, 32 items, `nextCursor` 32).
- `.buffer.json` sidecars are written by `gpu.resource` / `gpu.resource-batch` (replays): a re-read of the
  light buffers would give `gpu.buffer-compare` verified identities; `ResourceContentsMatchFixtureOracle`
  and `ResourceBatchReadsEqualSingleReadsInOneSession` exercise the write path but were not run here.
- U18 end to end: `gpu.warnings --group warnings-analysis --resolve-cpu-links true` on DLSSRR-ON.
- Still open from batch U: U1, U3 (L2 batches), U5, U6 (skip-and-continue), U7 (base vertex), U11,
  U12, U15; U2's "warning on replay reads after such a marker".

## Batch W (2026-11-20): replay-side gaps of batch U (U3, U1, U5, U7, U15, U12)

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 617.42, `game-2610/DLSSRR-ON.wpix` (workspace
`.local/ws`, warm capture cache, every replay with `--analysis-flags ignore-incompatibilities`) and `fixture-gpu` /
`fixture-rt` (workspace `.local/ws-agentW`). 7 game replays (2 pixel history, 2 shader debug, 2 mesh, 1 PIX API buffer
read); everything else static. No `gpu.driver_errors_during_run`, no `replay.gpu_reset`, no new
`WinPixEngineHost-*.dxdmp`, no PIX process left behind. No counter, occupancy, high-frequency-counter, Dr. PIX,
recapture or power-state work.

### U3: several L2 requests in one replay

pix-l2-host has a `gpu.l2-batch` request: one open + StartAnalysis, then up to 32 ordinary single requests through
their usual handlers on the shared session (`Session.Shared`; an item's `Dispose` leaves it open). Each item
re-establishes its own scope (pixel history re-reads the engine resource table, shader debugging generates a new
trace), keeps its own result or error (mapped to the same CLI codes, `replay.gpu_reset` included), and a timeout,
a device removal / hang HRESULT or an unexpected exception stops the batch (the rest are `batch.not_run`). Allowed
ops: `gpu.pixel-history`, `gpu.shader-debug` (no session state outlives their request; the debugger panes keep
breakpoints and are excluded). CLI atoms:

- `gpu.pixel-history-batch --targets 'id[@mip,slice,z,sample]:x,y;x,y|...'` (8 targets, 16 texels each, 64 in all):
  per item the single atom's shape, `origin`, per-item timing.
- `gpu.shader-debug-batch --global-id --stage --invocations 'a;b;...'` (8): per item the single atom's result with
  one page of steps, its own `item-<i>/` trace / DXBC / PDB files and steps artifact.

`gpu.bindings` answers without a replay unless PIX marks records as needing one, and `gpu.d3d-state` was not
batched.

Equality and time (host time from the response; "single" = one pix-cli call):

| Case | Batched | Single calls | Equal |
|---|---|---|---|
| Fixture pixel history: 6 (2 texels), 7 (1), buffer 9 | 3.1 s wall, items 54 / 7 / 1 ms; 9 = `resource.not_texture` on its item | 4.6 s + 2.6 s | yes (resource, subresource, engine-id check, records) |
| Fixture shader debug, draw 6 PS at 128,128 / 5,5 / 100,140 | 3.6 s wall; uncovered pixel 5,5 = `debug.no_invocation` on its item | 3.0 s each | yes (steps, final, trace SHA-256) |
| DLSSRR-ON pixel history: 63638 at 899,495 / 1062,740 and 63623 at 1200,130 / 1100,200 / 1350,100 / 1062,740 / 1021,736 / 952,776 | 48.1 s host (open 4.1 s, StartAnalysis 10.2 s, items 9.2 s and 16.5 s) | 31.4 s (63638, fresh) and 26.4 s + 27.5 s (63623 in batch U's two calls of 3 texels) = 85.3 s | all 8 histories byte-equal to the single calls; item 0 equal to the fresh single at CLI level. Dispatch 2782 writes (5.504, 2.719, 5.379, 10.41) and (6.004, 2.938, 5.879, 9.64) |
| DLSSRR-ON shader debug, Dispatch 2823 CS (970,250), (971,250) | 73.9 s host (open 3.5 s, StartAnalysis 10.8 s; item 0 trace 2.6 s + steps 12.6 s, item 1 trace 1.4 s + steps 34.3 s) | 38.5 s (970,250, batch U) and 38.1 s (971,250, fresh: trace 2.5 s, steps 12.4 s) = 76.6 s | both items equal (1,790 steps, final registers, trace SHA-256) |

Finding: in a shared session the second trace stepped 2.8x slower (34.3 s against 12.4 s for the same invocation on
its own), which ate most of the saved StartAnalysis. There is no engine opcode to end a capture debug session on
this path (only RESET/GO/STEP...). Batching shader debugging pays off for many short traces or for probing
coverage; for a few long traces it is break-even on this game. Pixel history batches cleanly (per extra texture: its
texels only, about 1.6-2.7 s per texel on the game).

### U1: screen vs texture orientation as a measured fact

`gpu.orientation` (wrapper; texture by replay read or a saved `.texture.json` artifact, screenshot from the PIX API
primary plane without replay) reduces both to luminance, box-averages them onto one grid (64 columns, rows from the
screenshot's aspect) and scores identity / flip_y / flip_x / rotate_180 by Spearman rank correlation (insensitive to
tone mapping) and Pearson of log(1 + L). It reports every score, the best orientation, the margin, the `--origin`
value that applies, and `inconclusive` below 0.5 or a margin under 0.1 (both adjustable). Results:

| Texture | identity | flip_y | flip_x | rotate_180 | Verdict |
|---|---|---|---|---|---|
| DLSSRR-ON `_CameraColorAttachment` (63623) after 3035, 1920x1080 vs 3840x2160 screenshot | 0.162 | 0.769 | 0.057 | 0.273 | flip_y, margin 0.50 |
| DLSSRR-ON `_DLSSRRTarget_3840x2160` (49868) before 3035 | 0.222 | 0.758 | 0.049 | 0.191 | flip_y, margin 0.54 |
| DLSSRR-ON `_GBuffer0` (63621) after 2823 (albedo, other content) | -0.173 | -0.114 | 0.236 | 0.224 | inconclusive (margin 0.01) |
| fixture `FixtureOffscreenRT` (6) after GID 6 (copied to the back buffer as is) | 1.0 | -0.530 | -1.0 | 0.530 | identity, margin 0.47 |

From artifacts the call is static (2.1-2.3 s on the game). `--origin texture|screen` (default texture) on
`gpu.texture-stats`, `-render`, `-compare` (`--region`), `gpu.resource --pixel`, `gpu.resource-batch --pixel`,
`gpu.pixel-history` and `-batch` converts only when the caller asserts screen: texture row = H - 1 - screen row,
a region x,y,w,h becomes x,H-y-h,w,h, x unchanged; results carry `origin` and every converted texel its `screen`
coordinates. Pixel history takes H from the PIX API resource description at the mip. Check on DLSSRR-ON: screen
1062,339 = texture 1062,740 (2.69, 1.61, 3.24, batch U's VRSDenoiseGuard value), and batch I's screen box
750,225,450,300 gives statistics identical to texture 750,555,450,300.

### U5: heap-backed root descriptors and shader tables

`IPixD3D12ResourceView::GetD3D12Resource` / `IPixShaderTable::GetD3D12Resource` hand back the ID3D12Heap when the GPU
address lies in a heap; the extension method's IPixD3D12Resource cast threw InvalidCastException. The API host now
asks for `IPixD3D12ApiObject` and reports `resource.kind` resource / heap, plus the view's
`GetBufferLocationOffset` (CBV, buffer SRV/UAV, VB, IB). The CLI resolves heap-backed views to the placed resource
whose certain byte range covers the offset (`gpu.heaps`, cached static inventory) as `resource.placement`. PIX's
size of such a binding is (backing size - offset) with a heap size of 0: 2^32 - offset in the CBV desc (labelled
`wrapped_negative` only when size + offset = 0 mod 2^32, so VB/IB sizes stay), 2^64 - offset in L2's
`gpu.bindings` (`sizeBytes` null, `sizeBytesRaw`, the offset derived from it). DLSSRR-ON:

- Dispatch 2823 root CBV 1: `gpu.state` heap 520, `bufferLocationOffset` 33,065,984; `gpu.bindings` heap 520,
  derived offset 33,065,984; both resolve to placed `Buffer-512-1088` (obj 765, 1,280 bytes, offset 0 in it).
  The SetComputeRootConstantBufferView call (event 17813) names `{Offset 33065984, obj#520}`.
- DispatchRays 2779: ray generation heap 2239 + 33,549,824 = `Buffer-2048-64` obj 2439, miss + 33,550,080 = obj 2440,
  hit group heap 22316 + 30,186,496 = `Buffer-2048-116224` obj 22362 (offsets from the call's start addresses).
- Draw 841's VB / IB views are heap-backed too (IB: heap 85755 + 7,843,712 = placed `face_lod2`, 4,800 bytes).

### U7: draw parameters in `gpu.mesh`

The CLI reads the draw's own call (PIX API ApiCallData of the event) and sends it to the host; the result carries it
as `draw` (indirect draws: `state unknown`). Measured on DLSSRR-ON DrawIndexedInstanced 841 (IndexCountPerInstance 420,
StartIndexLocation 1,980, BaseVertexLocation 0): PIX_OP_VIEW_BUFFER on the index buffer returns 840 bytes from a
4,800-byte view, and those 420 indices equal bytes 3,960..4,799 of the IB read through the PIX API (`gpu.resource`
of `face_lod2` at 841), not bytes 0..839. So PIX already applies StartIndexLocation; the host offsets PIX's bytes only
when they hold the whole view. Positions are the vertices the indices select, BaseVertexLocation + [minIndex,
maxIndex] (841: 432..581 of the 582 in the view, `firstVertex` 432); non-indexed draws start at
StartVertexLocation (fixture draw 6: 0, unchanged). Batch U's draw 1800 has both locations 0. The indexed draws checked
(every 25th of the game's 1,094 until four with a non-zero StartIndexLocation turned up) all have BaseVertexLocation 0,
so the base-vertex arm follows the D3D12 rule (PIX's vertex bytes are the whole view: 16,296 bytes = SizeInBytes) without a game check.

### U15: engine teardown

Every PIX host run (L2 and PIX API) now ends with `EngineTeardown.WaitForEngines`: WinPixEngineHost.exe processes whose
parent is the host process and that started after it (toolhelp snapshot) are waited for up to 15 s, then ended;
`provenance.l2Host/apiHost.engineTeardown` records the state (`none_alive`, `exited_within_bound`,
`killed_after_bound`, with pids and the wait). Observed: the L2 host's engine is its direct child; in all batch W runs
none was alive when the CLI returned (`none_alive`), also when checked from outside right after return.

### U12: shader-debug steps as an artifact

`gpu.shader-debug` (and each batch item) writes `shader-debug.steps.json` (schema `pix-cli-shader-steps/1`: capture
key, PIX build, event, Global ID, stage, invocation, start / end, every step) with a `.sha256` sidecar and reports it
as `stepsArtifact`. `gpu.shader-debug --steps-artifact <path> --cursor --limit` pages it without a host or replay
(0.1 s), after checking the SHA-256 and that capture, build, Global ID, stage and invocation are the artifact's
(`artifact.invalid` otherwise).

Tests (all pass): `BatchWUnitTests` (target spec, `--origin` conversion, orientation scoring on a synthetic flipped
scene, heap placement, engine teardown states) and `BatchWFixtureTests` (pixel-history batch = single calls with a
per-item error, shader-debug batch = single call + `debug.no_invocation` item + artifact paging and identity check,
fixture orientation identity and `--origin screen` statistics).

## Batch X (2026-11-21): performance-logging permission, G5.1–G5.3 closed; batch V's game checks

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 617.42 (32.0.16.1742). After a reboot the logon
token carries `BUILTIN\Performance Log Users` (S-1-5-32-559, enabled); the user was already a member and NVIDIA's
`RmProfilingAdminOnly` is 0, only the token was stale. Fixture work on `fixture-gpu` (workspace `.local/ws-main`), game
work on `game-2610/DLSSRR-ON.wpix` / `DLSSRR-OFF.wpix` (workspace `.local/ws`, warm cache,
`--analysis-flags ignore-incompatibilities`). 6 game replays, about 15 small fixture replays; no
`gpu.driver_errors_during_run`, no `replay.gpu_reset`, no nvlddmkm / Display event in the System log, no new
LiveKernelReports or `WinPixEngineHost-*.dxdmp`, no PIX process left behind.

### G5.1 timing

`gpu.timing` on the fixture: `CollectTiming` 277 ms (whole request 4 s), 14 timed events of the 34-event queue.
The PIX API documents no unit for `PIX_EVENT_TIMING`. pixtool `save-event-list` has four timing columns, and the
same 14 rows carry values there. Two `gpu.timing` runs and four pixtool runs:

| API field | pixtool column | Dispatch (GID 2) over the runs |
|---|---|---|
| topStart | Execution Start Time (ns) | 13,600 to 15,136 |
| topDuration | TOP to EOP Duration (ns) | 128 (all runs) |
| eopStart | EOP Start Time (ns) | 0 (all runs; the dispatch is the first EOP) |
| eopDuration | EOP to EOP Duration (ns) | 13,728 to 15,264 |

Every field of every event agrees within the replay-to-replay spread (the frame shifts by up to ~1.5 us between
replays; values are multiples of 32 ns), so the unit is ns. `units` now states it with the column mapping and the
basis ("observed"). Test `TimingEqualsPixtoolTimingColumns` (same timed events, each field within max(4 us, 25 %)).
The game was not timed (performance only, not this project's main line).

**pixtool counter patterns are regular expressions.** `save-event-list --counters="TOP to EOP Duration (ns)"`
exits 0 without the column; `--counters="TOP to EOP Duration \(ns\)"` adds it; `"*Start Time \(ns\)"` adds both
start-time columns; `gpu__time_duration\.sum` matches the literal name. So pixtool turns `*` into `.*` and matches
the whole name as a regex. pix-cli's `--counters` contract is a plain name with `*` as the only wildcard: it now
escapes every other regex metacharacter before calling pixtool (`PixtoolCounterPattern`), and the column check uses
the same glob semantics, so a wildcard that matches no column is `counter.not_collected` like an exact name (it was
silently empty before). Unit test `CounterNamesWithRegexCharactersAreEscapedForPixtool`.

### G5.2 occupancy, G5.3 high-frequency counters

Both collect now. Fixture `gpu.occupancy --collect true`: 4 global series (one per stage) of 3 points 8.2 us apart
over the 22 us frame. Only Sync CS is non-zero (1 slot at 21,760 ns). The fixture frame is too short for useful
values, and there is no independent oracle (pixtool `collect-occupancy` writes nothing). `gpu.high-frequency-counters
--collect true --counter-sets "NVIDIA: Unit Throughputs" --counters "VRAM Throughput(%)"`: 10 series in one pass,
3 samples 8.2 us apart. The user counter has the same id and samples as the set member `NVIDIA: VRAM(%)`. pixtool
`save-high-frequency-counters` (run by hand on a copy) collects all 140 counters in 11 passes with the same cadence
and range (0 to 9 %), but only as integers. The API gives doubles. Values agree per pass, not per sample, because
each pass is its own replay. The existing gated tests (`OccupancyFixtureTests`, `HighFrequencyCounterFixtureTests`)
pass on the collected branch. None of this ran on the game: counters and occupancy are performance-only and the
replay class that TDR'd most on this GPU.

### O1 sampling

With the permission, `StartCounterCollection` / `StopCounterCollection` succeed and `GetCounterData` returns
E_NOTIMPL (0x80004001). The 2610.28 header declares `PIX_GET_COUNTER_DATA_DESC` as a placeholder and has no result
interface. Sampled System Monitor values have no PIX API path, so `sampling.state` is now `unavailable: ...`. O1
stays "verified, partial"; sampled counters are available from timing captures (`timing.counters`).

### Batch V's game checks

- **U13** `gpu.acceleration-structure --global-id 2779 --max-bottom-level 32` (DLSSRR-ON): bottomLevel total 902,
  32 items, nextCursor 32; 210 KB result, 33 s.
- **U18** `gpu.warnings --group warnings-analysis --resolve-cpu-links true` failed on every run with `host.internal`
  (NullReferenceException in PIX's `WarningInstanceCellNavLink.ToString`). PIX's `NavigationObject.CreateFromNavLink`
  returns null for an API object / PSO id of 0 and for view ids without a link. 17 cells of this group have view
  NONE. pix-l2-host now reads the cell's `NavObject` itself: text null with `textState` "absent: ..." and the raw
  target. Batches A and U never asked for this group on the game; the fixture has no such cell. Result: 14 warnings,
  1,925 links, 45 s. That group's 213 queue links all point at GPU queues (`notCpuContext`). The CPU Timeline links
  are in `static-analysis`: 6 of 6 resolve (`#93240` → `ExecuteCommandLists` with `ppCommandLists` obj#6, events
  8352..8354), 30 s.
- **U9** light buffers re-read with `gpu.resource-batch` (ON GID 2849 obj 1534, OFF GID 2732 obj 185, ~32 s each):
  bytes identical to batch U's reads (SHA-256 098fbea8…, bcc8ae56…). Both reads now have `.buffer.json` sidecars.
  `gpu.buffer-compare --format float4` verified both identities: 1,098 elements, 297 differ.

### X2 for real games: `acquire.launch-capture` (batch X, 2026-11-21)

pixtool `launch` + `take-capture` captures as soon as the target presents, so on a game it records the
loading screen, and pixtool has no delay or wait option (`--help launch`, `take-capture`,
`set-gpu-capture-parameters`). The PIX API connection document has the pieces (2610.28 headers;
signatures read from PixApiCsExt with ilspycmd into `.local/decomp/PixApiCsExt-2610`, not committed):
`LaunchProcess` (`PIX_APPLICATION_LAUNCH_FLAG_UNDER_GPU_CAPTURE`) → `IPixLaunchProcessResults` (pid);
`SetGpuCaptureOptions` (delimiter, frame count, capture key F1–F12, target pid); `TakeGpuCapture` →
`IPixGpuCaptureResult` (file name, PNG screenshot, POSSIBLY_TRUNCATED flag);
`NotifyGpuCaptureTargetProcessesStatus` (per process: NOT_USING_D3D12 / WRONG_ARCHITECTURE / TERMINATED /
NONE); `NewGpuCaptureFromTarget` (a capture triggered at the target, e.g. by the hotkey);
`DetachFromAllProcesses(terminate)`.

pix-api-host request `connection.launch-capture` (CLI `acquire.launch-capture`, under the analysis lock):
connect, set the options (before launch and again with the pid), launch, wait for status NONE (bounded,
fails `acquire.target_not_capturable` / `acquire.target_exited`), then either:
- **timed mode**: `--delay-seconds`, then `--captures` TakeGpuCapture calls `--interval-seconds` apart;
- **key mode**: `--capture-key F11`: the person at the target presses the key; the sink collects
  `NewGpuCaptureFromTarget` until `--captures` arrived (`acquire.key_not_pressed` after
  `--key-wait-seconds` or when the target exits).

Each capture: PIX writes it to `%TEMP%\yyyy_MM_dd__HH_mm_s.wpix`; the host copies it into the run directory
and deletes PIX's copy when the lengths match (a game capture is tens of MB to GBs), writes the screenshot,
and the CLI moves both to `--out` / `--out-dir`. Finally the host detaches with terminate and waits up to
15 s for the target's exit (then kills its tree): `targetTeardown`. Notifications repeat every known process
(a game run: 532 entries, mostly short-lived "NGX Updater" children); `statuses` keeps only changes.

**Fixture** (`d3d12-fixture.exe`): capturable 0.2 s after launch; timed mode with 2 captures 3 s / 2 s apart
and key mode (F11 sent with `keybd_event` after `AttachThreadInput` + `SetForegroundWindow`; a plain
`SetForegroundWindow` from a background process does not take focus) both work. These captures have 35
events: the pixtool oracle's 34 plus the queue's `Wait` (Global ID 2) at index 1, because a later frame waits
on the previous frame's fence; every later Global ID is shifted by one. A key press ~1.5 s after the window
appeared produced no capture; at ~5–6 s it did (3 / 3). Tests `LaunchCaptureFixtureTests` (timed delay and
interval, PIX copy removed, target gone, key mode, argument errors).

**A commercial game, internal development build** (identity, launch options and engine details are kept
in local notes, not in Git):
- Default launch: D3D11 (`d3d11.dll` loaded); PIX status stayed NOT_USING_D3D12 for 300 s.
- D3D12 requested, but the game stopped at a modal dialog of its own before creating a device: still
  NOT_USING_D3D12 for 300 s. Both cases end as `acquire.target_not_capturable` after the ready bound.
- D3D12 with the dialog avoided: `d3d12.dll` and `D3D12Core.dll` loaded; capturable 12.4 s after launch;
  timed capture after 90 s = title screen, 81,402,990 bytes, 276 events on the graphics queue, 305 on
  the CPU Timeline, take 1.4 s; target exited on teardown. A Windows Firewall prompt appears on first
  launch (left to the user).
- Key mode, 20-minute bound: no capture arrived. It is not known whether F11 was pressed in the game window.
- No option was known that loads a level directly; until one is, gameplay frames need key mode or a
  longer timed delay with someone playing.

**Follow-up (same day): trigger-file mode, the spinner, and a game-scene capture.**
- `--trigger-file <path>`: after the target is capturable, every appearance of the file takes one
  `TakeGpuCapture` and the file is deleted (`acquire.not_triggered` after `--key-wait-seconds` or when
  the target exits). This lets whoever drives the target (an Agent sending input, a script, a person
  saying "now") choose the frame without a hotkey. Fixture test `TriggerFileTakesOneCapturePerAppearance`.
- Key mode on the game never produced a capture, and two key / trigger runs hung on a black screen with
  a spinner. Cause, from the game's OutputDebugString (captured with a DBWIN_BUFFER listener): a retry
  loop of the game's own under the launch configuration used; the spinner is its indicator. Not PIX.
  A different configuration gets past it. The setting of capture options before launch was suspected
  and is now done only in key mode; it was not the cause.
- The standalone game could not load a level in this workspace, so a scene was captured from the game's
  editor under `acquire.launch-capture --trigger-file`: the user opened a map, the viewport rendered it,
  the trigger produced one capture: 1,619,440,045 bytes, take 5.6 s, not truncated, 42,516 events on the
  graphics queue, 1,049 on an async compute queue, 6,126 work items; the editor exited on teardown, no
  driver errors. Screen checks used `PrintWindow` (PW_RENDERFULLCONTENT) with a DPI-aware process: plain
  `CopyFromScreen` without DPI awareness saw only the top-left 2560x1440 of the 3840x2160 desktop at
  150 % scaling.

## Batch Y (2026-11-21): an Agent walk-through of the editor capture (no known bug)

PIX 2610.28 (`WinPIX_release_2610.28001`), RTX 5080 / driver 32.0.16.1742, the editor capture of batch X
(a commercial engine's editor viewport, 1,619,440,045 bytes, captured and replayed on the same machine,
no `ignore-incompatibilities`), workspace `.local/ws`. Engine-specific facts (resource, material and
pass names, traced values) are kept in local notes, not in Git; this section keeps what concerns
pix-cli. The question was not a known bug but whether an Agent can find its way through an unmarked
engine frame with pix-cli alone: walk from one screen pixel back to the lighting, then check PIX's
warnings. Analysis sessions: 6 `gpu.pixel-history`, 2 `gpu.pixel-history-batch`, 3 `gpu.texture-stats`,
1 `gpu.shader-debug`, 1 `gpu.resource-states`, 1 `gpu.debug-layer`, 5 `gpu.warnings` groups;
`gpu.bindings` needed no replay. No `nvlddmkm` / Display events, no LiveKernelReports, no leftover PIX
processes. Outputs in `.local/walk/` (not in Git).

**Frame shape.**
- **No PIX markers.** The 26 "markers" `gpu.marker-work` lists are `ExecuteIndirect` events with one
  child. The frame is 42,516 flat events (graphics: 5,203 `DrawIndexedInstanced`, 110 `Dispatch`,
  26 `ExecuteIndirect`, 566 barriers; compute queue: 157 `Dispatch`, 34 `ExecuteIndirect`). Paging the
  whole list takes 86 `gpu.events` calls (19.3 s); `gpu.resources` 21 pages (10,361 resources, 4.2 s).
- **Resource and PSO debug names carry the structure** (render targets named by role, PSOs named after
  their material), so `gpu.bindings` per work item replaces markers.
- Present names the backbuffer resource, which is written once per frame.

**One screen pixel traced to the lighting, 10 hops.** Each hop is `gpu.pixel-history` (8–12 s) on the
input and `gpu.bindings` (3–5 s) on its last writer: from the backbuffer through the post-processing
chain to an R11G11B10_FLOAT lighting target, whose records are a clear, two lighting resolves that
change the texel and later draws that fail depth or leave it. `gpu.shader-debug` of the pixel at the
last resolve: DXBC, no PDB (`missing_pdb`), 75 steps, and its output equals the value the history shows
added, up to R11G11B10 rounding. `gpu.pixel-history-batch` of two targets: 10.9 s vs 16.8 s single.

**Gaps found and fixed.**
- **Y1. Pixel history did not decode R11G11B10_FLOAT** (the lighting targets of this capture) nor SNORM,
  R10G10B10A2_UINT, R9G9B9E5, packed 16-bit or depth-stencil: `decode.unsupported_format`. `TexelDecoder`
  (pixel history, `gpu.resource --pixel`) now falls back to `TextureImage`'s full decoder (stored
  domain: UNORM / SNORM codes, floats as values, NaN / Inf as strings). Unit tests
  `TexelDecoderGeneralTests`.
- **Y2. Typeless records stayed undecoded.** A `recreation` record carries the resource's TYPELESS
  format; it is now decoded with the view format PIX recorded for the other modifications of the same
  texel, when exactly one of that texel size exists, and says so (`decodedAs.format`, `decodedAs.basis`).
  On the editor capture the recreation record of an R16G16B16A16 target decodes this way.
- **Y3. `gpu.resource-history` `programStateUnavailable` read like missing coverage** (1,025 of 6,503
  work items). Now split per API call: `ResourceBarrier` 730, `DiscardResource` 122, `ExecuteIndirect`
  60 (parents; their draws / dispatches are child work items with state), `Signal` 40,
  `ClearRenderTargetView` 37, `Wait` 16, `CopyTextureRegion` 8, `ClearDepthStencilView` 7,
  `CopyBufferRegion` 2, `ResolveQueryData` 2, `Present` 1. No draw or dispatch lacks state.

**Correctness checks.**
- `gpu.texture-stats`: no NaN / Inf in the lighting target, in the R16G16B16A16 post-processing input
  (`--interpret-as R16G16B16A16_FLOAT`) or in the exposure texture.
- `gpu.warnings`: static-analysis 4 (performance), dynamic-analysis 0, sdk-layers 7, warnings-analysis
  16, driver-reported `feature.unsupported_by_adapter` (E_NOTIMPL). `gpu.debug-layer`: verdict passed
  with the known device-removed log line (G0.4, also on the fixture).
- **Followed up: "Potentially incorrect subresource transitions" x9** (experimental) on the compute
  queue. `gpu.event` on the barriers gives the subresources each one moves, and
  `gpu.pixel-history-batch` on texel (0,0) of the upper mips shows which mips a dispatch wrote and
  which have no modification in the frame, so "transitioned but never written" can be told from the
  facts. `gpu.resource-states` cannot show this per subresource: PIX's history record carries only the
  base state and `D3D12SubresourceStateCount` (the response blob has no per-subresource states).

**Follow-up (same day): the two wrappers the walk-through asked for.**
- **`gpu.frame-outline`** (no replay). New PIX API host request `gpu.work-item-outputs`: per work item
  of a queue the call name, command list, marker path, pipeline state and the resources of its bound
  RTV / DSV / UAV views (`GetProgramState` → `GetResourceViews`). On 2610.28 barriers, clears, discards
  and ExecuteIndirect parents also have a program state, but `GetResourceViews` fails with E_FAIL for
  them; only draws and dispatches resolve views (graphics queue: 5,321 of 6,126). The wrapper groups
  consecutive work items with the same marker path and the same output set (by resource, order
  ignored) into segments; items without views join the next segment. Editor capture: 260 graphics
  segments (165 draw, 94 dispatch, one tail) and 61 compute segments; the largest are the shadow-map
  and G-buffer runs (up to 1,472 draws), then lighting and the post chain with one segment per
  resolve / blur / copy. First call 13.2 s, cached 0.3 s.
  Fixture: 3 segments equal to main.cpp's `Frame/ComputePass`, `Frame/OffscreenPass` and the present tail.
- **`gpu.pixel-trace`** (one L2 session, `gpu.pixel-trace` in pix-l2-host). Per node: the texel's
  pixel history (queried once per texel, cut to Global IDs before the reading work item), the base
  record (last recreation / clear / copy / resolve) and the contributors after it that passed and
  changed the bytes (latest first); per contributor PIX's active resource list (PSO and SRV / UAV
  bind points); referenced SRV textures of the same mip-0 size become child nodes at the same texel
  (`--follow-scaled` maps other sizes, labelled per input; `--skip-name-contains` lists matching inputs
  without following them). A child whose texel has exactly the same records before its reader as an
  existing node links to that node. Breadth first, `--max-nodes` (32, max 96), `--max-depth` (12).
  Editor backbuffer pixel, skipping history, motion-vector and depth inputs by name: 31 nodes, 60 edges,
  30 pixel-history queries, 22.1 s (11.7 s of it pixel history, bindings 34 ms), budget not exhausted:
  the 10 hops of the hand walk, then the inputs of the lighting resolves down to a G-buffer draw. The
  first version spent its 16-node budget on the temporal upsampler's history and motion-vector inputs
  and repeated texels; the name skip, the larger default and the same-records link fixed both. Fixture:
  RT (128,128) → clear 4, contributor Draw 6 (`FixtureTrianglePSO`), checker 64x64 `size_differs` or
  (32,32) with `--follow-scaled`.
- **A lead the trace surfaced (fact for a Skill, not a verdict):** a texture that several work items
  read full-screen as an SRV gets, in this frame, only an aliasing barrier, a `DiscardResource` and two
  small draws; no clear. At the traced texel a reader sees the frame-start content. Whether the readers
  gate on a material flag is not visible from these facts, nor whether the replay reproduces what the
  hardware leaves in discarded memory (the replay's frame-start value here is 0).
