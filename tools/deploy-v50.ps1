$ErrorActionPreference = 'Continue'

$log     = 'D:\app\OpenTabletDriver\deploy-v50.log'
$appDir  = 'D:\app\OpenTabletDriver'
$src     = 'E:\000 app\OpenTabletDriver\dist-v50-limited\OpenTabletDriver.Slim.exe'
$srcW    = 'E:\000 app\OpenTabletDriver\dist-v50-watchdog\OtdWatchdog.exe'

function Log([string]$text) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $text
    Add-Content -LiteralPath $log -Value $line -Encoding Default
}

function Run([string]$exe, [string[]]$arguments, [int]$timeoutMs) {
    try {
        $info = New-Object System.Diagnostics.ProcessStartInfo $exe
        foreach ($a in $arguments) { [void]$info.ArgumentList.Add($a) }
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $p = [System.Diagnostics.Process]::Start($info)
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($timeoutMs)) {
            try { $p.Kill() } catch { }
            return @{ Ok = $false; Out = "TIMEOUT after $timeoutMs ms" }
        }
        $out = ($outTask.Result + $errTask.Result).Trim()
        return @{ Ok = ($p.ExitCode -eq 0); Out = ("exit=$($p.ExitCode) " + $out) }
    } catch {
        return @{ Ok = $false; Out = ('EXCEPTION: ' + $_.Exception.Message) }
    }
}

function TestLocked([string]$path) {
    try {
        $fs = [System.IO.File]::Open($path, 'Open', 'Write', 'None')
        $fs.Close()
        return $false
    } catch {
        return $true
    }
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Log "deploy v50 start, elevated=$elevated"
if (-not $elevated) { Log 'not elevated, abort'; exit 2 }

# ---------------------------------------------------------------- 0.5 脉冲脚本先装到位
# 下面第 1 步创建/重建的脉冲任务指向 $appDir\otd-watchdog-pulse.vbs，
# 但以前这里只建任务不装脚本。12/08 现场就因此每 5 分钟弹一次
# "Windows Script Host 无法找到脚本文件"，所以先复制，失败就别往下走。

try {
    Copy-Item -LiteralPath 'E:\000 app\OpenTabletDriver\tools\otd-watchdog-pulse.vbs' `
              -Destination (Join-Path $appDir 'otd-watchdog-pulse.vbs') -Force
    Log 'pulse vbs installed'
} catch {
    Log ('pulse vbs copy failed: ' + $_.Exception.Message)
    exit 4
}

# ---------------------------------------------------------------- 1. 计划任务降为普通权限

foreach ($task in @('\OTD Watchdog', '\OTD Watchdog Pulse')) {
    $r = Run 'schtasks.exe' @('/Change', '/TN', $task, '/RL', 'LIMITED') 20000
    Log "change $task -> $($r.Out)"
    if (-not $r.Ok) {
        Log "/Change 不行，重建 $task"
        if ($task -eq '\OTD Watchdog') {
            $r = Run 'schtasks.exe' @('/Create', '/F', '/TN', $task, '/TR', "`"$appDir\OtdWatchdog.exe`"", '/SC', 'ONLOGON', '/RL', 'LIMITED', '/DELAY', '0000:20') 20000
        } else {
            $r = Run 'schtasks.exe' @('/Create', '/F', '/TN', $task, '/TR', "wscript.exe `"$appDir\otd-watchdog-pulse.vbs`"", '/SC', 'MINUTE', '/MO', '5', '/RL', 'LIMITED') 20000
        }
        Log "recreate $task -> $($r.Out)"
    }
}

foreach ($task in @('\OTD Watchdog', '\OTD Watchdog Pulse')) {
    $xml = (Run 'schtasks.exe' @('/Query', '/TN', $task, '/XML') 20000).Out
    $level = ($xml -split "`n" | Select-String '<RunLevel>').Line
    Log "verify $task $level"
}

# ---------------------------------------------------------------- 2. 停掉提权的看护和驱动

Log 'end/kill watchdog + app'
[void](Run 'schtasks.exe' @('/End', '/TN', '\OTD Watchdog') 15000)
[void](Run 'taskkill.exe' @('/F', '/IM', 'OtdWatchdog.exe') 10000)
[void](Run 'taskkill.exe' @('/F', '/IM', 'OpenTabletDriver.Slim.exe') 10000)

# ---------------------------------------------------------------- 3. 等 exe 解锁

$target = Join-Path $appDir 'OpenTabletDriver.Slim.exe'
$deadline = (Get-Date).AddSeconds(40)
while ((Get-Date) -lt $deadline -and (TestLocked $target)) {
    Start-Sleep -Milliseconds 700
}
if (TestLocked $target) { Log 'exe 一直没解锁，放弃'; exit 3 }
Log 'exe unlocked'

# ---------------------------------------------------------------- 4. 备份 + 替换

$backupApp = Join-Path $appDir 'OpenTabletDriver.Slim.exe.bak-v49-20261204'
$backupW   = Join-Path $appDir 'OtdWatchdog.exe.bak-v49-20261204'
if (-not (Test-Path -LiteralPath $backupApp)) {
    Copy-Item -LiteralPath $target -Destination $backupApp -Force
    Log 'app exe 已备份'
}
if (-not (Test-Path -LiteralPath $backupW)) {
    Copy-Item -LiteralPath (Join-Path $appDir 'OtdWatchdog.exe') -Destination $backupW -Force
    Log 'watchdog 已备份'
}

Copy-Item -LiteralPath $src -Destination $target -Force
Log ("copy app exe -> " + (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.Substring(0, 16) + " " + (Get-Item -LiteralPath $target).Length)

Copy-Item -LiteralPath $srcW -Destination (Join-Path $appDir 'OtdWatchdog.exe') -Force
Log ("copy watchdog -> " + (Get-FileHash -LiteralPath (Join-Path $appDir 'OtdWatchdog.exe') -Algorithm SHA256).Hash.Substring(0, 16))

# ---------------------------------------------------------------- 5. 用普通权限重新拉起

$r = Run 'schtasks.exe' @('/Run', '/TN', '\OTD Watchdog') 20000
Log "run watchdog -> $($r.Out)"

Start-Sleep -Seconds 12

# ---------------------------------------------------------------- 6. 结果

$procs = Get-Process OpenTabletDriver.Slim, OtdWatchdog -ErrorAction SilentlyContinue
if ($procs) {
    foreach ($p in $procs) { Log ("proc {0} pid={1} start={2}" -f $p.ProcessName, $p.Id, $p.StartTime) }
} else {
    Log 'proc: none'
}

$sup = Join-Path $appDir 'data\supervisor.log'
if (Test-Path -LiteralPath $sup) {
    Get-Content -LiteralPath $sup -Tail 8 | ForEach-Object { Log ("sup| " + $_) }
}
$tray = Join-Path $appDir 'data\tray.log'
if (Test-Path -LiteralPath $tray) {
    Get-Content -LiteralPath $tray -Tail 8 | ForEach-Object { Log ("tray| " + $_) }
}

Log 'deploy v50 done'
exit 0
