# pix-cli engineering rules

pix-cli retrieves facts from PIX on Windows captures for Agents, aiming for parity with what the
PIX GUI shows. See [survey](docs/survey.md), [capability matrix](docs/capability-matrix.md) and
[roadmap](docs/roadmap.md).

1. **Reuse before probing.** If `pixtool.exe` or the timing-capture SQLite path exposes a fact,
   wrap it; do not re-implement it through internal requests. Internal (L2) atoms cover only
   what those official paths lack.
2. **Sources are labelled.** Every result names its source tier (pixtool / timing SQLite /
   Automation / L2 internal request), the exact PIX build, and whether the path is official,
   officially described but unsupported, or unsupported/version-pinned.
3. **Exact builds only.** Admitted host: PIX 2505.30 (`WinPIX_release_2505.30001`). No version
   wildcards. A new PIX build gets a new host row only after the real-fixture suite passes.
   Unknown builds fail closed.
4. **Facts flow downward:** Agent Skill → deterministic wrapper → atom → source adapter.
   Diagnosis, causality and recommendations stay in the Skill. Wrappers only resolve, page,
   filter, join and compare exact facts.
5. **Atoms are semantic and self-contained.** Expose `event.state(GpuEventKey)`, not "select
   event then read panel". Each call re-establishes its scope and verifies the event name matches
   the Global ID. Never depend on a previous call's state.
6. **DAG order.** An atom is built only after the atoms it depends on are verified (see the
   matrix's "Depends on" column). L2 event atoms must first match pixtool's `save-event-list`
   output for the same capture.
7. **Probe code is separate.** Generic reflection dumps, arbitrary request invocation and
   experiments live under `tools/probes/`. Product code takes only the smallest proven path.
   Do not expose internal type names, request classes or blob layouts as product operations.
8. **Isolate PIX code.** L2 runs PIX assemblies in a separate, bounded host process. A crash,
   hang or dialog in PIX must not take down the CLI. Every run leaves no `WinPixEngineHost`,
   host or replay process behind.
9. **Distinct states.** Keep unknown, absent, empty, unavailable, unsupported-by-adapter,
   missing-PDB and not-yet-implemented distinct. Missing data never becomes zero or an empty list.
10. **Identity everywhere.** Every fact carries `CaptureKey` (hash + length + PIX build), exact
    scope (`GpuEventKey`, `ResourceKey`, `TimingKey`) and provenance. Counter IDs are per capture.
11. **Bounded output.** Stdout is exactly one versioned JSON result. Collections have stable order,
    cursor/limit paging, totals and explicit truncation. pixtool logs, CSVs and artifacts go under
    `.local/` or a caller-provided directory.
12. **Never touch the caller's capture.** Work on a run-local copy when a tool may write next to
    the input. Effectful operations (acquisition, artifact export, edits) are labelled as such.
13. **L2 host invariants** (proven on 2505.30, see survey): start `PIXApp` headless yourself, never
    Automation's own hosted path; detach `LayoutManager` from `ActiveDocumentChanged`; preflight
    every capture with `CaptureDocumentIdentity` before Automation `Open` (its error path
    deadlocks); reserve real stdout and redirect `Console.Out` before PIX starts; never start the
    host with exactly one command-line argument; bound every dispatcher call with a timeout.
    **PIX deletes a capture opened through Automation when it closes** (it is treated as an
    untitled new capture): hand PIX only a run-local copy, never the caller's file.
    pixtool command lines are built with `PixtoolCommandLine` (quoted `--opt="value"` form).
14. **Decompiled PIX code stays out of the repo.** Decompile only into a scratch or `.local/`
    directory; commit findings and our own code, never PIX source or binaries.
15. **Fixtures close rows.** A matrix row becomes `verified` only with a real fixture, exact build
    and clean shutdown. Captures and outputs stay under `.local/` and never enter Git.
