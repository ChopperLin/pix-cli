# Downloads the WinPixEventRuntime NuGet package into .local/deps (never committed).
# By running this you accept the WinPixEventRuntime license:
# https://www.nuget.org/packages/WinPixEventRuntime
param([string]$Version = "1.0.240308001")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$deps = Join-Path $root ".local/deps"
$dest = Join-Path $deps "winpixeventruntime"
New-Item -ItemType Directory -Force $deps | Out-Null
$pkg = Join-Path $deps "WinPixEventRuntime.$Version.nupkg"
Invoke-WebRequest "https://www.nuget.org/api/v2/package/WinPixEventRuntime/$Version" -OutFile $pkg
if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
Expand-Archive -Path $pkg -DestinationPath $dest
Write-Output $dest
