#requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or updates BroadcastTransferService on 192.168.3.202 (Workgroup or Domain server).
  Runs cleanly as LocalSystem and authenticates to remote SMB shares using SmbCredentials
  (e.g. merkez\tv.admin) inside ACL-hardened appsettings.json.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-service.ps1 -TransferApiKey "xfr_..." -SmbUsername "merkez\tv.admin"
#>
param(
    [string]$InstallDir = "C:\Program Files\BroadcastTransferService",
    [string]$TransferApiKey = "",
    [string]$SmbUsername = "merkez\tv.admin",
    [string]$SmbPassword = ""
)

$ErrorActionPreference = 'Stop'
$svcName = "BroadcastTransferService"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSource = Join-Path $srcDir "BroadcastTransferService.exe"

if (-not (Test-Path $exeSource)) {
    throw "BroadcastTransferService.exe not found in $srcDir. Extract the release zip first."
}

if ([string]::IsNullOrWhiteSpace($TransferApiKey)) {
    $TransferApiKey = (Read-Host "192.168.100.82 TRANSFER_API_KEY (xfr_...) degerini girin").Trim()
}

if (-not [string]::IsNullOrWhiteSpace($SmbUsername) -and [string]::IsNullOrWhiteSpace($SmbPassword)) {
    $sec = Read-Host "SMB paylasim hesabi ($SmbUsername) sifresini girin" -AsSecureString
    $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
    try { $SmbPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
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

$targetConfig = Join-Path $InstallDir "appsettings.json"
$hadConfig = Test-Path $targetConfig

Write-Host "Copying service binaries to $InstallDir..." -ForegroundColor Cyan
Get-ChildItem -Path $srcDir -File | ForEach-Object {
    if ($_.Name -eq "appsettings.json" -and $hadConfig) {
        Write-Host "  [KEEP] Updating existing appsettings.json" -ForegroundColor Green
        return
    }
    if ($_.Name -in @("install-service.ps1", "uninstall-service.ps1")) { return }
    Copy-Item -Path $_.FullName -Destination (Join-Path $InstallDir $_.Name) -Force
}

# Inject TransferApiKey & SmbCredentials into appsettings.json safely
if (Test-Path $targetConfig) {
    $cfgObj = Get-Content $targetConfig -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not [string]::IsNullOrWhiteSpace($TransferApiKey)) {
        $cfgObj.TransferService.TransferApiKey = $TransferApiKey.Trim()
    }
    if ($null -eq $cfgObj.TransferService.PSObject.Properties["SmbCredentials"]) {
        $cfgObj.TransferService | Add-Member -NotePropertyName "SmbCredentials" -NotePropertyValue ([PSCustomObject]@{ Username = ""; Password = "" })
    }
    if (-not [string]::IsNullOrWhiteSpace($SmbUsername)) {
        $cfgObj.TransferService.SmbCredentials.Username = $SmbUsername.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($SmbPassword)) {
        $cfgObj.TransferService.SmbCredentials.Password = $SmbPassword
    }
    $cfgObj | ConvertTo-Json -Depth 10 | Set-Content -Path $targetConfig -Encoding UTF8

    # Restrict appsettings.json permissions strictly to SYSTEM and Administrators
    icacls $targetConfig /inheritance:r /grant:r "SYSTEM:(F)" "BUILTIN\Administrators:(F)" /Q | Out-Null
    Write-Host "  [OK] appsettings.json updated & ACL-locked (SYSTEM + Administrators only)" -ForegroundColor Green
}

$binPath = "`"$InstallDir\BroadcastTransferService.exe`""
if (-not $existing) {
    Write-Host "Creating Windows Service '$svcName' (LocalSystem + WNet SMB auth)..." -ForegroundColor Cyan
    sc.exe create $svcName binPath= $binPath start= auto DisplayName= "Semerkand Broadcast Transfer Service"
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
} else {
    sc.exe config $svcName binPath= $binPath start= auto obj= LocalSystem | Out-Null
}

sc.exe description $svcName "Semerkand TV 7/24 Automated Playout Clip Transfer & Verification Service" | Out-Null
sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

# Open Windows Firewall TCP 8091 on 202 for MCR Controller API Proxy
try {
    netsh advfirewall firewall delete rule name="BroadcastTransferService API Proxy (TCP 8091)" 2>$null | Out-Null
    netsh advfirewall firewall add rule name="BroadcastTransferService API Proxy (TCP 8091)" dir=in action=allow protocol=TCP localport=8091 | Out-Null
    Write-Host "  [OK] Windows Firewall TCP 8091 (Controller Proxy) acildi." -ForegroundColor Green
} catch { }

# Create Desktop shortcut for local Config Web UI (http://127.0.0.1:9560/)
try {
    $desktop = [Environment]::GetFolderPath("Desktop")
    $urlFile = Join-Path $desktop "Broadcast Transfer Ayarlari.url"
    Set-Content -Path $urlFile -Value "[InternetShortcut]`r`nURL=http://127.0.0.1:9560/`r`n" -Encoding ASCII
    Write-Host "  [OK] Masaustu kisayolu olusturuldu: $urlFile" -ForegroundColor Green
} catch { }

Write-Host ""
Write-Host "=== KURULUM TAMAMLANDI ===" -ForegroundColor Green
Write-Host "1) Servisi baslatin:"
Write-Host "   Start-Service $svcName"
Write-Host "2) Tarayicidan baglanti & sifre ayar arayuzunu acin (veya masaustundeki kisayola tiklayin):"
Write-Host "   http://127.0.0.1:9560/"
