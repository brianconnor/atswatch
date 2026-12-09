#Requires -Version 5.1
<#
.SYNOPSIS
    Poll every board, then refresh the roundup. One scheduled task instead of two.

.DESCRIPTION
    `watch` writes a digest; `tools\roundup.py` merges the digests folder into
    roundup.html and roundup.csv. They are deliberately uncoupled — the .NET poller
    knows nothing about Python — which means the roundup goes stale unless something
    runs it. That something is this script.

    Staleness matters in two ways. New digests do not appear until the roundup is
    regenerated, and `age_days` is computed at generation time, so it drifts by a day
    every day. The age column is the whole reason the roundup recomputes it from
    posted_at rather than copying the stored value, and it is only honest if the file
    is fresh.

    Point the scheduled task at this script instead of AtsWatch.exe and the page is
    always current when you open it.

.PARAMETER Data
    Project folder holding config.json, companies.csv, atswatch.db and digests\.
    Defaults to this script's own folder, which is the repo root.

.PARAMETER All
    Pass --all to watch: report every match rather than only what is new. Writes a
    digest even on a day with nothing new, which is the one case where a digest file
    is wanted despite the skip-empty rule.

.PARAMETER Exe
    Override the AtsWatch executable. Defaults to bin\Release\net8.0\AtsWatch.exe
    under -Data.

.EXAMPLE
    .\run-watch.ps1

.EXAMPLE
    .\run-watch.ps1 -All

.EXAMPLE
    # From Task Scheduler, capturing output:
    powershell -NoProfile -ExecutionPolicy Bypass -File C:\Projects\AtsWatch\run-watch.ps1 *> C:\Projects\AtsWatch\last-run.log
#>
[CmdletBinding()]
param(
    [string]$Data = $PSScriptRoot,
    [switch]$All,
    [string]$Exe
)

$ErrorActionPreference = 'Stop'

if (-not $Data) { $Data = (Get-Location).Path }
$root = (Resolve-Path -LiteralPath $Data).Path

if (-not $Exe) { $Exe = Join-Path $root 'bin\Release\net8.0\AtsWatch.exe' }

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Error "AtsWatch.exe not found at $Exe`nBuild it first:  dotnet build -c Release"
    exit 2
}

# --- 1. poll ---------------------------------------------------------------
# --data is the one real footgun in this project: without it a Debug run and a
# Release run keep separate databases and separate copies of companies.csv. Always
# pass it. See the comment block in Program.cs.
$watchArgs = @('watch', '--data', $root)
if ($All) { $watchArgs += '--all' }

& $Exe @watchArgs
$watchExit = $LASTEXITCODE

# $ErrorActionPreference does not catch a native exe's exit code, so check it.
if ($watchExit -ne 0) {
    Write-Error "watch exited $watchExit — roundup not refreshed"
    exit $watchExit
}

# --- 2. refresh the roundup ------------------------------------------------
# The roundup is a convenience, not the job. A missing Python must not turn a
# successful poll into a failed scheduled task, so this step warns and exits 0.
$script = Join-Path $root 'tools\roundup.py'
if (-not (Test-Path -LiteralPath $script)) {
    Write-Warning "tools\roundup.py not found — poll succeeded, roundup not refreshed"
    exit 0
}

$python = $null
foreach ($candidate in 'py', 'python') {
    if (Get-Command $candidate -ErrorAction SilentlyContinue) { $python = $candidate; break }
}
if (-not $python) {
    Write-Warning "neither 'py' nor 'python' is on PATH — poll succeeded, roundup not refreshed"
    exit 0
}

& $python $script '--data' $root '--quiet'
if ($LASTEXITCODE -ne 0) {
    Write-Warning "roundup.py exited $LASTEXITCODE — poll succeeded, roundup may be stale"
}

exit 0
