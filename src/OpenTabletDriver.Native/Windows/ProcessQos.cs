using System;
using System.Runtime.InteropServices;

namespace OpenTabletDriver.Native.Windows
{
    /// <summary>
    /// 把本进程从 Windows 的"节能/后台降级"里摘出来。
    ///
    /// 为什么需要：Win10 2004 以后，系统会给后台常驻程序套 EcoQoS（效率模式）：
    ///   · 线程被降频/降调度优先级，满载时抢不到 CPU；
    ///   · 更关键的一条是 <c>PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION</c>：
    ///     系统会**忽略**这个进程申请的定时器精度。我们启动时明明调了
    ///     NtSetTimerResolution(0.5ms)，但只要这条标志生效，Sleep(1) 实测仍然是
    ///     15.6ms —— 报文线程、注入线程、shim 的 4ms 通知循环全都被量化到 15.6ms。
    ///
    /// 驱动是"托盘里不出声"的常驻程序，正好是节能策略的重点照顾对象；而鼠标走内核，
    /// 完全不受影响，于是表现就是"资源一紧张，鼠标还顺，笔先卡"。
    ///
    /// 这两个调用只是改本进程的调度/节能属性，不改系统全局设置，失败也不影响功能。
    /// </summary>
    public static class ProcessQos
    {
        // PROCESS_INFORMATION_CLASS：ProcessMemoryPriority = 0、ProcessPowerThrottling = 4
        private const int ProcessMemoryPriority = 0;
        private const int ProcessPowerThrottling = 4;

        // THREAD_INFORMATION_CLASS：ThreadPowerThrottling = 3
        private const int ThreadPowerThrottling = 3;

        private const uint ThrottlingCurrentVersion = 1;
        private const uint ExecutionSpeed = 0x1;
        private const uint IgnoreTimerResolution = 0x4;

        /// <summary>MEMORY_PRIORITY_NORMAL：不让系统因为我们"在后台"就先 trimming 工作集。</summary>
        private const uint MemoryPriorityNormal = 5;

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessPowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ThreadPowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass,
            ref ProcessPowerThrottlingState info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass,
            ref uint info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadInformation(IntPtr thread, int infoClass,
            ref ThreadPowerThrottlingState info, int size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        /// <summary>
        /// 进程级：关掉执行速度节流、关掉"忽略定时器精度"，并把内存优先级提到 Normal。
        /// 返回一行人话，调用方直接写进日志，出问题能看出是哪一条没成功。
        /// </summary>
        public static string ApplyToProcess()
        {
            if (!OperatingSystem.IsWindows())
                return "非 Windows，跳过";

            var power = new ProcessPowerThrottlingState
            {
                Version = ThrottlingCurrentVersion,
                // 两件事都要管：不降频、也不忽略定时器精度；StateMask 全 0 = 关闭这两项
                ControlMask = ExecutionSpeed | IgnoreTimerResolution,
                StateMask = 0
            };

            var powerOk = Try(() => SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling,
                ref power, Marshal.SizeOf<ProcessPowerThrottlingState>()));
            var powerError = powerOk ? 0 : Marshal.GetLastWin32Error();
            // 1 = ERROR_INVALID_FUNCTION：这个系统没实现这条进程级开关（本机 22631 就是），
            // 说明系统没有在执行速度/EcoQoS 上做进程级限制，线程级那条仍然生效。
            var powerState = powerOk ? "off" : powerError == 1 ? "n/a(1)" : $"FAIL({powerError})";

            var memory = MemoryPriorityNormal;
            var memoryOk = Try(() => SetProcessInformation(GetCurrentProcess(), ProcessMemoryPriority,
                ref memory, sizeof(uint)));
            var memoryError = memoryOk ? 0 : Marshal.GetLastWin32Error();

            return $"powerThrottle={powerState} " +
                   $"memoryPriority={(memoryOk ? "normal" : $"FAIL({memoryError})")}";
        }

        /// <summary>
        /// 线程级：给报文/注入线程单独关掉执行速度节流。进程级已经设过，这里是双保险：
        /// 某些系统只认线程级状态，且线程被单独降级时进程设置不会自动跟过去。
        /// </summary>
        public static bool ApplyToCurrentThread()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            var state = new ThreadPowerThrottlingState
            {
                Version = ThrottlingCurrentVersion,
                ControlMask = ExecutionSpeed,
                StateMask = 0
            };

            return Try(() => SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling,
                ref state, Marshal.SizeOf<ThreadPowerThrottlingState>()));
        }

        private static bool Try(Func<bool> call)
        {
            try
            {
                return call();
            }
            catch
            {
                return false;
            }
        }
    }
}
