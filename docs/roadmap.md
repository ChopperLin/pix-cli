# Atom-first roadmap (DAG)

Goal: parity with the PIX on Windows GUI, tracked row by row in the
[capability matrix](capability-matrix.md). Build atoms bottom-up along the dependency DAG.
Reuse `pixtool` wherever it already exposes a fact; probe and implement only what it lacks.

## Fixture strategy

- **Real game `.wpix`** (user will supply): the closure fixture for G0–G5 and, if it uses DXR or
  work graphs, G6. Large; store under `.local/fixtures/`, never in Git.
- **Small owned D3D12 fixture** (optional, recommended): a tiny app we build so that each family
  has a known expected answer (one draw, one known texture, one known buffer). It gives exact
  oracles that a game capture cannot.
- **Timing capture**: take one with `pixtool take-new-timing-capture` against the same app.
- Until the game capture arrives, only P0 and the capture-free part of P2 can make progress.

## Phase DAG

```
P0 harness ──┬── P1 official slice (pixtool + timing SQLite) ─────────────┐
             │                                                            │ oracle
             └── P2 L2 host probe ── P3 event structure ── P4 state ── P5 resources ── P6 geometry/shader exec
                                         │                                  └── P7 RT / work graphs (RT fixture)
                                         └── P6b perf extras (timeline, occupancy, deep analysis)
T track:  P0 ── T-S (SQLite atoms) ── T-L2 (symbols, memory view) ── T-W (range/compare wrappers)
Later:    D1 TDR dump, O1 System Monitor, O2 vendor traces, G7.1 edits (needs a decision)
```

## Goal: fill the matrix (standing, 2026-11-19)

Push every target row of the [capability matrix](capability-matrix.md) to `verified`, or to an
honest terminal state (`unavailable` with the audit that proves it). Work in batches; independent
probing runs in parallel worktrees and is merged here.

**Batches** (rows; source; owner):

| Batch | Rows | Source | State |
|---|---|---|---|
| A | G2.7 PSO usage, G2.8 shader references, G1.4/G1.5 warnings and debug-layer messages, G4.1 mesh, G4.2 shader output | L2 (`src/PixL2Host`) | done |
| B | G0.4 debug layer, G0.5 recapture, G0.6 export to C++, G0.7 replay CPU timing | pixtool | done (G0.7 needs a user-writable PIX copy) |
| C | G2.4 descriptor heaps, G3.8 heaps/memory, G1.3 full object inventory, G5.5 LOD stats | API + L2 | done (G3.8 without residency; G5.5 unavailable in 2610.28) |
| D | G4.3 shader debugging, G4.4 shader exceptions, G4.5 shader stats | L2 + API | done (G4.4 NaN/Inf only; G4.5 counts only) |
| E | T1.4 thread lanes, T1.5 sample tree, T1.6 file IO, T1.7 memory, T2.1–T2.3 range/metrics/compare | timing SQLite (undocumented PixStorage virtual tables) | done (T1.7 partial; X3 launch path) |
| F | X1–X4 acquisition, G6.1–G6.4 ray tracing and work graphs (new fixtures/d3d12-rt-fixture, DXR 1.2 + work graphs on the in-box runtime) | pixtool / API / L2 | done |
| G | G5.1 timing, G0.1 counter columns, G5.2 occupancy, G5.3 high-frequency counters, G5.4 vendor deep analysis | API | done: G0.1 counter values and G5.4 Dr. PIX verified (no permission needed); G5.1–G5.3 fixture-ready, blocked by the proven E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS (0x8ABC0076); batch X (2026-11-21): permission present after re-logon, G5.1–G5.3 verified on the fixture (timing unit ns = pixtool's timing columns) |
| H | D1–D10 TDR dump, G7.1 edits (O1 System Monitor done: metrics + catalog; O2 dropped: no 2610.28 surface) | API / L2 | needs a fixture or a user decision (a TDR fixture resets the GPU driver; G7.1 mutates replay state) |
| N | G2.13 ISA, G4.5 live profiling, G5.2 occupancy, G5.4 plugin experiments on the AMD Radeon iGPU; G2.9 null SRV / OOB | L2 + API (`--adapter-id`) | done: AMD driver ISA verified; no GPU plugin loads on the iGPU, so plugin features are unsupported_by_adapter on both adapters; G2.9 null SRV proven never flagged, OOB left untested (no TDR-safe variant) |
| M | G3.11 texture statistics, G3.12 texture rendering, G3.13 texture compare, G1.10 marker work, G1.8 CPU timeline / scheduler | W over PIX API bytes + L2 | done (scheduler lane absent on PC captures; replay reads are not bit-reproducible on DLSSRR-ON) |

**GUI inventory (2026-11-19).** A bottom-up inventory of the 2610.28 GUI
([gui-inventory.md](gui-inventory.md)) added 55 rows: the ledger went from 56 / 63 to 56 / 117.
Order for the new rows: inventory → probing → fill, ranked by value for localising a bug in a game
frame, and closed on the game capture as well as the fixtures.

Proposed next batches (awaiting confirmation):

| Batch | Rows | Source | Why first |
|---|---|---|---|
| I | G2.9 per-binding flags and states, G2.12 root constants, G2.11 state view, G3.9 engine resource history, G2.14 shader symbols | L2 (parsers partly in place) | Highest value for game bugs (wrong binding, wrong state, missing barrier), low–medium cost |
| J | T0.3 capture health, T0.4, T1.10 markers, T1.12 event attribution, T2.6 call graph, T2.7 function details, T2.8 wait analysis, T2.9 CPU usage, T2.11 inclusive / exclusive, T1.8 / T1.9 GPU work and CPU↔GPU link, T1.11 VSync, T1.14 leak pairing, T1.16 API objects | timing SQLite + W, PIX MCP oracle | Independent of batch I; mostly easy, oracle already wired |
| K | "modern" GPU fixture: DXIL SM 6.6 bindless, ExecuteIndirect, two queues with fences, enhanced barriers, MS / AS, GS / tessellation | fixture | Prerequisite for L; settles the DXIL debugger question (G4.3) |
| L | G2.10 accessed resources, G2.13 IL / ISA, G3.10 + G1.6 buffer formatting and ExecuteIndirect, G1.7 fence edges, G1.8 CPU / scheduler contexts, G4.6 / G4.7 debugger stages and panes, G4.2 PS / MS output | API + L2 + W | Needs K's fixture |
| Later | T2.5 hot path, T2.10 normalisation, T1.18 DirectStorage (hard); G0.9, G1.9, G5.6, G6.5, G7.3, S1, X5, T1.13, T1.15, T1.17, T1.19, T2.12–T2.16 (low value) | — | — |

**DAG rules for every batch.** An atom lives in its own files (host handler + CLI operation +
test); shared registries (`MetaOperations`, `ErrorCodes`, host request switch, matrix summary
counts) change only at merge. Atoms depend on atoms, never on another atom's internals: L2 atoms
take PIX API identities as input (Global ID resolved via the API event list, API object id mapped
to engine ids) so the L2 adapter stays replaceable. Every PIX analysis on the machine goes through
the `pix-cli-pix-analysis` lock (hosts, pixtool runner, probes).

**Performance (Pareto front).** Measured per call on DLSSRR-OFF (3.3 GB): capture copy + SHA-256
dominate static reads (~8–20 s), replay start 11 s, one L2 engine request ~1.5 s, PIX API static
open 1.7 s. In order of payoff:
1. **Done.** Content-addressed run-local copy, reused across calls and discarded if its size or
   timestamp changed after a run (PIX may write to captures it opens); hash once per (path, size,
   mtime) (`src/PixCli/Tools/CaptureCache.cs`). DLSSRR-OFF `gpu.info`: 7.6 s cold → 1.9 s warm;
   `gpu.pixel-history`: 51 s → 37 s. Off with `PIX_CLI_NO_CAPTURE_CACHE=1`.
2. Batch several facts in one replay session (one host process, several engine requests), as
   `gpu.mesh` already does for input + VS output; expose multi-item inputs (pixels, PSOs, groups).
3. Cache immutable L2 answers per (capture hash, build, request) like the API event lists.
4. Keep static paths static: prefer the PIX API document (no replay) whenever it has the fact.

## Status (2026-11-19)

| Phase | State |
|---|---|
| P0 | **Done.** `capabilities`, `describe`, `doctor`, `version`; exact host admission (2610.28; 2505.30 retired), job-contained bounded runner, versioned JSON envelope. |
| Fixture | **Done.** `fixtures/d3d12-fixture` (deterministic oracle app) + GPU and timing captures under `.local/fixtures`, re-captured with 2610.28; 2505.30 captures kept as the migration oracle. |
| P1 | **First slice verified on the fixture:** `capture.info`, `gpu.events` (G0.1 structure), `gpu.screenshot` (G0.3), `gpu.export-target` (G3.2), `capture.upgrade` (migration), all re-verified on 2610.28. Counter columns blocked by missing counter permission on this machine. Remaining: X1–X4 acquisition atoms, G0.2, G0.4–G0.7, G5.3. |
| P1-T | **Verified on the fixture:** `timing.info`, `timing.events`, `timing.executions`, `timing.counters` (T0.1, T0.2, T1.1–T1.3). |
| P2 | **Gate passed on the PIX API.** `src/PixApiHost` (net10.0, one request per bounded process) over `PixApiCsExt.dll`: `PIX_EVENT_INFO` (Index, ParentIndex, Name, GpuId) equals pixtool's event list row for row on the fixture, DLSSRR-OFF (20,980 events, 3,109 Global IDs) and DLSSRR-ON (20,896 / 3,240). Static document reads need no replay (game: open 1.7 s, events 0.2 s vs ~75 s for pixtool). Shipped: `gpu.info` (G0.8), `gpu.events --source api` (G0.1/G1.1), `gpu.event` (G1.2). Then `gpu.resources` (G3.1), `gpu.objects` (G1.3 partial) and `gpu.state` (G2.1/G2.2/G2.3/G2.5, static program state). Next: shader identity and disassembly (G2.6, `IPixShader::GetNodes`), then the replay-based API rows (timing, counters, texture/buffer bytes) once replay works on this machine. `gpu.resource-history` (G3.5) is static: an exact scan reconciled against PIX's own binding list. |
| Replay | **Works on driver 617.42.** `gpu.export-target` on DLSSRR-OFF draw 347 succeeds (49 s). `gpu.replay-check` reports PIX's own verdict before any long replay (capture vs analysis GPU/driver). `gpu.resource` (G3.3/G3.4/G3.6) and `gpu.shader` (G2.6, HLSL source via analysis) work through the PIX API replay. `gpu.timing` works since batch X (permission in the logon token). |
| Game capture | **Opens after migration.** 2610.28 needs `capture.upgrade` (~20 s per 3.3 GB). `gpu.events` reads 20,980 graphics-queue events and 3,109 Global IDs on DLSSRR-OFF. The capture used an RTX 5070 Ti with driver 617.42. On the RTX 5080, target export failed with driver 610.88 and succeeded for draw 347 with the matching driver 617.42. [Replay environment](survey.md#replay-environment-2026-11-19) |

173 tests pass on 2610.28 (unit + fixture oracle + legacy-capture migration + PIX API host).

P1 and P2 run in parallel. P1's `save-event-list` output is the oracle that P3 must match
(same Global IDs, names, queues, timings) before any L2 atom is admitted.

| Phase | Matrix rows | Work | Completion gate | Needs fixture |
|---|---|---|---|---|
| P0 | — | Exact PIX host detection (registry `SOFTWARE\Microsoft\PIX\InstalledVersions` + file versions), bounded `pixtool` runner (logs to `.local/`, timeouts, exit-code and log validation), JSON envelope, error codes, `capabilities`, `describe`, `doctor`, `version` | doctor reports the exact admitted build; runner proves bounded output and cleanup | No |
| P1 | X1–X4, G0.1–G0.7, G3.2, G5.3 | pixtool atoms; CSV/PNG parsed into paged JSON with provenance | Each atom closes on the real `.wpix` | Yes (game `.wpix`) |
| P1-T | T0.1–T1.3 | SQLite + `PixStorage.dll` atoms | Closes on a real timing capture; no hardcoded counter IDs | Yes (timing capture) |
| P2 | G0.8 | Out-of-process `pix-host` that loads PIX's managed assemblies, opens a capture, starts analysis and issues one request. First fix or bypass the `Microsoft.PIX.Automation` init failure (`BooleanSettingTemplate`). Fallback: host `Microsoft.PIX.Core` engine instances directly | Host starts and shuts down cleanly without a capture; then `GetEventListMultiColumnRequest` matches the P1 CSV exactly | Partly (host start needs none) |
| P3 | G1.1–G1.5 | Event tree, API parameters, objects, warnings, debug messages | Matches P1 oracle; stable keys and paging | Yes |
| P4 | G2.1–G2.8 | State at event, bindings, root args, descriptors, samplers, shaders | Each request re-establishes the event by `GpuEventKey` | Yes |
| P5 | G3.1, G3.3–G3.8 | Resource inventory, arbitrary texture/buffer contents, history, pixel value/history | Artifact validated (hash, dims, format); RTV path cross-checked with pixtool `save-resource` | Yes |
| P6 | G4.1–G4.5 | Mesh, shader output, bounded shader debugging, exceptions, stats | Bounded one-shot sessions; no hanging debugger state | Yes |
| P6b | G5.1, G5.2, G5.4, G5.5 | GPU timeline, occupancy, vendor deep analysis, LOD stats | Vendor/adapter limits reported as explicit states | Yes |
| P7 | G6.1–G6.4 | Acceleration structures, shader tables, DXR invocations, work graphs | Needs a capture that actually uses DXR / work graphs | Yes (RT) |
| T-L2 / T-W | T1.4–T2.3 | Context switches, callstacks with symbols, file IO, memory, range/compare wrappers | Symbol resolution status explicit | Yes |
| Later | D1, O1, O2, G7.1 | TDR dumps, System Monitor, vendor traces, edit-and-replay | Each needs its own fixture or user decision | Yes |

## Open decisions

- **G7.1 (shader/PSO edits):** decided 2026-11-20: out of scope for now, pix-cli stays read-only (row is `not a target`).
- **Acquisition (X):** NSightAnalyzer excluded acquisition; here it is in scope because pixtool
  already provides it. Confirm.
- **Language/runtime:** C#/.NET 8 matches PIX's own runtime (`net8.0-windows`), so the L2 host can
  load PIX assemblies directly. The CLI itself can share the solution.
