using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 把原来那套 AutoHotKey 脚本的功能搬进程序本体：
    /// 两个低级钩子（键盘 / 鼠标）跑在一条独立消息循环线程上，
    /// 功能开关全部读 Tweaks，界面上勾掉就立刻生效。
    ///
    /// 关键约束：低级钩子的回调必须**极快**返回。Windows 对超过
    /// LowLevelHooksTimeout 的回调会直接把钩子卸掉（表现就是"刚启动能用、几秒后全失效"）。
    /// 所以回调里只做判断和吞事件，所有 SendInput / 剪贴板 / 注册表类的动作都从这里
    /// 丢到队列，由后台线程执行。
    /// </summary>
    public static class HotkeyEngine
    {
        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int WmReinstall = 0x8001;

        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int WmMouseMove = 0x0200;
        private const int WmLeftButtonDown = 0x0201;
        private const int WmRightButtonDown = 0x0204;
        private const int WmRightButtonUp = 0x0205;
        private const int WmMouseWheel = 0x020A;
        private const int WmMouseHWheel = 0x020E;

        /// <summary>我们自己 SendInput 出去的事件带这个标记，钩子里见到就放行。</summary>
        private static readonly IntPtr OtdMarker = (IntPtr)0x4F54444C;

        private const uint LlkhfInjected = 0x10;
        private const uint LlmhfInjected = 0x01;

        private const int VkSpace = 0x20;
        private const int VkReturn = 0x0D;
        private const int VkCapital = 0x14;
        private const int VkLWin = 0x5B;
        private const int VkLShift = 0xA0;
        private const int VkMenu = 0x12;
        private const int VkRButton = 0x02;
        private const int VkVolumeUp = 0xAF;
        private const int VkVolumeDown = 0xAE;

        private const uint KeyEventKeyUp = 0x0002;
        private const uint MouseEventWheel = 0x0800;
        private const uint MouseEventHWheel = 0x1000;

        private static Tweaks _cfg = new();
        private static Thread? _thread;

        private static HookProc? _keyboardProc;
        private static HookProc? _mouseProc;
        private static IntPtr _keyboardHook;
        private static IntPtr _mouseHook;

        // 回调动作队列：钩子只往这里丢，真正的 SendInput 在后台线程跑
        private static readonly BlockingCollection<Action> Actions = new(new ConcurrentQueue<Action>());

        // Win 键长按
        private static long _winDownAt;
        private static volatile bool _winForwarded;
        private static System.Threading.Timer? _winTimer;

        // 双击 Shift：按住不放时系统会连发 keydown（没有中间的抬起），
        // 所以要靠"按住状态 + 上一次抬起时间"分辨真正的两下，不能按 keydown 间隔猜
        private static bool _shiftHeld;
        private static long _shiftReleasedAt;
        private static int _copyRunning;

        // Alt + 右键单方向拖动（volatile，鼠标移动时只读这个，不做任何系统调用）
        private static volatile bool _axisActive;
        private static bool _axisLocked;
        private static bool _axisAdjusting;

        // 任务栏矩形缓存，来源是后台 2 秒刷新，回调里只做数值比较
        private static volatile int _taskbarLeft;
        private static volatile int _taskbarTop;
        private static volatile int _taskbarRight;
        private static volatile int _taskbarBottom;
        private static volatile bool _taskbarKnown;
        private static readonly List<int[]> TaskbarRects = new();

        private static long _callbackCount;
        private static System.Threading.Timer? _taskbarTimer;
        private static System.Threading.Timer? _heartbeat;
        private static System.Threading.Timer? _watchdog;
        private static uint _threadId;
        private static long _lastEventAt;

        // 各功能实际触发的次数，界面上直接显示，能一眼看出是哪一环没走到
        private static readonly bool DebugWheel =
            Environment.GetEnvironmentVariable("OTD_WHEEL_DEBUG") == "1";

        private static long _wheelProbe;
        private static long _wheelProbeSend;
        private static long _wheelInverted;
        private static long _wheelVolume;
        private static long _capsIme;
        private static long _winHeld;
        private static long _shiftCopied;
        private static long _axisLockedCount;
        private static float _lockScreenY;
        private static int _lockedAxis;
        private static long _everythingGuard;

        public static long WheelInverted => Interlocked.Read(ref _wheelInverted);
        public static long WheelVolume => Interlocked.Read(ref _wheelVolume);
        public static long CapsIme => Interlocked.Read(ref _capsIme);
        public static long WinHeld => Interlocked.Read(ref _winHeld);
        public static long ShiftCopied => Interlocked.Read(ref _shiftCopied);
        public static long AxisLocked => Interlocked.Read(ref _axisLockedCount);
        public static long EverythingGuarded => Interlocked.Read(ref _everythingGuard);

        /// <summary>除了自己以外还跑着几个本程序实例（旧实例的钩子会抢事件，必须提示）。</summary>
        public static string OtherInstances()
        {
            try
            {
                var others = 0;
                foreach (var process in System.Diagnostics.Process.GetProcessesByName("OpenTabletDriver.Slim"))
                {
                    // 进程列表里可能混进已经退出的句柄，必须排除，否则会虚报"还有 N 个实例"
                    if (process.Id == Environment.ProcessId || process.HasExited)
                        continue;

                    others++;
                }

                return others == 0 ? string.Empty : $"检测到还有 {others} 个旧的本程序实例在跑，它们的钩子会抢事件，先全部关掉。";
            }
            catch
            {
                return string.Empty;
            }
        }

        public static Tweaks Config => _cfg;

        /// <summary>键盘钩子是否挂上了（给界面显示状态用）。</summary>
        public static bool KeyboardHooked => _keyboardHook != IntPtr.Zero;

        /// <summary>鼠标钩子是否挂上了。</summary>
        public static bool MouseHooked => _mouseHook != IntPtr.Zero;

        /// <summary>累计收到的事件数。长时间不动说明钩子没在工作。</summary>
        public static long EventCount => Interlocked.Read(ref _callbackCount);

        /// <summary>最后一次收到事件的时间（Environment.TickCount64）。</summary>
        public static long LastEventAt => _lastEventAt;

        /// <summary>调试用：直接注入滚轮，验证 dwData 编码对不对。</summary>
        public static bool TestWheel(int delta, int count)
        {
            var ok = true;
            for (var i = 0; i < count; i++)
                ok &= SendWheel(delta, false);
            return ok;
        }

        /// <summary>
        /// 给触摸环用的滚轮注入：delta 为 120 的整数倍（正 = 向上/向前）。
        /// 开了平滑滚动就先喂给平滑管线（环转出来的滚动也是一段一段的，平滑后才是连续的）；
        /// 事件带 OtdMarker，自己的鼠标钩子会放行，不会被当成"用户滚轮"再翻译一次。
        /// </summary>
        public static bool Wheel(int delta, bool horizontal = false)
        {
            if (SmoothScroll.Feed(delta, horizontal, invert: false, guardModifiers: false))
                return true;

            return SendWheel(delta, horizontal);
        }

        /// <summary>
        /// 笔的坐标是先算出来再由我们自己注入的，所以锁方向要在这里夹一次，
        /// 不能指望鼠标钩子里再改（注入的事件改 lParam 无效）。
        /// </summary>
        /// <summary>锁轴是否正在生效（输出侧据此决定要不要做距离过滤）。</summary>
        public static bool AxisLockActive => _axisActive;

        public static (float X, float Y) ClampAxis(float x, float y)
        {
            if (!_axisActive || !_axisLocked || !_cfg.PsBrushAxis)
                return (x, y);

            switch (_lockedAxis)
            {
                case 1: // 只放横向：纵向钉死在按下点，PS 那边再怎么拖都不会出量
                    return (x, _lockScreenY);
                default:
                    return (x, y);
            }
        }

        /// <summary>
        /// Alt + 右键按下这一下就锁死成横向（不再等第一下移动去"猜方向"）。
        /// 以前是看谁先动得多就锁谁，起手稍微带一点上下就锁成纵向，
        /// 结果上下大角度全放过去，PS 里就会触发不透明度/硬度。
        /// </summary>
        public static void ArmAxisLock(int x, int y)
        {
            if (!_cfg.PsBrushAxis)
                return;

            var wasActive = _axisActive;
            if (!wasActive)
                Interlocked.Increment(ref _axisLockedCount);

            _lockScreenY = y;
            _axisLocked = true;
            _lockedAxis = 1;

            // volatile 写在最后：读到 true 时上面的坐标已经就位
            _axisActive = true;

            // Wintab 那条流也要一起钉住（PS 是从 Wintab 拿纵向位移的），
            // 并且锁轴期间把距离过滤整条放行
            OpenTabletDriver.Wintab.WintabPointer.BeginAxisFreeze();

            if (!wasActive)
                Post(() => Log($"锁轴 armed at {x},{y}"));
        }

        public static void EndAxisLock()
        {
            var wasActive = _axisActive;
            _axisActive = false;
            _axisLocked = false;
            _lockedAxis = 0;
            OpenTabletDriver.Wintab.WintabPointer.EndAxisFreeze();

            if (wasActive)
                Post(() => Log("锁轴 released"));
        }

        /// <summary>手动在钩子线程里重挂一次。</summary>
        public static void ReinstallNow()
        {
            if (_threadId != 0)
                PostThreadMessage(_threadId, WmReinstall, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>按配置整体刷新一次（界面改开关后调用）。</summary>
        public static void Apply(Tweaks cfg)
        {
            _cfg = cfg;
            TimerResolution.Set(cfg.TimerResolution);
            OpenTabletDriver.Wintab.WintabPointer.MinStepPixels = (float)cfg.MinOutputStep; // 输出只跟距离走

            // 平滑滚动刚被关掉时，还在往外补发的尾巴要立刻停下
            if (!cfg.SmoothScroll)
                SmoothScroll.Stop();
        }

        public static void Start()
        {
            if (_thread != null)
                return;

            _cfg = Tweaks.Load();
            TimerResolution.Set(_cfg.TimerResolution);
            OpenTabletDriver.Wintab.WintabPointer.MinStepPixels = (float)_cfg.MinOutputStep;

            // 后台执行队列
            var worker = new Thread(() =>
            {
                foreach (var action in Actions.GetConsumingEnumerable())
                {
                    try
                    {
                        action();
                    }
                    catch
                    {
                        // 单个动作失败不影响其它
                    }
                }
            })
            {
                IsBackground = true,
                Name = "OTD Hotkey Actions"
            };
            worker.Start();

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "OTD Hotkey Hooks"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            // 任务栏位置会变（换分辨率、加显示器），定时刷缓存，不在钩子里现算
            _taskbarTimer = new System.Threading.Timer(_ => RefreshTaskbarRects(), null, 0, 2000);
            _heartbeat = new System.Threading.Timer(_ =>
                Log($"events={Interlocked.Read(ref _callbackCount)} hooks={_keyboardHook}/{_mouseHook}"), null, 60000, 60000);
        }

        private static void Loop()
        {
            _keyboardProc = KeyboardCallback;
            _mouseProc = MouseCallback;

            var module = GetModuleHandle(null);
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);

            Log($"hooks keyboard={_keyboardHook} mouse={_mouseHook} admin={IsElevated()} error={Marshal.GetLastWin32Error()}");

            _threadId = (uint)GetCurrentThreadId();

            // 系统偶尔会在超时后悄悄把低级钩子卸掉（表现就是"刚启动能用、过一会全失效"）。
            // 但定时无脑重挂会在滚动/绘图时卡一下，所以改成判断：系统刚有输入、我们却一个事件没收到，才重挂。
            _watchdog = new System.Threading.Timer(_ => CheckAlive(), null, 10000, 10000);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WmReinstall)
                {
                    Reinstall();
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        private static void Reinstall()
        {
            try
            {
                if (_keyboardHook != IntPtr.Zero)
                    UnhookWindowsHookEx(_keyboardHook);
                if (_mouseHook != IntPtr.Zero)
                    UnhookWindowsHookEx(_mouseHook);
            }
            catch
            {
                // 取消失败不影响重装
            }

            var module = GetModuleHandle(null);
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc!, module, 0);
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc!, module, 0);

            Log($"rehook keyboard={_keyboardHook} mouse={_mouseHook} events={Interlocked.Read(ref _callbackCount)}");
        }

        private static long _aliveCount;
        private static int _aliveDeadTicks;

        /// <summary>每 10 秒检查一次钩子还活着没。</summary>
        private static void CheckAlive()
        {
            try
            {
                if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
                {
                    PostThreadMessage(_threadId, WmReinstall, IntPtr.Zero, IntPtr.Zero);
                    return;
                }

                var info = new LastInputInfo();
                if (!GetLastInputInfo(ref info))
                    return;

                var idle = unchecked((uint)Environment.TickCount - info.Time);
                var count = Interlocked.Read(ref _callbackCount);

                if (idle < 10000)
                {
                    _aliveDeadTicks = count == _aliveCount ? _aliveDeadTicks + 1 : 0;
                    if (_aliveDeadTicks >= 2)
                    {
                        _aliveDeadTicks = 0;
                        Log("watchdog: 有输入但没收到事件，重挂钩子");
                        PostThreadMessage(_threadId, WmReinstall, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                else
                {
                    _aliveDeadTicks = 0;
                }

                _aliveCount = count;
            }
            catch
            {
                // 检查失败就当正常
            }
        }

        private static void Post(Action action)
        {
            try
            {
                Actions.Add(action);
            }
            catch
            {
                // 队列满了就丢掉，绝不能在钩子里等
            }
        }

        #region 键盘

        private static IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code < 0)
                return CallNextHookEx(_keyboardHook, code, wParam, lParam);

            _callbackCount++;
            _lastEventAt = Environment.TickCount64;

            var message = (int)wParam;
            var down = message is WmKeyDown or WmSysKeyDown;
            var up = message is WmKeyUp or WmSysKeyUp;

            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var vk = (int)data.VkCode;

            // 自己发出去的事件不要再过一遍
            var injected = (data.Flags & LlkhfInjected) != 0;

            if (injected)
            {
                // 长按 Win 时我们自己补发的那一对要放行
                if (vk == VkLWin && _winForwarded)
                    return CallNextHookEx(_keyboardHook, code, wParam, lParam);

                return CallNextHookEx(_keyboardHook, code, wParam, lParam);
            }

            if (vk == VkCapital && _cfg.CapsLockIme)
            {
                // 换成切换输入法，别再切大小写
                if (down)
                {
                    Interlocked.Increment(ref _capsIme);
                    Post(() => SendKeyChord(new[] { 0x11 }, VkSpace));
                }

                return (IntPtr)1;
            }

            if (vk == VkLWin && _cfg.WinKeyHold)
                return HandleWinKey(down, up);

            if (vk == VkLShift && _cfg.DoubleShiftCopyName)
            {
                if (down)
                {
                    // 按住不放会被系统连发 keydown，这个"连打"不是一次新的按
                    if (_shiftHeld)
                        return CallNextHookEx(_keyboardHook, code, wParam, lParam);

                    _shiftHeld = true;
                    HandleShiftTap();
                }
                else if (up)
                {
                    _shiftHeld = false;
                    _shiftReleasedAt = Environment.TickCount64;
                }

                return CallNextHookEx(_keyboardHook, code, wParam, lParam);
            }

            if (vk == VkSpace && down && _cfg.EverythingGuard && IsForegroundClass("EVERYTHING"))
                Post(GuardClipboardBriefly);

            if (vk == VkReturn && down && _cfg.EverythingGuard && IsForegroundClass("EVERYTHING"))
                Post(GuardClipboardBriefly);

            return CallNextHookEx(_keyboardHook, code, wParam, lParam);
        }

        private static IntPtr HandleWinKey(bool down, bool up)
        {
            if (down)
            {
                _winDownAt = Environment.TickCount64;
                _winForwarded = false;

                _winTimer?.Dispose();
                _winTimer = new System.Threading.Timer(_ =>
                {
                    if (_winForwarded || !IsKeyDown(VkLWin))
                        return;

                    _winForwarded = true;
                    Interlocked.Increment(ref _winHeld);
                    Post(() => SendKey(VkLWin, false));
                }, null, 1500, Timeout.Infinite);

                return (IntPtr)1;
            }

            if (up)
            {
                _winTimer?.Dispose();
                _winTimer = null;

                if (_winForwarded)
                {
                    _winForwarded = false;
                    Post(() => SendKey(VkLWin, true));
                }
            }

            return (IntPtr)1;
        }

        /// <summary>
        /// 双击 Shift：必须是"抬起 → 400ms 内再按下"。
        /// 之前按两次 keydown 的间隔判断，按住不放时自动重复的 keydown 全被算成双击，
        /// 于是 Ctrl+C 被连发出去，看起来就像在目标程序里"连打"。
        /// </summary>
        private static void HandleShiftTap()
        {
            var now = Environment.TickCount64;
            var sinceRelease = _shiftReleasedAt == 0 ? long.MaxValue : now - _shiftReleasedAt;
            var doubled = sinceRelease is > 0 and < 400;

            // 这一次按下已经用掉上一个抬起点：三连击不会连开三次
            _shiftReleasedAt = 0;

            if (!doubled)
                return;

            // 上一次复制还没跑完就不再叠加，免得一波接一波往目标程序灌 Ctrl+C
            if (Interlocked.CompareExchange(ref _copyRunning, 1, 0) != 0)
                return;

            Interlocked.Increment(ref _shiftCopied);
            OpenTabletDriver.Plugin.Log.Write(nameof(HotkeyEngine),
                $"双击 Shift（松开后 {sinceRelease}ms 再按）→ 复制文件名", OpenTabletDriver.Plugin.LogLevel.Debug);
            Post(() => _ = Task.Run(CopyFileNamesAsync));
        }

        #endregion

        #region 鼠标

        private static IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code < 0)
                return CallNextHookEx(_mouseHook, code, wParam, lParam);

            _callbackCount++;
            _lastEventAt = Environment.TickCount64;

            var message = (int)wParam;

            // 移动事件是最高频的，绝大多数时候什么也不做，连结构体都不解析
            if (message == WmMouseMove)
            {
                if (!_axisActive)
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);

                var move = Marshal.PtrToStructure<MsLlHookStruct>(lParam);

                // 笔的移动是程序自己 SendInput 出来的，带注入标记，锁方向时照样要处理；
                // 平时（没按 Alt + 右键）这类事件直接放过，别在钩子里白干活。
                if ((move.Flags & LlmhfInjected) != 0 && _axisAdjusting)
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);

                FollowAxis(move.X, move.Y);
                return CallNextHookEx(_mouseHook, code, wParam, lParam);
            }

            var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
            var injected = (data.Flags & LlmhfInjected) != 0;

            // 滚轮：任务栏调音量，其它地方按开关反向
            if (message is WmMouseWheel or WmMouseHWheel)
            {
                // 自己注入的滚轮，直接放行，否则会自己套自己。
                // 注意系统会把连续的小滚轮合成一条消息，合成后注入标记/注入标志都可能丢，
                // 所以再加一道"刚由平滑线程发出过小增量"的判断兜底。
                var delta = (short)((data.MouseData >> 16) & 0xFFFF);
                if (data.ExtraInfo == OtdMarker
                    || (injected && !DebugWheel)
                    || (injected && SmoothScroll.IsRecentOutput(delta)))
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);

                if (delta == 0)
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);

                var horizontal = message == WmMouseHWheel;
                var onTaskbar = _cfg.TaskbarVolume && !horizontal && IsTaskbarWindow(data.X, data.Y);
                var x = data.X;
                var y = data.Y;
                var taskbarFlag = onTaskbar;

                if (Interlocked.Increment(ref _wheelProbe) <= 10 || _wheelProbe % 25 == 0)
                    Post(() => Log("wheel d=" + delta + " at " + x + "," + y + " taskbar=" + taskbarFlag + " invert=" + _cfg.InvertScroll));

                if (onTaskbar)
                {
                    // 同步注入，注入成功才吞掉原始滚轮；失败就放行，绝不让滚动彻底失效
                    var volumeKey = delta > 0 ? VkVolumeUp : VkVolumeDown;
                    Interlocked.Increment(ref _wheelVolume);
                    Post(() => Log("volume d=" + delta + " at " + x + "," + y));
                    Post(() =>
                    {
                        var ok = SendKeyPair(volumeKey);
                        Log("volume d=" + delta + " send=" + ok);
                    });
                    return (IntPtr)1;
                }

                // 平滑滚动优先：吞掉原始整格滚轮，交给后台线程按弹簧曲线拆成小增量补发
                if (_cfg.SmoothScroll && SmoothScroll.Feed(delta, horizontal, _cfg.InvertScroll, guardModifiers: true))
                    return (IntPtr)1;

                if (_cfg.InvertScroll)
                {
                    Interlocked.Increment(ref _wheelInverted);
                    Post(() =>
                    {
                        var sent = SendWheel(-delta, horizontal);
                        if (Interlocked.Increment(ref _wheelProbeSend) <= 10 || _wheelProbeSend % 25 == 0)
                            Log("invert " + delta + " -> " + (-delta) + " send=" + sent);
                    });
                    return (IntPtr)1;
                }

                return CallNextHookEx(_mouseHook, code, wParam, lParam);
            }

            if (message == WmLeftButtonDown && _cfg.EverythingGuard && IsForegroundClass("EVERYTHING"))
                Post(GuardClipboardBriefly);

            // 右键按下这一下才查 Alt：按住 Alt 就是"调笔刷尺寸"那套手势，立刻锁死横向
            if (message == WmRightButtonDown)
            {
                if (_cfg.PsBrushAxis && IsKeyDown(VkMenu))
                    ArmAxisLock(data.X, data.Y);
            }
            else if (message == WmRightButtonUp)
            {
                EndAxisLock();
            }

            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        /// <summary>
        /// Alt + 右键按住期间每帧只判断"还在不在这个模式"。纵向的屏蔽由 ClampAxis
        /// 在指针坐标上完成 —— 程序自己是先算坐标再 SendInput，注入出来的坐标再改 lParam 没用。
        /// </summary>
        private static void FollowAxis(int x, int y)
        {
            if (!_axisActive)
                return;

            // Alt 中途松开就退出这个手势；右键抬起由钩子里的 RUp 收尾，
            // 不再用 GetAsyncKeyState(VK_RBUTTON) 判断 —— 笔侧键注入的按下不一定都落到这个键位上。
            if (!_cfg.PsBrushAxis || !IsKeyDown(VkMenu))
            {
                EndAxisLock();
                return;
            }

            // 不做 SetCursorPos 纠偏：ClampAxis 已经把 Y 钉死在按下点，
            // 再往队列里塞 SetCursorPos 只会把注入事件洪水一样刷回来。
        }

        /// <summary>Everything 里空格/回车/单击会把文件名塞剪贴板，这里把它撤回去。</summary>
        private static void GuardClipboardBriefly()
        {
            Interlocked.Increment(ref _everythingGuard);
            var before = ClipHelper.GetText();
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 12; i++)
                {
                    await Task.Delay(100);
                    var now = ClipHelper.GetText();
                    if (!string.IsNullOrEmpty(now) && now != before)
                    {
                        ClipHelper.SetText(before ?? string.Empty);
                        return;
                    }
                }
            });
        }

        private static async Task CopyFileNamesAsync()
        {
            try
            {
                var before = ClipHelper.GetText();
                SendKeyChord(new[] { 0x11 }, 0x43); // Ctrl+C

                string? result = null;
                for (var i = 0; i < 8; i++)
                {
                    await Task.Delay(120);

                    var files = ClipHelper.GetFileList();
                    if (files.Count > 0)
                    {
                        result = string.Join(Environment.NewLine,
                            files.Select(f => Path.GetFileName(f)));
                        break;
                    }

                    var text = ClipHelper.GetText();
                    if (!string.IsNullOrEmpty(text) && text != before)
                    {
                        var lines = text
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .Select(l => l.Trim().Trim('"'))
                            .Where(l => l.Length > 0)
                            .ToList();

                        if (lines.Count > 0 && lines.Any(l => l.Contains('\\') || l.Contains(':')))
                        {
                            result = string.Join(Environment.NewLine,
                                lines.Select(l => Path.GetFileName(l)));
                        }
                        break;
                    }
                }

                if (!string.IsNullOrEmpty(result))
                    ClipHelper.SetText(result);
            }
            catch
            {
                // 复制失败就算了，不要弹窗打扰
            }
            finally
            {
                Volatile.Write(ref _copyRunning, 0);
            }
        }

        #endregion

        #region 环境判断

        /// <summary>
        /// 鼠标下的窗口是不是任务栏：从该窗口一直往上找父窗口，撞到 Shell_TrayWnd /
        /// Shell_SecondaryTrayWnd 就算。Win10 和 Win11 的任务栏结构不同，但这两层都在。
        /// </summary>
        private static bool IsTaskbarWindow(int screenX, int screenY)
        {
            var point = new WinPoint { X = screenX, Y = screenY };
            var hwnd = WindowFromPoint(point);
            for (var level = 0; level < 16 && hwnd != IntPtr.Zero; level++)
            {
                var name = ClassNameOf(hwnd);
                if (name is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                    return true;

                hwnd = GetAncestor(hwnd, 1); // GA_PARENT
            }

            return IsTaskbarPoint(screenX, screenY);
        }

        private static string ClassNameOf(IntPtr hwnd)
        {
            try
            {
                var buffer = new System.Text.StringBuilder(128);
                return GetClassName(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsTaskbarPoint(int x, int y)
        {
            if (!_taskbarKnown)
                return false;

            if (x >= _taskbarLeft && x < _taskbarRight && y >= _taskbarTop && y < _taskbarBottom)
                return true;

            lock (TaskbarRects)
            {
                foreach (var rect in TaskbarRects)
                {
                    if (x >= rect[0] && x < rect[2] && y >= rect[1] && y < rect[3])
                        return true;
                }
            }

            return false;
        }

        private static void RefreshTaskbarRects()
        {
            try
            {
                var rects = new List<int[]>();
                var main = FindWindow("Shell_TrayWnd", null);
                if (main != IntPtr.Zero && TryGetRect(main, out var primary))
                    rects.Add(primary);

                var secondary = FindWindow("Shell_SecondaryTrayWnd", null);
                while (secondary != IntPtr.Zero)
                {
                    if (TryGetRect(secondary, out var rect))
                        rects.Add(rect);
                    secondary = FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null);
                }

                if (rects.Count == 0)
                {
                    _taskbarKnown = false;
                    return;
                }

                lock (TaskbarRects)
                {
                    TaskbarRects.Clear();
                    TaskbarRects.AddRange(rects);
                }

                _taskbarLeft = rects[0][0];
                _taskbarTop = rects[0][1];
                _taskbarRight = rects[0][2];
                _taskbarBottom = rects[0][3];
                _taskbarKnown = true;
            }
            catch
            {
                _taskbarKnown = false;
            }
        }

        private static bool TryGetRect(IntPtr handle, out int[] rect)
        {
            rect = new int[4];
            if (!GetWindowRect(handle, out var native))
                return false;

            rect[0] = native.Left;
            rect[1] = native.Top;
            rect[2] = native.Right;
            rect[3] = native.Bottom;
            return native.Right > native.Left && native.Bottom > native.Top;
        }

        private static bool IsForegroundClass(string className)
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero)
                return false;

            var name = ClassName(handle);
            return name.Contains(className, StringComparison.OrdinalIgnoreCase);
        }

        private static string ClassName(IntPtr handle)
        {
            var buffer = new StringBuilder(64);
            GetClassName(handle, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private static bool IsElevated()
        {
            try
            {
                return new System.Security.Principal.WindowsPrincipal(
                        System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
        /// <summary>钩子没挂上时静默失效最难受，所以留一行日志。</summary>
        private static void Log(string text)
        {
            try
            {
                var root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                Directory.CreateDirectory(root);
                File.AppendAllText(Path.Combine(root, "hotkeys.log"),
                    $"{DateTime.Now:HH:mm:ss} [{Environment.ProcessId}] {text}{Environment.NewLine}");
            }
            catch
            {
                // 日志写不了不影响功能
            }
        }

        #endregion

        #region 发键 / 发滚轮

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion Data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyInput Key;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        private static bool SendKey(int vk, bool up)
        {
            var inputs = new[]
            {
                new Input
                {
                    Type = 1,
                    Data = new InputUnion
                    {
                        Key = new KeyInput { VirtualKey = (ushort)vk, Flags = up ? KeyEventKeyUp : 0, ExtraInfo = OtdMarker }
                    }
                }
            };
            return SendInput(1, inputs, Marshal.SizeOf<Input>()) > 0;
        }

        private static void SendKeyChord(int[] modifiers, int key)
        {
            var list = new List<Input>();
            foreach (var modifier in modifiers)
                list.Add(KeyInputOf((ushort)modifier, false));
            list.Add(KeyInputOf((ushort)key, false));
            list.Add(KeyInputOf((ushort)key, true));
            for (var i = modifiers.Length - 1; i >= 0; i--)
                list.Add(KeyInputOf((ushort)modifiers[i], true));

            SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<Input>());
        }

        private static Input KeyInputOf(ushort vk, bool up) => new()
        {
            Type = 1,
            Data = new InputUnion { Key = new KeyInput { VirtualKey = vk, Flags = up ? KeyEventKeyUp : 0 } }
        };

        /// <summary>
        /// 直接把 WM_MOUSEWHEEL 投给鼠标下的窗口。走消息而不是注入，
        /// 别的全局钩子（比如残留的旧实例）就拦不到我们补发的这一下。
        /// </summary>
        private static bool PostWheel(int screenX, int screenY, int delta, bool horizontal)
        {
            var point = new WinPoint { X = screenX, Y = screenY };
            var hwnd = WindowFromPoint(point);
            if (hwnd == IntPtr.Zero)
                return false;

            var root = GetAncestor(hwnd, 2);
            var target = root != IntPtr.Zero ? root : hwnd;

            var wp = (IntPtr)((delta << 16) | 0);
            var lp = (IntPtr)((screenY << 16) | (screenX & 0xFFFF));
            var message = horizontal ? WmMouseHWheel : WmMouseWheel;
            return PostMessage(target, message, wp, lp);
        }

        internal static bool SendWheel(int delta, bool horizontal)
        {
            var inputs = new[]
            {
                new Input
                {
                    Type = 0,
                    Data = new InputUnion
                    {
                        Mouse = new MouseInput
                        {
                            MouseData = unchecked((uint)delta),
                            Flags = horizontal ? MouseEventHWheel : MouseEventWheel,
                            ExtraInfo = OtdMarker
                        }
                    }
                }
            };
            return SendInput(1, inputs, Marshal.SizeOf<Input>()) > 0;
        }

        /// <summary>按一下再松开，返回是否注入成功（失败就别吞原始事件）。</summary>
        private static bool SendKeyPair(int vk) =>
            SendKey(vk, false) && SendKey(vk, true);

        #endregion

        #region Win32

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint VkCode;
            public uint ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsLlHookStruct
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;
            public uint Time;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LastInputInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(WinPoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public int X;
            public int Y;
            public uint Private;
        }

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint threadId, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg msg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Msg msg);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string? name);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] inputs, int size);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int count);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? className, string? windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

        #endregion
    }

    /// <summary>低延迟模式：把系统计时器分辨率提到 0.5ms。</summary>
    internal static class TimerResolution
    {
        [DllImport("ntdll.dll")]
        private static extern int NtSetTimerResolution(int desired, bool set, out int actual);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryTimerResolution(out int min, out int max, out int current);

        private static bool _active;

        public static void Set(bool enable)
        {
            if (enable == _active)
                return;

            try
            {
                if (enable)
                {
                    var rc = NtSetTimerResolution(5000, true, out var actual);
                    NtQueryTimerResolution(out _, out var max, out var current);

                    // 记一行实际拿到多少：如果系统因为 EcoQoS 忽略了这个请求，
                    // 这里会看到 current 还是 15.6ms —— 那就是"笔卡而鼠标不卡"的根。
                    OpenTabletDriver.Plugin.Log.Write("Timer",
                        $"定时器精度 request=0.5ms rc={rc} actual={actual / 10000.0:F2}ms " +
                        $"current={current / 10000.0:F2}ms max={max / 10000.0:F2}ms",
                        OpenTabletDriver.Plugin.LogLevel.Debug);
                }
                else
                {
                    NtSetTimerResolution(0, false, out _);
                }

                _active = enable;
            }
            catch
            {
                // 有些系统不让改，静默忽略
            }
        }

        public static bool Active => _active;
    }

    /// <summary>读写系统剪贴板（文本 / 文件列表）。</summary>
    internal static class ClipHelper
    {
        private const uint CfUnicodeText = 13;
        private const uint CfHDrop = 15;
        private const uint GmemMoveable = 0x0002;

        /// <summary>剪贴板是全局独占资源，多个线程同时开会把对方的句柄搞失效。</summary>
        private static readonly object _clipSync = new object();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardData(uint format);

        [DllImport("user32.dll")]
        private static extern IntPtr SetClipboardData(uint format, IntPtr data);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll")]
        private static extern UIntPtr GlobalSize(IntPtr memory);

        public static string? GetText()
        {
            lock (_clipSync)
            {
                if (!OpenClipboard(IntPtr.Zero))
                    return null;

                try
                {
                    if (!IsClipboardFormatAvailable(CfUnicodeText))
                        return null;

                    var handle = GetClipboardData(CfUnicodeText);
                    if (handle == IntPtr.Zero)
                        return null;

                    var size = GlobalSize(handle);
                    if (size == UIntPtr.Zero || (ulong)size > 8UL * 1024 * 1024)
                        return null;

                    var pointer = GlobalLock(handle);
                    if (pointer == IntPtr.Zero)
                        return null;

                    try
                    {
                        return ReadWideString(pointer, (int)(ulong)size);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }
                catch
                {
                    return null;
                }
                finally
                {
                    CloseClipboard();
                }
            }
        }

        /// <summary>
        /// 只读锁定块里"能证明范围"的那部分：
        /// 以前直接用 PtrToStringUni / DragQueryFile，剪贴板里的块一旦不是规范 HDROP
        /// （Photoshop 之类放来的延迟渲染句柄），就会在 shell32 里访问冲突 -> 整个进程 0xC0000005 退出。
        /// 这里改成自己按字节边界走，越界就停，绝不把指针交给系统去猜。
        /// </summary>
        private static string ReadWideString(IntPtr start, int maxBytes)
        {
            var maxChars = maxBytes / 2;
            var builder = new StringBuilder(maxChars > 4096 ? 4096 : maxChars);
            for (var i = 0; i < maxChars; i++)
            {
                var ch = (char)Marshal.ReadInt16(start, i * 2);
                if (ch == '\0')
                    break;
                builder.Append(ch);
            }

            return builder.ToString();
        }

        private static string ReadAnsiString(IntPtr start, int maxBytes)
        {
            var builder = new StringBuilder(maxBytes > 4096 ? 4096 : maxBytes);
            for (var i = 0; i < maxBytes; i++)
            {
                var ch = Marshal.ReadByte(start, i);
                if (ch == 0)
                    break;
                builder.Append((char)ch);
            }

            return builder.ToString();
        }

        public static List<string> GetFileList()
        {
            var result = new List<string>();
            lock (_clipSync)
            {
                if (!OpenClipboard(IntPtr.Zero))
                    return result;

                try
                {
                    if (!IsClipboardFormatAvailable(CfHDrop))
                        return result;

                    var handle = GetClipboardData(CfHDrop);
                    if (handle == IntPtr.Zero)
                        return result;

                    var size = (ulong)GlobalSize(handle);
                    if (size < 20 || size > 64UL * 1024 * 1024)
                        return result;

                    var pointer = GlobalLock(handle);
                    if (pointer == IntPtr.Zero)
                        return result;

                    try
                    {
                        // DROPFILES 头：pFiles(0) pt(4..12) fNC(12) fWide(16)
                        var offset = (uint)Marshal.ReadInt32(pointer, 0);
                        var wide = Marshal.ReadInt32(pointer, 16) != 0;
                        if (offset < 20 || offset >= size)
                            return result;

                        var pos = (int)offset;
                        var limit = (int)size;
                        while (pos < limit)
                        {
                            var text = wide
                                ? ReadWideString(IntPtr.Add(pointer, pos), limit - pos)
                                : ReadAnsiString(IntPtr.Add(pointer, pos), limit - pos);

                            if (text.Length == 0)
                                break;

                            result.Add(text);
                            pos += wide ? (text.Length + 1) * 2 : text.Length + 1;
                        }
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }
                catch
                {
                    // 读不出来就当没有，绝不把异常扩到进程级
                }
                finally
                {
                    CloseClipboard();
                }
            }

            return result;
        }

        public static bool SetText(string text)
        {
            lock (_clipSync)
            {
                if (!OpenClipboard(IntPtr.Zero))
                    return false;

                try
                {
                    EmptyClipboard();

                    var bytes = (text.Length + 1) * 2;
                    var memory = GlobalAlloc(GmemMoveable, (UIntPtr)(uint)bytes);
                    if (memory == IntPtr.Zero)
                        return false;

                    var pointer = GlobalLock(memory);
                    if (pointer == IntPtr.Zero)
                        return false;

                    Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
                    Marshal.WriteInt16(pointer, text.Length * 2, 0);
                    GlobalUnlock(memory);

                    return SetClipboardData(CfUnicodeText, memory) != IntPtr.Zero;
                }
                finally
                {
                    CloseClipboard();
                }
            }
        }
    }
}
