using System;
using System.Runtime.InteropServices;

namespace OtdHelper
{
    /// <summary>
    /// 服务 / SCM / 命名管道 / 安全描述符的 P/Invoke。
    /// 刻意不引 System.ServiceProcess 和 System.IO.Pipes.AccessControl 包：
    /// 这两个包要么要 NuGet 还原，要么在 service 账户下拿不到想要的 DACL。
    /// </summary>
    internal static class Native
    {
        // ---- 服务状态常量 ----
        public const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
        public const uint SERVICE_AUTO_START = 0x00000002;
        public const uint SERVICE_ERROR_NORMAL = 0x00000001;

        public const uint SERVICE_STOPPED = 0x00000001;
        public const uint SERVICE_START_PENDING = 0x00000002;
        public const uint SERVICE_STOP_PENDING = 0x00000003;
        public const uint SERVICE_RUNNING = 0x00000004;

        public const uint SERVICE_ACCEPT_STOP = 0x00000001;
        public const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
        public const uint SERVICE_CONTROL_STOP = 0x00000001;
        public const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;

        public const uint SC_MANAGER_CONNECT = 0x0001;
        public const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
        public const uint SERVICE_ALL_ACCESS = 0xF01FF;
        public const uint SERVICE_QUERY_STATUS = 0x0004;
        public const uint SERVICE_STOP = 0x0020;
        public const uint SERVICE_DELETE = 0x10000;

        public const int ERROR_ACCESS_DENIED = 5;
        public const int ERROR_SERVICE_EXISTS = 1073;
        public const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
        public const int ERROR_FAILED_SERVICE_CONTROLLER_CONNECT = 1063;

        // ---- 管道常量 ----
        private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
        private const uint PIPE_TYPE_BYTE = 0x00000000;
        private const uint PIPE_READMODE_BYTE = 0x00000000;
        private const uint PIPE_WAIT = 0x00000000;
        private const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;
        private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
        private const int ERROR_PIPE_CONNECTED = 535;
        private const int ERROR_BROKEN_PIPE = 109;

        [StructLayout(LayoutKind.Sequential)]
        public struct ServiceStatus
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceTableEntry
        {
            public IntPtr lpServiceName;
            public IntPtr lpServiceProc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void ServiceMainFn(int argc, IntPtr argv);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate uint HandlerFn(uint control, uint eventType, IntPtr eventData, IntPtr context);

        // ---- SCM ----
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateServiceW(
            IntPtr scm, string serviceName, string displayName, uint access,
            uint serviceType, uint startType, uint errorControl, string binaryPath,
            string? loadOrderGroup, IntPtr tagId, string? dependencies,
            string? startName, string? password);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenServiceW(IntPtr scm, string serviceName, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool StartServiceW(IntPtr service, int argc, IntPtr argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool ControlService(IntPtr service, uint control, ref ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool QueryServiceStatus(IntPtr service, ref ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool DeleteService(IntPtr service);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CloseServiceHandle(IntPtr handle);

        // ---- 服务本体 ----
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool StartServiceCtrlDispatcherW(IntPtr table);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, HandlerFn handler, IntPtr context);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);

        // ---- 命名管道 ----
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string sddl, uint revision, out IntPtr descriptor, out uint size);

        // LocalFree 在 kernel32 里，不在 advapi32（写错过一次，管道建不出来）
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateNamedPipeW(
            string name, uint openMode, uint pipeMode, uint maxInstances,
            uint outBufferSize, uint inBufferSize, uint defaultTimeout, IntPtr securityAttributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ConnectNamedPipe(IntPtr pipe, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DisconnectNamedPipe(IntPtr pipe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr file, byte[] buffer, uint bytesToRead, out uint bytesRead, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr file, byte[] buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// 建一个命名管道实例。DACL 手写成：SYSTEM 全权、管理员全权、交互用户全权。
        /// 管道名在 \\.\pipe\ 下是机器级可见的（不像 Local\ 共享内存按会话隔离），
        /// 所以服务能跨会话被用户进程连上，这是这套方案能成立的前提。
        /// </summary>
        public static IntPtr CreatePipeInstance(string pipeName, bool firstInstance)
        {
            // SY = LocalSystem, BA = Administrators, IU = 交互登录的用户
            const string sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)";

            IntPtr descriptor;
            uint size;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out descriptor, out size))
                throw new InvalidOperationException("安全描述符构造失败");

            try
            {
                var attributes = new SecurityAttributes
                {
                    nLength = Marshal.SizeOf<SecurityAttributes>(),
                    lpSecurityDescriptor = descriptor,
                    bInheritHandle = 0
                };

                var attributesPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityAttributes>());
                try
                {
                    Marshal.StructureToPtr(attributes, attributesPtr, false);

                    var openMode = PIPE_ACCESS_DUPLEX
                                   | (firstInstance ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
                    var pipeMode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;

                    var handle = CreateNamedPipeW(@"\\.\pipe\" + pipeName, openMode, pipeMode,
                        4, 4096, 4096, 0, attributesPtr);
                    if (handle == IntPtr.Zero)
                        throw new InvalidOperationException("CreateNamedPipeW 失败：" + Marshal.GetLastWin32Error());

                    return handle;
                }
                finally
                {
                    Marshal.FreeHGlobal(attributesPtr);
                }
            }
            finally
            {
                LocalFree(descriptor);
            }
        }

        /// <summary>等客户端连上来。已经连上的情况（新建实例后客户端抢先连接）返回 true。</summary>
        public static bool AcceptClient(IntPtr pipe)
        {
            if (ConnectNamedPipe(pipe, IntPtr.Zero))
                return true;

            var error = Marshal.GetLastWin32Error();
            return error == ERROR_PIPE_CONNECTED;
        }

        public static string? ReadLine(IntPtr pipe)
        {
            // 一次阻塞读拿到整条请求（byte 模式下 ReadFile 有数据就立刻返回，不会凑满）
            var buffer = new byte[8192];
            uint read;

            if (!ReadFile(pipe, buffer, (uint)buffer.Length, out read, IntPtr.Zero) || read == 0)
                return null;

            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, (int)read);
            var newline = text.IndexOf('\n');
            return newline >= 0 ? text[..newline] : text;
        }

        public static void WriteLine(IntPtr pipe, string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text + "\n");
            if (!WriteFile(pipe, bytes, (uint)bytes.Length, out var written, IntPtr.Zero) || written == 0)
                Program.Log("WriteFile failed, err=" + Marshal.GetLastWin32Error());
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);

        public static void DropPipe(IntPtr pipe)
        {
            // 关键：字节模式管道上 FlushFileBuffers 会一直等客户端把数据读完，
            // 少了这一步，写完立刻 DisconnectNamedPipe 会把还没被读走的响应丢掉
            // （表现就是客户端读到空字符串）。
            try { FlushFileBuffers(pipe); } catch { }
            try { DisconnectNamedPipe(pipe); } catch { }
            try { CloseHandle(pipe); } catch { }
        }

        public static int LastError() => Marshal.GetLastWin32Error();
    }
}
