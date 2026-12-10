using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 平滑滚动 —— 把 SnapClick（macOS 版）那套弹簧曲线搬到 Windows 上。
    ///
    /// 做法：钩子里把原始滚轮整格（120）吞掉，只把位移喂给运动状态；
    /// 另开一条线程按 144Hz 把位移拆成「不足一格」的小增量补发出去。
    /// 应用自己会累加这些零头（实测 WinForms 列表、RichEdit 这类老控件
    /// 把 24 次 -5 和一次 -120 滚出来的距离完全一样），所以总距离不变。
    ///
    /// 曲线与 macOS 版逐项对齐：临界阻尼弹簧、频率滤波、快速滚动加速、
    /// 反向时保留速度。参数换算：一格 = 120 单位，静止阈值
    /// 0.025 像素 / 0.05 像素每秒 按「一格 22 像素」折成 0.15 单位 / 0.3 单位每秒。
    /// </summary>
    internal static class SmoothScroll
    {
        private const double UnitsPerNotch = 120.0;
        private const double FrameInterval = 1.0 / 144.0;

        private const double SettlePosition = 0.15;
        private const double SettleVelocity = 0.3;

        /// <summary>
        /// 落地判据（单位 / 单位每秒）：剩下的位移不到 1 单位、速度也快没了就直接收尾。
        /// 1 单位是滚轮能表达的最小刻度，再等下去只是把最后一步拖成"过一会儿又踢一下"。
        /// </summary>
        private const double LandingPosition = 1.0;
        private const double LandingVelocity = 48.0;

        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;

        private static readonly object Gate = new();
        private static readonly AutoResetEvent Wake = new(false);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static readonly Axis Vertical = new();
        private static readonly Axis Horizontal = new();
        private static readonly RateFilter Rate = new();

        private static Thread? _thread;
        private static double _response = 0.18;
        private static double _lastTick;
        private static double _lastInput;
        private static double _lastOutput;
        private static double _remainderX;
        private static double _remainderY;
        private static double _intendedX;
        private static double _intendedY;
        private static int _sentX;
        private static int _sentY;
        private static IntPtr _anchorRoot;
        private static bool _active;

        private static long _count;
        private static long _events;
        private static long _units;
        private static long _gestureUnits;

        /// <summary>最近一次补发的时间戳（毫秒），给钩子辨认"这是我自己刚发出去的"。</summary>
        private static long _emitAt;

        /// <summary>
        /// 平滑线程补发的都是 1~8 单位的小增量，系统把它们合成一条消息时会丢掉注入标记，
        /// 钩子再按用户滚轮处理就会自己套自己。真滚轮的 delta 基本是 40 或 120，不会被误伤。
        /// </summary>
        public static bool IsRecentOutput(int delta) =>
            Math.Abs(delta) < 100 && Environment.TickCount64 - Interlocked.Read(ref _emitAt) < 60;

        /// <summary>生效过几次滚动（界面状态栏显示用）。</summary>
        public static long Count => Interlocked.Read(ref _count);

        /// <summary>补发过多少个滚轮事件、合计多少单位（调试用）。</summary>
        public static long Events => Interlocked.Read(ref _events);

        public static long Units => Interlocked.Read(ref _units);

        /// <summary>
        /// 钩子/触摸环送进来一格滚轮（±120）。返回 true 表示已接管，调用方要吞掉原始事件。
        /// </summary>
        /// <param name="invert">是否先按「反向滚动」翻方向（钩子路径要翻，触摸环原本就不受它影响）。</param>
        /// <param name="guardModifiers">Ctrl / Alt 按下时让给应用（缩放之类的组合键不能被我们拆碎）。</param>
        public static bool Feed(int delta, bool horizontal, bool invert, bool guardModifiers)
        {
            var cfg = HotkeyEngine.Config;
            if (!cfg.SmoothScroll || delta == 0)
                return false;

            if (guardModifiers && (KeyDown(VkControl) || KeyDown(VkMenu)))
                return false;

            if (invert)
                delta = -delta;

            var point = new WinPoint();
            if (!GetCursorPos(out point))
                return false;

            var root = RootWindow(point);
            if (root == IntPtr.Zero)
                return false;

            var now = Now();
            lock (Gate)
            {
                // 刚开始、或者光标换到别的窗口了：都从静止重新起一段
                if (!_active || _anchorRoot != root)
                {
                    ResetMotion();
                    StartThread();
                    _active = true;
                    _anchorRoot = root;
                    _lastTick = now;
                }

                var ticks = Math.Abs(delta) / UnitsPerNotch;
                var direction = delta > 0 ? 1 : -1;
                var (filtered, directionChanged) = Rate.Update(ticks, direction, now);

                _response = Math.Clamp(cfg.SmoothScrollDuration / 1000.0, 0.06, 0.5);
                var distance = Math.Clamp(cfg.SmoothScrollDistance, 0.3, 3.0)
                               * Gain(filtered, cfg.SmoothScrollAcceleration);
                var move = delta * distance;

                if (horizontal)
                {
                    Horizontal.Add(move, _response, directionChanged);
                    _intendedX += move;
                }
                else
                {
                    Vertical.Add(move, _response, directionChanged);
                    _intendedY += move;
                }

                _lastInput = now;
                Interlocked.Increment(ref _count);
            }

            Wake.Set();
            return true;
        }

        /// <summary>界面上一关掉开关，正在跑的尾巴也要立刻停下。</summary>
        public static void Stop()
        {
            lock (Gate)
            {
                ResetMotion();
            }
        }

        /// <summary>调试用：直接走一遍平滑管线（--smoothtest），不经过钩子。</summary>
        public static string RunProbe(int notches)
        {
            var cfg = HotkeyEngine.Config;
            var previous = cfg.SmoothScroll;
            cfg.SmoothScroll = true;

            var startEvents = Interlocked.Read(ref _events);
            var startUnits = Interlocked.Read(ref _units);

            var sign = notches >= 0 ? 1 : -1;
            var steps = Math.Min(12, Math.Abs(notches));
            for (var i = 0; i < steps; i++)
            {
                Feed(sign * (int)UnitsPerNotch, false, false, false);
                Thread.Sleep(35);
            }

            Thread.Sleep(1200);

            cfg.SmoothScroll = previous;

            var events = Interlocked.Read(ref _events) - startEvents;
            var units = Interlocked.Read(ref _units) - startUnits;

            var point = new WinPoint();
            GetCursorPos(out point);
            var root = RootWindow(point);

            return string.Join(Environment.NewLine,
                $"输入格数  : {sign * steps}",
                $"补发事件  : {events}",
                $"补发单位  : {units}（理论 {sign * steps * 120}）",
                $"目标窗口  : 0x{root.ToInt64():X}",
                $"每格距离  : {cfg.SmoothScrollDistance}",
                $"平滑度    : {cfg.SmoothScrollDuration} ms",
                $"加速      : {cfg.SmoothScrollAcceleration}");
        }

        private static double Now() => Clock.Elapsed.TotalSeconds;

        /// <summary>排查用（OTD_SMOOTH_DEBUG=1）：每段滚动实际补发了多少单位，落在 data 目录的 smooth-&lt;pid&gt;.log。</summary>
        private static readonly bool DebugTrace =
            Environment.GetEnvironmentVariable("OTD_SMOOTH_DEBUG") == "1";

        private static void Trace(string message)
        {
            if (!DebugTrace)
                return;

            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                Directory.CreateDirectory(dir);
                File.AppendAllText(
                    Path.Combine(dir, $"smooth-{Environment.ProcessId}.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // 日志写不进去不影响滚动
            }
        }

        private static void StartThread()
        {
            if (_thread != null)
                return;

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "OTD Smooth Scroll"
            };
            _thread.Start();
        }

        /// <summary>按 144Hz 把剩余位移拆成小增量补发，直到弹簧静止。</summary>
        private static void Loop()
        {
            var timer = CreateHighResolutionTimer();

            while (true)
            {
                Wake.WaitOne(5000);

                var deadline = Now();
                while (RenderFrame())
                {
                    deadline += FrameInterval;
                    var wait = deadline - Now();
                    if (wait < -FrameInterval)
                        deadline = Now(); // 落后太多就别追了，按实际时间重新对齐

                    WaitFrame(timer, wait);
                }
            }
        }

        private static bool RenderFrame()
        {
            var now = Now();
            int vertical = 0;
            int horizontal = 0;
            var finished = false;

            lock (Gate)
            {
                if (!_active)
                    return false;

                if (!HotkeyEngine.Config.SmoothScroll)
                {
                    ResetMotion();
                    return false;
                }

                // 光标已经不在原来那个窗口上了：剩下的尾巴直接丢掉，
                // 否则滚动的后半截会跑到用户刚移过去的窗口里。
                var point = new WinPoint();
                if (!GetCursorPos(out point) || RootWindow(point) != _anchorRoot)
                {
                    ResetMotion();
                    return false;
                }

                var dt = Math.Clamp(now - _lastTick, 1.0 / 240.0, 1.0 / 30.0);
                _lastTick = now;

                var dx = Horizontal.Advance(dt, _response);
                var dy = Vertical.Advance(dt, _response);

                // 数学上的"静止"要等指数尾巴走完，360ms 的配置下接近两秒；手感上
                // 只剩不到 1 单位、速度也快没了就该收尾，否则最后一步会拖成"过一会儿又踢一下"。
                var landed = Horizontal.Landed && Vertical.Landed;
                finished = landed || (Horizontal.Settled && Vertical.Settled);

                _remainderX += dx;
                _remainderY += dy;
                horizontal = Consume(ref _remainderX, finished);
                vertical = Consume(ref _remainderY, finished);

                // 兜底：输入停了很久弹簧还没落地（参数极端 / 时钟异常），别无限期往外补发。
                // 基准是"最后一次输入"而不是第一格——连续滚几秒也不会被它从中间截断。
                // 3 秒是给 500ms 平滑度 + 高速连滚留的余量：那种组合落地约需 2 秒。
                if (finished || now - _lastInput > 3.0)
                    finished = true;

                // 收尾对齐：经典控件按整格累加，少 1 单位就会少滚一整格。
                // 所以一段滚动的合计位移必须精确等于目标值（不是四舍五入到"差不多"）。
                // 本帧要发的量还没记进 _sentY，对齐时要连它一起算，
                // 否则这一部分会被重复补一遍（末尾多出来的一跳和"缺一块"都出在这里）。
                if (finished)
                {
                    var fixY = (int)Math.Round(_intendedY - (_sentY + vertical), MidpointRounding.AwayFromZero);
                    var fixX = (int)Math.Round(_intendedX - (_sentX + horizontal), MidpointRounding.AwayFromZero);
                    vertical += fixY;
                    horizontal += fixX;
                }

                if (vertical == 0 && horizontal == 0)
                {
                    if (finished)
                        ResetMotion();
                    return !finished;
                }

                _lastOutput = now;
                _sentY += vertical;
                _sentX += horizontal;
                Interlocked.Increment(ref _events);
                Interlocked.Add(ref _units, Math.Abs(vertical) + Math.Abs(horizontal));
                _gestureUnits += Math.Abs(vertical) + Math.Abs(horizontal);
            }

            var ok = true;
            if (vertical != 0)
            {
                Interlocked.Exchange(ref _emitAt, Environment.TickCount64);
                ok &= HotkeyEngine.SendWheel(vertical, false);
            }

            if (horizontal != 0)
            {
                Interlocked.Exchange(ref _emitAt, Environment.TickCount64);
                ok &= HotkeyEngine.SendWheel(horizontal, true);
            }

            if (!ok)
            {
                lock (Gate)
                    ResetMotion();
                return false;
            }

            if (finished)
            {
                lock (Gate)
                    ResetMotion();
                return false;
            }

            return true;
        }

        private static void ResetMotion()
        {
            if (_gestureUnits != 0)
                Trace($"gesture units={_gestureUnits}");

            Vertical.Reset();
            Horizontal.Reset();
            Rate.Reset();
            _remainderX = 0;
            _remainderY = 0;
            _intendedX = 0;
            _intendedY = 0;
            _sentX = 0;
            _sentY = 0;
            _gestureUnits = 0;
            _lastInput = 0;
            _lastOutput = 0;
            _anchorRoot = IntPtr.Zero;
            _active = false;
        }

        /// <summary>把小数位移攒成整数滚轮单位；收尾时四舍五入，免得最后一小截被截掉。</summary>
        private static int Consume(ref double remainder, bool finishing)
        {
            var integral = finishing
                ? Math.Round(remainder, MidpointRounding.AwayFromZero)
                : Math.Truncate(remainder);

            var value = (int)Math.Clamp(integral, -UnitsPerNotch * 8, UnitsPerNotch * 8);
            remainder -= value;
            return value;
        }

        /// <summary>macOS 版：t = clamp((rate-10)/40)，增益 1 + acceleration * t²(3-2t)。</summary>
        private static double Gain(double rate, double acceleration)
        {
            var t = Math.Clamp((rate - 10) / 40.0, 0, 1);
            return 1 + Math.Max(0, acceleration) * t * t * (3 - 2 * t);
        }

        private static bool KeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private static IntPtr RootWindow(WinPoint point)
        {
            var hwnd = WindowFromPoint(point);
            if (hwnd == IntPtr.Zero)
                return IntPtr.Zero;

            var root = GetAncestor(hwnd, 2); // GA_ROOT
            return root != IntPtr.Zero ? root : hwnd;
        }

        #region 高精度等待

        /// <summary>不打乱系统计时器分辨率的高精度等待（Win10 1803+ 支持）。</summary>
        private static IntPtr CreateHighResolutionTimer()
        {
            try
            {
                return CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 0x00000002, 0x1F0003);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static void WaitFrame(IntPtr timer, double seconds)
        {
            if (seconds <= 0)
                return;

            if (timer != IntPtr.Zero)
            {
                var due = -(long)(seconds * 10_000_000.0); // 负值 = 相对时间，单位 100ns
                if (due == 0)
                    due = -1;

                if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    WaitForSingleObject(timer, 0xFFFFFFFF);
                    return;
                }
            }

            Thread.Sleep(1);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr handle, IntPtr name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period,
                                                    IntPtr completion, IntPtr context, bool noAlert);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        #endregion

        #region Win32

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out WinPoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(WinPoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vk);

        #endregion

        #region 运动模型

        /// <summary>单轴：临界阻尼弹簧。与 macOS 版 SmoothScrollMotion.Axis 同式。</summary>
        private sealed class Axis
        {
            private double _position;
            private double _velocity;
            private double _target;

            public bool Settled =>
                Math.Abs(_target - _position) < SettlePosition &&
                Math.Abs(_velocity) < SettleVelocity;

            /// <summary>该收尾了：剩下不到一单位、速度也快没了（比 Settled 松，专门用来结束一段滚动）。</summary>
            public bool Landed =>
                Math.Abs(_target - _position) <= LandingPosition &&
                Math.Abs(_velocity) <= LandingVelocity;

            public void Add(double distance, double response, bool directionChanged)
            {
                if (distance == 0)
                    return;

                if (directionChanged)
                {
                    // 反向：目标改成「当前位置 + 这一下」，速度保留，手感不断
                    _target = _position + distance;
                    return;
                }

                var settled = Settled;
                _target += distance;

                if (settled)
                    _velocity = (2 / Math.Max(0.01, response)) * (_target - _position) * 0.35;
            }

            public double Advance(double dt, double response)
            {
                var omega = 2 / Math.Max(0.01, response);
                var displacement = _position - _target;
                var coefficient = _velocity + omega * displacement;
                var decay = Math.Exp(-omega * dt);
                var previous = _position;

                _position = _target + (displacement + coefficient * dt) * decay;
                _velocity = (_velocity - omega * coefficient * dt) * decay;

                return _position - previous;
            }

            public void Reset() => _position = _velocity = _target = 0;
        }

        /// <summary>滚轮频率滤波：220ms 没新输入或反向就清零，指数平滑常数 55ms。</summary>
        private sealed class RateFilter
        {
            private double _rate;
            private double _lastTime = -1;
            private int _lastDirection;

            public (double Rate, bool DirectionChanged) Update(double ticks, int direction, double time)
            {
                var reversed = _lastDirection != 0 && direction != _lastDirection;
                var previous = _lastTime;
                _lastTime = time;
                _lastDirection = direction;

                if (reversed || previous < 0 || time <= previous || time - previous >= 0.22)
                {
                    _rate = 0;
                    return (0, reversed);
                }

                var dt = Math.Clamp(time - previous, 1.0 / 240.0, 0.22);
                var instantaneous = Math.Abs(ticks) / dt;
                _rate = _rate == 0 ? instantaneous : _rate + (instantaneous - _rate) * (1 - Math.Exp(-dt / 0.055));
                return (_rate, reversed);
            }

            public void Reset()
            {
                _rate = 0;
                _lastTime = -1;
                _lastDirection = 0;
            }
        }

        #endregion
    }
}
