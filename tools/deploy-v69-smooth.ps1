# 一次性提权部署 v69（平滑滚动收尾修复）
#
#   停看护 + 停 OTD -> 备份旧 exe -> 换新 exe -> 用 \OTD Watchdog 拉起 -> 自检
#   新 exe 起不来会自动回滚到备份，不会把笔废掉。
#
# 用法（普通权限即可，会自己弹 UAC）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File "E:\000 app\OpenTabletDriver\tools\deploy-v69-smooth.ps1"

param([switch]$Elevated)

$ErrorActionPreference = 'Continue'
$appDir = 'D:\app\OpenTabletDriver'
$src    = 'E:\000 app\OpenTabletDriver\dist-v69-smooth\OpenTabletDriver.Slim.exe'
$log    = Join-Path $appDir 'deploy-v69.log'

function Log([string]$text) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $text
    Write-Host $line
    try { Add-Content -LiteralPath $log -Value $line -Encoding UTF8 } catch { }
}

$isAdmin = (New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

Log "deploy v69 start elevated=$isAdmin"
if (-not $isAdmin) {
    Log 'not elevated -> relaunch with UAC'
    try {
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated'
        ) | Out-Null
    }
    catch {
        Log ('elevation cancelled: ' + $_.Exception.Message)
    }
    exit 0
}

if (-not (Test-Path -LiteralPath $src)) {
    Log "FAIL: source missing: $src"
    exit 3
}
Log ("source size=" + (Get-Item -LiteralPath $src).Length)

# ------------------------------------------------------------------ 1. 停
Get-Process -Name OtdWatchdog -ErrorAction SilentlyContinue | Stop-Process -Force
Log 'watchdog stopped'
Start-Sleep -Milliseconds 800
Get-Process -Name OpenTabletDriver.Slim -ErrorAction SilentlyContinue | Stop-Process -Force
Log 'otd stopped'
Start-Sleep -Milliseconds 1500

# ------------------------------------------------------------------ 2. 备份
$dst = Join-Path $appDir 'OpenTabletDriver.Slim.exe'
$bak = Join-Path $appDir ('OpenTabletDriver.Slim.prev-{0}.bak' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
try {
    if (Test-Path -LiteralPath $dst) { Copy-Item -LiteralPath $dst -Destination $bak -Force }
    Log "backup=$bak"
}
catch { Log ('backup failed: ' + $_.Exception.Message) }

# ------------------------------------------------------------------ 3. 换
$copied = $false
for ($i = 1; $i -le 6; $i++) {
    try {
        Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
        $copied = $true
        break
    }
    catch {
        Log ("copy retry $i : " + $_.Exception.Message)
        Start-Sleep -Milliseconds 700
    }
}
if (-not $copied) {
    Log 'FAIL: copy failed, old exe untouched'
    exit 4
}
Log ("copied size=" + (Get-Item -LiteralPath $dst).Length)

$h1 = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash
$h2 = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash
if ($h1 -ne $h2) {
    Log 'FAIL: hash mismatch after copy'
    exit 5
}
Log "hash ok $($h2.Substring(0,16))"

# ------------------------------------------------------------------ 4. 拉起
& schtasks /Run /TN "\OTD Watchdog" | Out-Null
Log "watchdog task run, exit=$LASTEXITCODE"

$proc = $null
for ($i = 0; $i -lt 25; $i++) {
    Start-Sleep -Milliseconds 1000
    $proc = Get-Process -Name OpenTabletDriver.Slim -ErrorAction SilentlyContinue
    if ($proc) { break }
}

if (-not $proc) {
    Log 'FAIL: app did not come back in 25s -> rollback'
    Get-Process -Name OtdWatchdog -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 800
    if (Test-Path -LiteralPath $bak) {
        Copy-Item -LiteralPath $bak -Destination $dst -Force
        Log 'rolled back to backup'
    }
    & schtasks /Run /TN "\OTD Watchdog" | Out-Null
    exit 6
}

Log ("app up pid=" + $proc.Id)

# ------------------------------------------------------------------ 5. 自检
Start-Sleep -Seconds 3
$crash = Join-Path $env:LOCALAPPDATA ("OTDWintab\crash-{0}.log" -f $proc.Id)
if (Test-Path -LiteralPath $crash) {
    Log ('WARN crash log: ' + ((Get-Content -LiteralPath $crash -Raw) -replace "`r?`n", ' '))
}
else {
    Log 'no crash log'
}

Log 'done'
exit 0
