# Batch S probe: attributes event-log entries to the runs of run-ab.ps1 and tabulates them per
# (operation, condition). Run i owns [start_i, start_{i+1}) (the last run owns 60 s after its end),
# so every entry is counted exactly once. Sources (read only):
#   System:      nvlddmkm (any id, level 1-3; 153 = "Error occurred on GPUID"), Display 4101 (TDR recovered)
#   Application: Windows Error Reporting 1001 "LiveKernelEvent" with P1 141 (GPU timeout / TDR),
#                Application Error 1000 for WinPixEngineHost.exe (engine crash)
# A "faulted" run has at least one of these entries. Fisher's exact test (two-sided) compares
# faulted-run counts between the conditions.
# -TailSeconds: how long after the last recorded run its window extends (use a short one when a later run was killed unrecorded).
param([Parameter(Mandatory)] [string] $OutDir, [int] $TailSeconds = 60)
$ErrorActionPreference = 'Stop'
# ConvertFrom-Json already turns ISO strings into DateTime (Kind Utc); re-parsing them would apply the local offset.
function Utc($v) { if ($v -is [DateTime]) { $v.ToUniversalTime() } else { [DateTime]::Parse($v, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime() } }
$runs = @(Get-Content (Join-Path $OutDir 'runs.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
$runs = @($runs | Sort-Object { Utc $_.startUtc })
$t0 = Utc $runs[0].startUtc
$t1 = (Utc $runs[-1].endUtc).AddSeconds($TailSeconds)

$entries = [System.Collections.Generic.List[object]]::new()
function Add-Entries($events, $kind) { foreach ($e in $events) { $entries.Add([pscustomobject]@{ time = $e.TimeCreated.ToUniversalTime(); kind = $kind }) } }
$sys = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'nvlddmkm', 'Display'; StartTime = $t0.ToLocalTime(); EndTime = $t1.ToLocalTime() } -ErrorAction SilentlyContinue)
Add-Entries ($sys | Where-Object { $_.ProviderName -eq 'nvlddmkm' -and $_.Id -eq 153 }) 'nv153'
Add-Entries ($sys | Where-Object { $_.ProviderName -eq 'nvlddmkm' -and $_.Id -ne 153 -and $_.Level -le 3 }) 'nvOther'
Add-Entries ($sys | Where-Object { $_.ProviderName -eq 'Display' -and $_.Id -eq 4101 }) 'display4101'
$wer = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Windows Error Reporting'; Id = 1001; StartTime = $t0.ToLocalTime(); EndTime = $t1.ToLocalTime() } -ErrorAction SilentlyContinue)
# WER logs each LiveKernelEvent twice (queued, then with its cab); one report per Report Id, at its first entry.
$lke = @($wer | Where-Object { $_.Message -match 'LiveKernelEvent' -and $_.Message -match 'P1: 141' } | Sort-Object TimeCreated |
    Group-Object { if ($_.Message -match 'Report Id: ([0-9a-f-]+)') { $Matches[1] } else { $_.RecordId } } | ForEach-Object { $_.Group[0] })
Add-Entries $lke 'lke141'
$app = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Application Error'; Id = 1000; StartTime = $t0.ToLocalTime(); EndTime = $t1.ToLocalTime() } -ErrorAction SilentlyContinue)
Add-Entries ($app | Where-Object { $_.Message -match 'WinPixEngineHost' }) 'engineCrash'

$kinds = 'nv153', 'nvOther', 'display4101', 'lke141', 'engineCrash'
for ($i = 0; $i -lt $runs.Count; $i++) {
    $s = Utc $runs[$i].startUtc
    $e = if ($i + 1 -lt $runs.Count) { Utc $runs[$i + 1].startUtc } else { $t1 }
    $mine = @($entries | Where-Object { $_.time -ge $s -and $_.time -lt $e })
    foreach ($k in $kinds) { $runs[$i] | Add-Member -NotePropertyName $k -NotePropertyValue @($mine | Where-Object kind -eq $k).Count -Force }
    $runs[$i] | Add-Member -NotePropertyName faulted -NotePropertyValue ($mine.Count -gt 0) -Force
}
$runs | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 6 } | Set-Content (Join-Path $OutDir 'runs-attributed.jsonl')

function LogFact([int]$n) { $s = 0.0; for ($k = 2; $k -le $n; $k++) { $s += [Math]::Log($k) }; $s }
function Fisher([int]$a, [int]$b, [int]$c, [int]$d) {
    # 2x2 [[a b] [c d]], rows = condition, columns = faulted / clean; two-sided.
    $r1 = $a + $b; $r2 = $c + $d; $c1 = $a + $c; $n = $r1 + $r2
    $base = (LogFact $r1) + (LogFact $r2) + (LogFact $c1) + (LogFact ($n - $c1)) - (LogFact $n)
    function P([int]$x) { [Math]::Exp($base - (LogFact $x) - (LogFact ($r1 - $x)) - (LogFact ($c1 - $x)) - (LogFact ($r2 - $c1 + $x))) }
    $p0 = P $a; $p = 0.0
    for ($x = [Math]::Max(0, $c1 - $r2); $x -le [Math]::Min($r1, $c1); $x++) { $px = P $x; if ($px -le $p0 * (1 + 1e-9)) { $p += $px } }
    [Math]::Min(1.0, $p)
}

$rows = foreach ($g in ($runs | Group-Object op, condition | Sort-Object Name)) {
    $r = $g.Group
    [pscustomobject]@{
        op = $r[0].op; condition = $r[0].condition; runs = $r.Count
        faultedRuns = @($r | Where-Object faulted).Count
        # StartAnalysis normally takes 0.7-1.5 s; >= 2.5 s means it sat through a TDR (2 s delay) at power state 0.
        faultedInStartAnalysis = @($r | Where-Object { $_.faulted -and $_.startAnalysisMs -ge 2500 }).Count
        faultedPhaseUnknown = @($r | Where-Object { $_.faulted -and $null -eq $_.startAnalysisMs }).Count
        nv153 = ($r | Measure-Object nv153 -Sum).Sum; nvOther = ($r | Measure-Object nvOther -Sum).Sum
        display4101 = ($r | Measure-Object display4101 -Sum).Sum; lke141 = ($r | Measure-Object lke141 -Sum).Sum
        engineCrash = ($r | Measure-Object engineCrash -Sum).Sum
        failedRuns = @($r | Where-Object { -not $_.ok }).Count
        errors = (@($r | Where-Object { $_.error } | Group-Object error | ForEach-Object { "$($_.Name) x$($_.Count)" }) -join '; ')
        warnedRuns = @($r | Where-Object { $_.warnings -contains 'gpu.driver_errors_during_run' }).Count
        wrongValues = @($r | Where-Object { $_.valuesOk -eq $false }).Count
        werDumps = (@($r | ForEach-Object { $_.newWerDumps } | Where-Object { $_ }) -join ', ')
        medianSeconds = ($r.seconds | Sort-Object)[[int][Math]::Floor($r.Count / 2)]
    }
}
$rows | Format-Table -AutoSize | Out-String -Width 300
$tests = foreach ($op in ($rows.op | Select-Object -Unique) + @('all')) {
    $sel = if ($op -eq 'all') { $runs } else { @($runs | Where-Object op -eq $op) }
    $a = @($sel | Where-Object { $_.condition -eq 'ps0' -and $_.faulted }).Count; $b = @($sel | Where-Object { $_.condition -eq 'ps0' -and -not $_.faulted }).Count
    $c = @($sel | Where-Object { $_.condition -eq 'ps1' -and $_.faulted }).Count; $d = @($sel | Where-Object { $_.condition -eq 'ps1' -and -not $_.faulted }).Count
    [pscustomobject]@{ op = $op; ps0Faulted = "$a/$($a + $b)"; ps1Faulted = "$c/$($c + $d)"; fisherTwoSidedP = [Math]::Round((Fisher $a $b $c $d), 4) }
}
$tests | Format-Table -AutoSize | Out-String -Width 200
@{ perCell = $rows; tests = $tests; window = @{ fromUtc = $t0.ToString('O'); toUtc = $t1.ToString('O') }; entries = $entries.Count } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $OutDir 'summary.json')
