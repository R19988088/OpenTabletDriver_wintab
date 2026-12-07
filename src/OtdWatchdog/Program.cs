using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace OtdWatchdog
{
    /// <summary>
    /// 看护进程。唯一职责是把 OpenTabletDriver.Slim.exe 当子进程拉住：
    ///   · 记录它的启动时间、资源曲线（内存/句柄/线程/GDI/USER）
    ///   · 它一消失就记下退出码和存活时长 —— 这是"被外部 kill"和"自己崩"唯一可靠的分界线
    ///   · 非 0 退出自动拉起来，10 分钟内超过 5 次就停手，免得变成重启循环
    /// 名字故意不叫 OpenTabletDriver.Slim，这样 OTD 的单实例清理不会把自己杀掉。
    /// </summary>
    internal static class Program
    {
        private static readonly string BaseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        private static readonly string OtdExe = Path.Combine(BaseDir, "OpenTabletDriver.Slim.exe");
        private static readonly string DataDir = Path.Combine(BaseDir, "data");
        private static readonly string LogPath = Path.Combine(DataDir, "supervisor.log");
        private const string TaskName = "OTD Watchdog";

        private static bool _noRestart;

        [DllImport("user32.dll")] private static extern int GetGuiResources(IntPtr hProcess, int uiFlags);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        private static void Main(string[] args)
        {
            _noRestart = args.Contains("--no-restart");
            Log($"===== watchdog start pid={Environment.ProcessId} otd={OtdExe} admin={IsElevated()}");

            if (args.Contains("--install-autostart"))
                InstallAutostart();

            if (!File.Exists(OtdExe))
            {
                Log($"找不到 {OtdExe}，退出");
                return;
            }

            Supervise();
        }

        private static void Supervise()
        {
            var restarts = new List<DateTime>();

            while (true)
            {
                var leftover = FindOtd();
                if (leftover != 0)
                {
                    Log($"已有 OTD 实例 pid={leftover} 在跑，等它退出（不抢设备）");
                    if (!WaitGone(leftover, 30000))
                    {
                        Log($"pid={leftover} 30 秒还在，看护退出");
                        return;
                    }
                }

                Process child;
                try
                {
                    var psi = new ProcessStartInfo(OtdExe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = BaseDir
                    };

                    // 看护拉起的是"开机时的那个 OTD"：只在托盘里起来，不弹面板。
                    // 用户想开面板就自己双击 exe / 点托盘图标（走唤醒管道，设备不断）。
                    psi.ArgumentList.Add("--tray");

                    child = Process.Start(psi)
                            ?? throw new InvalidOperationException("Process.Start 返回 null");
                }
                catch (Exception ex)
                {
                    Log("启动 OTD 失败：" + ex.Message);
                    return;
                }

                var started = DateTime.Now;
                var lastSample = "(还没有采样)";
                var lastSampleAt = started;
                Log($"child start pid={child.Id} at {started:HH:mm:ss}");

                // 1.5 秒探一次，闪退后 2 秒内就能拉起来；资源采样还是 1 分钟一次
                while (!child.WaitForExit(1500))
                {
                    if ((DateTime.Now - lastSampleAt).TotalSeconds < 60)
                        continue;

                    lastSampleAt = DateTime.Now;
                    lastSample = Snapshot(child);
                    Log($"sample pid={child.Id} {lastSample}");
                }

                int code = 0;
                try
                {
                    child.WaitForExit();
                    code = child.ExitCode;
                }
                catch
                {
                    // 连句柄都没拿到时只能记 0，分类里会写成"未知"
                }

                var seconds = (long)(DateTime.Now - started).TotalSeconds;
                Log($"child exited pid={child.Id} code={code} (0x{unchecked((uint)code):X8}) 存活 {Span(seconds)}");
                if (seconds > 60)
                    Log($"最后采样：{lastSample}");
                Log("→ " + Classify(code));

                if (code == 0)
                {
                    // 正常退出：托盘“退出”，或者程序内“重启程序”（它自己会再拉新实例）
                    Thread.Sleep(2000);
                    var next = FindOtd();
                    Log(next != 0
                        ? $"程序内重启：新实例 pid={next} 已起来，看护退出，下次登录再接管"
                        : "正常退出（托盘退出），看护退出");
                    return;
                }

                var other = FindOtd();
                if (other != 0)
                {
                    Log($"检测到别的实例 pid={other} 已接管，看护退出，不去抢");
                    return;
                }

                if (_noRestart)
                {
                    Log("--no-restart：不自动拉起，看护退出");
                    return;
                }

                var now = DateTime.Now;
                restarts.Add(now);
                restarts.RemoveAll(t => (now - t).TotalMinutes > 10);
                if (restarts.Count > 5)
                {
                    Log("10 分钟内已经拉起 5 次，停止自动重启，先查原因");
                    return;
                }

                Thread.Sleep(2000);
                Log("自动拉起 OTD");
            }
        }

        private static string Snapshot(Process child)
        {
            string gdi = "?", user = "?";
            try
            {
                var h = OpenProcess(0x1000, false, child.Id); // PROCESS_QUERY_LIMITED_INFORMATION
                if (h != IntPtr.Zero)
                {
                    gdi = GetGuiResources(h, 0).ToString();
                    user = GetGuiResources(h, 1).ToString();
                    CloseHandle(h);
                }
            }
            catch
            {
            }

            long ws = 0, threads = 0, handles = 0;
            try
            {
                ws = child.WorkingSet64 / (1024 * 1024);
                threads = child.Threads.Count;
                handles = child.HandleCount;
            }
            catch
            {
            }

            return $"uptime={Span((long)(DateTime.Now - child.StartTime).TotalSeconds)} ws={ws}MB threads={threads} handles={handles} gdi={gdi} user={user}";
        }

        private static string Classify(int code)
        {
            switch (unchecked((uint)code))
            {
                case 0x00000000:
                    return "正常退出（ExitProcess(0)：托盘退出或程序内重启）";
                case 0x00000001:
                    return "被强制结束：taskkill /F、Process.Kill 或任务管理器结束，走的是 TerminateProcess，不会有崩溃日志";
                case 0xC0000005:
                    return "原生崩溃：访问冲突（0xC0000005），应该同时有 Application Error 事件和 dump";
                case 0xC00000FD:
                    return "原生崩溃：栈溢出（0xC00000FD）";
                case 0xC0000374:
                    return "原生崩溃：堆损坏（0xC0000374）";
                case 0xC0000409:
                    return "fail-fast（0xC0000409）：CLR 或 CRT 主动终止";
                case 0xC000013A:
                    return "Ctrl+C / 控制台关闭（0xC000013A）";
                case 0xFFFFFFFF:
                    return "未知的异常终止（0xFFFFFFFF），多半是被外部结束";
                default:
                    return "退出码不在已知表里，按数值判断（1 左右 = 被杀，0xC0… = 原生崩溃）";
            }
        }

        private static int FindOtd()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("OpenTabletDriver.Slim"))
                {
                    if (p.Id != Environment.ProcessId)
                        return p.Id;
                }
            }
            catch
            {
            }

            return 0;
        }

        private static bool WaitGone(int pid, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.HasExited)
                        return true;
                }
                catch
                {
                    return true;
                }

                Thread.Sleep(500);
            }

            return false;
        }

        private static void InstallAutostart()
        {
            var exe = Path.Combine(BaseDir, "OtdWatchdog.exe");

            var info = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("/Create");
            info.ArgumentList.Add("/F");
            info.ArgumentList.Add("/TN");
            info.ArgumentList.Add(TaskName);
            info.ArgumentList.Add("/TR");
            info.ArgumentList.Add($"\"{exe}\"");
            info.ArgumentList.Add("/SC");
            info.ArgumentList.Add("ONLOGON");
            info.ArgumentList.Add("/RL");
            info.ArgumentList.Add("LIMITED");
            info.ArgumentList.Add("/DELAY");
            info.ArgumentList.Add("0000:20");

            try
            {
                using var p = Process.Start(info);
                if (p != null)
                {
                    var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    Log($"注册登录自启：exit={p.ExitCode} {output.Trim()}");
                }
            }
            catch (Exception ex)
            {
                Log("注册登录自启失败：" + ex.Message);
            }

            // 旧的 Run 项指向裸 OTD，会和看护抢着启动，删掉它
            foreach (var value in new[] { "OTD Slim", "OTD Watchdog" })
            {
                try
                {
                    var del = new ProcessStartInfo("reg.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    del.ArgumentList.Add("delete");
                    del.ArgumentList.Add(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
                    del.ArgumentList.Add("/v");
                    del.ArgumentList.Add(value);
                    del.ArgumentList.Add("/f");
                    using var p = Process.Start(del);
                    p?.WaitForExit(10000);
                    if (p != null && p.ExitCode == 0)
                        Log($"已从 Run 移除旧自启项：{value}");
                }
                catch
                {
                    // 没有这一项就算了
                }
            }
        }

        private static bool IsElevated()
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static string Span(long seconds)
        {
            var span = TimeSpan.FromSeconds(seconds);
            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours}h{span.Minutes:D2}m{span.Seconds:D2}s"
                : $"{span.Minutes}m{span.Seconds:D2}s";
        }

        private static void Log(string text)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(
                    LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {text}{Environment.NewLine}");
            }
            catch
            {
                // 日志写不进去也不能把看护带崩
            }
        }
    }
}
