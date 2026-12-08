# 一次性提权部署：停看护 + 停 OTD -> 换 exe -> 用看护把 OTD 重新拉起
$ErrorActionPreference = 'Continue'
$src  = 'E:\000 app\OpenTabletDriver\dist-v44-supervisor'
$dest = 'D:\app\OpenTabletDriver'
$log  = Join-Path $dest 'data\deploy-run.log'

function W($t) { Add-Content -LiteralPath $log -Value ((Get-Date -Format 'HH:mm:ss.fff') + ' ' + $t) }

W "start admin=$((New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"

# 2026-12-08 防护：同 deploy-v44-watchdog.ps1 —— 目标比 v44 源新就拒绝降级
$srcExe = Join-Path $src 'OpenTabletDriver.Slim.exe'
$dstExe = Join-Path $dest 'OpenTabletDriver.Slim.exe'
if ((Test-Path -LiteralPath $srcExe) -and (Test-Path -LiteralPath $dstExe) -and
    ((Get-Item -LiteralPath $dstExe).LastWriteTimeUtc -gt (Get-Item -LiteralPath $srcExe).LastWriteTimeUtc)) {
    W "refuse downgrade: dest newer than v44 source"
    W "done"
    exit 0
}

Get-Process -Name OtdWatchdog -ErrorAction SilentlyContinue | Stop-Process -Force
W "watchdog stopped"
Start-Sleep -Milliseconds 800
Get-Process -Name OpenTabletDriver.Slim -ErrorAction SilentlyContinue | Stop-Process -Force
W "otd stopped"
Start-Sleep -Milliseconds 1200

try {
    Copy-Item -LiteralPath (Join-Path $src 'OpenTabletDriver.Slim.exe') -Destination (Join-Path $dest 'OpenTabletDriver.Slim.exe') -Force
    W "copied otd=$((Get-Item (Join-Path $dest 'OpenTabletDriver.Slim.exe')).Length)"
}
catch {
    W ('COPY FAILED ' + $_.Exception.Message)
}

try {
    Copy-Item -LiteralPath 'E:\000 app\OpenTabletDriver\tools\otd-watchdog-pulse.cmd' -Destination (Join-Path $dest 'otd-watchdog-pulse.cmd') -Force
    W "copied pulse.cmd"
}
catch {
    W ('PULSE COPY FAILED ' + $_.Exception.Message)
}

try {
    Start-Process -FilePath (Join-Path $dest 'OtdWatchdog.exe')
    W "watchdog launched"
}
catch {
    W ('LAUNCH FAILED ' + $_.Exception.Message)
}

# 看护自己也可能被杀（11/23 那次连看护带主程序一起消失），加一条 5 分钟脉冲任务：
# 看护不在了就重新拉起来，避免"整晚都是停的"。
try {
    & schtasks /create /tn "OTD Watchdog Pulse" /sc minute /mo 5 /rl HIGHEST /f `
        /tr ('cmd /c "' + (Join-Path $dest 'otd-watchdog-pulse.cmd') + '"') | Out-Null
    W "pulse task created"
}
catch {
    W ('PULSE TASK FAILED ' + $_.Exception.Message)
}

W "done"
