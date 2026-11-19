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

## Status (2026-11-19)

| Phase | State |
|---|---|
| P0 | **Done.** `capabilities`, `describe`, `doctor`, `version`; exact host admission (2610.28; 2505.30 retired), job-contained bounded runner, versioned JSON envelope. |
| Fixture | **Done.** `fixtures/d3d12-fixture` (deterministic oracle app) + GPU and timing captures under `.local/fixtures`, re-captured with 2610.28; 2505.30 captures kept as the migration oracle. |
| P1 | **First slice verified on the fixture:** `capture.info`, `gpu.events` (G0.1 structure), `gpu.screenshot` (G0.3), `gpu.export-target` (G3.2), `capture.upgrade` (migration), all re-verified on 2610.28. Counter columns blocked by missing counter permission on this machine. Remaining: X1–X4 acquisition atoms, G0.2, G0.4–G0.7, G5.3. |
| P1-T | **Verified on the fixture:** `timing.info`, `timing.events`, `timing.executions`, `timing.counters` (T0.1, T0.2, T1.1–T1.3). |
| P2 | **Gate passed on the PIX API.** `src/PixApiHost` (net10.0, one request per bounded process) over `PixApiCsExt.dll`: `PIX_EVENT_INFO` (Index, ParentIndex, Name, GpuId) equals pixtool's event list row for row on the fixture, DLSSRR-OFF (20,980 events, 3,109 Global IDs) and DLSSRR-ON (20,896 / 3,240). Static document reads need no replay (game: open 1.7 s, events 0.2 s vs ~75 s for pixtool). Shipped: `gpu.info` (G0.8), `gpu.events --source api` (G0.1/G1.1), `gpu.event` (G1.2). Then `gpu.resources` (G3.1), `gpu.objects` (G1.3 partial) and `gpu.state` (G2.1/G2.2/G2.3/G2.5, static program state). Next: shader identity and disassembly (G2.6, `IPixShader::GetNodes`), then the replay-based API rows (timing, counters, texture/buffer bytes) once replay works on this machine. `gpu.resource-history` (G3.5) is static: an exact scan reconciled against PIX's own binding list. |
| Replay | **Works on driver 617.42.** `gpu.export-target` on DLSSRR-OFF draw 347 succeeds (49 s). `gpu.replay-check` reports PIX's own verdict before any long replay (capture vs analysis GPU/driver). `gpu.resource` (G3.3/G3.4/G3.6) and `gpu.shader` (G2.6, HLSL source via analysis) work through the PIX API replay. `gpu.timing` waits on the performance-logging permission. |
| Game capture | **Opens after migration.** 2610.28 needs `capture.upgrade` (~20 s per 3.3 GB). `gpu.events` closes on DLSSRR-OFF (20,980 events, 3,109 Global IDs). Replay-dependent atoms (`gpu.export-target`) hit `replay.device_removed` on this machine: capture RTX 5070 Ti / driver 617.42, analysis RTX 5080 / driver 610.88. Next: update the analysis driver (≥ 617.42) or replay on the capture machine. |

94 tests pass on 2610.28 (unit + fixture oracle + legacy-capture migration + PIX API host).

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

- **G7.1 (shader/PSO edits):** these mutate replay state. In scope for parity, or read-only only?
- **Acquisition (X):** NSightAnalyzer excluded acquisition; here it is in scope because pixtool
  already provides it. Confirm.
- **Language/runtime:** C#/.NET 8 matches PIX's own runtime (`net8.0-windows`), so the L2 host can
  load PIX assemblies directly. The CLI itself can share the solution.
