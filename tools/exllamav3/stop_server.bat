@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -Command "$c = Get-NetTCPConnection -LocalPort 8100 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { Stop-Process -Id $c.OwningProcess -Force -ErrorAction SilentlyContinue; Write-Host ('Stopped exllamav3 server (PID ' + $c.OwningProcess + ').') } else { Write-Host 'exllamav3 server is not running.' }"
timeout /t 2 >nul
