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
