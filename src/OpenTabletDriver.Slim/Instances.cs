using System;
using System.Diagnostics;
using System.Threading;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 单实例守卫。本程序会装全局钩子、独占数位板和一块共享内存，
    /// 同时跑两份的后果是滚轮被互相吞掉、笔坐标卡死。
    ///
    /// 规则按用户要求：**后开的留下，先开的自己退出**。
    /// 注意：绝不能因为"已经有实例在跑"就把自己退掉——那会表现为双击完全没反应。
    /// </summary>
    public static class Instances
    {
        private const string ProcessName = "OpenTabletDriver.Slim";
        private const string MutexName = @"Local\OTDSlim.Instance";

        /// <summary>
        /// "把窗口亮出来"的唤醒管道。命名管道由当前用户独占，只有同一个用户能连，
        /// 不牵扯任何权限提升；比发窗口消息省事，也不怕窗口被 Hide 掉了没有句柄可找。
        /// </summary>
        private const string ShowPipeName = "otd-slim-show";

        /// <summary>
        /// 唤醒请求的落盘兜底。管理员运行时，管道服务端是 High 完整性、客户端是 Medium，
        /// 连接会被"Access to the path is denied"直接拒绝；data 目录两边都写得进去，
        /// 所以管道连不上时改用一个标记文件，由常驻实例盯着它的修改时间。
        /// </summary>
        private static string ShowRequestFile => System.IO.Path.Combine(
            AppContext.BaseDirectory, "data", "show.request");

        /// <summary>清理过程落盘一行，用来判断到底杀掉几个、失败几个。</summary>
        private static void Note(string text)
        {
            try
            {
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dir, $"app-{Environment.ProcessId}.log"),
                    $"{DateTime.Now:HH:mm:ss} [Cleanup] {text}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        private static Mutex? _mutex;
        private static long _killed;

        /// <summary>被关掉的旧实例数量（界面上显示用）。</summary>
        public static long Killed => Interlocked.Read(ref _killed);

        /// <summary>
        /// 启动时调用：把旧实例结束掉（后开的顶掉先开的），再占住单实例互斥体。
        /// 结束动作放后台线程，绝不拖住窗口出现。
        /// </summary>
        public static void EnforceSingle()
        {
            var killer = new Thread(() =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (KillOthers() == 0)
                        break;

                    Thread.Sleep(400);
                }
            })
            {
                IsBackground = true,
                Name = "single-instance-kill"
            };
            killer.Start();

            try
            {
                // 只用来占名字，不拿它做任何"让谁退出"的判断：
                // 之前的实现会在互斥体被占时给自己发退出事件，结果新实例把自己秒退，表现为双击没反应。
                _mutex = new Mutex(false, MutexName);
            }
            catch
            {
                // 互斥体拿不到也继续跑，至少钩子还能用
            }
        }

        /// <summary>除了自己以外还有没有同程序实例在跑（不杀、只判断）。</summary>
        public static bool OthersRunning()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(ProcessName))
                {
                    if (process.Id == Environment.ProcessId)
                        continue;

                    if (!process.HasExited)
                        return true;
                }
            }
            catch
            {
                // 枚举失败当成"没有"，让启动继续
            }

            return false;
        }

        /// <summary>
        /// 已经在跑的时候，让那份实例把窗口亮出来，然后本进程直接退出。
        ///
        /// 这条路的用处：托盘图标在 Win11 里可能被折叠进"隐藏的图标"，或者被别的
        /// 清理软件搞没了，用户就只剩"再双击一次 exe"这一招。以前双击等于顶掉旧实例
        /// （重新读设备、丢当前状态），现在双击 = 把旧窗口叫出来，设备不断。
        /// </summary>
        public static bool TryShowExisting(int timeoutMs = 1200)
        {
            try
            {
                using var client = new System.IO.Pipes.NamedPipeClientStream(
                    ".",
                    ShowPipeName,
                    System.IO.Pipes.PipeDirection.Out);

                client.Connect(timeoutMs);
                try { client.WriteByte(1); client.Flush(); } catch { }
                Note("show-existing signalled");
                return true;
            }
            catch
            {
                // 管道过不去：多半是两份实例的完整性级别不同（管理员/普通各一份）。
                // 只要还有同程序实例在跑，就写标记文件把请求递过去，别再顶掉它。
                if (OthersRunning() && WriteShowRequest())
                {
                    Note("show-existing signalled by file");
                    return true;
                }

                // 没人在跑（或旧实例还没开始监听）：走正常启动
                return false;
            }
        }

        private static bool WriteShowRequest()
        {
            try
            {
                var path = ShowRequestFile;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, DateTime.UtcNow.Ticks.ToString());
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>盯住标记文件；内容一变就把窗口亮出来。管道可用时不依赖这条路。</summary>
        public static void StartShowRequestWatcher(Action onShow)
        {
            var watcher = new Thread(() =>
            {
                var last = ReadStamp();

                while (true)
                {
                    Thread.Sleep(400);

                    var now = ReadStamp();
                    if (now == last)
                        continue;

                    last = now;
                    Note("show request served by file");
                    onShow();
                }
            })
            {
                IsBackground = true,
                Name = "show-request-watcher"
            };
            watcher.Start();
        }

        private static string ReadStamp()
        {
            try
            {
                var info = new System.IO.FileInfo(ShowRequestFile);
                return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>监听唤醒请求；收到就执行 onShow（回调里自己切到 UI 线程）。</summary>
        public static void StartShowListener(Action onShow)
        {
            var listener = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using var server = new System.IO.Pipes.NamedPipeServerStream(
                            ShowPipeName,
                            System.IO.Pipes.PipeDirection.In,
                            1,
                            System.IO.Pipes.PipeTransmissionMode.Byte,
                            System.IO.Pipes.PipeOptions.None);

                        server.WaitForConnection();
                        try { server.ReadByte(); } catch { }
                        Note("show request served");
                        onShow();

                        // 让客户端先看到连接成功再拆管道，否则对面会以为没人应
                        Thread.Sleep(80);
                    }
                    catch
                    {
                        // 管道名被另一份实例占着（或正在退出）就歇一下再抢
                        Thread.Sleep(500);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "show-listener"
            };
            listener.Start();
        }

        /// <summary>把除自己以外的同程序实例全部结束，返回结束掉的数量。</summary>
        public static int KillOthers()
        {
            var killed = 0;
            var failed = 0;
            try
            {
                foreach (var process in Process.GetProcessesByName(ProcessName))
                {
                    if (process.Id == Environment.ProcessId)
                        continue;

                    try
                    {
                        if (process.HasExited)
                            continue;

                        process.Kill(true);
                        process.WaitForExit(500);
                        killed++;
                    }
                    catch
                    {
                        // 权限更高或已被保护的实例杀不掉，计数后跳过
                        failed++;
                    }
                }
            }
            catch
            {
                // 枚举失败不影响启动
            }

            if (killed > 0)
                Interlocked.Add(ref _killed, killed);

            Note($"cleanup killed={killed} failed={failed}");

            // 结束失败时再用 taskkill 兜一次（有时 .NET 的 OpenProcess 被拦，taskkill 却能过）
            if (failed > 0)
            {
                try
                {
                    using var taskkill = Process.Start(new ProcessStartInfo("taskkill", "/F /IM OpenTabletDriver.Slim.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    taskkill?.WaitForExit(3000);
                    Note("cleanup taskkill executed");
                }
                catch
                {
                    Note("cleanup taskkill failed");
                }
            }

            return killed;
        }
    }
}
