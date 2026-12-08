# 把看护程序和 5 分钟脉冲脚本装回运行目录（普通权限即可）。
#
# 为什么需要这个脚本：D:\app\OpenTabletDriver 是"绿色版"整包目录，换版本时
# 会整个替换掉；而计划任务 \OTD Watchdog Pulse 固定指向该目录下的
# otd-watchdog-pulse.vbs。脚本一旦被换没，wscript 每 5 分钟弹一次
# "Windows Script Host 无法找到脚本文件"（2026-12-08 现场踩到过）。
#
# 用法：.\tools\install-watchdog.ps1
#       .\tools\install-watchdog.ps1 -AppDir 'D:\app\OpenTabletDriver'

param(
    [string]$AppDir = 'D:\app\OpenTabletDriver'
)

$ErrorActionPreference = 'Stop'

$here     = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo     = Split-Path -Parent $here
$pulseSrc = Join-Path $here 'otd-watchdog-pulse.vbs'
$wdSrc     = Join-Path $repo 'dist-v50-watchdog\OtdWatchdog.exe'

if (-not (Test-Path -LiteralPath $AppDir))  { throw "运行目录不存在：$AppDir" }
if (-not (Test-Path -LiteralPath $pulseSrc)) { throw "缺少 $pulseSrc" }
if (-not (Test-Path -LiteralPath $wdSrc))    { throw "缺少 $wdSrc（先构建或恢复 dist-v50-watchdog）" }

Copy-Item -LiteralPath $wdSrc    -Destination (Join-Path $AppDir 'OtdWatchdog.exe')        -Force
Copy-Item -LiteralPath $pulseSrc -Destination (Join-Path $AppDir 'otd-watchdog-pulse.vbs')  -Force

$wd    = Get-Item -LiteralPath (Join-Path $AppDir 'OtdWatchdog.exe')
$pulse = Get-Item -LiteralPath (Join-Path $AppDir 'otd-watchdog-pulse.vbs')

"watchdog  {0}  {1} bytes  {2}" -f $wd.FullName, $wd.Length, $wd.LastWriteTime.ToString('yyyy-MM-dd HH:mm')
"pulse     {0}  {1} bytes  {2}" -f $pulse.FullName, $pulse.Length, $pulse.LastWriteTime.ToString('yyyy-MM-dd HH:mm')
