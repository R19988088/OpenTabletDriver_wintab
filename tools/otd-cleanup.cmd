@echo off
>>"%TEMP%\otd-deploy-trace.log" echo [1] cmd started %DATE% %TIME%
"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "E:\000 app\OpenTabletDriver\tools\deploy-v44-watchdog.ps1" >>"%TEMP%\otd-deploy-trace.log" 2>&1
>>"%TEMP%\otd-deploy-trace.log" echo [2] ps exit=%errorlevel%
