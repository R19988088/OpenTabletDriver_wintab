using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Components;
using OpenTabletDriver.Plugin.Devices;
using OpenTabletDriver.Plugin.Logging;
using OpenTabletDriver.Plugin.Output;
using OpenTabletDriver.Plugin.Platform.Pointer;
using OpenTabletDriver.Plugin.Tablet;
using OpenTabletDriver.Wintab;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 精简版的启动编排：只装 core + configurations + 内置 Wintab 输出三块，
    /// 不含插件管理、设置文件、RPC、自动更新。
    /// </summary>
    public sealed class SlimHost : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly Driver _driver;
        private WintabOutputMode? _outputMode;
        private WindowsPointer? _pointer;
        private PenButtonPipeline? _buttons;

        public event Action<string>? LogReceived;
        public event Action? StateChanged;

        /// <summary>显示器拓扑变了（插拔屏、改分辨率）；界面页要跟着重画。</summary>
        public event Action? DisplaysChanged;

        private IReadOnlyList<Displays.Info> _displays = Displays.Enum();
        private System.Threading.Timer? _displayWatch;

        public int ConfigCount { get; }
        public int DeviceCount { get; private set; }
        public IReadOnlyList<string> Devices { get; private set; } = [];
        public string TabletName { get; private set; } = "未检测到";

        /// <summary>数位板有效区域尺寸（毫米），图形化区域编辑器用它当画布。</summary>
        public Vector2 TabletSizeMm { get; private set; } = new(224, 148);
        public string WintabState { get; private set; } = "未检查";
        public string OutputState { get; private set; } = "未启动";

        /// <summary>显示器区域 / 数位板区域（原版 AbsoluteModeSettings 的精简版）。</summary>
        public MappingConfig Mapping { get; } = MappingConfig.Load();

        /// <summary>
        /// 触摸 / 环 管线：0x11 的环和 0x21/0xD2 的触点都从这里进来，
        /// 由 WintabOutputMode.ReportReceived 喂包（笔的报文也走同一个事件，但这里会忽略）。
        /// </summary>
        public TouchEngine Touch { get; } = new();

        // 相对触摸的死区/限速：0x21 静止时原始坐标仍有约 2 个单位的抖动
        // （现场抓包最大偶发 29），直接按每包增量移动会让光标自己飘。
        private Vector2 _touchRelativeAccum;
        private const float TouchRelativeDeadband = 4f;
        private const float TouchRelativeMaxStep = 16f;
        private const float TouchMouseGain = 1.6f;

        public SlimHost()
        {
            Log.Output += OnLogMessage;

            var services = new DriverServiceCollection().BuildServiceProvider();
            _services = services;

            var configurations = services.GetRequiredService<IDeviceConfigurationProvider>();
            var parsers = services.GetRequiredService<IReportParserProvider>();
            var hub = services.GetRequiredService<ICompositeDeviceHub>();

            ConfigCount = configurations.TabletConfigurations.Count();
            _driver = new Driver(hub, parsers, configurations);

            // 环的开关 / 功能就在按键页那份配置里，喂同一个实例，界面一改立刻生效
            Touch.Buttons = Buttons;
            Touch.TouchMove = MoveTouchPointer;
            Touch.TouchMoveRelative = MoveTouchPointerRelative;
            Touch.TouchMoveReset = ResetTouchPointerRelative;
            Touch.TouchClick = ClickTouchPointer;

            // 睡眠唤醒 / 拔插 / 无线断链都会让 HID 设备列表抖动：
            // 只盯和数位板有关的 VID，插个键盘不能把笔重连一次
            hub.DevicesChanged += OnDevicesChanged;

            DetectWintabShim();
        }

        public Task<bool> DetectAsync() => Task.Run(() =>
        {
            try
            {
                var detected = _driver.Detect();

                var endpoints = _driver.CompositeDeviceHub.GetDevices().ToArray();
                DeviceCount = endpoints.Length;
                Devices = endpoints.Select(Describe).ToArray();
                TabletName = _driver.Tablets.FirstOrDefault()?.Properties.Name ?? "未检测到";
                if (_driver.Tablets.FirstOrDefault()?.Properties.Specifications.Digitizer is { } digitizerSpec)
                    TabletSizeMm = new Vector2(digitizerSpec.Width, digitizerSpec.Height);

                Log.Write(nameof(SlimHost), $"检测结果：{(detected ? "找到数位板" : "没有匹配的设备")}", LogLevel.Info);

                // 启动这条路径不走 Rebind，接口留痕也要在这里做一遍
                if (detected)
                {
                    ProbeInterface("启动检测", force: true);
                    LogInterfaceChange();
                }
                else
                {
                    ProbeInterface("启动检测", force: true);
                }

                StateChanged?.Invoke();
                return detected;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                StateChanged?.Invoke();
                return false;
            }
        });

        /// <summary>
        /// 默认把映射区域里的屏幕像素发给 Wintab；现场要回退成设备单位时，
        /// 在 data 目录放一个 screencoords.txt 写 0（或 raw）。
        /// </summary>
        private static bool ScreenSpaceEnabled()
        {
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab",
                    "screencoords.txt");

                if (!File.Exists(path))
                    return true;

                var text = File.ReadAllText(path).Trim().ToLowerInvariant();
                return text is not ("0" or "off" or "raw" or "device");
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 把第一个检测到的数位板接到 Wintab 输出模式上。
        ///
        /// 除了绝对定位和笔压，还必须挂上按键管线（PenButtonPipeline）：
        /// 原版这一步由 Desktop 的 BindingHandler 承担，精简版把它内建化，
        /// 否则笔尖按下去只会更新压力，永远不会产生鼠标点击。
        /// </summary>
        /// <summary>笔上按键的映射（按键页里点着切换），和管线共用同一个实例。</summary>
        public ButtonsConfig Buttons { get; } = ButtonsConfig.Load();

        /// <param name="nativeOverride">测试用替身指针；正常运行时传 null。</param>
        public string StartOutput(IAbsolutePointer? nativeOverride = null)
        {
            try
            {
                // 坐标空间开关要在建共享内存之前定下来（shim 读的是它的最高位）
                OpenTabletDriver.Wintab.WintabPointer.ScreenSpace = ScreenSpaceEnabled();
                var tree = _driver.InputDevices.FirstOrDefault();
                if (tree == null)
                {
                    OutputState = "没有可用数位板，无法启动";
                    StateChanged?.Invoke();
                    return OutputState;
                }

                var digitizer = tree.Properties.Specifications.Digitizer;
                if (digitizer == null)
                {
                    OutputState = "该配置缺少数位板参数";
                    StateChanged?.Invoke();
                    return OutputState;
                }

                // 记住匹配到的是哪张配置：睡眠/拔插重挂时只按它匹配，不扫整张配置表
                _lastConfig = tree.Properties;

                var native = nativeOverride ?? _pointer ?? (_pointer = new WindowsPointer());
                var screen = native is WindowsPointer windowPointer
                    ? windowPointer.ScreenSize
                    : new Vector2(1920, 1080);
                _outputMode?.Dispose();
                _buttons = null;

                var mode = new WintabOutputMode
                {
                    NativePointer = native
                };

                // 触摸/环：同一根读取线程上的旁路，不单独开 HID，也不会和笔抢接口
                mode.ReportReceived += report => Touch.Feed(report);
                Mapping.EnsureDefaults(digitizer.Width, digitizer.Height);

                // 上次退出时屏已拔掉、mapping.json 里留着比屏幕还大的区域：
                // 启动时先按当前拓扑修一次，别让旧值带着跑
                Mapping.RefitToDisplays();
                Mapping.Save();
                mode.Tablet = tree.CreateReference();
                // WintabOutputMode 的 Pointer 会把原生指针包成 WintabPointer，
                // 它同时实现 IPenActionHandler：按键走它才能同步到 Wintab 共享内存。
                if (mode.Pointer is IPenActionHandler penActionHandler)
                {
                    _buttons = new PenButtonPipeline(penActionHandler, Buttons);
                    mode.Elements = new List<IPositionedPipelineElement<IDeviceReport>> { _buttons };
                }

                tree.OutputMode = mode;
                _outputMode = mode;
                ApplyMapping();
                StartDisplayWatch();
                StartRebindWatch();

                OutputState = native is WindowsPointer pointer
                    ? $"运行中 · 屏幕 {pointer.ScreenSize.X:0}x{pointer.ScreenSize.Y:0} · 数位板 {Mapping.TabletWidth:0.#}x{Mapping.TabletHeight:0.#}mm"
                    : "运行中（测试替身指针）";
                Log.Write(nameof(SlimHost), "Wintab 输出已启动（含按键管线）", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                OutputState = "启动失败：" + ex.Message;
            }

            StateChanged?.Invoke();
            return OutputState;
        }

        /// <summary>
        /// 0x21 触摸坐标（Touch.MaxX/MaxY）→ 屏幕像素。
        /// 先按 digitizer 的原始量程换算，再套 WintabOutputMode 的同一张
        /// TransformationMatrix；这样触摸和笔的区域、旋转、多屏映射完全一致。
        /// </summary>
        public void MoveTouchPointer(Vector2 touch)
        {
            if (_outputMode is null || _pointer is null)
                return;

            var spec = _driver.Tablets.FirstOrDefault()?.Properties.Specifications;
            if (spec?.Touch is null || spec.Digitizer is null)
                return;

            var raw = new Vector2(
                touch.X / spec.Touch.MaxX * spec.Digitizer.MaxX,
                touch.Y / spec.Touch.MaxY * spec.Digitizer.MaxY);
            var screen = Vector2.Transform(raw, _outputMode.TransformationMatrix);

            _pointer.SetPosition(screen);
            _pointer.Flush();
        }

        /// <summary>
        /// 单指相对移动（鼠标/触控板式）：把触摸坐标增量映射到屏幕增量，
        /// 再叠加当前光标位置。和绝对模式不同，手指到触摸区边缘不会把光标
        /// 永久钉在屏幕右/下边缘；抬指重新从中间按下即可继续。
        /// </summary>
        public void MoveTouchPointerRelative(Vector2 delta)
        {
            if (_outputMode is null || _pointer is null)
                return;

            var spec = _driver.Tablets.FirstOrDefault()?.Properties.Specifications;
            if (spec?.Touch is null || spec.Digitizer is null)
                return;

            // 静止时原始触点仍有 1–3 个单位的抖动，先累计到死区以上再动；
            // 单包超过 MaxStep 的只走 MaxStep，余量留到下一包，避免偶发
            // 大抖动直接把光标甩出去。
            _touchRelativeAccum += delta;
            var length = _touchRelativeAccum.Length();
            if (length < TouchRelativeDeadband)
                return;

            var move = _touchRelativeAccum;
            if (length > TouchRelativeMaxStep)
            {
                move *= TouchRelativeMaxStep / length;
                _touchRelativeAccum -= move;
            }
            else
            {
                _touchRelativeAccum = Vector2.Zero;
            }

            var rawDelta = new Vector2(
                move.X / spec.Touch.MaxX * spec.Digitizer.MaxX,
                move.Y / spec.Touch.MaxY * spec.Digitizer.MaxY);
            var screenDelta = Vector2.TransformNormal(rawDelta, _outputMode.TransformationMatrix);
            screenDelta *= TouchMouseGain;

            if (!GetCursorPos(out var current))
                return;

            _pointer.SetPosition(new Vector2(current.X + screenDelta.X, current.Y + screenDelta.Y));
            _pointer.Flush();
        }

        public void ResetTouchPointerRelative() => _touchRelativeAccum = Vector2.Zero;

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        private void ClickTouchPointer()
        {
            if (_pointer is null)
                return;

            _pointer.MouseDown(MouseButton.Left);
            _pointer.MouseUp(MouseButton.Left);
        }

        /// <summary>
        /// 把 mapping.json 里的区域热更新到当前输出模式，界面上一改就生效，不用重启。
        /// </summary>
        public void ApplyMapping()
        {
            if (_outputMode == null)
                return;

            _outputMode.Input = new Area(
                (float)Mapping.TabletWidth, (float)Mapping.TabletHeight,
                new Vector2((float)Mapping.TabletX, (float)Mapping.TabletY),
                // 按键在右侧 = 把映射整体转 180°，和 Wacom 驱动里那个"左右手"选项等价
                Mapping.ButtonsOnRight ? 180f : 0f);
            _outputMode.Output = new Area(
                (float)Mapping.DisplayWidth, (float)Mapping.DisplayHeight,
                new Vector2((float)Mapping.DisplayX, (float)Mapping.DisplayY));
            _outputMode.AreaClipping = Mapping.EnableClipping;

            Log.Write(nameof(SlimHost),
                $"MAPPING display={Mapping.DisplayWidth:0}x{Mapping.DisplayHeight:0}@{Mapping.DisplayX:0},{Mapping.DisplayY:0} " +
                $"tablet={Mapping.TabletWidth:0.0}x{Mapping.TabletHeight:0.0}@{Mapping.TabletX:0.0},{Mapping.TabletY:0.0} " +
                $"buttonsOnRight={Mapping.ButtonsOnRight} lock={Mapping.LockAspectRatio} clip={Mapping.EnableClipping} " +
                $"device={Mapping.DisplayDevice}", LogLevel.Info);
        }
        public string ButtonState => _buttons == null
            ? "按键：未接线"
            : $"按键：按下 {_buttons.PressCount} / 抬起 {_buttons.ReleaseCount} · 报文 {_buttons.ReportCount} · 峰值压力 {_buttons.MaxPressure}";

        private System.Threading.Timer? _rebindWatch;
        private long _lastRebindMs;
        private readonly object _rebindSync = new();
        private volatile bool _rebinding;

        /// <summary>
        /// 拔插数位板后程序不会自己回来：设备被拔掉时 Driver 把设备树丢掉，
        /// 但没有人再调一次 Detect，插回来就一直是"没有可用数位板"，只能重启。
        /// 这里每 2 秒看一次：没有设备就重试绑定（3 秒一次），设备回来了但输出没接上就接上。
        /// </summary>
        public void StartRebindWatch()
        {
            // 定时器回调里漏出去的异常会直接把进程带走（.NET 的线程池异常 =
            // 进程终止，也没有任何进程内日志），所以每个回调都包一层 Guard。
            _rebindWatch ??= new System.Threading.Timer(_ => Guard(HealthWatch, "HealthWatch"), null, 1000, 2000);
        }

        /// <summary>
        /// 定时器回调的统一护栏：任何异常都只记日志，绝不让它冒到线程池上。
        /// 这个程序是常驻的，掉一次设备、关一次屏都不该让它退出。
        /// </summary>
        private void Guard(Action action, string name)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                try
                {
                    Log.Write(nameof(SlimHost), $"{name} 出错，进程继续运行：{ex.GetType().Name}: {ex.Message}", LogLevel.Error);
                    Log.Exception(ex);
                }
                catch
                {
                    // 日志本身失败也不能再抛
                }
            }
        }

        /// <summary>
        /// 每 2 秒一次的自检：没设备/没接输出 → 走重新绑定；
        /// 有设备但长时间一条报文都没有 → 判定句柄已随睡眠失效，重置连接。
        /// </summary>
        private void HealthWatch()
        {
            if (_rebinding)
                return;

            var trees = _driver.InputDevices;
            if (_outputMode == null || trees.Length == 0)
            {
                Rebind(false);
                return;
            }

            // 板子健康时一直有心跳（0x13，约两秒一包）；睡眠或无线断链后
            // 读取流变成"永远超时"，Connected 仍是 true，只能靠时间戳判死
            var last = 0L;
            foreach (var tree in trees)
                foreach (var dev in tree.InputDevices)
                    last = Math.Max(last, dev.LastReportTicks);

            var now = Environment.TickCount64;
            var idle = now - last;

            // 数据恢复流动后把退避级别放回去，下次真掉线又能快速重连
            if (idle < 3000 && now - _lastStaleMs > 30000)
                _staleStage = 0;

            var threshold = StaleBaseMs << Math.Min(_staleStage, 4);
            if (idle < threshold || now - _lastStaleMs < 4000)
                return;

            _lastStaleMs = now;
            if (_staleStage < 4)
                _staleStage++;

            Log.Write(nameof(SlimHost),
                $"数位板 {idle / 1000.0:0.0}s 没有任何报文，按掉线重置连接（第 {_staleStage} 次）",
                LogLevel.Warning);

            ResetDevices();
        }

        private const long StaleBaseMs = 6000;
        private int _staleStage;
        private long _lastStaleMs;

        /// <summary>上一块匹配到的配置（快速重挂用）。</summary>
        private TabletConfiguration? _lastConfig;

        /// <summary>
        /// 接管/恢复 Wacom 前先松手：把输出管线和所有设备句柄放掉。
        /// 驱动包卸载（pnputil /delete-driver）不允许设备还被本进程打开着；
        /// 不先松手，脚本会报"驱动包正在使用"，表现出来就是接管到一半板子掉了。
        /// 调用方做完特权操作后再 Rebind(true, fullDetect: true) 接回来。
        /// </summary>
        public void ReleaseDriver(string reason)
        {
            try
            {
                Log.Write(nameof(SlimHost), "释放驱动：" + reason, LogLevel.Info);

                try
                {
                    _outputMode?.Dispose();
                }
                catch
                {
                    // 旧模式可能已经随设备一起被释放了
                }

                _outputMode = null;
                _buttons = null;
                DisposeDevices();

                TabletName = "未检测到";
                DeviceCount = 0;
                Devices = [];
                OutputState = reason;
                StateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        /// <summary>
        /// 重启驱动（托盘菜单用）：放掉输出管线和设备句柄，重新枚举、重新接上。
        /// 不动进程、不重建窗口，全局钩子和当前页面都保留；比"退出再打开"轻得多，
        /// 也是拔插板子/设备卡住之后最常用的一招。
        /// </summary>
        public string RestartDriver()
        {
            Log.Write(nameof(SlimHost), "重启驱动：释放输出与设备后重新接上…", LogLevel.Info);

            try
            {
                // 先松手再说：输出管线停掉、设备句柄全部释放
                try
                {
                    _outputMode?.Dispose();
                }
                catch
                {
                    // 旧模式可能已经随设备一起被释放了
                }

                _outputMode = null;
                _buttons = null;
                DisposeDevices();

                // 走完整 Detect（不用 TryFastRestore）：快速重挂会跳过辅助设备枚举，
                // 实测重启后 express keys / 环会变成"不可用"；手动重启驱动不差这几秒，
                // 换来的是和冷启动完全一致的状态。
                Rebind(true, fullDetect: true);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }

            Log.Write(nameof(SlimHost), "重启驱动完成：输出=" + OutputState, LogLevel.Info);
            StateChanged?.Invoke();
            return OutputState;
        }

        /// <summary>先放掉旧句柄再重新枚举：僵尸流不放手的话，同一个设备是打不开第二遍的。</summary>
        private void ResetDevices()
        {
            try
            {
                _outputMode?.Dispose();
            }
            catch
            {
            }

            _outputMode = null;
            _buttons = null;

            DisposeDevices();
            Rebind(true);
        }

        private void DisposeDevices()
        {
            try
            {
                foreach (var tree in _driver.InputDevices)
                    foreach (var dev in tree.InputDevices.ToArray())
                        dev.Dispose();
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        /// <summary>
        /// 知道上一块是什么板子就只匹配那一张配置（几百毫秒），
        /// 匹配不上（换了型号/设备）才退回完整 Detect（要好几秒）。
        /// </summary>
        private bool TryFastRestore()
        {
            if (_lastConfig == null)
                return _driver.Detect();

            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (_driver.TryRestore(_lastConfig))
                    return true;

                // 刚唤醒时 Windows 还在把设备挂回来，给它几百毫秒再看
                if (attempt < 2)
                    System.Threading.Thread.Sleep(300);
            }

            Log.Write(nameof(SlimHost), "快速重挂失败，退回完整检测", LogLevel.Info);
            return _driver.Detect();
        }

        private System.Threading.Timer? _deviceChangeTimer;
        private readonly object _deviceChangeSync = new object();

        /// <summary>
        /// HID 设备列表变了（睡眠唤醒、拔插、无线重连）：只处理数位板自己的 VID。
        /// 延迟 1.5 秒再重绑，等设备枚举稳定下来。
        /// </summary>
        private void OnDevicesChanged(object? sender, DevicesChangedEventArgs e)
        {
            try
            {
                var vids = _driver.KnownVendorIDs;
                var relevant = false;
                foreach (var change in e.Changes)
                {
                    if (vids.Contains(change.VendorID))
                    {
                        relevant = true;
                        break;
                    }
                }

                if (!relevant)
                    return;

                Log.Write(nameof(SlimHost), "设备列表变化（数位板相关），0.5 秒后重新绑定", LogLevel.Info);

                lock (_deviceChangeSync)
                {
                    _deviceChangeTimer?.Dispose();
                    _deviceChangeTimer = new System.Threading.Timer(
                        _ => Guard(() => Rebind(true), "DevicesChanged→Rebind"),
                        null, 500, System.Threading.Timeout.Infinite);
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        /// <summary>
        /// 重新枚举并重新接上输出。force=true 时忽略节流，界面上的"重新检测"用它。
        /// fullDetect=true 走完整 Detect（含辅助设备枚举），手动"重启驱动"用这条。
        /// </summary>
        public string Rebind(bool force, bool fullDetect = false)
        {
            if (_rebinding)
                return OutputState;

            var now = Environment.TickCount64;
            if (!force && now - _lastRebindMs < 3000)
                return OutputState;

            if (!System.Threading.Monitor.TryEnter(_rebindSync))
                return OutputState;

            try
            {
                if (!force && _driver.InputDevices.Length > 0 && _outputMode != null)
                    return OutputState;
                _rebinding = true;
                _lastRebindMs = now;
                Log.Write(nameof(SlimHost), "重新绑定数位板…", LogLevel.Info);

                try
                {
                    _outputMode?.Dispose();
                }
                catch
                {
                    // 旧模式可能已经随设备一起被释放了
                }

                _outputMode = null;
                _buttons = null;

                // 旧句柄先放掉：僵尸流如果不放手，同一个设备是打不开第二遍的
                DisposeDevices();

                var started = Environment.TickCount64;
                var detected = fullDetect ? _driver.Detect() : TryFastRestore();
                Log.Write(nameof(SlimHost),
                    $"重新绑定完成：用时 {Environment.TickCount64 - started}ms，{(detected ? "已接上" : "没找到设备")}",
                    LogLevel.Info);
                var endpoints = _driver.CompositeDeviceHub.GetDevices().ToArray();
                DeviceCount = endpoints.Length;
                Devices = endpoints.Select(Describe).ToArray();
                TabletName = _driver.Tablets.FirstOrDefault()?.Properties.Name ?? "未检测到";

                if (!detected)
                {
                    ProbeInterface("没找到设备", force: true);
                    OutputState = "没有可用数位板，等它插回来";
                    Log.Write(nameof(SlimHost), OutputState, LogLevel.Warning);
                    StateChanged?.Invoke();
                    return OutputState;
                }

                ProbeInterface("接上后", force: true);
                LogInterfaceChange();

                var state = StartOutput();
                StateChanged?.Invoke();
                return state;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                OutputState = $"重新绑定失败：{ex.Message}";
                StateChanged?.Invoke();
                return OutputState;
            }
            finally
            {
                _rebinding = false;
                System.Threading.Monitor.Exit(_rebindSync);
            }
        }

        /// <summary>
        /// 显示器热插拔不能只刷新界面文字，三样东西都得跟着重算：
        ///   · WindowsPointer 缓存的虚拟桌面尺寸/原点（注入坐标按它归一化，
        ///     拔掉一块屏后还用旧值，笔就只覆盖屏幕的一部分）
        ///   · mapping.json 的显示器区域（那块屏没了或变小了就重新铺）
        ///   · 输出管线的 Area（ApplyMapping 重新下发）
        /// 每秒比对一次拓扑，变了就按新拓扑重算，不用重启程序。
        /// </summary>
        private void StartDisplayWatch()
        {
            _displayWatch ??= new System.Threading.Timer(
                _ => Guard(WatchDisplays, "WatchDisplays"), null, 1000, 1000);
        }

        public void WatchDisplays()
        {
            try
            {
                var now = Displays.Enum();

                // 关屏 / 显示器断电 / 拔线时枚举结果会是 0 块屏。
                // 这时候绝不能把映射和指针尺寸重算成 0，否则屏回来之前笔就是废的。
                if (now.Count == 0)
                {
                    if (_displays.Count != 0)
                    {
                        _displays = now;
                        Log.Write(nameof(SlimHost),
                            "显示器全部离线（关屏/断电/拔线），保持上一次映射，等它回来", LogLevel.Warning);
                        DisplaysChanged?.Invoke();
                    }
                    return;
                }

                if (SameTopology(now, _displays))
                    return;

                _displays = now;
                Log.Write(nameof(SlimHost), "显示器变化：" + DescribeTopology(now), LogLevel.Info);

                (_pointer as WindowsPointer)?.RefreshScreen();

                if (Mapping.RefitToDisplays())
                {
                    Mapping.Save();
                    ApplyMapping();
                }

                DisplaysChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        private static bool SameTopology(IReadOnlyList<Displays.Info> a, IReadOnlyList<Displays.Info> b)
        {
            if (a.Count != b.Count)
                return false;

            for (var i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Device, b[i].Device, StringComparison.OrdinalIgnoreCase)
                    || a[i].X != b[i].X || a[i].Y != b[i].Y
                    || a[i].Width != b[i].Width || a[i].Height != b[i].Height
                    || a[i].Primary != b[i].Primary)
                {
                    return false;
                }
            }

            return true;
        }

        private static string DescribeTopology(IReadOnlyList<Displays.Info> list) =>
            string.Join(" | ", list.Select(d =>
                $"{d.Device.Replace(@"\\.\", "")} {d.Width}x{d.Height}@({d.X},{d.Y}){(d.Primary ? " 主屏" : "")}"));

        // ---- 接口层识别：板子不在时，到底"设备掉了"还是"驱动没认出来" ----
        private long _lastProbeMs;
        private string _lastProbeText = string.Empty;
        private string _lastTabletPath = string.Empty;

        private (int VendorId, int ProductId)? KnownTabletId()
        {
            // 首次接上时 _lastConfig 还没写（它在输出启动时才记住），先问已检测到的表
            var ids = _lastConfig?.DigitizerIdentifiers;
            if ((ids == null || ids.Count == 0) && _driver is { } driver)
                ids = driver.Tablets.FirstOrDefault()?.Properties.DigitizerIdentifiers;

            if (ids == null || ids.Count == 0)
                return null;
            return (ids[0].VendorID, ids[0].ProductID);
        }

        private static string ShortPath(string path)
        {
            // 设备路径形如 \\?\hid#vid_056a&pid_0357&mi_00&col_02#7&2a1b3c&0&0000#{guid}
            // 后面的 GUID 都一样，真正区分"插在哪个口"的是 #{ 前面那段实例路径
            var cut = path.IndexOf("#{", StringComparison.Ordinal);
            return cut > 0 ? path[..cut] : path;
        }

        private static string[] HidPaths(int vendorId, int productId)
        {
            try
            {
                return HidSharp.DeviceList.Local
                    .GetHidDevices(vendorId, productId)
                    .Select(d => d.DevicePath)
                    .ToArray();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// 直接问 HID 层：这个 VID/PID 的接口还在不在、挂在哪个口。
        /// 拔插/关显示器以后靠它区分"板子没了"和"程序没认出来"，也顺手记下接口路径。
        /// </summary>
        private void ProbeInterface(string tag, bool force)
        {
            try
            {
                var id = KnownTabletId();
                if (id == null)
                    return;

                var now = Environment.TickCount64;
                if (!force && now - _lastProbeMs < 4000)
                    return;
                _lastProbeMs = now;

                var paths = HidPaths(id.Value.VendorId, id.Value.ProductId);
                var online = paths.Length > 0;
                var text = $"VID_{id.Value.VendorId:X4} PID_{id.Value.ProductId:X4} " +
                           (online ? $"接口在线（{string.Join(" | ", paths.Select(ShortPath))}）" : "接口上已经看不到这块板子");

                if (text != _lastProbeText)
                {
                    _lastProbeText = text;
                    Log.Write(nameof(SlimHost), $"{tag}：{text}", online ? LogLevel.Info : LogLevel.Warning);
                }
            }
            catch (Exception ex)
            {
                Log.Write(nameof(SlimHost), "接口探测失败：" + ex.Message, LogLevel.Warning);
            }
        }

        /// <summary>接上以后记一下这次是从哪个接口挂上来的；换了口（比如插到显示器上）会写一行。</summary>
        private void LogInterfaceChange()
        {
            try
            {
                var id = KnownTabletId();
                if (id == null)
                    return;

                var paths = HidPaths(id.Value.VendorId, id.Value.ProductId);
                if (paths.Length == 0)
                    return;

                var signature = string.Join(" | ", paths.Select(ShortPath).OrderBy(p => p, StringComparer.Ordinal));
                if (_lastTabletPath.Length == 0)
                    Log.Write(nameof(SlimHost), $"板子接在：{signature}", LogLevel.Info);
                else if (signature != _lastTabletPath)
                    Log.Write(nameof(SlimHost),
                        $"板子换了接口接回来：旧 {_lastTabletPath} → 新 {signature}", LogLevel.Info);

                _lastTabletPath = signature;
            }
            catch (Exception ex)
            {
                // 只是留痕，失败不影响连接，但要能看到为什么没留痕
                Log.Write(nameof(SlimHost), "接口留痕失败：" + ex.Message, LogLevel.Warning);
            }
        }

        /// <summary>
        /// 端到端验证点击链路：用替身指针跑完整管线，喂真实语义的报文 ——
        /// 笔尖靠压力触发（不是 PenButtons 位），侧键才是 PenButtons。
        /// 不依赖真实硬件，也不会点桌面。
        /// </summary>
        public string TestButtonPath()
        {
            DetectAsync().GetAwaiter().GetResult();

            var probe = new ProbePointer();
            var state = StartOutput(probe);

            var tree = _driver.InputDevices.FirstOrDefault();
            var mode = tree?.OutputMode;
            if (mode == null)
                return $"启动失败：{state}";

            // 1. 笔尖触底靠压力：PenButtons 全 false，压力 4000
            mode.Read(new FakeTabletReport { Position = new Vector2(20000, 14000), Pressure = 4000, PenButtons = [false, false] });
            // 2. 笔尖抬起：压力归零
            mode.Read(new FakeTabletReport { Position = new Vector2(20000, 14000), Pressure = 0, PenButtons = [false, false] });
            // 3. 第一侧键按下/抬起：这才是 PenButtons[0]
            mode.Read(new FakeTabletReport { Position = new Vector2(20000, 14000), Pressure = 0, PenButtons = [true, false] });
            mode.Read(new FakeTabletReport { Position = new Vector2(20000, 14000), Pressure = 0, PenButtons = [false, false] });

            var leftOk = probe.LeftDown == 1 && probe.LeftUp == 1;
            var rightOk = probe.RightDown == 1 && probe.RightUp == 1;
            var pass = leftOk && rightOk;

            return string.Join(Environment.NewLine,
                $"启动状态    : {state}",
                $"按键管线    : {ButtonState}",
                $"笔尖(压力)  : 左键按下 {probe.LeftDown} / 抬起 {probe.LeftUp}  {(leftOk ? "✓" : "✗")}",
                $"侧键1       : 右键按下 {probe.RightDown} / 抬起 {probe.RightUp}  {(rightOk ? "✓" : "✗")}",
                $"指针移动    : {probe.Moves} 次 / 刷新 {probe.Flushes} 次",
                $"结论        : {(pass ? "点击链路通（笔尖走压力、侧键走按键位）" : "点击链路断开")}");
        }


        /// <summary>
        /// 命令行验收：打印当前显示器拓扑 + 映射区域，再拿"双屏铺满、然后拔掉一块"
        /// 这组数值跑一遍 RefitToDisplays，看区域会不会被拉回单屏范围内。
        /// </summary>
        public static string RunDisplayCheck()
        {
            var list = Displays.Enum();
            var lines = new List<string> { $"显示器数量  : {list.Count}" };

            foreach (var d in list)
            {
                lines.Add($"  {d.Device.Replace(@"\\.\", "")}  {d.Width}x{d.Height} at ({d.X},{d.Y}){(d.Primary ? "  主屏" : "")}");
            }

            var pointer = new WindowsPointer();
            lines.Add($"虚拟桌面    : {pointer.ScreenSize.X:0}x{pointer.ScreenSize.Y:0}");

            var cfg = MappingConfig.Load();
            lines.Add($"当前映射    : display={cfg.DisplayWidth:0}x{cfg.DisplayHeight:0}@{cfg.DisplayX:0},{cfg.DisplayY:0} device={cfg.DisplayDevice}");
            lines.Add($"区域在屏内  : {(Displays.Find(cfg.DisplayDevice) is { } target && IsInsideFor(cfg, target) ? "是" : "否/查不到该屏")}");

            // 模拟：双屏时区域铺满 7680x2160，然后是拔掉右屏（只剩 3840x2160）
            var sim = new MappingConfig
            {
                DisplayDevice = cfg.DisplayDevice,
                DisplayWidth = 7680,
                DisplayHeight = 2160,
                DisplayX = 3840,
                DisplayY = 1080,
                TabletWidth = cfg.TabletWidth,
                TabletHeight = cfg.TabletHeight,
                TabletX = cfg.TabletX,
                TabletY = cfg.TabletY,
                DigitizerWidth = cfg.DigitizerWidth,
                DigitizerHeight = cfg.DigitizerHeight,
                LockAspectRatio = cfg.LockAspectRatio
            };

            var changed = sim.RefitToDisplays();
            lines.Add($"模拟拔屏后  : changed={changed} display={sim.DisplayWidth:0}x{sim.DisplayHeight:0}@{sim.DisplayX:0},{sim.DisplayY:0} tablet={sim.TabletWidth:0.0}x{sim.TabletHeight:0.0}");

            return string.Join(Environment.NewLine, lines);
        }

        private static bool IsInsideFor(MappingConfig cfg, Displays.Info display) =>
            cfg.DisplayX - cfg.DisplayWidth / 2.0 >= display.X - 1
            && cfg.DisplayY - cfg.DisplayHeight / 2.0 >= display.Y - 1
            && cfg.DisplayX + cfg.DisplayWidth / 2.0 <= display.X + display.Width + 1
            && cfg.DisplayY + cfg.DisplayHeight / 2.0 <= display.Y + display.Height + 1;

        private void DetectWintabShim()
        {
            var candidates = new[]
            {
                Path.Join(AppContext.BaseDirectory, "WintabNative", "Wintab32.dll"),
                Path.Join(AppContext.BaseDirectory, "Wintab32.dll")
            };

            var found = candidates.FirstOrDefault(File.Exists);
            WintabState = found == null
                ? "Wintab32.dll 缺失，内置输出不可用"
                : $"已内置 Wintab32.dll（{new FileInfo(found).Length / 1024} KB）";
        }

        private static string Describe(OpenTabletDriver.Plugin.Devices.IDeviceEndpoint endpoint)
        {
            try
            {
                return $"{endpoint.VendorID:X4}:{endpoint.ProductID:X4}  {endpoint.FriendlyName ?? endpoint.DevicePath}";
            }
            catch
            {
                return $"{endpoint.VendorID:X4}:{endpoint.ProductID:X4}";
            }
        }

        private void OnLogMessage(object? sender, LogMessage message)
        {
            LogReceived?.Invoke($"[{message.Level}] {message.Group}: {message.Message}");

            // 设备/解析相关的错误只在这里出现，落盘一份，出问题才能查。
            // 这条回调会从报文线程进来（例如每次笔尖按下），所以只入队，写盘交给后台线程。
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                if (!_logDirReady)
                {
                    Directory.CreateDirectory(dir);
                    _logDirReady = true;
                }

                AsyncFileLog.Append(
                    Path.Combine(dir, $"app-{Environment.ProcessId}.log"),
                    $"{DateTime.Now:HH:mm:ss} [{message.Level}] {message.Group}: {message.Message}{Environment.NewLine}");
            }
            catch
            {
                // 写日志失败不影响运行
            }
        }

        private bool _logDirReady;

        /// <summary>
        /// 命令行自检：不弹窗，直接跑一遍底层并把结果拼成文本，用于验证环境。
        /// </summary>
        public static string RunSelfTest()
        {
            using var host = new SlimHost();
            host.DetectAsync().GetAwaiter().GetResult();

            var lines = new List<string>
            {
                $"配置条目      : {host.ConfigCount}",
                $"HID 设备      : {host.DeviceCount}",
                $"数位板        : {host.TabletName}",
                $"Wintab        : {host.WintabState}",
                $"输出          : {host.OutputState}",
                "---- 设备列表 ----"
            };

            var shown = host.Devices.Take(15).ToArray();
            lines.AddRange(shown);
            if (host.Devices.Count > shown.Length)
                lines.Add($"… 其余 {host.Devices.Count - shown.Length} 个省略");

            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>
        /// 命令行验证点击链路，结果写入 buttontest.txt。
        /// </summary>
        public static string RunButtonTest()
        {
            using var host = new SlimHost();
            return host.TestButtonPath();
        }

        /// <summary>
        /// 验证 feel.json 的读写：读当前值 → 改成 0.12 → 存 → 再读 → 还原。
        /// 裁剪发布下如果序列化被裁坏，这里会直接露出"写进去读不出来"。
        /// </summary>
        public static string RunFeelTest()
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OTDWintab",
                "feel.json");

            var original = File.Exists(path) ? File.ReadAllText(path) : null;
            var before = FeelConfig.Load();

            before.DeadZone = 0.12;
            before.Save();

            var after = FeelConfig.Load();

            if (original != null)
                File.WriteAllText(path, original);
            else
                before.Save();

            var roundTripOk = Math.Abs(after.DeadZone - 0.12) < 1e-9;

            return string.Join(Environment.NewLine,
                $"配置文件    : {path}",
                $"读取(前)    : DeadZone={before.DeadZone:0.000} Elasticity={before.Elasticity:0.0} StrokeFilter={before.StrokeFilter} MaxPressure={before.MaxPressure:0.00} Mode={before.InputMode}",
                $"写入后读取  : DeadZone={after.DeadZone:0.000}",
                $"结论        : {(roundTripOk ? "feel.json 读写正常" : "feel.json 读写异常（可能是裁剪导致序列化失效）")}");
        }

        /// <summary>
        /// 命令行验收：把输出接起来跑 N 秒，只统计触摸 / 环报文，指针用替身不点桌面。
        /// 用来回答"0x11 环到底有没有进来、0x21/0xD2 到底来没来"，不需要开界面。
        /// </summary>
        public static string RunTouchDump(int seconds)
        {
            using var host = new SlimHost();
            host.DetectAsync().GetAwaiter().GetResult();

            var state = host.StartOutput(new ProbePointer());
            if (!state.StartsWith("运行中", StringComparison.Ordinal))
                return $"输出没起来：{state}";

            var deadline = Environment.TickCount64 + seconds * 1000L;
            while (Environment.TickCount64 < deadline)
                System.Threading.Thread.Sleep(200);

            return string.Join(Environment.NewLine,
                $"时长        : {seconds}s",
                $"数位板      : {host.TabletName}",
                $"输出        : {state}",
                $"触摸统计    : {host.Touch.Describe()}",
                $"最近动作    : {host.Touch.LastAction}");
        }

        /// <summary>替身指针：只记账，不碰真实鼠标，用来验证管线是否把点击送到了指针。</summary>
        private sealed class ProbePointer : IAbsolutePointer, IMouseButtonHandler, IPressureHandler, ISynchronousPointer
        {
            public int Moves;
            public int Flushes;
            public int LeftDown;
            public int LeftUp;
            public int RightDown;
            public int RightUp;
            public int MiddleDown;
            public int MiddleUp;

            public void SetPosition(Vector2 pos) => Moves++;
            public void SetPressure(float percentage) { }

            public void MouseDown(MouseButton button)
            {
                switch (button)
                {
                    case MouseButton.Left: LeftDown++; break;
                    case MouseButton.Right: RightDown++; break;
                    case MouseButton.Middle: MiddleDown++; break;
                }
            }

            public void MouseUp(MouseButton button)
            {
                switch (button)
                {
                    case MouseButton.Left: LeftUp++; break;
                    case MouseButton.Right: RightUp++; break;
                    case MouseButton.Middle: MiddleUp++; break;
                }
            }

            public void Reset() { }
            public void Flush() => Flushes++;
        }

        private sealed class FakeTabletReport : ITabletReport
        {
            public byte[] Raw { get; set; } = new byte[8];
            public Vector2 Position { get; set; }
            public uint Pressure { get; set; }
            public bool[] PenButtons { get; set; } = [];
        }

        public void Dispose()
        {
            Log.Output -= OnLogMessage;
            _displayWatch?.Dispose();
            _displayWatch = null;
            _rebindWatch?.Dispose();
            _rebindWatch = null;
            _outputMode?.Dispose();
            _driver.Dispose();
            _services.Dispose();
        }
    }
}
