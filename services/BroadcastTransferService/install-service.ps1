#requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or updates BroadcastTransferService on 192.168.3.202 as a 24/7 Windows Service.
  Configures the Windows Service Log On account (default: merkez\tv.admin), grants
  'Log on as a service' (SeServiceLogonRight), and configures automatic crash recovery.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-service.ps1 -ServiceAccount "merkez\tv.admin"
#>
param(
    [string]$InstallDir = "C:\Program Files\BroadcastTransferService",
    [string]$ServiceAccount = "merkez\tv.admin",
    [string]$ServicePassword = "",
    [string]$TransferApiKey = "",
    [switch]$UseLocalSystem
)

$ErrorActionPreference = 'Stop'
$svcName = "BroadcastTransferService"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSource = Join-Path $srcDir "BroadcastTransferService.exe"

if (-not (Test-Path $exeSource)) {
    throw "BroadcastTransferService.exe not found in $srcDir. Extract the release zip first."
}

# Prompt securely for service account password if not supplied via parameter
if (-not $UseLocalSystem -and -not [string]::IsNullOrWhiteSpace($ServiceAccount) -and [string]::IsNullOrWhiteSpace($ServicePassword)) {
    $sec = Read-Host "Windows servis hesabi ($ServiceAccount) sifresini girin" -AsSecureString
    $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
    try { $ServicePassword = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

function Grant-ServiceLogonRight([string]$AccountName) {
    try {
        $nt = New-Object System.Security.Principal.NTAccount($AccountName)
        $sid = $nt.Translate([System.Security.Principal.SecurityIdentifier]).Value
        $tmpCfg = Join-Path $env:TEMP "bts_secpol.cfg"
        $tmpDb  = Join-Path $env:TEMP "bts_secpol.sdb"
        secedit /export /cfg $tmpCfg /quiet | Out-Null
        $content = Get-Content $tmpCfg -Raw
        if ($content -notmatch [regex]::Escape("*$sid")) {
            if ($content -match "SeServiceLogonRight\s*=") {
                $content = $content -replace "(SeServiceLogonRight\s*=\s*[^\r\n]+)", "`$1,*$sid"
            } else {
                $content = $content -replace "\[Privilege Rights\]", "[Privilege Rights]`r`nSeServiceLogonRight = *$sid"
            }
            Set-Content -Path $tmpCfg -Value $content -Encoding Unicode
            secedit /configure /db $tmpDb /cfg $tmpCfg /areas USER_RIGHTS /quiet | Out-Null
            Write-Host "  [OK] Granted 'Log on as a service' right to $AccountName" -ForegroundColor Green
        }
        Remove-Item $tmpCfg, $tmpDb -Force -ErrorAction SilentlyContinue
    } catch {
        Write-Warning "Could not auto-grant SeServiceLogonRight for ${AccountName}: $($_.Exception.Message)"
    }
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

# Optionally inject TRANSFER_API_KEY directly into appsettings.json
if (-not [string]::IsNullOrWhiteSpace($TransferApiKey) -and (Test-Path $targetConfig)) {
    $cfgRaw = Get-Content $targetConfig -Raw -Encoding UTF8
    $cfgObj = $cfgRaw | ConvertFrom-Json
    $cfgObj.TransferService.TransferApiKey = $TransferApiKey.Trim()
    $cfgObj | ConvertTo-Json -Depth 10 | Set-Content -Path $targetConfig -Encoding UTF8
    Write-Host "  [OK] TransferApiKey updated in appsettings.json" -ForegroundColor Green
}

# Ensure service account can write to logs directory
if (-not $UseLocalSystem -and -not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
    Grant-ServiceLogonRight -AccountName $ServiceAccount
    icacls "C:\ProgramData\BroadcastTransferService" /grant "${ServiceAccount}:(OI)(CI)M" /T /Q | Out-Null
}

$binPath = "`"$InstallDir\BroadcastTransferService.exe`""
if (-not $existing) {
    Write-Host "Creating Windows Service '$svcName'..." -ForegroundColor Cyan
    if (-not $UseLocalSystem -and -not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
        sc.exe create $svcName binPath= $binPath start= auto obj= $ServiceAccount password= $ServicePassword DisplayName= "Semerkand Broadcast Transfer Service"
    } else {
        sc.exe create $svcName binPath= $binPath start= auto DisplayName= "Semerkand Broadcast Transfer Service"
    }
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
} else {
    sc.exe config $svcName binPath= $binPath start= auto | Out-Null
    if (-not $UseLocalSystem -and -not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
        sc.exe config $svcName obj= $ServiceAccount password= $ServicePassword | Out-Null
    }
}

sc.exe description $svcName "Semerkand TV 7/24 Automated Playout Clip Transfer & Verification Service" | Out-Null
sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

Write-Host ""
Write-Host "=== KURULUM TAMAMLANDI ===" -ForegroundColor Green
if ([string]::IsNullOrWhiteSpace($TransferApiKey)) {
    Write-Host "1) TRANSFER_API_KEY girin:"
    Write-Host "   notepad `"$targetConfig`""
}
Write-Host "2) Servisi baslatin (acilir acilmaz tum baglanti ve SMB kontrollerini yapar):"
Write-Host "   Start-Service $svcName"
Write-Host "3) Acilis kontrol logunu canli izleyin:"
Write-Host "   Get-Content `"C:\ProgramData\BroadcastTransferService\logs\transfer_$(Get-Date -Format yyyy-MM-dd).log`" -Wait -Tail 30"
