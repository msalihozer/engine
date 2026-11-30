# Run as Administrator on Dell EMC Windows Server to install BroadcastEngineService
param(
    [string]$BinPath = "$PSScriptRoot\..\build\BroadcastEngineService.exe",
    [string]$ConfigPath = "$PSScriptRoot\..\config\engine.default.json"
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path $BinPath).Path
$cfg = (Resolve-Path $ConfigPath).Path
$svcName = "BroadcastEngineService"

Write-Host "Installing Windows Service '$svcName'..." -ForegroundColor Cyan
sc.exe create $svcName binPath= "`"$exe`" --service --config `"$cfg`"" start= auto DisplayName= "Broadcast TV Playout & Ingest Engine"
sc.exe description $svcName "24/7 1080i50 MXF Broadcast Playout, Live SDI Pass-through & Ingest Engine (AJA/DeckLink)"
# Configure automatic crash recovery (restart immediately after 3s on failure)
sc.exe failure $svcName reset= 86400 actions= restart/3000/restart/3000/restart/5000
Write-Host "Service installed. Start with: Start-Service $svcName" -ForegroundColor Green
