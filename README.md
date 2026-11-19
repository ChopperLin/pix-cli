# pix-cli

Agent-facing fact retrieval CLI for PIX on Windows captures. The goal is parity with what the PIX
GUI shows, delivered as semantic atoms with one versioned JSON result per call.

Data paths, cheapest first: documented `pixtool.exe`, timing-capture SQLite (`PixStorage.dll`),
then PIX's own managed request types hosted headless in a separate process (unsupported,
exact-build pinned). Admitted host: PIX on Windows **2505.30** (`WinPIX_release_2505.30001`) only.

```powershell
dotnet build .\PixCli.slnx -c Release
.\src\PixCli\bin\Release\net8.0-windows\pix-cli.exe doctor --pretty
dotnet test .\tests\PixCli.Tests -c Release
```

Current operations: `capabilities`, `describe <op>`, `doctor`, `version`. No arguments returns
the operation directory. Exit codes: 0 success, 1 operation failure, 2 usage error.

Global options: `--pretty`, `--detail`, `--help`, `--workspace <dir>` (default
`PIX_CLI_WORKSPACE` or `%LOCALAPPDATA%\pix-cli`), `--pix-dir <dir>` (default `PIX_CLI_PIX_DIR`
or the newest admitted registered install).

L2 probe (not a product path yet):

```powershell
dotnet build .\tools\probes\pix-host-probe -c Release -o .\.local\build\pix-host-probe
.\.local\build\pix-host-probe\pix-host-probe.exe --list-processes true
.\.local\build\pix-host-probe\pix-host-probe.exe --capture C:\path\game.wpix --max-events 50
```

Docs: [survey](docs/survey.md) · [capability matrix](docs/capability-matrix.md) ·
[roadmap](docs/roadmap.md) · [engineering rules](AGENTS.md).

Captures, run outputs and decompiled PIX code stay under `.local/` and never enter Git.
