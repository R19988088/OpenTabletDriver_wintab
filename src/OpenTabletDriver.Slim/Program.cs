using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Avalonia;
using OpenTabletDriver.Plugin.Platform.Pointer;

namespace OpenTabletDriver.Slim
{
    internal static class Program
    {
        internal static string? StartupPage { get; private set; }

        /// <summary>
        /// 启动时不显示窗口（`--tray`）：开机自启和 watchdog 拉起的都是这条路径，
        /// 驱动应该安静地待在托盘里，只有用户自己双击 exe / 点托盘图标才出面板。
        /// </summary>
        internal static bool StartupHidden { get; private set; }

        [STAThread]
        public static void Main(string[] args)
        {
            // 崩溃/退出留痕：以前进程消失时既没有事件日志也没有日志尾巴，
            // 分不清是用户关的、被别的实例顶掉的还是一次性崩掉。
            InstallCrashLogging();

            // 笔的延迟对 GC 停顿很敏感：一次全堆回收就是几十毫秒的"笔钉住不动"。
            // 低延迟模式只做 gen0/gen1 回收，把大回收推迟到内存真的紧张时再做。
            try
            {
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            }
            catch
            {
                // 拿不到就算了，不影响功能
            }

            // 托盘常驻程序会被 Windows 当成"后台"套上 EcoQoS：线程降速，而且系统会
            // 直接忽略我们申请的 0.5ms 定时器精度（实测 Sleep(1) 仍是 15.6ms）。
            // 鼠标走内核不受影响，笔走用户态就吃亏 —— 见 ProcessQos 里的说明。
            var qos = OpenTabletDriver.Native.Windows.ProcessQos.ApplyToProcess();

            // 开机留一条：谁、什么参数、什么时间起来的。闪退时这行就是最后能对上号的时间线。
            Trace("start", $"pid={Environment.ProcessId} qos=[{qos}] args={string.Join(' ', args)}{Environment.NewLine}{Environment.ProcessPath}");

            // 重启交接：等上一个实例彻底退出（它占着数位板）
            var waitArg = args.FirstOrDefault(a => a.StartsWith("--wait-pid=", StringComparison.Ordinal));
            if (waitArg != null && int.TryParse(waitArg["--wait-pid=".Length..], out var waitPid))
            {
                try
                {
                    using var previous = System.Diagnostics.Process.GetProcessById(waitPid);
                    previous.WaitForExit(15000);
                }
                catch
                {
                    // 已经退出了
                }

                Thread.Sleep(500);
            }

            var mode = args.FirstOrDefault(arg => arg.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant();

            // 开机自启 / watchdog 拉起时不显示面板，只留托盘
            // （--hidden / --minimized 接受旧写法，别因为参数对不上就突然弹窗）
            StartupHidden = args.Any(a =>
                string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--hidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            // 诊断/接管类命令不占设备、也不该把正在用的实例顶掉，所以放在单实例守卫之前
            if (mode == "--wacom-status")
            {
                WriteReport("wacom-status.txt", WacomControl.Status());
                return;
            }

            // 诊断用：助手连不连得上（不占设备、也不提权）
            if (mode == "--helper-status")
            {
                var reply = HelperClient.Call("ping", 3000);
                var text = reply.Reached
                    ? $"助手：在（{reply.Message}）" + Environment.NewLine + "exe=" + HelperClient.ExePath
                    : "助手：连不上（没装、没启动，或被安全软件拦了）" + Environment.NewLine + "exe=" + HelperClient.ExePath;
                WriteReport("helper-status.txt", text);
                return;
            }

            if (mode == "--wacom-takeover")
            {
                WriteReport("wacom-takeover.txt", WacomControl.Takeover());
                return;
            }

            if (mode == "--wacom-restore")
            {
                WriteReport("wacom-restore.txt", WacomControl.Restore());
                return;
            }
            // 显示器拓扑 + 映射区域自检（只读，不占设备、不改 mapping.json）
            if (mode == "--displaycheck")
            {
                WriteReport("displaycheck.txt", SlimHost.RunDisplayCheck());
                return;
            }

            // 剪贴板自检：把当前剪贴板里的文件列表/文本读出来看一眼。
            // 双击 Shift 复制文件名走的同一段代码，出问题时用它可以单独复现。
            if (mode == "--clipfiles")
            {
                var files = ClipHelper.GetFileList();
                var text = ClipHelper.GetText();
                WriteReport("clipfiles.txt",
                    $"files={files.Count}{Environment.NewLine}file:{string.Join(" | ", files)}{Environment.NewLine}" +
                    $"text.Length={text?.Length ?? -1}");
                return;
            }

            // 原生库自检：单文件发布最常见的坑就是它们没被释放出来，
            // 表现是窗口第一次显示就崩在文本排版里（托盘点了没反应）。
            if (mode == "--nativecheck")
            {
                WriteReport("nativecheck.txt", NativeBootstrap.Report());
                return;
            }

            // 已经被 watchdog 拉起来过一次（或用户自己开着）：静默退出，不要把窗口蹦出来
            if (StartupHidden && Instances.OthersRunning())
            {
                Trace("tray-launch", "已有实例在跑，静默退出");
                return;
            }

            // 已经在跑：把那份实例的窗口亮出来，本次进程直接退出（不重复占设备）。
            // 只有这样"双击 exe"才是可靠的唤回手段——托盘图标被折叠/丢失时全靠它。
            if (mode == null && Instances.TryShowExisting())
            {
                Trace("show-existing", "交给已在运行的实例显示窗口");
                return;
            }

            // 单实例：后开的留下，先开的自己退出（旧版本直接结束掉）
            Instances.EnforceSingle();

            // 提权清理：管理员权限下把其它实例全结束掉，然后直接退出（不开界面）
            if (mode == "--killothers")
            {
                var killed = Instances.KillOthers();
                Thread.Sleep(800);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "otd-killothers.txt"), $"killed={killed}");
                return;
            }

            // 裸读检测：绕开整套驱动，直接用 HidSharp 打开 PTH-660 的 HID 口，
            // 把每次读到的原始报告落盘。用来区分"设备只发一条"和"我们的读取只拿到一条"。
            if (mode == "--hiddump")
            {
                HidDump(args);
                return;
            }
            if (mode == "--selftest")
            {
                WriteReport("selftest.txt", SlimHost.RunSelfTest());
                return;
            }

            if (mode == "--buttontest")
            {
                WriteReport("buttontest.txt", SlimHost.RunButtonTest());
                return;
            }

            if (mode == "--feeltest")
            {
                WriteReport("feeltest.txt", SlimHost.RunFeelTest());
                return;
            }


            // 触摸/环验收：接上输出跑几秒，只统计报文种类（不开界面、不点桌面）
            if (mode == "--touchdump")
            {
                var seconds = 10;
                foreach (var arg in args)
                {
                    if (arg.StartsWith("--seconds=", StringComparison.Ordinal)
                        && int.TryParse(arg["--seconds=".Length..], out var parsed))
                        seconds = parsed;
                }

                WriteReport("touchdump.txt", SlimHost.RunTouchDump(seconds));
                return;
            }

            if (mode == "--realtest")
            {
                WriteReport("realtest.txt", RealClickTest(args));
                return;
            }

            // 调试用：--wheeltest 直接注入滚轮，配合 scrolltest.ps1 检查滚动是否真的发生
            if (mode == "--wheeltest")
            {
                Thread.Sleep(200);
                var wheelOk = HotkeyEngine.TestWheel(-120, 3);
                File.WriteAllText("wheeltest.txt", wheelOk ? "OK" : "FAIL");
                return;
            }

            // 调试用：--smoothtest 走一遍平滑管线（配合 scrollprobe.ps1 看积分出来的滚动量）
            if (mode == "--smoothtest")
            {
                var notches = -3;
                foreach (var arg in args)
                {
                    if (arg.StartsWith("--notches=", StringComparison.Ordinal)
                        && int.TryParse(arg["--notches=".Length..], out var parsed))
                        notches = parsed;
                }

                WriteReport("smoothtest.txt", SmoothScroll.RunProbe(notches));
                return;
            }

            // 调试/截图用：--page=映射 直接打开某一页
            var pageArg = args.FirstOrDefault(a => a.StartsWith("--page=", StringComparison.Ordinal));
            if (pageArg != null)
                StartupPage = pageArg["--page=".Length..];

            // 开机自启 / watchdog 拉起时不显示面板，只留托盘（--tray 也接受旧写法 --minimized）
            StartupHidden = args.Any(a =>
                string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--hidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            // 原生库提前装进来并留一份副本：托盘唤回窗口时不会再因为缺 libHarfBuzzSharp 而 Show 不出来
            NativeBootstrap.Warmup();

            AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
        }

        /// <summary>
        /// 用真实的内置指针在指定屏幕坐标上做一次移动 + 左键按下/抬起，
        /// 用来验证 SendInput 真的落到了目标窗口（正常使用时不走这里）。
        /// </summary>
        private static string RealClickTest(string[] args)
        {
            var x = args.Length > 1 ? float.Parse(args[1]) : 200f;
            var y = args.Length > 2 ? float.Parse(args[2]) : 200f;

            var pointer = new WindowsPointer();
            pointer.SetPosition(new Vector2(x, y));
            pointer.Flush();
            Thread.Sleep(150);
            pointer.MouseDown(MouseButton.Left);
            Thread.Sleep(60);
            pointer.MouseUp(MouseButton.Left);

            return $"目标坐标  : {x:0},{y:0}" + Environment.NewLine +
                   $"虚拟屏幕  : {pointer.ScreenSize.X:0}x{pointer.ScreenSize.Y:0}" + Environment.NewLine +
                   "已发送    : 移动到目标 → 左键按下 → 左键抬起";
        }

        private static void HidDump(string[] args)
        {
            var seconds = 60;
            foreach (var arg in args)
            {
                if (arg.StartsWith("--seconds=", StringComparison.Ordinal) &&
                    int.TryParse(arg["--seconds=".Length..], out var parsed))
                    seconds = parsed;
            }

            using var log = new StreamWriter("hiddump.txt", false);
            void Line(string text)
            {
                log.WriteLine(text);
                log.Flush();
            }

            foreach (var device in HidSharp.DeviceList.Local.GetHidDevices(0x056A, 0x0357))
            {
                Line($"DEV path={device.DevicePath} in={device.GetMaxInputReportLength()} out={device.GetMaxOutputReportLength()}");

                try
                {
                    using var stream = device.Open();
                    Line("OPEN ok");

                    // Wacom 需要先发 FeatureInit(0x02,0x02) 才会进入 192 字节 raw 模式
                    try
                    {
                        stream.SetFeature(new byte[] { 0x02, 0x02 });
                        Line("FEATURE sent");
                    }
                    catch (Exception ex)
                    {
                        Line("FEATURE fail " + ex.GetType().Name + " " + ex.Message);
                    }

                    var deadline = Environment.TickCount64 + seconds * 1000L;
                    while (Environment.TickCount64 < deadline)
                    {
                        var started = Environment.TickCount64;
                        var data = stream.Read();
                        var head = string.Join(" ", data.Length >= 8 ? data[..8] : data);
                        Line($"{DateTime.Now:HH:mm:ss.fff} len={data.Length} el={Environment.TickCount64 - started}ms head={head}");
                    }
                }
                catch (Exception ex)
                {
                    Line("ERR " + ex.GetType().Name + " " + ex.Message);
                }
            }

            Line("done");
        }
        private static void WriteReport(string fileName, string report)
        {
            var path = Path.Join(AppContext.BaseDirectory, fileName);
            File.WriteAllText(path, report);
            Console.WriteLine(report);
        }

        /// <summary>
        /// 进程消失得不明不白时（09:44 那次既没有事件日志也没有日志尾巴），
        /// 至少能留下是谁、什么异常、什么时候。日志写在 data 目录，跟 app-*.log 一起看。
        /// </summary>
        private static void InstallCrashLogging()
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Trace("crash", $"unhandled terminating={e.IsTerminating}{Environment.NewLine}{ex}");
            };

            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Trace("task", e.Exception.ToString());
                e.SetObserved();
            };

            AppDomain.CurrentDomain.ProcessExit += (_, _) => Trace("exit", "process exit");
        }

        internal static void Trace(string kind, string message)
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                Directory.CreateDirectory(dir);
                var path = Path.Join(dir, $"crash-{Environment.ProcessId}.log");
                File.AppendAllText(
                    path,
                    $"{DateTime.Now:HH:mm:ss.fff} [{kind}] pid={Environment.ProcessId}{Environment.NewLine}{message}{Environment.NewLine}");
            }
            catch
            {
                // 连日志都写不进去就算了，不能让它再把进程带崩
            }
        }
    }
}
