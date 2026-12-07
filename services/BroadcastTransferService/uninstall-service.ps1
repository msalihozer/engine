#requires -RunAsAdministrator
$svcName = "BroadcastTransferService"
$svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne 'Stopped') { Stop-Service -Name $svcName -Force }
    sc.exe delete $svcName
    Write-Host "Service '$svcName' removed." -ForegroundColor Yellow
} else {
    Write-Host "Service '$svcName' not installed."
}
