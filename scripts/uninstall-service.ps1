# Run as Administrator to remove BroadcastEngineService
$svcName = "BroadcastEngineService"
sc.exe stop $svcName 2>$null
Start-Sleep -Seconds 2
sc.exe delete $svcName
Write-Host "Service '$svcName' removed." -ForegroundColor Yellow
