# Batch S probe: does playback power state 1 ("Default State") instead of PIX's start state 0
# ("Stable Power State", D3D12 SetStablePowerState) change how often replays hit GPU driver faults?
#
# Runs each replay operation N times per condition, interleaved (the order of the two conditions
# is shuffled inside every pair), one pix-cli process per run, sequentially (every analysis also
# holds the pix-cli-pix-analysis lock). Condition "ps0" passes no option (PIX's default start state
# 0); "ps1" passes --power-state 1 (IPixGpuCaptureAnalysis::SetPowerState right after StartAnalysis).
# Writes runs.jsonl (one line per run: window, exit, error code, warnings, value check) into the
# output directory; analyze-ab.ps1 attributes event-log entries to runs afterwards.
# After every run: new WER %LOCALAPPDATA%\WerCrashDumps\WinPixEngineHost-*.dxdmp files are copied
# to -DumpDir (filename kept) and recorded with the run; no PIX process may be left behind.
# It never triggers a fault by other means: only the normal replays below.
# WARNING: on the RTX 5080 machine these replays caused repeated driver resets (black screens) the
# user saw; Batch S was stopped by the user. Do not run it again without the user's explicit consent.
param(
    [Parameter(Mandatory)] [string] $PixCli,
    [Parameter(Mandatory)] [string] $Workspace,
    [Parameter(Mandatory)] [string] $Fixtures,
    [Parameter(Mandatory)] [string] $OutDir,
    [Parameter(Mandatory)] [string] $DumpDir,
    [int] $N = 40,
    [string[]] $Ops = @('counters-gpu', 'occupancy-rt', 'counters-rt'),
    [int] $PauseMs = 3000,
    [int] $Seed = 20261120
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $OutDir, $DumpDir | Out-Null
$runsPath = Join-Path $OutDir 'runs.jsonl'
$werDir = Join-Path $env:LOCALAPPDATA 'WerCrashDumps'
$crashDir = Join-Path $env:LOCALAPPDATA 'CrashDumps'
function DumpSet($dir, $filter) { if (Test-Path $dir) { @(Get-ChildItem $dir -Filter $filter | ForEach-Object Name) } else { @() } }
$seenWer = [System.Collections.Generic.HashSet[string]]::new([string[]](DumpSet $werDir 'WinPixEngineHost-*.dxdmp'))
$seenCrash = [System.Collections.Generic.HashSet[string]]::new([string[]](DumpSet $crashDir 'WinPixEngineHost*.dmp'))

$gpu = Join-Path $Fixtures 'fixture-gpu.wpix'
$rt = Join-Path $Fixtures 'fixture-rt.wpix'
$counterNames = 'PS Invocations,IA Vertices,CS Invocations,CTAs Completed,VS Invocations,IA Primitives'
$defs = @{
    'counters-gpu' = @('gpu.counter-values', '--capture', $gpu, '--counters', $counterNames, '--limit', '500')
    'occupancy-rt' = @('gpu.occupancy', '--capture', $rt, '--limit', '50', '--max-points', '0')
    'counters-rt'  = @('gpu.counter-values', '--capture', $rt, '--counters', $counterNames, '--limit', '500')
}
$pixProcs = 'WinPixEngineHost', 'pix-api-host', 'pix-l2-host', 'pixtool', 'WinPix', 'PIXApp'

# Known-good values of the fixture (oracle of CounterValuesFixtureTests): PS 8192 at Global ID 6, CS 64 at Global ID 2.
function CheckValues($op, $data) {
    if ($op -ne 'counters-gpu' -or $null -eq $data) { return $null }
    $byGid = @{}; foreach ($e in $data.events) { if ($null -ne $e.globalId) { $byGid[[int]$e.globalId] = $e.counters } }
    return ($byGid[6].'PS Invocations' -eq 8192) -and ($byGid[6].'IA Vertices' -eq 3) -and ($byGid[2].'CS Invocations' -eq 64)
}

$rng = [Random]::new($Seed)
$seq = 0
for ($i = 1; $i -le $N; $i++) {
    foreach ($op in $Ops) {
        $conds = if ($rng.Next(2) -eq 0) { @('ps0', 'ps1') } else { @('ps1', 'ps0') }
        foreach ($cond in $conds) {
            $seq++
            $a = @($defs[$op]) + @('--workspace', $Workspace)
            if ($cond -eq 'ps1') { $a += @('--power-state', '1') }
            $start = [DateTime]::UtcNow
            $text = & $PixCli @a
            $exit = $LASTEXITCODE
            $end = [DateTime]::UtcNow
            $o = $null; try { $o = $text | ConvertFrom-Json -Depth 64 } catch { }
            # A replay engine may still be exiting for a moment after its host returned: wait up to 10 s.
            $left = @(); $lingerMs = 0
            for ($w = 0; $w -lt 40; $w++) {
                $left = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $pixProcs -contains $_.ProcessName } | ForEach-Object { "$($_.ProcessName):$($_.Id)" })
                if ($left.Count -eq 0) { break }
                Start-Sleep -Milliseconds 250; $lingerMs += 250
            }
            $newWer = @(); foreach ($f in (DumpSet $werDir 'WinPixEngineHost-*.dxdmp')) {
                if ($seenWer.Add($f)) {
                    $dest = Join-Path $DumpDir $f
                    if (-not (Test-Path $dest)) { Copy-Item (Join-Path $werDir $f) $dest }
                    $newWer += $f
                }
            }
            $newCrash = @(); foreach ($f in (DumpSet $crashDir 'WinPixEngineHost*.dmp')) { if ($seenCrash.Add($f)) { $newCrash += $f } }
            $warn = @($o.warnings | ForEach-Object { $_.code })
            # Phase evidence: the host's StartAnalysis duration (normally 0.7-1.5 s; a TDR inside it adds the 2 s TDR delay).
            $startMs = $null; $req = $o.provenance.apiHost.requestPath ?? $o.error.details.invocation.requestPath
            $runDir = if ($req) { Split-Path $req } else { $null }
            if ($runDir -and (Test-Path $runDir)) {
                foreach ($resp in Get-ChildItem $runDir -Filter *.response.json) {
                    try { $j = Get-Content $resp.FullName -Raw | ConvertFrom-Json -Depth 64 } catch { continue }
                    $v = if ($j.ok) { $j.data.analysis.startAnalysisMs } else { $j.error.details.startAnalysisMs }
                    if ($null -ne $v) { $startMs = [Math]::Max([int]$v, [int]($startMs ?? 0)) }
                }
            }
            $rec = [ordered]@{
                seq = $seq; round = $i; op = $op; condition = $cond
                startUtc = $start.ToString('O'); endUtc = $end.ToString('O'); seconds = [Math]::Round(($end - $start).TotalSeconds, 2)
                exit = $exit; ok = $o.ok; error = $o.error.code; errorMessage = $o.error.message
                warnings = $warn
                driverEventsReported = $o.warnings | Where-Object { $_.code -eq 'gpu.driver_errors_during_run' } | ForEach-Object { $_.gpuDriverEvents.total }
                appliedPowerState = $o.provenance.apiHost.analysisPowerState.id
                startAnalysisMs = $startMs; runDirectory = $runDir
                valuesOk = CheckValues $op $o.data
                newWerDumps = $newWer; newCrashDumps = $newCrash; leftover = $left; lingerMs = $lingerMs
            }
            ($rec | ConvertTo-Json -Compress -Depth 6) | Add-Content $runsPath
            "{0,4} {1,-13} {2} {3,6:n1}s exit={4} err={5} warn={6} dumps={7} left={8}" -f $seq, $op, $cond, $rec.seconds, $exit, $rec.error, ($warn -join ','), ($newWer -join ','), ($left -join ',')
            if ($left.Count -gt 0) { throw "PIX processes left behind after run $seq : $($left -join ', ')" }
            Start-Sleep -Milliseconds $PauseMs
        }
    }
}
