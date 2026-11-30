param(
    [switch]$SkipEngineBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not $SkipEngineBuild) {
    Write-Host "=== Step 1: Building BroadcastEngineService (with AJA NTV2 SDK) ===" -ForegroundColor Cyan
    & "$PSScriptRoot\build.ps1" -EnableAja -SkipUI -RunTests
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Locate Inno Setup Compiler (ISCC.exe)
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install with: winget install JRSoftware.InnoSetup --scope user"
}

Write-Host "=== Step 2: Building Dell EMC Server Installer (BroadcastEngineSetup.exe) ===" -ForegroundColor Cyan
& $iscc "$root\installer\BroadcastEngineSetup.iss"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$setupExe = Join-Path $root "dist\BroadcastEngineSetup.exe"
if (-not (Test-Path $setupExe)) {
    throw "Expected installer not found at $setupExe"
}

$info = Get-Item $setupExe
$hash = (Get-FileHash $setupExe -Algorithm SHA256).Hash
Write-Host ""
Write-Host "=== INSTALLER READY FOR DELL EMC WINDOWS SERVER ===" -ForegroundColor Green
Write-Host "File   : $($info.FullName)"
Write-Host "Size   : $([math]::Round($info.Length / 1MB, 2)) MB"
Write-Host "SHA256 : $hash"
