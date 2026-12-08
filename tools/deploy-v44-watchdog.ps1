# 部署 v44：替换 D 盘的 OTD 主程序 + 放进看护程序 + 用看护程序把 OTD 拉起来
# 需要管理员权限（要停掉正在跑的提权实例、覆盖被占用的 exe、注册登录自启任务）
$ErrorActionPreference = 'Stop'

$src  = 'E:\000 app\OpenTabletDriver\dist-v44-supervisor'
$dest = 'D:\app\OpenTabletDriver'
$log  = Join-Path $dest 'data\deploy-v44.log'

function W($text) {
    Add-Content -LiteralPath $log -Value ("{0} {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $text)
}

$isAdmin = (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
W "deploy start admin=$isAdmin pid=$PID"

# 2026-12-08 防护：这是 v44 时代的部署脚本，会把 v44 的 exe 覆盖到运行目录。
# 「OTD Startup Cleanup」登录任务还在调用它，现场 exe 已经比 v44 新得多，
# 一旦它拿到足够权限就会把版本悄悄降回 v44。目标比源新时直接拒绝。
$srcExe = Join-Path $src 'OpenTabletDriver.Slim.exe'
$dstExe = Join-Path $dest 'OpenTabletDriver.Slim.exe'
if ((Test-Path -LiteralPath $srcExe) -and (Test-Path -LiteralPath $dstExe) -and
    ((Get-Item -LiteralPath $dstExe).LastWriteTimeUtc -gt (Get-Item -LiteralPath $srcExe).LastWriteTimeUtc)) {
    W "refuse downgrade: $dstExe 比 v44 源新，退出"
    W "deploy done"
    return
}

try {
    Get-Process -Name OpenTabletDriver.Slim -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 1000
    W "old instance stopped"

    Copy-Item -LiteralPath (Join-Path $src 'OpenTabletDriver.Slim.exe') -Destination (Join-Path $dest 'OpenTabletDriver.Slim.exe') -Force
    Copy-Item -LiteralPath (Join-Path $src 'OtdWatchdog.exe')          -Destination (Join-Path $dest 'OtdWatchdog.exe') -Force
    $a = (Get-Item -LiteralPath (Join-Path $dest 'OpenTabletDriver.Slim.exe')).Length
    $b = (Get-Item -LiteralPath (Join-Path $dest 'OtdWatchdog.exe')).Length
    W "copied: otd=$a watchdog=$b"

    Start-Process -FilePath (Join-Path $dest 'OtdWatchdog.exe') -ArgumentList '--install-autostart'
    W "watchdog launched"
}
catch {
    W ("ERROR " + $_.Exception.Message)
}

W "deploy done"
