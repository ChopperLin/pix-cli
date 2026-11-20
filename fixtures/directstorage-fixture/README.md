# directstorage-fixture: a fixed DirectStorage request script (batch P, T1.18)

A console app that repeats one DirectStorage round every `--interval-ms` (200) for `--seconds`, each round
one PIX CPU event `Round` on the thread `FixtureMain`. Built against several DirectStorage NuGet versions
from the same source (`-DDSTORAGE_DIR`, `-DDSTORAGE_VERSION`). Every request gets the cancellation tag
`(round << 16) | code`.

```text
directstorage-fixture.exe run [--seconds S] [--interval-ms N] [--out DIR] [--adapter I]
```

Startup writes into `--out`: `ds-a.bin` 1 MiB, `ds-b.bin` 256 KiB, `ds-c.bin` 4 MiB and `ds-d.gdf`
(1 MiB GDeflate-compressed with `DStorageCreateCompressionCodec`, 4,232 B). Queues: `FixtureFileQueue`
(file, normal), `FixtureMemoryQueue` (memory), `FixtureErrorQueue` (file), `FixtureCancelQueue` (file, low),
all with capacity 8192 and the D3D12 device of adapter 0. Per round:

| Queue | Script |
|---|---|
| file | `a` 1 MiB → memory; `b0`–`b3` 64 KiB at 0 / 64K / 128K / 192K → memory; `c` 4 MiB → GPU buffer; `d` GDeflate 4,232 B → 1 MiB GPU buffer; `EnqueueStatus` (index round & 1); `EnqueueSignal`; `Submit` |
| memory | `m` 256 KiB → GPU buffer; `EnqueueRequests` batch of 2 × 64 KiB memory → memory (fence already signalled); `EnqueueSetEvent`; `EnqueueSignal`; `Submit` |
| error | 64 KiB at the end of `ds-b.bin` (fails with E_DSTORAGE_END_OF_FILE 0x89240007); `EnqueueStatus`; `EnqueueSignal`; `Submit` |
| cancel | 2 × 64 KiB of `ds-a.bin`; `CancelRequestsWithTag(0xFFFF, 0xC0DE)` before `Submit`; `EnqueueSignal`; `Submit` |

The round waits for all four fences and the event and checks the CPU results and both status entries.
`GetCompressionSupport(GDEFLATE)` is 0x19 on the RTX 5080 (GPU optimized, copy and compute queue).

## Build and capture

```powershell
# NuGet Microsoft.Direct3D.DirectStorage, extracted to .local/deps/directstorage-<version>
cmake -S fixtures/directstorage-fixture -B <ws>/build/directstorage-ds14 -G "Visual Studio 17 2022" -A x64 `
      -DWINPIXEVENTRUNTIME_DIR=E:/Code/pix-cli/.local/deps/winpixeventruntime `
      -DDSTORAGE_DIR=E:/Code/pix-cli/.local/deps/directstorage-1.4.0-preview2-2606.904 -DDSTORAGE_VERSION=1.4.0-preview2-2606.904
cmake --build <ws>/build/directstorage-ds14 --config RelWithDebInfo
pix-cli timing.capture --exe <ws>\build\directstorage-ds14\RelWithDebInfo\directstorage-fixture.exe `
        --args "run --seconds 6 --out <dir>" --out <timing-p>\directstorage-ds14.wpix --duration-ms 3000 --file-io true
```

Captures (PIX 2610.28, `.local/fixtures/timing-p`, never committed): `directstorage-ds14.wpix`
(1.4.0-preview2) 12,525,568 B (sha256 6c77fc51…) and `directstorage-ds13.wpix` (1.3.0) 24,956,928 B
(298c0f1d…), 16 complete rounds each; `directstorage-ds12.wpix` (1.2.4, the earlier two-queue script)
30,797,824 B (8ed7dfbf…).

## What PIX recorded (= P3S QueryDS14* and MCP tc_query_ds14_*)

Every version lands in the `DS14*` tables; the older `DsQueue` / `DsBatch` / `DsRange` / `DsWorkBlock`
tables stay empty. Per round: file queue 7 EnqueueRequest + EnqueueStatus + EnqueueSignal + Submit +
StatusCompleted + SignalCompleted (12) and processing 7 FileIO, 7 RequestStarted / RequestCompleted,
5 CpuDecompress (memory destinations), GpuCopy (`c`), GpuUpload + GpuDecompress (`d`) (29); memory
queue 3 EnqueueRequest (`m` and the batch's two), EnqueueBatch (2 requests), EnqueueSetEvent,
EnqueueSignal, Submit, SetEventCompleted, SignalCompleted (9), processing 3 started / completed + GpuCopy
(7); error queue 6 queue ops, request completed with 0x89240007 (also on StatusCompleted); cancel queue
2 EnqueueRequest + signal, submit, completion (5), processing 2 RequestCompleted with 0x800703E3
(ERROR_OPERATION_ABORTED). Not stored: queue names, file paths (NameId / PathId null), status arrays,
`DS14CancelledRequest`, `DS14QueueHardware`, cancellation tags. `DS14ActivitySummary.TotalBytesRead`
is a whole number of rounds × 5,509,256 B (the file queue's bytes), written after the capture stop.
