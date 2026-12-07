using System;
using System.IO;
using System.Text;
using System.Threading;

namespace OtdHelper
{
    /// <summary>
    /// OTD 特权助手：以 LocalSystem 常驻，替普通权限的 OTD 做那三件必须管理员才能做的事
    /// （写 System32\Wintab32.dll、接管/恢复 Wacom 服务、清理残留实例）。
    ///
    /// 装一次（要一次 UAC），之后永远不再弹：日常启动、装 DLL、接管 Wacom 全走这条管道。
    /// </summary>
    internal static class Program
    {
        public const string ServiceName = "OtdPrivilegedHelper";
        public const string ServiceDisplay = "OTD 特权助手";
        public const string PipeName = "otd-helper";
        public const string Version = "1.0.0";

        private static readonly ManualResetEventSlim StopEvent = new(false);
        private static readonly object LogLock = new();

        private static IntPtr _statusHandle;
        private static Native.ServiceMainFn? _serviceMain;
        private static Native.HandlerFn? _handler;

        private static int Main(string[] args)
        {
            var mode = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;

            switch (mode)
            {
                case "--install":
                    return Install();
                case "--uninstall":
                    return Uninstall();
                case "--console":
                    return RunConsole();
                case "--status":
                    return Status();
                case "--help":
                case "-h":
                    Usage();
                    return 0;
            }

            // 没有参数：正常情况下是被服务控制管理器拉起来的
            var result = RunAsService();
            if (result == Native.ERROR_FAILED_SERVICE_CONTROLLER_CONNECT)
            {
                Console.Error.WriteLine("这个程序是服务，不是给双击用的。");
                Console.Error.WriteLine("  安装：OtdHelper.exe --install   （需要管理员，只弹一次 UAC）");
                Console.Error.WriteLine("  调试：OtdHelper.exe --console");
                return 2;
            }

            return result;
        }

        private static void Usage()
        {
            Console.WriteLine("OtdHelper " + Version);
            Console.WriteLine("  --install     安装并启动服务（需要管理员，只弹一次 UAC）");
            Console.WriteLine("  --uninstall   停止并删除服务（需要管理员）");
            Console.WriteLine("  --status      打印服务状态");
            Console.WriteLine("  --console     前台跑管道服务，方便调试（不装服务也能测）");
        }

        // ---------------------------------------------------------------- 服务本体

        private static int RunAsService()
        {
            _serviceMain = ServiceMain;
            _handler = OnControl;

            var namePointer = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(ServiceName);
            var table = System.Runtime.InteropServices.Marshal.AllocHGlobal(
                System.Runtime.InteropServices.Marshal.SizeOf<ServiceTableEntryNative>() * 2);

            try
            {
                var entrySize = System.Runtime.InteropServices.Marshal.SizeOf<ServiceTableEntryNative>();

                var first = new ServiceTableEntryNative
                {
                    lpServiceName = namePointer,
                    lpServiceProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_serviceMain)
                };
                System.Runtime.InteropServices.Marshal.StructureToPtr(first, table, false);

                var sentinel = new ServiceTableEntryNative { lpServiceName = IntPtr.Zero, lpServiceProc = IntPtr.Zero };
                System.Runtime.InteropServices.Marshal.StructureToPtr(sentinel, table + entrySize, false);

                if (!Native.StartServiceCtrlDispatcherW(table))
                    return Native.LastError();

                return 0;
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(table);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(namePointer);
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ServiceTableEntryNative
        {
            public IntPtr lpServiceName;
            public IntPtr lpServiceProc;
        }

        private static void ServiceMain(int argc, IntPtr argv)
        {
            _statusHandle = Native.RegisterServiceCtrlHandlerExW(ServiceName, _handler!, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero)
                return;

            ReportStatus(Native.SERVICE_START_PENDING, 0, 5000);
            Log("service starting, version " + Version);
            ReportStatus(Native.SERVICE_RUNNING, 0, 0);

            var worker = new Thread(ServeLoop) { IsBackground = true, Name = "otd-helper-pipe" };
            worker.Start();

            StopEvent.Wait();

            Log("service stopping");
            ReportStatus(Native.SERVICE_STOPPED, 0, 0);
        }

        private static uint OnControl(uint control, uint eventType, IntPtr eventData, IntPtr context)
        {
            if (control == Native.SERVICE_CONTROL_STOP || control == Native.SERVICE_CONTROL_SHUTDOWN)
            {
                ReportStatus(Native.SERVICE_STOP_PENDING, 1, 3000);
                StopEvent.Set();
            }

            return 0;
        }

        private static void ReportStatus(uint state, uint checkpoint, uint waitHint)
        {
            if (_statusHandle == IntPtr.Zero)
                return;

            var status = new Native.ServiceStatus
            {
                dwServiceType = Native.SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = state,
                dwControlsAccepted = Native.SERVICE_ACCEPT_STOP | Native.SERVICE_ACCEPT_SHUTDOWN,
                dwWin32ExitCode = 0,
                dwServiceSpecificExitCode = 0,
                dwCheckPoint = checkpoint,
                dwWaitHint = waitHint
            };

            Native.SetServiceStatus(_statusHandle, ref status);
        }

        // ---------------------------------------------------------------- 管道

        private static int RunConsole()
        {
            Log("console starting, version " + Version);
            Console.WriteLine("OtdHelper " + Version + " · 前台模式，管道 \\\\.\\pipe\\" + PipeName);
            Console.WriteLine("（当前权限：" + (IsSystem() ? "SYSTEM" : "非 SYSTEM，特权操作多半会失败") + "）");

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                StopEvent.Set();
            };

            var worker = new Thread(ServeLoop) { IsBackground = true };
            worker.Start();
            StopEvent.Wait();
            return 0;
        }

        private static void ServeLoop()
        {
            var first = true;
            var failures = 0;

            while (!StopEvent.IsSet)
            {
                IntPtr pipe;
                try
                {
                    pipe = Native.CreatePipeInstance(PipeName, first);
                }
                catch (Exception ex)
                {
                    // 别刷屏：每 10 次才写一条
                    if (++failures % 10 == 1)
                        Log("建管道失败：" + ex.Message);

                    if (failures > 30 && IsSystem() == false)
                    {
                        Log("连续建管道失败，前台模式退出");
                        StopEvent.Set();
                        return;
                    }

                    Thread.Sleep(1000);
                    continue;
                }

                failures = 0;

                first = false;
                Log("pipe instance created");

                try
                {
                    if (!Native.AcceptClient(pipe))
                    {
                        Log("accept failed, err=" + Native.LastError());
                        Native.DropPipe(pipe);
                        continue;
                    }

                    Log("client accepted");

                    var request = Native.ReadLine(pipe);
                    Log("req=" + (request ?? "<null>"));
                    if (request != null)
                    {
                        var response = Ops.Handle(request);
                        Log("resp=" + response);
                        Native.WriteLine(pipe, response);
                    }
                }
                catch (Exception ex)
                {
                    Log("处理请求失败：" + ex);
                }
                finally
                {
                    Native.DropPipe(pipe);
                }
            }
        }

        private static bool IsSystem()
        {
            try
            {
                return Environment.UserName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- 安装 / 卸载 / 状态

        private static int Install()
        {
            var path = Environment.ProcessPath;
            if (path == null)
            {
                Console.Error.WriteLine("拿不到自身路径");
                return 2;
            }

            var scm = Native.OpenSCManagerW(null, null, Native.SC_MANAGER_CREATE_SERVICE);
            if (scm == IntPtr.Zero)
            {
                Console.Error.WriteLine($"打开服务管理器失败（错误 {Native.LastError()}）——需要管理员权限。");
                return 5;
            }

            try
            {
                var existing = Native.OpenServiceW(scm, ServiceName, Native.SERVICE_ALL_ACCESS);
                if (existing != IntPtr.Zero)
                {
                    Console.WriteLine("服务已存在，先停掉再重建");
                    Native.ServiceStatus ignored = default;
                    Native.ControlService(existing, Native.SERVICE_CONTROL_STOP, ref ignored);
                    Native.DeleteService(existing);
                    Native.CloseServiceHandle(existing);
                    Thread.Sleep(1200);
                }

                var binaryPath = "\"" + path + "\"";
                var created = IntPtr.Zero;
                var lastError = 0;

                // 删除是异步标记的，马上重建会撞 ERROR_SERVICE_MARKED_FOR_DELETE(1072)，重试几次
                for (var attempt = 0; attempt < 8 && created == IntPtr.Zero; attempt++)
                {
                    if (attempt > 0)
                        Thread.Sleep(700);

                    created = Native.CreateServiceW(
                        scm, ServiceName, ServiceDisplay, Native.SERVICE_ALL_ACCESS,
                        Native.SERVICE_WIN32_OWN_PROCESS, Native.SERVICE_AUTO_START, Native.SERVICE_ERROR_NORMAL,
                        binaryPath, null, IntPtr.Zero, null, null, null);

                    lastError = Native.LastError();
                }

                if (created == IntPtr.Zero)
                {
                    Console.Error.WriteLine($"创建服务失败（错误 {lastError}）");
                    return 6;
                }

                Console.WriteLine("服务已创建：" + ServiceName + " → " + path);

                if (!Native.StartServiceW(created, 0, IntPtr.Zero))
                {
                    var error = Native.LastError();
                    if (error != 1056) // 1056 = 已经在运行
                        Console.Error.WriteLine($"启动服务失败（错误 {error}），稍后系统会自动再试");
                    else
                        Console.WriteLine("服务已经在运行");
                }
                else
                {
                    Console.WriteLine("服务已启动");
                }

                Native.CloseServiceHandle(created);
                return 0;
            }
            finally
            {
                Native.CloseServiceHandle(scm);
            }
        }

        private static int Uninstall()
        {
            var scm = Native.OpenSCManagerW(null, null, Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                Console.Error.WriteLine($"打开服务管理器失败（错误 {Native.LastError()}）——需要管理员权限。");
                return 5;
            }

            try
            {
                var service = Native.OpenServiceW(scm, ServiceName, Native.SERVICE_STOP | Native.SERVICE_DELETE | Native.SERVICE_QUERY_STATUS);
                if (service == IntPtr.Zero)
                {
                    var error = Native.LastError();
                    if (error == Native.ERROR_SERVICE_DOES_NOT_EXIST)
                    {
                        Console.WriteLine("服务本来就没装");
                        return 0;
                    }

                    Console.Error.WriteLine($"打开服务失败（错误 {error}）");
                    return 6;
                }

                var status = new Native.ServiceStatus();
                if (Native.QueryServiceStatus(service, ref status) && status.dwCurrentState != Native.SERVICE_STOPPED)
                {
                    Native.ControlService(service, Native.SERVICE_CONTROL_STOP, ref status);
                    Thread.Sleep(1000);
                }

                if (!Native.DeleteService(service))
                {
                    Console.Error.WriteLine($"删除服务失败（错误 {Native.LastError()}）");
                    return 7;
                }

                Console.WriteLine("服务已删除（进程会在几秒内退出）");
                Native.CloseServiceHandle(service);
                return 0;
            }
            finally
            {
                Native.CloseServiceHandle(scm);
            }
        }

        private static int Status()
        {
            var scm = Native.OpenSCManagerW(null, null, Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                Console.Error.WriteLine("打开服务管理器失败，错误 " + Native.LastError());
                return 5;
            }

            try
            {
                var service = Native.OpenServiceW(scm, ServiceName, Native.SERVICE_QUERY_STATUS);
                if (service == IntPtr.Zero)
                {
                    var error = Native.LastError();
                    Console.WriteLine(error == Native.ERROR_SERVICE_DOES_NOT_EXIST ? "未安装" : "查询失败，错误 " + error);
                    return error == Native.ERROR_SERVICE_DOES_NOT_EXIST ? 1 : 6;
                }

                try
                {
                    var status = new Native.ServiceStatus();
                    if (!Native.QueryServiceStatus(service, ref status))
                    {
                        Console.Error.WriteLine("查询状态失败，错误 " + Native.LastError());
                        return 6;
                    }

                    Console.WriteLine(ServiceName + " state=" + DescribeState(status.dwCurrentState));
                    return status.dwCurrentState == Native.SERVICE_RUNNING ? 0 : 1;
                }
                finally
                {
                    Native.CloseServiceHandle(service);
                }
            }
            finally
            {
                Native.CloseServiceHandle(scm);
            }
        }

        private static string DescribeState(uint state) => state switch
        {
            1 => "STOPPED",
            2 => "START_PENDING",
            3 => "STOP_PENDING",
            4 => "RUNNING",
            5 => "CONTINUE_PENDING",
            6 => "PAUSE_PENDING",
            7 => "PAUSED",
            _ => state.ToString()
        };

        // ---------------------------------------------------------------- 日志

        public static void Log(string message)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OTD");
                Directory.CreateDirectory(directory);

                var file = Path.Combine(directory, "helper.log");
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";

                lock (LogLock)
                {
                    if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024)
                        File.Move(file, file + ".1", true);

                    File.AppendAllText(file, line, Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败绝不能影响服务
            }
        }
    }
}
