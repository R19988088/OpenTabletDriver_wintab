using System;
using System.IO;
using System.Numerics;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Attributes;
using OpenTabletDriver.Plugin.DependencyInjection;
using OpenTabletDriver.Plugin.Output;
using OpenTabletDriver.Plugin.Platform.Pointer;
using OpenTabletDriver.Plugin.Tablet;
using OpenTabletDriver.Plugin.Tablet.Touch;

namespace OpenTabletDriver.Wintab
{
    /// <summary>
    /// Absolute mode that feeds a Wintab32 shim while delegating cursor and click
    /// handling to OTD's own platform pointer.
    /// </summary>
    [PluginName("Wintab (No Driver)")]
    [SupportedPlatform(PluginPlatform.Windows)]
    public sealed class WintabOutputMode : AbsoluteOutputMode
    {
        private IAbsolutePointer? nativePointer;
        private WintabPointer? pointer;

        [Resolved]
        public IAbsolutePointer? NativePointer
        {
            set
            {
                nativePointer = value;
                pointer = null;
            }
        }

        public override IAbsolutePointer? Pointer
        {
            get => ResolvedPointer();
            set { }
        }

        private WintabPointer? ResolvedPointer()
        {
            if (nativePointer == null)
                return null;
            return pointer ??= new WintabPointer(nativePointer);
        }

        public override TabletReference? Tablet
        {
            set
            {
                base.Tablet = value;
                ApplyTablet(value);
            }
            get
            {
                ApplyTablet(base.Tablet);
                SyncDisplay();
                return base.Tablet;
            }
        }

        /// <summary>
        /// Every report the OTD device tree hands to this output mode, before it is interpreted.
        /// The Slim host subscribes to translate aux (0x11) and touch (0x21/0xD2) reports into
        /// ring scrolling and gestures; the pen path itself does not depend on this event.
        /// </summary>
        public event Action<IDeviceReport>? ReportReceived;

        public override void Read(IDeviceReport deviceReport)
        {
            try
            {
                ReadCore(deviceReport);
            }
            catch (Exception ex)
            {
                WriteReadError(deviceReport, ex);
                throw;
            }
        }

        private void ReadCore(IDeviceReport deviceReport)
        {
            SyncDisplay();
            StatReport(deviceReport);

            // 触摸/环的翻译绝不能影响笔：哪怕订阅方抛异常也直接吞掉，笔照常走。
            try
            {
                ReportReceived?.Invoke(deviceReport);
            }
            catch
            {
                // 手势侧出错不影响输出
            }

            // 0x21/0xD2 只走 TouchEngine，不进笔的 Wintab 管线：
            // 触摸不是 ITabletReport，硬走 base.Read 会让 WintabPointer 在
            // 没有笔位置时也 Flush，现场会抛出 IndexOutOfRangeException 并把
            // 设备读取线程打断（表现为板子反复“重新绑定”）。
            if (deviceReport is ITouchReport)
                return;

            base.Read(deviceReport);
        }

        private static void WriteReadError(IDeviceReport? deviceReport, Exception ex)
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetEnvironmentVariable("LOCALAPPDATA")
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                Directory.CreateDirectory(dir);
                File.AppendAllText(
                    Path.Combine(dir, "wintab-read-error.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {deviceReport?.GetType().Name}{Environment.NewLine}{ex}{Environment.NewLine}");
            }
            catch
            {
                // 诊断写盘失败不能影响重抛
            }
        }

        // Counters behind the once-per-second STAT line. Cheap atomics-free fields: Read runs
        // on the output-mode thread only, so plain updates are enough.
        private static long _reports;
        private static long _pressured;
        private static uint _maxPressure;
        private static uint _lastPressure;
        private static string _lastKind = "-";
        private static long _statTick;
        private static bool _started;

        private void StatReport(IDeviceReport report)
        {
            _reports++;

            if (!_started)
            {
                _started = true;
                _statTick = Environment.TickCount64;
                WintabDiag.Write(
                    $"START pid={Environment.ProcessId} " +
                    $"bits={(Environment.Is64BitProcess ? 64 : 32)} " +
                    $"plugin={typeof(WintabOutputMode).Assembly.GetName().Version} " +
                    $"wintabMax={WintabPressure.Max}");
            }

            if (report is null)
            {
                _lastKind = "null";
                return;
            }

            _lastKind = report.GetType().Name;

            if (report is ITabletReport tabletReport)
            {
                _lastPressure = tabletReport.Pressure;
                if (tabletReport.Pressure > 0)
                {
                    _pressured++;
                    if (tabletReport.Pressure > _maxPressure)
                        _maxPressure = tabletReport.Pressure;
                }
            }

            var now = Environment.TickCount64;
            if (now - _statTick < 1000)
                return;

            _statTick = now;
            WintabDiag.Write(
                $"STAT reports={_reports} pressured={_pressured} maxP={_maxPressure} " +
                $"lastP={_lastPressure} lastKind={_lastKind} " +
                $"pos={WintabPointer.SetPositionCalls} pres={WintabPointer.SetPressureCalls} " +
                $"flush={WintabPointer.FlushCalls} pub={WintabPointer.PublishCalls} " +
                $"skip={WintabPointer.SkipPublishCalls} step={WintabPointer.MinStepPixels:0.##}");
        }

        private void SyncDisplay()
        {
            if (pointer != null && Output is { } area)
                pointer.ConfigureDisplay(new Vector2(area.Width, area.Height));
        }

        /// <summary>
        /// A Wintab driver reports the digitizer's own units; it is the application's job to
        /// map them onto the screen through the context's in/out extents. Reporting screen
        /// pixels instead means the application's own tablet→screen measurement is computed
        /// from two already-transformed coordinate spaces, and every stroke lands shifted and
        /// scaled. Capture the untransformed position here, before the base class replaces it.
        /// </summary>
        protected override IAbsolutePositionReport? Transform(IAbsolutePositionReport report)
        {
            var rawPosition = report.Position;
            var transformed = base.Transform(report);
            if (transformed != null)
            {
                // ScreenSpace 模式下发布的是"映射区域里的屏幕像素"：位置和光标走同一条
                // 管线，应用（SAI）就只能画到光标所在的位置，区域设置也就生效了。
                // shim 再按客户端缓存的 lcSysExt 把它换算回设备单位。
                var published = WintabPointer.ScreenSpace ? transformed.Position : rawPosition;
                ResolvedPointer()?.SetTabletPosition(published);
            }

            return transformed;
        }

        private void ApplyTablet(TabletReference? tablet)
        {
            if (tablet?.Properties.Specifications is not { } spec)
                return;
            if (spec.Digitizer is not { } digitizer || spec.Pen is not { } pen)
                return;

            // One line per distinct configuration: the tablet the daemon resolved and the
            // numbers every later pressure value is scaled against.
            var summary = $"TABLET name={tablet.Properties.Name} " +
                $"digitizer={digitizer.MaxX}x{digitizer.MaxY} " +
                $"penMax={pen.MaxPressure} wintabMax={WintabPressure.Max}";
            if (summary != _tabletLogged)
            {
                _tabletLogged = summary;
                WintabDiag.Write(summary);
            }

            // Wintab pressure is reported in the 0..32767 range that desktop
            // applications expect, independent of the tablet's own resolution.
            ResolvedPointer()?.Configure((int)digitizer.MaxX, (int)digitizer.MaxY, WintabPressure.Max);
        }

        private static string? _tabletLogged;
    }
}
