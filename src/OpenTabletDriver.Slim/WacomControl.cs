using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// Wacom 用户态接管 / 恢复。
    ///
    /// 为什么需要它：Wacom 自己的服务（PTH-660 上是 WTabletServicePro）和触摸进程
    /// （Wacom_TouchUser 等）会同时打开同一个 HID 接口，OTD 抢到笔、抢不到触摸，
    /// 才会出现"0x11 环能收到、0x21/0xD2 一个都没有"。只把服务设成 Disabled 还不够：
    /// 服务停了之后它注册的进程会立刻把它拉起来，所以必须先杀进程、再禁服务、再补杀。
    ///
    /// 顺序（v34 修正后的四步，见 docs/otd-slim.md 896-917 行）：
    ///   1. 先杀全部 Wacom 用户态进程
    ///   2. sc config &lt;服务&gt; start= disabled，再 sc stop
    ///   3. 再补杀三轮，每轮间隔 300ms
    ///   4. 回读 HKLM\...\Services\&lt;服务&gt;\Start，确认 = 4（Disabled）
    ///
    /// 但只停用户态服务还不够。Wacom 驱动装回来以后，它的 HID 路由驱动
    /// （wachidrouter_pro.inf）和过滤驱动（wacomrouterfilter.inf）会把 MI_00/MI_02
    /// 重新绑走：OTD 看到的是 193 字节的输入报告，SetFeature(02-02) 也会被拦，
    /// 检测直接失败，表现就是"接管完板子断开"。所以接管时必须把这两个驱动包
    /// 从驱动库里卸掉（整包先导出留底），接口才会落回微软的 input.inf
    /// （192 字节、SetFeature 能过）；恢复时再把留底的包原样装回去。
    /// 内核服务 WacomPen 本身不碰，笔仍由本程序读。
    ///
    /// 原始 Start 值写在 data\wacom-state.ini（"服务名=Start数值"），恢复时按它写回。
    /// 驱动包留底在 data\wacom-driver-backup\，恢复时装回 wachidrouter_pro.inf
    /// 和 wacomrouterfilter.inf。
    /// 所有需要管理员权限的步骤都塞进一个提权 PowerShell 里一次跑完，只弹一次 UAC。
    /// </summary>
    public static class WacomControl
    {
        public const string ServiceName = "WTabletServicePro";

        private static readonly string ServiceKey =
            @"SYSTEM\CurrentControlSet\Services\" + ServiceName;

        /// <summary>接管前的原始 Start 值，恢复时照它写回（格式：WTabletServicePro=2）。</summary>
        public static string StateFile =>
            Path.Combine(AppContext.BaseDirectory, "data", "wacom-state.ini");

        /// <summary>
        /// 接管前 System32 里那份 Wintab32.dll 的留底。只有它不是本程序的 shim 时才会写这个文件，
        /// 恢复时原样放回去；早前就已经被换成 shim 的话这台机器上本来就没有 Wacom 原版可备份。
        /// </summary>
        public static string DllBackup =>
            Path.Combine(AppContext.BaseDirectory, "data", "Wintab32-before-wacom-takeover.dll");

        /// <summary>
        /// 接管时从驱动库导出的 Wacom HID 路由/过滤驱动包（wachidrouter_pro.inf /
        /// wacomrouterfilter.inf）。恢复时按这里的 INF 原样装回。
        /// </summary>
        public static string DriverBackupDir =>
            Path.Combine(AppContext.BaseDirectory, "data", "wacom-driver-backup");

        private static string SystemDll =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Wintab32.dll");

        /// <summary>一行状态，界面每两秒刷一次。</summary>
        public static string Status()
        {
            var parts = new List<string>();

            var start = QueryStart();
            parts.Add(start == null
                ? $"服务 {ServiceName}：读不到（可能没装 Wacom 驱动）"
                : $"服务 {ServiceName}：{DescribeStart(start.Value)}");

            var processes = CountWacomProcesses();
            parts.Add(processes < 0 ? "Wacom 进程：查询失败" : $"Wacom 进程：{processes} 个");

            var saved = SavedStart();
            parts.Add(saved == null ? "接管记录：无" : $"接管记录：原始 Start={saved.Value}");

            parts.Add(File.Exists(Path.Combine(DriverBackupDir, "wachidrouter_pro.inf"))
                ? "Wacom 驱动：有接管留底"
                : "Wacom 驱动：无留底");

            parts.Add(DescribeDll());

            return string.Join(" · ", parts);
        }

        /// <summary>Wintab32.dll 一眼状态：本程序 / 别人（Wacom 原版） / 没有，再加上有没有留底。</summary>
        private static string DescribeDll()
        {
            var state = WintabSetup.Detect();
            var text = state switch
            {
                WintabState.Ours => "Wintab32.dll：本程序的 shim",
                WintabState.Outdated => "Wintab32.dll：不是本程序（Wacom 原版）",
                WintabState.Missing => "Wintab32.dll：System32 里没有",
                _ => "Wintab32.dll：随包缺失"
            };

            text += File.Exists(DllBackup) ? "（有接管前留底）" : "（无留底）";
            return text;
        }

        /// <summary>四步接管 + 换 Wintab32.dll。返回提权脚本的完整输出（成功与否都在里面）。</summary>
        public static string Takeover()
        {
            // 随包 shim 缺了就先用内嵌那份释放出来，接管时要拿它覆盖 System32
            WintabSetup.EnsureLocal();

            var helper = HelperClient.Call("wacom-takeover", 45000);
            var text = helper.Reached
                ? (helper.Detail.Length > 0 ? helper.Detail : helper.Message)
                : RunElevated(TakeoverScript(), "otd-wacom-takeover");
            if (string.IsNullOrWhiteSpace(text))
                return "接管失败：没有拿到执行结果（UAC 可能被拒绝，或被安全软件拦下）。";

            var served = text.Contains("DONE OK");
            var dll = text.Contains("DLL OURS");
            var dev = text.Contains("DEV OK");
            var verdict = served && dll && dev
                ? "接管完成：服务已禁用、进程已清、Wacom 驱动已让开、Wintab32.dll 已换成本程序的。"
                : "接管未完成，看下面哪一步没成（DEV FAIL 表示板子还绑在 Wacom 驱动上）。";

            return verdict + Environment.NewLine + text.Trim();
        }

        /// <summary>按 data\wacom-state.ini 把服务写回去并启动，并把接管前的 Wintab32.dll 还回去。</summary>
        public static string Restore()
        {
            var helper = HelperClient.Call("wacom-restore", 45000);
            var text = helper.Reached
                ? (helper.Detail.Length > 0 ? helper.Detail : helper.Message)
                : RunElevated(RestoreScript(), "otd-wacom-restore");
            if (string.IsNullOrWhiteSpace(text))
                return "恢复失败：没有拿到执行结果（UAC 可能被拒绝，或被安全软件拦下）。";

            var served = text.Contains("DONE OK");
            var dll = text.Contains("DLL RESTORED");
            var dev = text.Contains("DEV RESTORED");
            var verdict = served && dll && dev
                ? "恢复完成：Wacom 驱动已装回、服务已按原值启动、Wintab32.dll 已还原为接管前那份。"
                : served && text.Contains("DEV NO-BACKUP")
                    ? "服务与 DLL 已恢复，但没有 Wacom 驱动留底，板子仍由本程序接管；要回 Wacom 请重装 Wacom 驱动。"
                    : served && text.Contains("DLL NO-BACKUP")
                        ? "服务已恢复；Wintab32.dll 没有留底（接管前就已换成本程序 shim，机器上没有 Wacom 原版），保持现状。"
                        : "恢复未完成，看下面哪一步没成。";

            return verdict + Environment.NewLine + text.Trim();
        }

        private static string DescribeStart(int start) => start switch
        {
            0 => "0 引导（内核阶段）",
            1 => "1 系统（内核阶段）",
            2 => "2 自动",
            3 => "3 手动",
            4 => "4 已禁用",
            _ => $"Start={start}"
        };

        /// <summary>读注册表里的 Start；读不到返回 null。</summary>
        public static int? QueryStart()
        {
            var output = Run("reg.exe", ["query", @"HKLM\" + ServiceKey, "/v", "Start"], 8000);
            if (output == null)
                return null;

            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("Start", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;

                var last = parts[^1];
                if (last.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        return Convert.ToInt32(last, 16);
                    }
                    catch
                    {
                        // 格式不认识就继续找下一行
                    }
                }
                else if (int.TryParse(last, out var value))
                {
                    return value;
                }
            }

            return null;
        }

        private static int? SavedStart()
        {
            try
            {
                if (!File.Exists(StateFile))
                    return null;

                foreach (var raw in File.ReadAllLines(StateFile))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith(ServiceName + "=", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var value = line[(ServiceName.Length + 1)..].Trim();
                    return int.TryParse(value, out var parsed) ? parsed : null;
                }
            }
            catch
            {
                // 文件被占用/损坏时当作没有记录
            }

            return null;
        }

        private static int CountWacomProcesses()
        {
            try
            {
                var count = 0;
                foreach (var process in Process.GetProcesses())
                {
                    try
                    {
                        var name = process.ProcessName;
                        if (name.StartsWith("Wacom", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("ExpressKey", StringComparison.OrdinalIgnoreCase))
                            count++;
                    }
                    catch
                    {
                        // 受保护/已退出的进程跳过
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                return count;
            }
            catch
            {
                return -1;
            }
        }

        private static string TakeoverScript()
        {
            var log = LogPath("otd-wacom-takeover");
            var state = StateFile;
            var shim = WintabSetup.LocalDll;
            var backup = DllBackup;
            var driverDir = DriverBackupDir;

            return $$"""
                $svc = '{{ServiceName}}'
                $state = '{{Escape(state)}}'
                $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $svc
                $shim = '{{Escape(shim)}}'
                $backup = '{{Escape(backup)}}'
                $driverDir = '{{Escape(driverDir)}}'
                $sys = Join-Path $env:SystemRoot 'System32\Wintab32.dll'
                $lines = @()

                function Get-WacomProc {
                    Get-Process | Where-Object { ($_.ProcessName -like 'Wacom*' -or $_.ProcessName -like 'ExpressKey*' -or $_.ProcessName -like '*TabletUser*') -and $_.Id -ne $PID }
                }

                # 1. 先杀用户态进程
                $procs = @(Get-WacomProc)
                $lines += 'STEP1 proc=' + $procs.Count
                $procs | Stop-Process -Force
                Start-Sleep -Milliseconds 300

                # 2. 禁服务 + 停服务（原始值只在第一次接管时落盘）
                $orig = (Get-ItemProperty -LiteralPath $key -Name Start).Start
                $lines += 'ORIG ' + $orig
                $saved = $null
                if (Test-Path -LiteralPath $state) {
                    $line = Get-Content -LiteralPath $state |
                        Where-Object { $_ -match '^\s*[^=]+=\s*\d+\s*$' } |
                        Select-Object -First 1
                    if ($line) { $saved = [int]($line.Split('=')[1].Trim()) }
                }
                # 当前不是 4：以当前值为准（Wacom 刚装回来，之前那份 4 的记录已经过期）。
                # 当前是 4：只有没记录、或记录本身也是 4（上次接管时误记的），才按出厂默认 2 记，
                # 否则"恢复"会把服务一直留在禁用状态。
                $record = $null
                if ($orig -ne 4) { $record = $orig }
                elseif ($saved -eq $null -or $saved -eq 4) { $record = 2 }
                if ($record -ne $null -and ($saved -eq $null -or $saved -ne $record)) {
                    $lines += 'RECORD ' + $record
                    $dir = Split-Path -Parent $state
                    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
                    ($svc + '=' + $record) | Set-Content -LiteralPath $state -Encoding ascii
                }

                $out = (& sc.exe config $svc start= disabled) 2>&1 | Out-String
                $lines += 'CFG ' + $out.Trim()
                $out = (& sc.exe stop $svc) 2>&1 | Out-String
                $lines += 'STOP ' + $out.Trim()
                Start-Sleep -Milliseconds 500

                # 3. 三轮补杀（服务停了之后它注册的进程还会把它拉起来）
                for ($i = 0; $i -lt 3; $i++) {
                    Start-Sleep -Milliseconds 300
                    $procs = @(Get-WacomProc)
                    $lines += ('KILL' + ($i + 1) + ' proc=' + $procs.Count)
                    $procs | Stop-Process -Force
                }

                # 4. Wacom HID 路由/过滤驱动：装回来的 Wacom 驱动会把 MI_00/MI_02 绑走，
                #    导致 193 字节输入报告、SetFeature 被拦。整包导出留底后从驱动库卸掉，
                #    接口才会落回微软的 input.inf（192 字节、能 SetFeature）。
                New-Item -ItemType Directory -Force -Path $driverDir | Out-Null
                $drvRemoved = 0
                $drvFail = @()
                $infDir = Join-Path $env:SystemRoot 'INF'
                foreach ($token in @('wachidrouter','wacomrouterfilter','wacom_intuos_pro_m')) {
                    $found = @()
                    Get-ChildItem -LiteralPath $infDir -Filter 'oem*.inf' -ErrorAction SilentlyContinue | ForEach-Object {
                        $head = Get-Content -LiteralPath $_.FullName -TotalCount 40 -ErrorAction SilentlyContinue
                        if (($head -join "`n").IndexOf($token, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                            $found += $_.Name
                        }
                    }
                    foreach ($oem in @($found | Sort-Object -Unique)) {
                        $export = (& pnputil /export-driver $oem $driverDir) 2>&1 | Out-String
                        $lines += 'DRV EXPORT ' + $oem + ' ' + $export.Trim()
                        $delete = (& pnputil /delete-driver $oem /uninstall /force) 2>&1 | Out-String
                        $lines += 'DRV DELETE ' + $oem + ' ' + $delete.Trim()
                        if (Test-Path -LiteralPath (Join-Path $infDir $oem)) { $drvFail += $oem } else { $drvRemoved++ }
                    }
                }
                if ($drvRemoved -gt 0) {
                    $out = (& pnputil /scan-devices) 2>&1 | Out-String
                    $lines += 'DRV SCAN ' + $out.Trim()
                }
                $leftRouter = @()
                Get-ChildItem -LiteralPath $infDir -Filter 'oem*.inf' -ErrorAction SilentlyContinue | ForEach-Object {
                    $head = Get-Content -LiteralPath $_.FullName -TotalCount 40 -ErrorAction SilentlyContinue
                    $text = $head -join "`n"
                    if ($text.IndexOf('wachidrouter', [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                        $text.IndexOf('wacomrouterfilter', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        $leftRouter += $_.Name
                    }
                }
                $lines += $(if ($drvFail.Count -eq 0 -and $leftRouter.Count -eq 0) { 'DEV OK' } else { 'DEV FAIL ' + (($drvFail + $leftRouter) -join ',') })

                # 5. Wintab32.dll：先把"不是本程序的"那份留底，再换成我们的 shim
                if (Test-Path -LiteralPath $shim) {
                    $shimHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $shim).Hash
                    if (Test-Path -LiteralPath $sys) {
                        $sysHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sys).Hash
                        if ($sysHash -ne $shimHash -and -not (Test-Path -LiteralPath $backup)) {
                            $dir = Split-Path -Parent $backup
                            if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
                            Copy-Item -LiteralPath $sys -Destination $backup -Force
                            $lines += 'DLL BACKUP ok'
                        }
                    }
                    try {
                        Copy-Item -LiteralPath $shim -Destination $sys -Force
                    } catch {
                        # System32 里那份可能正被 PS/SAI 加载，映像文件允许改名
                        try {
                            Move-Item -LiteralPath $sys -Destination ($sys + '.old') -Force
                            Copy-Item -LiteralPath $shim -Destination $sys -Force
                        } catch {
                            $lines += 'DLL COPY FAIL ' + $_.Exception.Message
                        }
                    }
                    if (Test-Path -LiteralPath $sys) {
                        $nowHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sys).Hash
                        $lines += $(if ($nowHash -eq $shimHash) { 'DLL OURS' } else { 'DLL MISMATCH' })
                    }
                } else {
                    $lines += 'DLL NO-SHIM'
                }

                # 6. 回读 Start 确认
                $now = (Get-ItemProperty -LiteralPath $key -Name Start).Start
                $lines += 'START ' + $now
                $left = @(Get-WacomProc).Count
                $lines += 'PROCS ' + $left
                $lines += $(if ($now -eq 4) { 'DONE OK' } else { 'DONE NOT-DISABLED' })

                $lines | Set-Content -LiteralPath $log -Encoding utf8
                """;
        }

        private static string RestoreScript()
        {
            var log = LogPath("otd-wacom-restore");
            var state = StateFile;
            var backup = DllBackup;
            var driverDir = DriverBackupDir;

            return $$"""
                $svc = '{{ServiceName}}'
                $state = '{{Escape(state)}}'
                $backup = '{{Escape(backup)}}'
                $driverDir = '{{Escape(driverDir)}}'
                $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $svc
                $sys = Join-Path $env:SystemRoot 'System32\Wintab32.dll'
                $lines = @()

                # 0. 先把接管时导出留底的 Wacom HID 路由/过滤驱动装回去。
                #    设备不回到 Wacom 手里，Wacom 服务起来也认不到笔。
                $added = 0
                foreach ($name in @('wachidrouter_pro.inf','wacomrouterfilter.inf')) {
                    $path = Join-Path $driverDir $name
                    if (Test-Path -LiteralPath $path) {
                        $out = (& pnputil /add-driver $path /install) 2>&1 | Out-String
                        $lines += 'DRV ADD ' + $name + ' ' + $out.Trim()
                        $added++
                    } else {
                        $lines += 'DRV NO-BACKUP ' + $name
                    }
                }
                if ($added -gt 0) {
                    $out = (& pnputil /scan-devices) 2>&1 | Out-String
                    $lines += 'DRV SCAN ' + $out.Trim()
                }
                $wacomBack = @()
                Get-ChildItem -LiteralPath (Join-Path $env:SystemRoot 'INF') -Filter 'oem*.inf' -ErrorAction SilentlyContinue | ForEach-Object {
                    $head = Get-Content -LiteralPath $_.FullName -TotalCount 40 -ErrorAction SilentlyContinue
                    if (($head -join "`n").IndexOf('wachidrouter', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        $wacomBack += $_.Name
                    }
                }
                $lines += $(if ($wacomBack.Count -gt 0) { 'DEV RESTORED' } else { 'DEV NO-BACKUP' })

                # 1. 服务按接管前的 Start 值写回去并启起来
                $start = 2
                if (Test-Path -LiteralPath $state) {
                    $line = Get-Content -LiteralPath $state |
                        Where-Object { $_ -match '^\s*[^=]+=\s*\d+\s*$' } |
                        Select-Object -First 1
                    if ($line) { $start = [int]($line.Split('=')[1].Trim()) }
                }
                $lines += 'RESTORE start=' + $start

                # sc.exe 的 start= 只认 boot/system/auto/demand/disabled，不认数字
                $startName = switch ($start) {
                    0 { 'boot' }
                    1 { 'system' }
                    2 { 'auto' }
                    3 { 'demand' }
                    4 { 'disabled' }
                    default { 'auto' }
                }
                $out = (& sc.exe config $svc start= $startName) 2>&1 | Out-String
                $lines += 'CFG ' + $out.Trim()
                $out = (& sc.exe start $svc) 2>&1 | Out-String
                $lines += 'RUN ' + $out.Trim()

                # 2. Wintab32.dll：把接管前留底的那份放回去（有的话）
                if (Test-Path -LiteralPath $backup) {
                    try {
                        Copy-Item -LiteralPath $backup -Destination $sys -Force
                    } catch {
                        try {
                            if (Test-Path -LiteralPath $sys) {
                                Move-Item -LiteralPath $sys -Destination ($sys + '.old') -Force
                            }
                            Copy-Item -LiteralPath $backup -Destination $sys -Force
                        } catch {
                            $lines += 'DLL RESTORE FAIL ' + $_.Exception.Message
                        }
                    }
                    if (Test-Path -LiteralPath $sys) {
                        $backHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $backup).Hash
                        $nowHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sys).Hash
                        $lines += $(if ($nowHash -eq $backHash) { 'DLL RESTORED' } else { 'DLL MISMATCH' })
                    }
                } else {
                    # 没有留底：说明接管前本来就是我们自己的 shim，机器上没有 Wacom 原版可还
                    $lines += 'DLL NO-BACKUP'
                }

                $now = (Get-ItemProperty -LiteralPath $key -Name Start).Start
                $lines += 'START ' + $now
                $lines += $(if ($now -eq $start) { 'DONE OK' } else { 'DONE MISMATCH' })

                $lines | Set-Content -LiteralPath $log -Encoding utf8
                """;
        }

        /// <summary>
        /// 用一次 UAC 跑完整个脚本：脚本自己把结果写进日志，这里等进程退出后读回来。
        /// （和装 Wintab32.dll / 建计划任务是一套做法，避免多次提权。）
        /// </summary>
        private static string RunElevated(string script, string name)
        {
            var log = LogPath(name);
            try { File.Delete(log); } catch { }

            // 结果文件名也交给脚本
            var full = $"$ErrorActionPreference = 'SilentlyContinue'{Environment.NewLine}" +
                       $"$log = '{Escape(log)}'{Environment.NewLine}" +
                       script;

            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));

            var info = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded,
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            try
            {
                using var process = Process.Start(info);
                if (process == null)
                    return string.Empty;

                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(true); } catch { }
                    return "脚本 60 秒没跑完（sc stop 可能被卡住）。";
                }
            }
            catch (Exception ex)
            {
                return "提权失败：" + ex.Message;
            }

            try
            {
                return File.Exists(log) ? File.ReadAllText(log, Encoding.UTF8) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string LogPath(string name) =>
            Path.Combine(Path.GetTempPath(), name + ".txt");

        private static string Escape(string value) => value.Replace("'", "''");

        /// <summary>跑一个控制台命令并把 stdout+stderr 一起返回；失败/超时返回 null。</summary>
        private static string? Run(string file, string[] arguments, int timeoutMs)
        {
            try
            {
                var info = new ProcessStartInfo(file)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var argument in arguments)
                    info.ArgumentList.Add(argument);

                using var process = Process.Start(info);
                if (process == null)
                    return null;

                var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(true); } catch { }
                    return output.Length > 0 ? output : null;
                }

                return output;
            }
            catch
            {
                return null;
            }
        }
    }
}
