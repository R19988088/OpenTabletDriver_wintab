using System;
using System.Runtime.InteropServices;

namespace OpenTabletDriver.Native.Windows
{
    /// <summary>
    /// MMCSS（Multimedia Class Scheduler Service，多媒体类调度服务）登记。
    ///
    /// 为什么需要：读报文、注入指针这两个线程是实时线程，晚 10ms 用户就能看见笔尖"跳一下"。
    /// 只设 ThreadPriority 是"相对优先级"，整机 CPU 被别的进程打满时照样排不上队；
    /// 而鼠标不卡，是因为鼠标走内核的原始输入线程，根本不跟用户态抢 CPU。
    ///
    /// 登记进 MMCSS（"Games" 类别）之后，系统会给这个线程一份受保护的 CPU 配额，
    /// 即使满载也能按周期拿到执行机会；再配合 AVRT_PRIORITY_CRITICAL 拿到该类别的最高档。
    /// 这是 Windows 上做音频/实时输入的标准做法（WASAPI 独占、部分驱动工具都这么写）。
    ///
    /// 失败（精简系统没有 avrt.dll、MMCSS 服务被关）时返回 IntPtr.Zero，
    /// 调用方退回普通调度即可，不影响功能。
    /// </summary>
    public static class Avrt
    {
        public const int PriorityCritical = 2;
        public const int PriorityHigh = 1;
        public const int PriorityNormal = 0;

        [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);

        [DllImport("avrt.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AvSetMmThreadPriority(IntPtr taskHandle, int priority);

        [DllImport("avrt.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AvRevertMmThreadCharacteristics(IntPtr taskHandle);

        /// <summary>
        /// 在当前线程登记 MMCSS，返回句柄交给 <see cref="Leave"/> 还原。
        /// 必须在**要提速的那个线程自己**里调用（登记是按线程走的）。
        /// </summary>
        public static IntPtr Enter(string task = "Games", int priority = PriorityCritical)
        {
            if (!OperatingSystem.IsWindows())
                return IntPtr.Zero;

            try
            {
                var handle = AvSetMmThreadCharacteristicsW(task, out _);
                if (handle == IntPtr.Zero)
                    return IntPtr.Zero;

                try { AvSetMmThreadPriority(handle, priority); } catch { }
                return handle;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static void Leave(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
                return;

            try { AvRevertMmThreadCharacteristics(handle); } catch { }
        }
    }
}
