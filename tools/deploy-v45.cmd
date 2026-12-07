@echo off
setlocal
rem ============================================================
rem  v44 -> v45 (privileged-helper build) deploy
rem  Only the last steps (swap exe + install service) need admin,
rem  so the whole thing self-elevates once.
rem  At the UAC prompt use the keyboard: Tab to "Yes" then Enter, or Alt+Y.
rem ============================================================

set "SRC=E:\000 app\OpenTabletDriver\dist-v45-helper"
set "DST=D:\app\OpenTabletDriver"
set "LOG=D:\app\OpenTabletDriver\deploy-v45.log"

fltmc >nul 2>&1
if errorlevel 1 (
    if /i "%~1"=="elevated" (
        > "%LOG%" echo FAIL: relaunched but still not elevated
        exit /b 2
    )
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList 'elevated' -Verb RunAs"
    exit /b 0
)

> "%LOG%" echo deploy start %DATE% %TIME%
whoami /groups | find "S-1-16-12288" >> "%LOG%" 2>&1

echo [1/6] stop watchdog and old instance
schtasks /End /TN "\OTD Watchdog" >> "%LOG%" 2>&1
taskkill /F /IM OtdWatchdog.exe >> "%LOG%" 2>&1
taskkill /F /IM OpenTabletDriver.Slim.exe >> "%LOG%" 2>&1
ping -n 3 127.0.0.1 >nul

echo [2/6] backup old exe
if exist "%DST%\OpenTabletDriver.Slim.exe" (
    copy /y "%DST%\OpenTabletDriver.Slim.exe" "%DST%\OpenTabletDriver.Slim.v44.exe.bak" >> "%LOG%" 2>&1
)

echo [3/6] copy new build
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
    exit /b 3
)
if exist "%DST%\helper" rmdir /s /q "%DST%\helper"
xcopy /E /I /Y "%SRC%\helper" "%DST%\helper" >> "%LOG%" 2>&1
copy /y "%SRC%\install-helper.cmd" "%DST%\install-helper.cmd" >> "%LOG%" 2>&1
copy /y "%SRC%\uninstall-helper.cmd" "%DST%\uninstall-helper.cmd" >> "%LOG%" 2>&1

echo [4/6] install the privileged helper service
"%DST%\helper\OtdHelper.exe" --install >> "%LOG%" 2>&1
"%DST%\helper\OtdHelper.exe" --status >> "%LOG%" 2>&1

echo [5/6] verify
if exist "%DST%\helper\OtdHelper.exe" (>> "%LOG%" echo helper present) else (>> "%LOG%" echo FAIL: helper missing)
for %%F in ("%DST%\OpenTabletDriver.Slim.exe") do >> "%LOG%" echo exe size=%%~zF

echo [6/6] start again the usual way (watchdog task, HighestAvailable, no UAC)
schtasks /Run /TN "\OTD Watchdog" >> "%LOG%" 2>&1

>> "%LOG%" echo deploy done %TIME%
exit /b 0
