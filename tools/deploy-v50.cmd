@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "E:\000 app\OpenTabletDriver\tools\deploy-v50.ps1"
exit /b %errorlevel%
