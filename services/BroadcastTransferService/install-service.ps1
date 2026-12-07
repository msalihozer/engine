#requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or updates BroadcastTransferService on 192.168.3.202 as a 24/7 Windows Service.
  IMPORTANT: Run with a domain/local service account that has SMB read access to
  \\192.168.3.70\tv_mam\HighRes, \\192.168.3.254\tv_yayin_arsiv, \\172.30.6.70\tv_it\Yayin_Listeleri
  and SMB write access to \\192.168.3.206\Clips (or ClipsSemTV).
#>
param(
    [string]$InstallDir = "C:\Program Files\BroadcastTransferService",
    [string]$ServiceAccount = "",
    [string]$ServicePassword = ""
)

$ErrorActionPreference = 'Stop'
$svcName = "BroadcastTransferService"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSource = Join-Path $srcDir "BroadcastTransferService.exe"

if (-not (Test-Path $exeSource)) {
    throw "BroadcastTransferService.exe not found in $srcDir. Extract the release zip first."
}

# Stop existing service if present
$existing = Get-Service -Name $svcName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping existing $svcName..." -ForegroundColor Yellow
    if ($existing.Status -ne 'Stopped') {
        Stop-Service -Name $svcName -Force
        Start-Sleep -Seconds 2
    }
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path "C:\ProgramData\BroadcastTransferService\logs" | Out-Null

# Preserve existing appsettings.json if already configured on 202!
$targetConfig = Join-Path $InstallDir "appsettings.json"
$hadConfig = Test-Path $targetConfig

Write-Host "Copying service binaries to $InstallDir..." -ForegroundColor Cyan
Get-ChildItem -Path $srcDir -File | ForEach-Object {
    if ($_.Name -eq "appsettings.json" -and $hadConfig) {
        Write-Host "  [KEEP] Preserving existing appsettings.json" -ForegroundColor Green
        return
    }
    if ($_.Name -in @("install-service.ps1", "uninstall-service.ps1")) { return }
    Copy-Item -Path $_.FullName -Destination (Join-Path $InstallDir $_.Name) -Force
}

$binPath = "`"$InstallDir\BroadcastTransferService.exe`""
if (-not $existing) {
    Write-Host "Creating Windows Service '$svcName'..." -ForegroundColor Cyan
    if (-not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
        sc.exe create $svcName binPath= $binPath start= auto obj= $ServiceAccount password= $ServicePassword DisplayName= "Semerkand Broadcast Transfer Service"
    } else {
        sc.exe create $svcName binPath= $binPath start= auto DisplayName= "Semerkand Broadcast Transfer Service"
    }
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
} else {
    sc.exe config $svcName binPath= $binPath start= auto | Out-Null
    if (-not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
        sc.exe config $svcName obj= $ServiceAccount password= $ServicePassword | Out-Null
    }
}

sc.exe description $svcName "Semerkand TV 7/24 Automated Playout Clip Transfer & Verification Service" | Out-Null
# Automatic crash recovery: restart after 5s, 15s, 30s
sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

Write-Host ""
Write-Host "=== KURULUM TAMAMLANDI ===" -ForegroundColor Green
Write-Host "1) Config dosyasini kontrol edin (TRANSFER_API_KEY girin):"
Write-Host "   notepad `"$targetConfig`""
Write-Host "2) SMB paylasimlarina erisen bir Windows kullanicisi gerekiyorsa:"
Write-Host "   services.msc -> 'Semerkand Broadcast Transfer Service' -> Log On sekmesinden kullaniciyi ayarlayin."
Write-Host "3) Servisi baslatin:"
Write-Host "   Start-Service $svcName"
Write-Host "4) Loglari canli izleyin:"
Write-Host "   Get-Content C:\ProgramData\BroadcastTransferService\logs\transfer_$(Get-Date -Format yyyy-MM-dd).log -Wait -Tail 30"
