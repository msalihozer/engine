$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$devCfg = Join-Path $root "config\engine.dev.json"
$clipsDir = Join-Path $root "test_clips"
$recDir = Join-Path $root "recordings"

New-Item -ItemType Directory -Force -Path $clipsDir, $recDir | Out-Null

# Create local dev config pointing to test_clips (since D:\Clips is on Dell EMC Server)
$cfgObj = Get-Content (Join-Path $root "config\engine.default.json") -Raw | ConvertFrom-Json
$cfgObj.engine.clips_directory = $clipsDir
$cfgObj.engine.recordings_directory = $recDir
$cfgObj.hardware.backend = "virtual"
$cfgObj | ConvertTo-Json -Depth 5 | Set-Content $devCfg -Encoding UTF8

$engineExe = Join-Path $root "build\BroadcastEngineService.exe"
$uiExe = Join-Path $root "ui\BroadcastControlUI\bin\Release\net8.0-windows\BroadcastControlUI.exe"

if (-not (Test-Path $engineExe)) { throw "Build engine first with scripts\build.ps1" }

Write-Host "Starting BroadcastEngineService (console mode)..." -ForegroundColor Cyan
Start-Process -FilePath $engineExe -ArgumentList "--console", "--config", "`"$devCfg`"" -WorkingDirectory $root
Start-Sleep -Seconds 1

if (Test-Path $uiExe) {
    Write-Host "Starting BroadcastControlUI (WPF)..." -ForegroundColor Green
    Start-Process -FilePath $uiExe -WorkingDirectory (Split-Path $uiExe)
}
