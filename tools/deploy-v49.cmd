@echo off
setlocal
rem ============================================================
rem  v48 -> v49 (tray window fix) deploy
rem  Replaces only the main exe; helper / shim / WintabNative untouched.
rem  Self-elevates once (UAC). At the prompt press Alt+Y or Tab to "Yes".
rem ============================================================

set "SRC=E:\000 app\OpenTabletDriver\dist-v49-trayfix"
set "DST=D:\app\OpenTabletDriver"
set "LOG=D:\app\OpenTabletDriver\deploy-v49.log"

fltmc >nul 2>&1
if errorlevel 1 (
    if /i "%~1"=="elevated" (
        > "%LOG%" echo FAIL: relaunched but still not elevated
        exit /b 2
    )
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList 'elevated' -Verb RunAs"
    exit /b 0
)

> "%LOG%" echo deploy v49 start %DATE% %TIME%

echo [1/7] stop watchdog task and kill old processes
schtasks /End /TN "\OTD Watchdog" >> "%LOG%" 2>&1
taskkill /F /IM OtdWatchdog.exe >> "%LOG%" 2>&1
taskkill /F /IM OpenTabletDriver.Slim.exe >> "%LOG%" 2>&1
ping -n 4 127.0.0.1 >nul

echo [2/7] wait until the old exe is unlocked
set "TRIES=0"
:waitunlock
set /a TRIES+=1
ren "%DST%\OpenTabletDriver.Slim.exe" "OpenTabletDriver.Slim.exe.locktest" >nul 2>&1
if errorlevel 1 (
    if %TRIES% LSS 10 (
        ping -n 2 127.0.0.1 >nul
        goto :waitunlock
    )
    >> "%LOG%" echo FAIL: old exe still locked
    exit /b 3
)
ren "%DST%\OpenTabletDriver.Slim.exe.locktest" "OpenTabletDriver.Slim.exe" >nul 2>&1

echo [3/7] keep a copy of the previous build
if exist "%DST%\OpenTabletDriver.Slim.exe" (
    copy /y "%DST%\OpenTabletDriver.Slim.exe" "%DST%\OpenTabletDriver.Slim.exe.bak-v48-20261204" >> "%LOG%" 2>&1
)

echo [4/7] copy the new build
set "TRIES=0"
:copyloop
set /a TRIES+=1
copy /y "%SRC%\OpenTabletDriver.Slim.exe" "%DST%\OpenTabletDriver.Slim.exe" >> "%LOG%" 2>&1
if errorlevel 1 (
    if %TRIES% LSS 6 (
        echo copy retry %TRIES% >> "%LOG%"
        ping -n 2 127.0.0.1 >nul
        goto :copyloop
    )
    >> "%LOG%" echo FAIL: copy exe
    exit /b 4
)

echo [5/7] verify
for %%F in ("%DST%\OpenTabletDriver.Slim.exe") do >> "%LOG%" echo exe size=%%~zF

echo [6/7] start the watchdog task again (HighestAvailable, no UAC)
schtasks /Run /TN "\OTD Watchdog" >> "%LOG%" 2>&1

echo [7/7] wait for the driver to come up
ping -n 6 127.0.0.1 >nul
tasklist /FI "IMAGENAME eq OpenTabletDriver.Slim.exe" >> "%LOG%" 2>&1

>> "%LOG%" echo deploy v49 done %TIME%
exit /b 0
