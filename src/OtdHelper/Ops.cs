using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace OtdHelper
{
    /// <summary>
    /// 服务端实现的四件事。注意：这里**不接受调用方给任意源文件路径**，
    /// 所有路径都从 appDir 推导出来（System32、Wacom 服务名、data 目录都是写死的），
    /// 免得把这条管道变成一个"以 SYSTEM 身份复制任意文件"的提权通道。
    /// </summary>
    internal static class Ops
    {
        private const string WacomService = "WTabletServicePro";
        private const string WacomKey = @"HKLM\SYSTEM\CurrentControlSet\Services\" + WacomService;

        public static string Handle(string requestLine)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(requestLine);
            }
            catch (Exception ex)
            {
                return Error("请求不是合法 JSON：" + ex.Message);
            }

            var root = document.RootElement;
            var op = root.TryGetProperty("op", out var opElement) ? opElement.GetString() ?? "" : "";
            var appDir = root.TryGetProperty("appDir", out var dirElement) ? dirElement.GetString() ?? "" : "";
            var pid = root.TryGetProperty("pid", out var pidElement) && pidElement.TryGetInt32(out var value) ? value : 0;

            if (op != "ping" && op.Length > 0)
            {
                if (appDir.Length == 0 || !Path.IsPathRooted(appDir) || !Directory.Exists(appDir))
                    return Error("appDir 无效：" + appDir);
            }

            try
            {
                return op switch
                {
                    "ping" => Success("ok", Program.Version),
                    "wintab-install" => WintabInstall(appDir),
                    "wacom-takeover" => WacomTakeover(appDir),
                    "wacom-restore" => WacomRestore(appDir),
                    "kill-others" => KillOthers(pid),
                    _ => Error("不认识的 op：" + op)
                };
            }
            catch (Exception ex)
            {
                Program.Log($"{op} 抛出异常：{ex}");
                return Error(ex.GetType().Name + "：" + ex.Message);
            }
        }

        // 手写 JSON：这个工程是 trimming 发布的，匿名类型的反射序列化会被裁掉，
        // 运行时直接抛"metadata not found"。字符串用 JsonEncodedText 转义，够安全也够简单。
        private static string Envelope(bool ok, string message, string detail = "") =>
            $"{{\"ok\":{(ok ? "true" : "false")},\"message\":\"{JsonEncodedText.Encode(message)}\",\"detail\":\"{JsonEncodedText.Encode(detail)}\"}}";

        private static string Success(string message, string detail = "") => Envelope(true, message, detail);

        private static string Error(string message, string detail = "") => Envelope(false, message, detail);

        // ---------------------------------------------------------------- Wintab32.dll

        private static string WintabInstall(string appDir)
        {
            var shim = LocateShim(appDir);
            if (shim == null)
                return Error("随包里没有 Wintab32.dll（" + appDir + "\\WintabNative）");

            var target = SystemDll();
            var shimHash = Hash(shim);

            if (File.Exists(target) && string.Equals(Hash(target), shimHash, StringComparison.OrdinalIgnoreCase))
                return Success("已经是最新版本", "DLL OURS");

            try
            {
                ReplaceWithRename(shim, target);
            }
            catch (Exception ex)
            {
                return Error("复制到 System32 失败：" + ex.Message);
            }

            if (File.Exists(target) && string.Equals(Hash(target), shimHash, StringComparison.OrdinalIgnoreCase))
                return Success("已安装到 System32（特权助手）", "DLL OURS");

            return Error("复制完成但校验未通过（System32 里的哈希和随包不一致）");
        }

        private static string? LocateShim(string appDir)
        {
            foreach (var relative in new[] { @"WintabNative\Wintab32.dll", @"data\Wintab32.dll" })
            {
                var candidate = Path.Combine(appDir, relative);
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static string SystemDll() =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Wintab32.dll");

        /// <summary>
        /// 被 PS / SAI 加载着的映像文件允许改名但禁止覆盖，所以先挪成 .old 再写新的：
        /// 正在跑的程序继续用旧映像，新启动的程序拿到新版本，不用关软件。
        /// </summary>
        private static void ReplaceWithRename(string source, string target)
        {
            try
            {
                File.Copy(source, target, true);
                return;
            }
            catch (IOException)
            {
                // 被占用，走改名
            }

            if (File.Exists(target))
            {
                var backup = target + ".old";
                try
                {
                    File.Move(target, backup, true);
                }
                catch
                {
                    try { File.Delete(backup); } catch { }
                    File.Move(target, backup, true);
                }

                try
                {
                    File.Copy(source, target, true);
                }
                catch
                {
                    try { if (!File.Exists(target)) File.Move(backup, target); } catch { }
                    throw;
                }

                return;
            }

            File.Copy(source, target, true);
        }

        // ---------------------------------------------------------------- Wacom

        private static string WacomTakeover(string appDir)
        {
            var lines = new List<string>();
            var state = StateFile(appDir);
            var backup = BackupFile(appDir);
            var shim = LocateShim(appDir);
            var sys = SystemDll();

            // 1. 先杀用户态进程
            var killed = KillWacom();
            lines.Add($"STEP1 proc={killed}");
            Thread.Sleep(300);

            // 2. 禁服务 + 停服务；原始值只在过期/缺失时更新
            var original = QueryStart();
            lines.Add("ORIG " + (original?.ToString() ?? "?"));

            var saved = ReadSavedStart(state);
            int? record = null;
            if (original != 4)
                record = original;                       // Wacom 刚装回来，当前值才是真的原始值
            else if (saved == null || saved == 4)
                record = 2;                              // 没记录 / 上次误记成 4：按 Wacom 出厂默认

            if (record.HasValue && saved != record)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(state)!);
                File.WriteAllText(state, WacomService + "=" + record + Environment.NewLine, Encoding.ASCII);
                lines.Add("RECORD " + record);
            }

            lines.Add("CFG " + RunTool("sc.exe", "config", WacomService, "start=", "disabled").Trim());
            lines.Add("STOP " + RunTool("sc.exe", "stop", WacomService).Trim());
            Thread.Sleep(500);

            // 3. 三轮补杀（服务停了之后它注册的那些进程还会互相拉起）
            for (var i = 1; i <= 3; i++)
            {
                Thread.Sleep(300);
                lines.Add($"KILL{i} proc={KillWacom()}");
            }

            // 4. Wacom HID 路由/过滤驱动：装回来的 Wacom 驱动会把 MI_00/MI_02 绑走，
            //    导致 193 字节报告、SetFeature 被拦。整包导出留底后卸载，接口落回 input.inf。
            RemoveWacomHidDrivers(appDir, lines);

            // 5. Wintab32.dll：不是本程序的那份先留底，再换成本程序的 shim
            if (shim != null)
            {
                var shimHash = Hash(shim);

                if (File.Exists(sys))
                {
                    var sysHash = Hash(sys);
                    if (!string.Equals(sysHash, shimHash, StringComparison.OrdinalIgnoreCase) && !File.Exists(backup))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Copy(sys, backup, true);
                        lines.Add("DLL BACKUP ok");
                    }
                }

                try
                {
                    ReplaceWithRename(shim, sys);
                }
                catch (Exception ex)
                {
                    lines.Add("DLL COPY FAIL " + ex.Message);
                }

                if (File.Exists(sys))
                    lines.Add(string.Equals(Hash(sys), shimHash, StringComparison.OrdinalIgnoreCase) ? "DLL OURS" : "DLL MISMATCH");
            }
            else
            {
                lines.Add("DLL NO-SHIM");
            }

            // 6. 回读确认
            var now = QueryStart();
            lines.Add("START " + (now?.ToString() ?? "?"));
            lines.Add("PROCS " + CountWacom());
            var devOk = lines.Any(l => l == "DEV OK");
            lines.Add(now == 4 ? "DONE OK" : "DONE NOT-DISABLED");

            var detail = string.Join(Environment.NewLine, lines);
            Program.Log("wacom-takeover" + Environment.NewLine + detail);
            return Success(now == 4 && devOk ? "接管完成" : "接管未完成", detail);
        }

        private static string WacomRestore(string appDir)
        {
            var lines = new List<string>();
            var state = StateFile(appDir);
            var backup = BackupFile(appDir);
            var sys = SystemDll();

            // 0. 把接管时导出留底的 Wacom HID 路由/过滤驱动装回去，设备才会回到 Wacom 手里
            RestoreWacomHidDrivers(appDir, lines);

            // 1. 按接管前记下的 Start 值写回去并启动
            var start = ReadSavedStart(state) ?? 2;
            lines.Add("RESTORE start=" + start);

            // sc.exe 的 start= 只认 boot/system/auto/demand/disabled，不认数字
            var startName = start switch
            {
                0 => "boot",
                1 => "system",
                2 => "auto",
                3 => "demand",
                4 => "disabled",
                _ => "auto"
            };
            lines.Add("CFG " + RunTool("sc.exe", "config", WacomService, "start=", startName).Trim());
            lines.Add("RUN " + RunTool("sc.exe", "start", WacomService).Trim());

            // 2. Wintab32.dll：把接管前留底的那份还回去（有的话）
            if (File.Exists(backup))
            {
                try
                {
                    ReplaceWithRename(backup, sys);
                }
                catch (Exception ex)
                {
                    lines.Add("DLL RESTORE FAIL " + ex.Message);
                }

                if (File.Exists(sys))
                {
                    var backupHash = Hash(backup);
                    lines.Add(string.Equals(Hash(sys), backupHash, StringComparison.OrdinalIgnoreCase) ? "DLL RESTORED" : "DLL MISMATCH");
                }
            }
            else
            {
                // 没有留底：接管前本来就是我们自己的 shim，机器上没有 Wacom 原版可还
                lines.Add("DLL NO-BACKUP");
            }

            var now = QueryStart();
            lines.Add("START " + (now?.ToString() ?? "?"));
            var devOk = lines.Any(l => l == "DEV RESTORED");
            lines.Add(now == start ? "DONE OK" : "DONE MISMATCH");

            var detail = string.Join(Environment.NewLine, lines);
            Program.Log("wacom-restore" + Environment.NewLine + detail);
            return Success(now == start && devOk ? "恢复完成" : "恢复未完成", detail);
        }

        private static string StateFile(string appDir) =>
            Path.Combine(appDir, "data", "wacom-state.ini");

        private static string BackupFile(string appDir) =>
            Path.Combine(appDir, "data", "Wintab32-before-wacom-takeover.dll");

        private static string DriverBackupDir(string appDir) =>
            Path.Combine(appDir, "data", "wacom-driver-backup");

        /// <summary>
        /// 在 C:\Windows\INF 里按内容找某个驱动包对应的 oemXX.inf。
        /// 不能按固定 oem 编号：每台机器、每次重装 Wacom 后发布名都可能不同。
        /// </summary>
        private static List<string> FindPublishedInfs(string token)
        {
            var result = new List<string>();
            var infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

            try
            {
                foreach (var file in Directory.GetFiles(infDir, "oem*.inf"))
                {
                    try
                    {
                        using var reader = new StreamReader(file);
                        for (var i = 0; i < 40; i++)
                        {
                            var line = reader.ReadLine();
                            if (line == null)
                                break;

                            if (line.Contains(token, StringComparison.OrdinalIgnoreCase))
                            {
                                result.Add(Path.GetFileName(file));
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // 读不了的 INF 跳过
                    }
                }
            }
            catch
            {
                // INF 目录不可访问时当作没有
            }

            return result;
        }

        /// <summary>
        /// 把 Wacom 的 HID 路由/过滤驱动整包导出到 data\wacom-driver-backup，再从驱动库卸掉。
        /// 顺带清掉以前 Zadig/libwdi 给这块板子装的 WinUSB 包，否则 MI_02 会落回 WinUSB，
        /// OTD 找不到 ExpressKey 的 44 字节 HID 集合。
        /// </summary>
        private static void RemoveWacomHidDrivers(string appDir, List<string> lines)
        {
            var dir = DriverBackupDir(appDir);
            Directory.CreateDirectory(dir);

            var removed = 0;
            var failed = new List<string>();
            var infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

            foreach (var token in new[] { "wachidrouter", "wacomrouterfilter", "wacom_intuos_pro_m" })
            {
                foreach (var oem in FindPublishedInfs(token).Distinct())
                {
                    var export = RunTool("pnputil.exe", "/export-driver", oem, dir);
                    lines.Add("DRV EXPORT " + oem + " " + export.Trim());

                    var delete = RunTool("pnputil.exe", "/delete-driver", oem, "/uninstall", "/force");
                    lines.Add("DRV DELETE " + oem + " " + delete.Trim());

                    if (File.Exists(Path.Combine(infDir, oem)))
                        failed.Add(oem);
                    else
                        removed++;
                }
            }

            if (removed > 0)
                lines.Add("DRV SCAN " + RunTool("pnputil.exe", "/scan-devices").Trim());

            var left = FindPublishedInfs("wachidrouter")
                .Concat(FindPublishedInfs("wacomrouterfilter"))
                .Distinct()
                .ToList();

            lines.Add(failed.Count == 0 && left.Count == 0
                ? "DEV OK"
                : "DEV FAIL " + string.Join(",", failed.Concat(left)));
        }

        /// <summary>把 data\wacom-driver-backup 里的 Wacom 驱动包原样装回，让设备回到 Wacom 手里。</summary>
        private static void RestoreWacomHidDrivers(string appDir, List<string> lines)
        {
            var dir = DriverBackupDir(appDir);
            var added = 0;

            foreach (var name in new[] { "wachidrouter_pro.inf", "wacomrouterfilter.inf" })
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path))
                {
                    lines.Add("DRV NO-BACKUP " + name);
                    continue;
                }

                var output = RunTool("pnputil.exe", "/add-driver", path, "/install");
                lines.Add("DRV ADD " + name + " " + output.Trim());
                added++;
            }

            if (added > 0)
                lines.Add("DRV SCAN " + RunTool("pnputil.exe", "/scan-devices").Trim());

            lines.Add(FindPublishedInfs("wachidrouter").Count > 0 ? "DEV RESTORED" : "DEV NO-BACKUP");
        }

        private static int? ReadSavedStart(string state)
        {
            try
            {
                if (!File.Exists(state))
                    return null;

                foreach (var raw in File.ReadAllLines(state))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || !line.Contains('='))
                        continue;

                    var value = line[(line.LastIndexOf('=') + 1)..].Trim();
                    if (int.TryParse(value, out var parsed) && parsed >= 0 && parsed <= 4)
                        return parsed;
                }
            }
            catch
            {
                // 读不出来就按默认
            }

            return null;
        }

        private static int? QueryStart()
        {
            var output = RunTool("reg.exe", "query", WacomKey, "/v", "Start");
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("Start", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;

                var last = parts[^1];
                try
                {
                    return last.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        ? Convert.ToInt32(last, 16)
                        : int.Parse(last);
                }
                catch
                {
                    // 换下一行
                }
            }

            return null;
        }

        private static int KillWacom()
        {
            var targets = new List<Process>();
            foreach (var process in Process.GetProcesses())
            {
                if (process.Id == Environment.ProcessId)
                    continue;

                var name = process.ProcessName;
                if (!(name.StartsWith("Wacom", StringComparison.OrdinalIgnoreCase)
                      || name.StartsWith("ExpressKey", StringComparison.OrdinalIgnoreCase)
                      || name.Contains("TabletUser", StringComparison.OrdinalIgnoreCase)))
                    continue;

                targets.Add(process);
            }

            var killed = 0;
            foreach (var process in targets)
            {
                try
                {
                    process.Kill();
                    killed++;
                }
                catch
                {
                    // 已经退了 / 权限不够，都不算失败
                }
            }

            return killed;
        }

        /// <summary>只数不杀：接管完回读"还剩几个进程"用。</summary>
        private static int CountWacom()
        {
            var count = 0;
            foreach (var process in Process.GetProcesses())
            {
                if (process.Id == Environment.ProcessId)
                    continue;

                var name = process.ProcessName;
                if (name.StartsWith("Wacom", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("ExpressKey", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("TabletUser", StringComparison.OrdinalIgnoreCase))
                    count++;
            }

            return count;
        }

        // ---------------------------------------------------------------- 其它实例

        private static string KillOthers(int callerPid)
        {
            var killed = new List<int>();
            foreach (var process in Process.GetProcessesByName("OpenTabletDriver.Slim"))
            {
                if (process.Id == callerPid || process.Id == Environment.ProcessId)
                    continue;

                try
                {
                    process.Kill();
                    killed.Add(process.Id);
                }
                catch
                {
                    // 杀不掉就算了，由调用方决定下一步
                }
            }

            Program.Log("kill-others pids=" + string.Join(",", killed));
            return Success("已结束 " + killed.Count + " 个实例", string.Join(",", killed));
        }

        // ---------------------------------------------------------------- 工具

        private static string RunTool(string file, params string[] arguments)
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
                    return "启动失败";

                var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit(15000);
                return output;
            }
            catch (Exception ex)
            {
                return "执行失败：" + ex.Message;
            }
        }

        private static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream));
        }
    }
}
