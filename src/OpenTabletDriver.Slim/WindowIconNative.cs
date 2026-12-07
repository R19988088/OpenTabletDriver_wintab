using System;
using System.Runtime.InteropServices;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 用 Windows 自己解 .ico，把图标直接塞进窗口（WM_SETICON）。
    ///
    /// 为什么不用 Avalonia 的 `Window.Icon`：Avalonia 解图片走 Skia，Skia 不支持 ICO，
    /// `new WindowIcon("data\\tray.ico")` 会抛异常。这里让 user32 的 LoadImage 去解，
    /// 标题栏 / 任务栏按钮 / Alt-Tab 就都和托盘用同一张图标了。
    /// </summary>
    internal static class WindowIconNative
    {
        private const int WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x10;

        /// <summary>把 ico 文件设为窗口图标；成功返回 true。句柄交给系统持有，不 DestroyIcon。</summary>
        public static bool Apply(IntPtr hwnd, string icoPath)
        {
            if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
                return false;

            try
            {
                if (!System.IO.File.Exists(icoPath))
                    return false;

                var small = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                var big = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
                if (small == IntPtr.Zero && big == IntPtr.Zero)
                    return false;

                SendMessageW(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, small);
                SendMessageW(hwnd, WM_SETICON, (IntPtr)ICON_BIG, big);
                return true;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
