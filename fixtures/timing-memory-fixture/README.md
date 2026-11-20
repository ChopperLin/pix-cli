# timing-memory-fixture: page faults, PIX custom allocators and D3D12 residency (batch P)

A small console app for PIX **timing** captures (T1.13, T1.15, T1.17). One mode per run; every mode
repeats the same round every `--interval-ms` (200) for `--seconds`, each round one PIX CPU event
`Round` (with a nested event per step) on the thread `FixtureMain`, so every complete round inside a
capture has the same expected facts. The log `<out>/timing-memory-<mode>.log` lists each round's
addresses and results.

```text
timing-memory-fixture.exe caps|pagefaults|pixalloc|residency|pressure [--seconds S] [--interval-ms N]
                          [--out DIR] [--adapter I] [--pressure-mb M]
```

| Mode | Round script |
|---|---|
| `pagefaults` | step `DemandZero`: commit 256 fresh pages, write one byte each. `GuardPage`: commit 32 pages, write them, `VirtualProtect(PAGE_GUARD)`, read each (SEH catches the 32 guard violations), read again. `Transition`: commit 128 pages, write them, `VirtualUnlock` (removes unlocked pages from the working set), read each again. `CopyOnWrite`: 64-page pagefile section, write all pages through a `FILE_MAP_WRITE` view, map a `FILE_MAP_COPY` view, read each page, then write each page. All regions are released at the end of the round. |
| `pixalloc` | `PIXRecordMemoryAllocationEvent` for allocator 1: 16 blocks i = 0..15 at the synthetic address `0x5A0000000000 + (1 << 32) + (round << 20) + i * 0x1000`, size `64 * (i + 1)`, metadata `(round << 16) \| i`; allocator 100: 4 blocks of 4096 B. Then `PIXRecordMemoryFreeEvent` for the even i of allocator 1 (8 leaks per round) and all 4 of allocator 100. Nothing is really allocated. |
| `residency` | on adapter `--adapter` (0 = RTX 5080 here): 6 committed 4 MiB buffers and 2 4 MiB heaps created once; per round `Evict(all 8)`, `MakeResident(all 8)`, `Evict(2 buffers + 1 heap)`, `EnqueueMakeResident` of those 3 (fence wait), `SetResidencyPriority(all 8, HIGH / NORMAL alternating)`. |
| `pressure` | committed 64 MiB buffers up to the adapter's local budget + 2 GiB (capped by `--pressure-mb`, 20480), then per round one command list copying 256 B from every buffer (so all must be resident), executed and waited for. Run only under the PIX analysis lock (no other replay on the GPU); nothing is read out of bounds. |
| `caps` | prints the adapters with their local / non-local budgets. On this machine the AMD iGPU is UMA (local budget ~104 GB), so only the RTX 5080 (15,209 MiB budget) can be pushed over budget. |

## Build and capture

WinPixEventRuntime is required (`.local/deps/winpixeventruntime`, NuGet 1.0.240308001):

```powershell
cmake -S fixtures/timing-memory-fixture -B <ws>/build/timing-memory-fixture -G "Visual Studio 17 2022" -A x64 `
      -DWINPIXEVENTRUNTIME_DIR=E:/Code/pix-cli/.local/deps/winpixeventruntime
cmake --build <ws>/build/timing-memory-fixture --config RelWithDebInfo
$exe = "<ws>\build\timing-memory-fixture\RelWithDebInfo\timing-memory-fixture.exe"
pix-cli timing.capture --exe $exe --args "pagefaults --seconds 6 --out <dir>" --out <timing-p>\pagefaults.wpix --duration-ms 3000 --page-faults true
pix-cli timing.capture --exe $exe --args "pixalloc --seconds 6 --out <dir>"   --out <timing-p>\pixalloc.wpix   --duration-ms 3000 --pix-alloc-events true
pix-cli timing.capture --exe $exe --args "residency --seconds 6 --out <dir>"  --out <timing-p>\residency.wpix  --duration-ms 3000
pix-cli timing.capture --exe $exe --args "pressure --seconds 9 --interval-ms 300 --out <dir>" --out <timing-p>\pressure.wpix --duration-ms 6000
```

Captures (PIX 2610.28, `.local/fixtures/timing-p`, never committed): `pagefaults.wpix` 9,605,120 B
(sha256 ee660a88…), `pixalloc.wpix` 8,458,240 B (29720bd9…), `residency.wpix` 16,228,352 B
(b54399bc…), `pressure.wpix` 15,654,912 B (4c6cc479…, 270 × 64 MiB = 17,280 MiB against a 15,209 MiB
budget; local usage 17,295 MiB every round).

## What PIX recorded (= P3S and MCP oracles, `tools/probes/timing-p3s-oracle/compare_p.py`)

- **Page faults** (`FaultType` = PIX's PageFaultQueryType: 0 Transition, 1 DemandZero, 2 CopyOnWrite,
  3 GuardPage, 4 HardPageFault; `FaultingAddress` = the faulting instruction, `FaultedPageAddress` = the
  data page). Per complete round: `Transition` step 128 Transition (the retouch) plus clustered
  DemandZero first touches; `CopyOnWrite` step 64 DemandZero (section view writes) + 64 Transition
  (copy view reads) + 64 CopyOnWrite (copy view writes); `GuardPage` step 32 Transition (the guarded
  pages; PIX's GuardPage type appeared only for thread-stack guard pages) plus clustered DemandZero;
  `DemandZero` step 46 DemandZero for 256 pages (Windows resolves fresh private pages in clusters; the
  count was 46 in both captures taken, the Transition step's first-touch count was 23 and 38).
- **Custom allocators**: allocator id n is PIX allocator 32 + n ("CustomAlloc n", GUI "Title Allocator
  n"); `Flags` holds the metadata argument. Capture Options gains no entry for `--pix-alloc-events`.
- **Residency**: none of the explicit calls produced a `ResidenceOperations` row, nor did the pressure
  run produce any `DemotedAllocations` / `AllocationMigrations` / `MemoryUsageSamples` row. The only
  rows PIX stores on PC are one MakeResident (residency count 1) per command allocator the D3D12 runtime
  makes resident (pressure: 1; DirectStorage fixture: 3; d3d12-fixture: 1).
