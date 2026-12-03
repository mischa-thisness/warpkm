#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish WarpKMWin (.NET 10 WPF single-file) into windows/WarpKMWin/publish.
    Supports live hot-redeploy via publish_stage when -RestartTray is passed.
.PARAMETER RestartTray
    Stop the \WarpKM-Peer scheduled task before copying and start it again afterwards.
.PARAMETER SelfContained
    Bundle the .NET runtime into WarpKMWin.exe so the target machine needs no .NET Desktop
    Runtime. The file is much larger, and runtime security fixes then arrive only by
    rebuilding with an updated SDK instead of through Windows Update. Without this switch
    the build is framework-dependent and needs the .NET 10 Desktop Runtime installed.
#>
param(
    [switch]$RestartTray,
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$projectDir = Join-Path $PSScriptRoot 'WarpKMWin'
$publishDir = Join-Path $projectDir 'publish'
$stageDir   = Join-Path $projectDir 'publish_stage'

$selfContainedArg = if ($SelfContained) { 'true' } else { 'false' }
$kind = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }

Write-Host "==> Publishing WarpKMWin ($kind) to $stageDir ..."
& dotnet publish (Join-Path $projectDir 'WarpKMWin.csproj') `
    -c Release -r win-x64 --self-contained $selfContainedArg `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

if ($RestartTray) {
    Write-Host "==> Stopping \WarpKM-Peer ..."
    schtasks /End /TN "\WarpKM-Peer" 2>$null | Out-Null
    Get-Process WarpKMWin -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
Copy-Item -Path (Join-Path $stageDir '*') -Destination $publishDir -Recurse -Force
Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue

Write-Host "==> Published: $(Join-Path $publishDir 'WarpKMWin.exe')"
Write-Host "    To run WarpKMWin elevated, copy this folder to `$env:ProgramFiles\WarpKM from an elevated shell"
Write-Host "    and start it from there (README: Elevation). Elevated from this folder, which any program you"
Write-Host "    run can modify, it reports a diagnostics issue and registers Start at login without elevation."

if ($RestartTray) {
    Write-Host "==> Restarting \WarpKM-Peer ..."
    schtasks /Run /TN "\WarpKM-Peer" | Out-Null
    Start-Sleep -Milliseconds 900
    Get-Process WarpKMWin -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
}
