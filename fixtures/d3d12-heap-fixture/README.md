# d3d12-heap-fixture: heaps, placement, aliasing and tile mappings oracle

A second tiny D3D12 app with exact memory-layout answers for G3.8 (`gpu.heaps`). It is separate
from `d3d12-fixture` so that fixture's object ids stay unchanged. Source is committed; builds and
captures stay under `.local/`.

## Build and capture

```powershell
cmake -S fixtures/d3d12-heap-fixture -B .local/build/d3d12-heap-fixture -G "Visual Studio 17 2022" -A x64
cmake --build .local/build/d3d12-heap-fixture --config Release
# Take the machine-wide analysis lock (Global\pix-cli-pix-analysis) around pixtool, like pix-cli does.
$px = "C:\Program Files\Microsoft PIX\2610.28\pixtool.exe"
$exe = ".\.local\build\d3d12-heap-fixture\Release\d3d12-heap-fixture.exe"
Start-Process $px -NoNewWindow -Wait -ArgumentList "launch $exe --setenv=`"FIXTURE_SECONDS=40`" take-capture --frames=1 save-capture .\.local\fixtures\heap-fixture-gpu.wpix"
```

PIX 2610.28 on an RTX 5080 (driver 32.0.16.1742): 327,821 bytes, ~2 s.

## Oracle

| Object | Expected |
|---|---|
| `HeapFixtureBufferHeap` | DEFAULT, 1,048,576 bytes, alignment 65,536, `ALLOW_ONLY_BUFFERS` |
| `HeapFixtureAliasA` | placed buffer at offset 0, 65,536 bytes |
| `HeapFixtureAliasB` | placed buffer at offset 0, 131,072 bytes (aliases A over 65,536 bytes) |
| `HeapFixtureAliasC` | placed buffer at offset 65,536, 65,536 bytes (aliases B over 65,536 bytes) |
| `HeapFixturePlacedD` | placed buffer at offset 262,144, 65,536 bytes (no alias) |
| `HeapFixtureTileHeap` | DEFAULT, 262,144 bytes (4 tiles), non-RT/DS textures only |
| `HeapFixtureReservedTex` | reserved 256×256 R8G8B8A8_UNORM, 4 tiles of 128×128 texels, 1 standard mip, no packed mips |
| `HeapFixtureUpload` | committed UPLOAD buffer, 65,536 bytes |

Tile mappings: at startup tiles (0,0) and (1,0) map to heap tiles 0 and 1. Every frame maps
(0,1) to heap tile 2 with `UpdateTileMappings` before the command list runs, so the captured frame
starts with 3 mapped tiles and contains one UPDATE event (region start (0,1), 1 tile, heap start
offset 2). The command list has aliasing barriers A → B and B → C and copies 256 bytes into B and C.
