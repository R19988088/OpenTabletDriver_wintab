@echo off
rem ============================================================
rem  OTD 看护脉冲：计划任务每 5 分钟跑一次
rem  看护进程不在了就把它拉起来（看护负责启动 OTD、记录退出码）
rem  已经有一个在跑就什么都不做
rem ============================================================
tasklist /fi "imagename eq OtdWatchdog.exe" 2>nul | find /i "OtdWatchdog.exe" >nul
if not errorlevel 1 exit /b 0
start "" "D:\app\OpenTabletDriver\OtdWatchdog.exe"
>>"%LOCALAPPDATA%\OTD-startup-cleanup.log" echo %DATE% %TIME% watchdog pulse: started a new watchdog
exit /b 0
