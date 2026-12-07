using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Logging;
using OpenTabletDriver.Plugin.Tablet;
using OpenTabletDriver.Plugin.Tablet.Touch;
using OpenTabletDriver.Plugin.Tablet.Wheel;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 触摸 / 环管线：从 OTD 的报文流里挑出两类输入，翻译成滚轮和快捷键。
    ///
    ///   0x11（IntuosV2AuxReport）  —— 环的绝对位置（0..71，report[4] 的 bit7 是"有效"标志）+ 环按钮
    ///   0x21 / 0xD2（TouchReport） —— 最多 5 个触点的坐标（0..8959 / 0..5919）
    ///
    /// 不自己开 HID：报文是 DeviceReader 读出来的，经 InputDeviceTree → OutputMode.Read →
    /// WintabOutputMode.ReportReceived 送到这里。触摸口和笔口共用同一条读取线程，
    /// 不会出现两个句柄抢同一个接口；也因此笔的压感和这个管线完全解耦。
    ///
    /// 三个开关（撤销 / 旋转 / 缩放）存在 feel.json 的 TouchUndo / TouchRotate / TouchZoom，
    /// 每次手势都先读一遍（1 秒缓存），关掉就只计数、不注入。
    /// </summary>
    public sealed class TouchEngine
    {
        // PTH-660 的环量程：PTH-660.json 里 Wheels.AbsoluteWheelMax = 71，即 0..71 共 72 格。
        private const int RingMax = 71;

        // 环每转过 3 格算一个滚轮刻度（WHEEL_DELTA = 120），太小会抖、太大会顿。
        private const int RingUnitsPerNotch = 3;

        // 双指缩放的步进阈值：相对“这次手势的基准距离”变化 6% 就发一档，
        // 发完把基准推到当前位置。旧版是拿相邻两帧比 15%，慢速捏合永远到不了。
        private const float ZoomStepRatio = 0.06f;
        private const float ZoomMinDistance = 24f;
        private const long ZoomCooldownMs = 90;

        // PTH-660 0x21 触点末尾的面积/压力字：手掌约 4500–5200，手指约 500–1100。
        // 取 1200 做分界，比 2000 更保守；没有 Size 字段的解析器（0）不受影响。
        private const ushort PalmSizeThreshold = 1200;

        // 双指手势确认：两指同时出现至少 120ms，且两指各自离开起始点
        // 至少 8 个触摸单位，才允许缩放/旋转。单指画圈时偶尔蹭出的手掌点
        // 或短暂第二触点，不会再被当成捏合。
        private const long GestureConfirmMs = 120;
        private const float GestureMoveMin = 8f;

        // 单指画圈时，手掌边缘会被报成第二个触点；两个点相距超过 1800
        // 个触摸单位（约 45mm）时按“手掌+手指”处理，只保留更像手指的那个。
        private const float PalmPairDistance = 1800f;

        // 旋转：两指连线角度变化 ≥ 12° 才发一次，两次之间至少隔 350ms。
        private const float RotateFireDegrees = 12f;
        private const long RotateCooldownMs = 350;

        // 三指撤销：手势结束后 400ms 内不重复触发，避免抬手抖动连发 Ctrl+Z。
        private const long UndoCooldownMs = 400;

        // 触摸报文超过这个时间没来，就当作侧面触控开关关掉/手指离开：清掉手势状态，
        // 避免关了开关之后还拿旧的两指距离触发缩放或三指撤销。
        private const long TouchIdleResetMs = 500;

        private FeelConfig _config = FeelConfig.Load();
        private long _configTick = Environment.TickCount64;

        /// <summary>
        /// 按键页的配置（环开关 + 环功能 + 8 个 ExpressKey 的动作）。
        /// SlimHost 会把它注入成和界面同一个实例，所以界面一改这里立刻生效。
        /// </summary>
        private ButtonsConfig _buttons = ButtonsConfig.Load();

        // 环：上一次读到的绝对位置，以及没攒够一格的余量
        private int? _lastRing;
        private double _wheelAccum;

        // 触点：一次手势里最多同时按了几根手指、这次手势是否已经触发过撤销
        private int _gesturePoints;
        private bool _gestureFired;
        private float _lastDistance;
        private float _lastAngle;
        private float _zoomBaselineDistance;
        private bool _zoomBaselineSet;
        private Vector2 _gestureAStart;
        private Vector2 _gestureBStart;
        private long _gestureStartTicks;
        private bool _gestureConfirmed;
        private long _lastTouchLogTicks;
        private long _lastRawTouchLogTicks;
        private long _lastZoomAt;
        private long _lastRotateAt;
        private long _lastUndoAt;

        // 最近一包 0x21/0xD2 的时刻。为 0 表示还没收到过，或者刚被空闲超时清掉。
        private long _lastTouchTicks;

        // 单指触控：和触控板一样，一指移光标，轻点一下左键。
        // 二指手势期间要抑制单指，否则捏合结束剩下一根手指会被当成一次点击。
        private bool _singleActive;
        private bool _singleMoved;
        private bool _suppressSingleUntilClear;
        private long _singleStartTicks;
        private Vector2 _singleStart;
        private Vector2 _singlePrev;
        private bool _singleHasPrev;
        private long _lastPenTicks;
        private readonly Dictionary<byte, Vector2> _lastPointPositions = new();

        /// <summary>单指移动：参数是 0x21 报文里的触摸坐标（0..8959 / 0..5919）。</summary>
        public Action<Vector2>? TouchMove { get; set; }

        /// <summary>单指相对移动：参数是相对上一包的触摸坐标增量。</summary>
        public Action<Vector2>? TouchMoveRelative { get; set; }

        /// <summary>单指开始/结束：让相对模式清掉上一次的累计死区。</summary>
        public Action? TouchMoveReset { get; set; }

        /// <summary>单指轻点：由 SlimHost 注入一次左键按下/抬起。</summary>
        public Action? TouchClick { get; set; }

        /// <summary>
        /// 最近 500ms 内有没有收到过 0x21/0xD2 触摸报文。
        /// PTH-660 侧面的触控开关没有独立的“开关报文”，它只是让 MI_02 的
        /// 0x21 流开/停；所以这是判断“触控是否真的在出数据”的唯一依据。
        /// </summary>
        public bool TouchStreamActive
        {
            get
            {
                var last = Interlocked.Read(ref _lastTouchTicks);
                return last != 0 && Environment.TickCount64 - last < TouchIdleResetMs;
            }
        }

        /// <summary>收到 0x11 报文的数量。</summary>
        public long RingReports { get; private set; }

        /// <summary>收到 0x21 / 0xD2 报文的数量（真机上目前一直是 0，见 docs/otd-slim.md）。</summary>
        public long TouchReports { get; private set; }

        /// <summary>既不是环也不是触点的报文数量（例如 0x13 按键报文）。</summary>
        public long OtherReports { get; private set; }

        public int UndoCount { get; private set; }
        public int ZoomCount { get; private set; }
        public int RotateCount { get; private set; }

        /// <summary>最后一包的解析类型，用来在界面上判断"到底有没有触摸报文进来"。</summary>
        public string LastKind { get; private set; } = "-";

        /// <summary>最后一次动作，例如 "缩放 +1" / "撤销"。</summary>
        public string LastAction { get; private set; } = "无";

        /// <summary>
        /// 注入动作都排到这条后台线程上执行。Feed 跑在 OTD 的设备读取线程上，
        /// 和笔的报文是同一个线程；SendInput 万一被目标程序卡住，绝不能拖住笔。
        /// </summary>
        private readonly BlockingCollection<Action> _actions = new(128);
        private readonly Thread _worker;

        public TouchEngine()
        {
            _worker = new Thread(Pump)
            {
                IsBackground = true,
                Name = "OTD Touch Actions",
                Priority = ThreadPriority.BelowNormal
            };
            _worker.Start();
        }

        /// <summary>按键页那份配置（环的开关和功能由它决定）。</summary>
        public ButtonsConfig Buttons
        {
            get => _buttons;
            set => _buttons = value;
        }

        private void Pump()
        {
            foreach (var action in _actions.GetConsumingEnumerable())
            {
                try
                {
                    action();
                }
                catch
                {
                    // 注入失败不能把辅助线程带崩
                }
            }
        }

        private void Post(Action action)
        {
            try
            {
                _actions.TryAdd(action);
            }
            catch
            {
                // 队列已关/满：宁可丢这一次手势，也不要卡住笔
            }
        }

        /// <summary>喂一包报文。必须在输出线程上调用（InputDeviceTree 已经串行化了）。</summary>
        public void Feed(IDeviceReport? report)
        {
            if (report == null)
                return;

            var now = Environment.TickCount64;
            var lastTouch = Interlocked.Read(ref _lastTouchTicks);

            // 开关关掉后 0x21 会直接断流；如果当时手指还按在板上，就不会再有
            // “0 个触点”的收尾包。这里用空闲超时把旧的两指距离/三指计数清掉，
            // 下一次打开开关时不能拿旧状态补发缩放或撤销。
            if (lastTouch != 0 && now - lastTouch > TouchIdleResetMs)
            {
                ResetTouchState();
                Interlocked.Exchange(ref _lastTouchTicks, 0);
            }

            // 笔自己的报文（0x10 / 0x1E）每支笔一秒几百包，这里一概不碰，
            // 免得计数和字符串拼接拖慢压感路径。记下最近一支笔的时刻，
            // 笔在附近时触摸硬件本来就会仲裁，软件侧再兜一层，避免手掌把光标带走。
            if (report is ITabletReport)
            {
                _lastPenTicks = now;
                _singleActive = false;
                return;
            }

            LastKind = report.GetType().Name;
            RefreshConfig();

            // 环的报文同时实现 IAuxReport 和 IAbsoluteWheelReport，必须先认环，
            // 否则会被当成普通辅助键吞掉。
            if (report is IAbsoluteWheelReport wheel)
            {
                HandleRing(wheel);
                return;
            }

            if (report is ITouchReport touch)
            {
                Interlocked.Exchange(ref _lastTouchTicks, now);
                HandleTouch(touch);
                return;
            }

            if (report is IAuxReport)
            {
                // 认得出形状但没给环位置（bit7 没置位）：只计数
                RingReports++;
                return;
            }

            OtherReports++;
        }

        /// <summary>界面刷新用的一行摘要。</summary>
        public string Describe() =>
            $"触控流 {(TouchStreamActive ? "活跃" : "静默")} · 环 {RingReports} 包 · 触点 {TouchReports} 包 · 撤销 {UndoCount} / 缩放 {ZoomCount} / 旋转 {RotateCount} · 最近 {LastKind} {LastAction}";

        private void RefreshConfig()
        {
            var now = Environment.TickCount64;
            if (now - _configTick < 1000)
                return;

            _configTick = now;
            _config = FeelConfig.Load();
        }

        private void HandleRing(IAbsoluteWheelReport report)
        {
            RingReports++;

            var positions = report.AnalogPositions;
            if (positions == null || positions.Length == 0)
                return;

            var reading = positions[0];
            if (reading == null)
                return; // 这一包没有环位置（"有效"位没置起来）

            var current = (int)reading.Value;
            if (current < 0 || current > RingMax)
                return;

            if (_lastRing is { } last)
            {
                var delta = current - last;

                // 0 和 71 首尾相接，转过端点时要当成一小步而不是一整圈
                if (delta > RingMax / 2)
                    delta -= RingMax + 1;
                else if (delta < -(RingMax / 2))
                    delta += RingMax + 1;

                if (delta != 0)
                {
                    _wheelAccum += delta;

                    // 环关着的时候不攒格，免得刚打开就"补发"一串滚轮
                    if (!_buttons.RingEnabled)
                        _wheelAccum = 0;

                    while (_wheelAccum >= RingUnitsPerNotch)
                    {
                        _wheelAccum -= RingUnitsPerNotch;
                        FireRing(-1);
                    }

                    while (_wheelAccum <= -RingUnitsPerNotch)
                    {
                        _wheelAccum += RingUnitsPerNotch;
                        FireRing(1);
                    }
                }
            }

            _lastRing = current;
        }

        /// <summary>
        /// 环转过一格要做什么，由按键页选的 RingFunction 决定：
        /// 滚轮 = ±1 格滚轮、缩放 = Ctrl +/−、旋转 = Ctrl+Alt+左右、无 = 不注入。
        /// step &gt; 0 是逆时针（往上滚 / 放大 / 顺时针转）。
        /// </summary>
        private void FireRing(int step)
        {
            if (!_buttons.RingEnabled)
                return;

            switch (_buttons.RingFunction)
            {
                case "缩放":
                    Zoom(step > 0);
                    break;
                case "旋转":
                    Rotate(step > 0);
                    break;
                case "无":
                    LastAction = "环→无动作";
                    break;
                default: // 滚轮
                    var delta = step > 0 ? 120 : -120;
                    Post(() => HotkeyEngine.Wheel(delta));
                    LastAction = step > 0 ? "环→上滚" : "环→下滚";
                    break;
            }
        }

        private void HandleTouch(ITouchReport report)
        {
            TouchReports++;

            // 先算每个触点这一包相对上一包移动了多少：下一步判断“手掌+手指”
            // 时，手掌通常几乎不动，手指在动。
            var moves = new Dictionary<byte, float>();
            foreach (var point in report.Touches)
            {
                if (point == null)
                    continue;
                if (_lastPointPositions.TryGetValue(point.TouchID, out var previous))
                    moves[point.TouchID] = (point.Position - previous).Length();
                _lastPointPositions[point.TouchID] = point.Position;
            }

            // 诊断：记录过滤前的原始触点（包括 n=1），用来判断“中间不动”
            // 是硬件没报点，还是被手掌/双指过滤掉了。正常使用每 250ms 最多一行。
            var rawNow = Environment.TickCount64;
            if (rawNow - _lastRawTouchLogTicks >= 250)
            {
                var rawDetail = new List<string>();
                foreach (var point in report.Touches)
                {
                    if (point != null)
                        rawDetail.Add($"id={point.TouchID} size={point.Size} x={point.Position.X:0} y={point.Position.Y:0}");
                }
                if (rawDetail.Count > 0)
                {
                    Log.Write(nameof(TouchEngine), $"触摸原始 n={rawDetail.Count} {string.Join(" | ", rawDetail)}", LogLevel.Debug);
                    _lastRawTouchLogTicks = rawNow;
                }
            }

            var points = new List<TouchPoint>(5);
            foreach (var point in report.Touches)
            {
                if (point != null && point.Size <= PalmSizeThreshold)
                    points.Add(point);
            }

            var falsePalmPair = false;
            if (points.Count == 2)
            {
                var first = points[0];
                var second = points[1];
                var small = first.Size <= second.Size ? first : second;
                var large = ReferenceEquals(small, first) ? second : first;

                if (large.Size > 900 && small.Size < 700)
                {
                    points.Remove(large);
                    falsePalmPair = true;
                }
                else if ((second.Position - first.Position).Length() > PalmPairDistance)
                {
                    // 两个点相距太远，不可能是同一只手的双指捏合；丢掉不动
                    // 或面积更大的那个，让剩下的手指继续走单指光标。
                    points.Remove(PickPalmPoint(points, moves));
                    falsePalmPair = true;
                }
            }

            if (falsePalmPair)
            {
                // 这次不是双指手势：只清手势基准，不能把单指跟踪也清掉。
                // 中间区域手掌点常和手指一起上报，之前每包 ResetTouchState()
                // 会把单指上一包位置抹掉，手指一恢复就重新起算，表现为中间不跟手
                // 或光标突然跳。保留 _singleActive/_singlePrev，让剩下的手指继续走。
                ResetGestureState();
                _suppressSingleUntilClear = false;
            }

            var now = Environment.TickCount64;

            if (points.Count == 0)
            {
                // 先结算单指轻点：FinishGesture 里的 ResetTouchState 会把
                // _singleActive 清掉，顺序反了就永远不会发左键。
                FinishSingle();
                FinishGesture();
                _suppressSingleUntilClear = false;
                return;
            }

            if (points.Count == 1)
            {
                // 二指/三指刚结束、还剩一根手指时不要点一下；
                // 笔刚离开 250ms 内也不要接管，避免笔和手掌的仲裁空窗。
                if (_suppressSingleUntilClear)
                    return;
                if (_lastPenTicks != 0 && now - _lastPenTicks < 250)
                    return;

                var touch = points[0].Position;
                if (!_singleActive)
                {
                    _singleActive = true;
                    _singleMoved = false;
                    _singleStart = touch;
                    _singleStartTicks = now;
                    _singleHasPrev = false;
                    TouchMoveReset?.Invoke();
                }
                else if ((touch - _singleStart).Length() > 30f)
                {
                    _singleMoved = true;
                }

                var delta = _singleHasPrev ? touch - _singlePrev : Vector2.Zero;
                _singlePrev = touch;
                _singleHasPrev = true;

                if (_config.TouchMouseMode)
                    TouchMoveRelative?.Invoke(delta);
                else
                    TouchMove?.Invoke(touch);
                return;
            }

            // 二指以上：取消单指点击，进入手势。0x21 里多出来的触点常常是
            // 手掌/边缘，不能因为“不是恰好两指”就把整次捏合丢掉；取距离最远的
            // 两个触点做缩放/旋转，其余触点只参与三指撤销计数。
            if (_singleActive)
            {
                _singleActive = false;
                _singleMoved = false;
            }
            _suppressSingleUntilClear = true;

            if (points.Count > _gesturePoints)
                _gesturePoints = points.Count;

            var (a, b) = PickGesturePair(points);
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var distance = MathF.Sqrt(dx * dx + dy * dy);
            var angle = MathF.Atan2(dy, dx) * 180f / MathF.PI;

            if (now - _lastTouchLogTicks >= 100)
            {
                var detail = new List<string>();
                foreach (var p in points)
                    detail.Add($"id={p.TouchID} size={p.Size} x={p.Position.X:0} y={p.Position.Y:0}");
                Log.Write(nameof(TouchEngine), $"触摸多点 n={points.Count} {string.Join(" | ", detail)}", LogLevel.Debug);
                _lastTouchLogTicks = now;
            }

            if (points.Count == 2)
            {
                if (!_zoomBaselineSet)
                {
                    _zoomBaselineDistance = distance;
                    _zoomBaselineSet = true;
                    _gestureAStart = a;
                    _gestureBStart = b;
                    _gestureStartTicks = now;
                    _gestureConfirmed = false;
                }
                else
                {
                    // 单指画圈时，手掌/边缘偶尔会蹭出第二个触点；如果其中一根
                    // 手指基本没动，就不是捏合。两指都离开起始点后才确认手势。
                    var movedA = (a - _gestureAStart).Length();
                    var movedB = (b - _gestureBStart).Length();
                    if (movedA >= GestureMoveMin && movedB >= GestureMoveMin)
                        _gestureConfirmed = true;

                    if (now - _gestureStartTicks >= GestureConfirmMs && _gestureConfirmed)
                        TryZoom(distance / _zoomBaselineDistance, distance);
                }

                if (_lastDistance > 1f && _gestureConfirmed)
                    TryRotate(angle);
            }
            else
            {
                // 三指及以上只用于撤销；不拿最远两点做缩放/旋转，避免手掌
                // 加两根手指也被当成捏合。
                _zoomBaselineSet = false;
                _gestureConfirmed = false;
            }

            _lastDistance = distance;
            _lastAngle = angle;
        }

        private static (Vector2 A, Vector2 B) PickGesturePair(List<TouchPoint> points)
        {
            var a = points[0].Position;
            var b = points[1].Position;
            if (points.Count == 2)
                return (a, b);

            var best = -1f;
            for (var i = 0; i < points.Count; i++)
            {
                for (var j = i + 1; j < points.Count; j++)
                {
                    var pa = points[i].Position;
                    var pb = points[j].Position;
                    var distance = (pb - pa).LengthSquared();
                    if (distance > best)
                    {
                        best = distance;
                        a = pa;
                        b = pb;
                    }
                }
            }

            return (a, b);
        }

        private static TouchPoint PickPalmPoint(List<TouchPoint> points, Dictionary<byte, float> moves)
        {
            if (points.Count < 2)
                return points[0];

            var first = points[0];
            var second = points[1];
            if (first.Size != second.Size)
                return first.Size > second.Size ? first : second;

            var firstMove = moves.GetValueOrDefault(first.TouchID, 0f);
            var secondMove = moves.GetValueOrDefault(second.TouchID, 0f);
            return firstMove <= secondMove ? first : second;
        }

        private void FinishSingle()
        {
            var click = _singleActive && !_singleMoved &&
                Environment.TickCount64 - _singleStartTicks <= 250;
            _singleActive = false;
            _singleMoved = false;
            _singleHasPrev = false;
            TouchMoveReset?.Invoke();

            if (click)
                TouchClick?.Invoke();
        }

        private void TryZoom(float ratio, float distance)
        {
            if (!_config.TouchZoom)
                return;
            if (distance < ZoomMinDistance || _zoomBaselineDistance < ZoomMinDistance)
                return;

            var now = Environment.TickCount64;
            if (now - _lastZoomAt < ZoomCooldownMs)
                return;

            if (ratio >= 1f + ZoomStepRatio)
            {
                Zoom(true);
                _gestureFired = true;
                _zoomBaselineDistance = distance;
                _lastZoomAt = now;
            }
            else if (ratio <= 1f - ZoomStepRatio)
            {
                Zoom(false);
                _gestureFired = true;
                _zoomBaselineDistance = distance;
                _lastZoomAt = now;
            }
        }

        private void TryRotate(float angle)
        {
            if (!_config.TouchRotate)
                return;
            if (_lastDistance <= 1f)
                return;

            var delta = NormalizeAngle(angle - _lastAngle);
            if (MathF.Abs(delta) < RotateFireDegrees)
                return;

            var now = Environment.TickCount64;
            if (now - _lastRotateAt < RotateCooldownMs)
                return;

            Rotate(delta > 0f);
            _gestureFired = true;
            _lastRotateAt = now;
        }

        private void FinishGesture()
        {
            if (_gesturePoints >= 3 && !_gestureFired && _config.TouchUndo)
            {
                var now = Environment.TickCount64;
                if (now - _lastUndoAt > UndoCooldownMs)
                {
                    _lastUndoAt = now;
                    _gestureFired = true;
                    Undo();
                }
            }

            ResetTouchState();
        }

        /// <summary>
        /// 只清手势状态，不触发撤销：开关关掉/手指离开属于“取消”，不是三指抬手。
        /// </summary>
        private void ResetTouchState()
        {
            ResetGestureState();
            _singleActive = false;
            _singleMoved = false;
            _singleHasPrev = false;
            _suppressSingleUntilClear = false;
            TouchMoveReset?.Invoke();
            _lastPointPositions.Clear();
        }

        /// <summary>
        /// 只清手势/缩放状态，不动单指跟踪和上一包位置。
        /// 手掌点和手指同时上报时走这里，避免每包都打断单指。
        /// </summary>
        private void ResetGestureState()
        {
            _gesturePoints = 0;
            _gestureFired = false;
            _lastDistance = 0f;
            _lastAngle = 0f;
            _zoomBaselineSet = false;
            _gestureAStart = Vector2.Zero;
            _gestureBStart = Vector2.Zero;
            _gestureStartTicks = 0;
            _gestureConfirmed = false;
        }

        private void Undo()
        {
            Post(() => Chord(["Ctrl"], WindowsKeyboard.VirtualKey("Z")));
            UndoCount++;
            LastAction = "撤销";
        }

        private void Zoom(bool zoomIn)
        {
            if (_config.TouchZoomInvert)
                zoomIn = !zoomIn;

            Post(() => Chord(["Ctrl"], WindowsKeyboard.VirtualKey(zoomIn ? "PLUS" : "MINUS")));
            ZoomCount++;
            LastAction = zoomIn ? "缩放 放大" : "缩放 缩小";
        }

        private void Rotate(bool clockwise)
        {
            Post(() => Chord(["Ctrl", "Alt"], WindowsKeyboard.VirtualKey(clockwise ? "RIGHT" : "LEFT")));
            RotateCount++;
            LastAction = clockwise ? "旋转 顺时针" : "旋转 逆时针";
        }

        /// <summary>按下修饰键 + 主键，然后整体松开。</summary>
        private static void Chord(string[] modifiers, ushort key)
        {
            try
            {
                WindowsKeyboard.Press(modifiers, key);
                WindowsKeyboard.Release(modifiers, key);
            }
            catch
            {
                // 注入失败不该把触摸线程带崩
            }
        }

        private static float NormalizeAngle(float degrees)
        {
            while (degrees > 180f)
                degrees -= 360f;
            while (degrees < -180f)
                degrees += 360f;
            return degrees;
        }
    }
}
