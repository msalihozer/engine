# Semerkand-TV BroadcastTransferService v2.0 — 192.168.3.202 Güncelleme Scripti
# Mevcut C:\ProgramData\BroadcastTransferService\live-config.json ayarlarına dokunmadan
# servisi v2.0'a (As-Run, Grafik, Teknik, Sistem log toplayıcı + Sem-Otomasyon-Log) yükseltir.
param(
    [string]$InstallDir = "C:\BroadcastTransferService",
    [string]$ServiceName = "BroadcastTransferService"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$ProjPath = Join-Path $PSScriptRoot "BroadcastTransferService.csproj"

Write-Host "=== [1/4] Git güncellemesi çekiliyor ===" -ForegroundColor Cyan
git -C $RepoRoot pull --ff-only origin main

Write-Host "=== [2/4] Mevcut servis durduruluyor ($ServiceName) ===" -ForegroundColor Cyan
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne "Stopped") {
    Stop-Service -Name $ServiceName -Force
    $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
}

Write-Host "=== [3/4] v2.0 derlenip kuruluyor -> $InstallDir ===" -ForegroundColor Cyan
dotnet publish $ProjPath -c Release -r win-x64 --self-contained true -o $InstallDir -p:PublishSingleFile=false

Write-Host "=== [4/4] Servis başlatılıyor ===" -ForegroundColor Cyan
Start-Service -Name $ServiceName
Start-Sleep -Seconds 3
Get-Service -Name $ServiceName | Format-Table Name, Status, StartType -AutoSize
Write-Host "✓ 192.168.3.202 BroadcastTransferService v2.0 çalışıyor!" -ForegroundColor Green
Write-Host "  Log klasörü: \\172.30.6.70\tv_it\Sem-Otomasyon-Log\" -ForegroundColor Yellow
