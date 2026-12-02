# Run from PowerShell 7 on Windows with an admitted PIX install. Produces one JSON summary.
param(
    [Parameter(Mandatory)][string]$Capture,
    [Parameter(Mandatory)][string]$Targets,
    [string]$Cli = "$PSScriptRoot\..\src\PixCli\bin\Release\net8.0-windows\pix-cli.exe",
    [string]$ResultsRoot = "$PSScriptRoot\..\.local\workflow-validation",
    [string]$Workspace,
    [switch]$ComparePixels
)
$ErrorActionPreference = 'Stop'
$watch = [Diagnostics.Stopwatch]::StartNew()
$run = New-Item -ItemType Directory -Path (Join-Path $ResultsRoot ([Guid]::NewGuid().ToString('N'))) -Force
if (!$Workspace) { $Workspace = Join-Path $run.FullName 'workspace' }
$capturePath = (Resolve-Path -LiteralPath $Capture).Path
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$receipts = [ordered]@{}

function Invoke-Pix([string]$Label, [string]$Operation, [string[]]$Options) {
    $psi = [Diagnostics.ProcessStartInfo]::new($cliPath)
    $psi.CreateNoWindow = $true
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($arg in (@($Operation, '--capture', $capturePath, '--workspace', $Workspace) + $Options)) {
        $psi.ArgumentList.Add($arg)
    }
    $p = [Diagnostics.Process]::Start($psi)
    try {
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        $p.WaitForExit()
        $raw = $stdout.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $run.FullName "$Label.json"), $raw)
        if (!$raw) { throw "$Operation returned no envelope. $($stderr.GetAwaiter().GetResult())" }
        $j = $raw | ConvertFrom-Json -Depth 100
        $receipts[$Label] = [ordered]@{ operation = $Operation; file = "$Label.json"; ok = $j.ok; elapsedMs = $j.elapsedMs; error = $j.error.code }
        return $j
    } finally { $p.Dispose() }
}

$result = [ordered]@{ schema = 'pix-cli/workflow-validation/1'; directory = $run.FullName; ok = $false; receipts = $receipts }
try {
    $identity = Invoke-Pix 'capture' 'capture.info' @()
    if (!$identity.ok) { throw $identity.error.message }
    $result.input = $identity.data.capture
    $info = Invoke-Pix 'document' 'gpu.info' @()
    if ($info.error.code -eq 'capture.needs_migration') {
        $upgraded = Join-Path $run.FullName 'upgraded.wpix'
        $upgrade = Invoke-Pix 'migration' 'capture.upgrade' @('--out', $upgraded)
        if (!$upgrade.ok) { throw $upgrade.error.message }
        $capturePath = $upgraded
        $info = Invoke-Pix 'migrated-document' 'gpu.info' @()
    }
    if (!$info.ok) { throw $info.error.message }
    $result.pix = $info.provenance.pix
    $result.application = $info.data.application
    $result.analyzed = $info.provenance.capture
    $first = Invoke-Pix 'first-overview' 'gpu.frame-overview' @()
    $warm = Invoke-Pix 'repeat-overview' 'gpu.frame-overview' @()
    if (!$first.ok -or !$warm.ok) { throw 'Overview failed.' }
    if ($first.data.replayCount -ne 0 -or $warm.data.replayCount -ne 0) { throw 'Overview started replay.' }
    $result.firstEventCaches = @($first.data.queues | ForEach-Object eventIndexCache)
    $result.repeatEventCaches = @($warm.data.queues | ForEach-Object eventIndexCache)
    $bundle = Invoke-Pix 'bundle' 'gpu.frame-report' @('--targets', $Targets)
    if (!$bundle.ok) { throw $bundle.error.message }
    $result.report = Join-Path $bundle.data.directory $bundle.data.report
    $evidence = Get-Content -LiteralPath (Join-Path $bundle.data.directory $bundle.data.evidence) -Raw | ConvertFrom-Json -Depth 100
    if ($evidence.capture.sha256 -ne $result.analyzed.sha256 -or $evidence.pixBuild -ne $result.pix.buildTag) { throw 'Report identity mismatch.' }
    $result.imageCount = $evidence.exports.succeeded
    $result.ok = $evidence.exports.total -eq $evidence.exports.succeeded
    if ($ComparePixels) {
        $result.comparison = @(
            foreach ($image in $evidence.exports.images) {
                $single = Invoke-Pix "single-$($image.index)" 'gpu.export-target' @('--global-id', $image.globalId, '--target', $image.target)
                $match = $false
                $pixels = $null
                if ($image.ok -and $single.ok) {
                    $a = $image.artifact
                    $b = $single.data.artifact
                    $pixels = & "$PSScriptRoot/compare-target-pixels.ps1" -Left (Join-Path $bundle.data.directory $a.path) -Right $b.path
                    $match = $image.event.queueId -eq $single.data.event.queueId -and $image.event.globalId -eq $single.data.event.globalId -and
                        $image.target -eq $single.data.target -and $a.width -eq $b.width -and $a.height -eq $b.height -and $a.bitDepth -eq $b.bitDepth -and
                        $pixels.equal
                }
                if (!$match) { $result.ok = $false }
                [ordered]@{ globalId = $image.globalId; target = $image.target; pixelsAndScopeMatch = $match; pixels = $pixels }
            }
        )
    }
} catch { $result.failure = $_.Exception.Message; $result.ok = $false }
$result.elapsedMs = $watch.ElapsedMilliseconds
$json = $result | ConvertTo-Json -Depth 12
[IO.File]::WriteAllText((Join-Path $run.FullName 'validation.json'), $json)
$json
if (!$result.ok) { exit 1 }
