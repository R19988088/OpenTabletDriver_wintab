using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 自己实现的托盘项（直接调 Shell_NotifyIcon），不走 Avalonia 的 TrayIcon。
    ///
    /// 起因：Avalonia 的 TrayIcon 在这台机器上"对象建出来了、托盘里却没有"——
    /// 不抛异常，`Icon` 属性也读得回来，但任务栏上什么都不出现，也没有任何可用于排查的信号。
    /// 自己调系统 API 之后可以立刻用 `Shell_NotifyIconGetRect` 把图标的真实位置读回来：
    /// 拿到矩形就说明图标确实落在任务栏上，拿不到就把错误码写进 data\tray.log。
    ///
    /// 顺带把交互做全：左键单击开窗口、右键弹原生菜单（打开面板 / 退出）。
    /// </summary>
    internal sealed class NativeTray : IDisposable
    {
        private const int WM_APP = 0x8000;
        private const int CallbackMessage = WM_APP + 0x21;
        private const int WM_DESTROY = 0x0002;
        private const int WM_COMMAND = 0x0111;
        private const int WM_CLOSE = 0x0010;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;

        private const uint NIM_ADD = 0;
        private const uint NIM_DELETE = 2;
        private const uint NIF_MESSAGE = 0x1;
        private const uint NIF_ICON = 0x2;
        private const uint NIF_TIP = 0x4;

        private const uint MF_STRING = 0x0;
        private const uint MF_SEPARATOR = 0x800;
        private const uint TPM_RETURNCMD = 0x100;
        private const uint TPM_RIGHTBUTTON = 0x2;

        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x10;
        private const uint LR_DEFAULTSIZE = 0x40;

        private const uint MenuOpen = 1;
        private const uint MenuRestart = 2;
        private const uint MenuQuit = 3;

        private readonly string _iconPath;
        private readonly string _className = "OtdSlimTrayWnd" + Environment.ProcessId;

        private IntPtr _hwnd;
        private IntPtr _hIcon;
        private Thread? _thread;
        private WndProcDelegate? _wndProc;      // 必须留一个强引用，否则回调会被 GC 掉
        private uint _taskbarCreatedMessage;
        private string _filter = "";

        /// <summary>NIM_ADD 是否成功。</summary>
        public bool Added { get; private set; }

        /// <summary>可读的状态/诊断文本，写进 data\tray.log。</summary>
        public string Status { get; private set; } = "not started";

        public event Action? Open;
        public event Action? Restart;
        public event Action? Quit;

        public NativeTray(string iconPath)
        {
            _iconPath = iconPath;
        }

        public bool Start()
        {
            var ready = new ManualResetEventSlim(false);

            _thread = new Thread(() =>
            {
                try
                {
                    var hInstance = GetModuleHandleW(null);
                    _wndProc = WndProc;

                    var wc = new WNDCLASSW
                    {
                        lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                        hInstance = hInstance,
                        lpszClassName = _className
                    };
                    RegisterClassW(ref wc);

                    _hwnd = CreateWindowExW(0, _className, "OTD Slim", 0, 0, 0, 0, 0,
                        IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

                    _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

                    if (_hwnd == IntPtr.Zero)
                    {
                        Status = "CreateWindow failed err=" + Marshal.GetLastWin32Error();
                        ready.Set();
                        return;
                    }

                    // 管理员运行时，本进程是 High 完整性、Explorer 是 Medium：UIPI 会把托盘回调
                    // （以及 TaskbarCreated）拦在门外，表现就是"图标在、点了没反应"。
                    // 把这两条消息显式放行，提权和不提权两种跑法都能收到点击。
                    AllowFromLowerIntegrity(CallbackMessage, "callback");
                    if (_taskbarCreatedMessage != 0)
                        AllowFromLowerIntegrity((int)_taskbarCreatedMessage, "taskbarCreated");

                    AddIcon();
                    Verify();
                    ready.Set();

                    while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref msg);
                        DispatchMessageW(ref msg);
                    }
                }
                catch (Exception ex)
                {
                    Status = "tray thread error: " + ex.GetType().Name + ": " + ex.Message;
                    ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "tray-native"
            };

            _thread.Start();
            ready.Wait(3000);
            return Added;
        }

        private void AddIcon()
        {
            _hIcon = LoadIconFromFile();

            var data = NewData();
            AddIfNeeded(data);

            if (!Added)
                Status = "NIM_ADD failed err=" + Marshal.GetLastWin32Error();
        }

        /// <summary>MSGFLT_ALLOW = 1；失败时把消息号和错误码记进 Status，方便对日志。</summary>
        private void AllowFromLowerIntegrity(int message, string label)
        {
            try
            {
                if (ChangeWindowMessageFilterEx(_hwnd, (uint)message, 1, IntPtr.Zero))
                    _filter += label + "=ok ";
                else
                    _filter += label + "=err" + Marshal.GetLastWin32Error() + " ";
            }
            catch (Exception ex)
            {
                _filter += label + "=" + ex.GetType().Name + " ";
            }
        }

        private string FilterSuffix => _filter.Length > 0 ? " uipi[" + _filter.TrimEnd() + "]" : "";

        /// <summary>回读图标位置：拿得到矩形才算真的挂上了任务栏。</summary>
        /// <remarks>
        /// 刚 NIM_ADD 完立刻问，Shell 常常还没把它排好版，会返回 E_FAIL（实测同一份代码
        /// 有时成功有时失败，但图标其实已经显示出来了）。所以重试几次再下结论。
        /// </remarks>
        private void Verify()
        {
            try
            {
                var id = new NOTIFYICONIDENTIFIER
                {
                    cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                    hWnd = _hwnd,
                    uID = 1
                };

                for (var attempt = 0; attempt < 6; attempt++)
                {
                    var hr = Shell_NotifyIconGetRect(ref id, out var rect);
                    if (hr == 0)
                    {
                        Status = $"added rect=({rect.Left},{rect.Top})-({rect.Right},{rect.Bottom}){FilterSuffix}";
                        return;
                    }

                    if (attempt < 5)
                        Thread.Sleep(250);
                }

                Status = "added but GetRect failed (多半在\"隐藏的图标\"里)" + FilterSuffix;
            }
            catch (Exception ex)
            {
                Status = "Verify failed: " + ex.GetType().Name;
            }
        }

        private NOTIFYICONDATAW NewData()
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = CallbackMessage,
                hIcon = _hIcon,
                szTip = "OTD Slim"
            };
            return data;
        }

        private void AddIfNeeded(NOTIFYICONDATAW data)
        {
            Added = Shell_NotifyIconW(NIM_ADD, ref data);
        }

        private IntPtr LoadIconFromFile()
        {
            try
            {
                if (!string.IsNullOrEmpty(_iconPath) && System.IO.File.Exists(_iconPath))
                {
                    // .ico 是 Windows 原生格式，LoadImage 解得动（Avalonia/Skia 解不动，这里没有那个坑）
                    var icon = LoadImageW(IntPtr.Zero, _iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                    if (icon != IntPtr.Zero)
                        return icon;
                }
            }
            catch
            {
                // 落到系统默认图标
            }

            return LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
        }

        private void ShowMenu()
        {
            var menu = CreatePopupMenu();
            try
            {
                AppendMenuW(menu, MF_STRING, MenuOpen, "打开面板");
                AppendMenuW(menu, MF_STRING, MenuRestart, "重启驱动");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
                AppendMenuW(menu, MF_STRING, MenuQuit, "退出");

                GetCursorPos(out var pt);

                // 不先抢前台，菜单点空白处收不回去（经典坑）
                SetForegroundWindow(_hwnd);
                var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
                PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero); // WM_NULL，菜单关闭的收尾

                if (cmd == MenuOpen)
                {
                    MainWindow.NoteTray("tray menu: 选中「打开面板」");
                    Open?.Invoke();
                }
                else if (cmd == MenuRestart)
                {
                    MainWindow.NoteTray("tray menu: 选中「重启驱动」");
                    Restart?.Invoke();
                }
                else if (cmd == MenuQuit)
                {
                    MainWindow.NoteTray("tray menu: 选中「退出」");
                    Quit?.Invoke();
                }
                else
                {
                    MainWindow.NoteTray("tray menu: 关闭/未选中（cmd=" + cmd + "）");
                }
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == _taskbarCreatedMessage && _taskbarCreatedMessage != 0)
            {
                // 资源管理器重启过：托盘项全没了，重新挂一次
                Added = false;
                var data = NewData();
                AddIfNeeded(data);
                Status = Added ? "readded after taskbar restart" : "readd failed err=" + Marshal.GetLastWin32Error();
                return IntPtr.Zero;
            }

            if (msg == (uint)CallbackMessage)
            {
                switch ((int)lParam)
                {
                    case WM_LBUTTONUP:
                        MainWindow.NoteTray("tray click: 左键单击");
                        Open?.Invoke();
                        return IntPtr.Zero;
                    case WM_LBUTTONDBLCLK:
                        MainWindow.NoteTray("tray click: 左键双击");
                        Open?.Invoke();
                        return IntPtr.Zero;
                    case WM_RBUTTONUP:
                        MainWindow.NoteTray("tray click: 右键");
                        ShowMenu();
                        return IntPtr.Zero;
                }

                return IntPtr.Zero;
            }

            if (msg == WM_COMMAND)
            {
                // TrackPopupMenu 用了 TPM_RETURNCMD，正常点选是直接返回 id 的，
                // 不会走这里；留着这条是为了兼容"别的程序/脚本发 WM_COMMAND"，
                // 也方便自动化测试直接触发菜单项。
                switch ((int)(wParam.ToInt64()) & 0xFFFF)
                {
                    case (int)MenuOpen:
                        Open?.Invoke();
                        return IntPtr.Zero;
                    case (int)MenuRestart:
                        Restart?.Invoke();
                        return IntPtr.Zero;
                    case (int)MenuQuit:
                        Quit?.Invoke();
                        return IntPtr.Zero;
                }

                return IntPtr.Zero;
            }

            if (msg == WM_CLOSE)
            {
                DestroyWindow(hWnd);
                return IntPtr.Zero;
            }

            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    var data = NewData();
                    Shell_NotifyIconW(NIM_DELETE, ref data);
                    PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // 退出路径上不纠结
            }

            try
            {
                if (_hIcon != IntPtr.Zero)
                    DestroyIcon(_hIcon);
            }
            catch
            {
            }

            _hIcon = IntPtr.Zero;
            _hwnd = IntPtr.Zero;
        }

        // ---- Win32 ----

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSW
        {
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;

            public uint dwState;
            public uint dwStateMask;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;

            public uint uVersion;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;

            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NOTIFYICONIDENTIFIER
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public Guid guidItem;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hWnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? name);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassW(ref WNDCLASSW wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int code);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref MSG msg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string name);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);

        [DllImport("shell32.dll")]
        private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int cx, int cy, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AppendMenuW(IntPtr menu, uint flags, uint id, string? text);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved,
            IntPtr hWnd, IntPtr rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr filter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT point);
    }
}
