using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenTabletDriver.Plugin;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 主窗口：系统自带的标题栏 + 左右两栏（左侧导航，右侧页面）。
    /// 标题栏、圆角、投影都交给系统，应用只负责内容。
    /// </summary>
    public sealed class MainWindow : Window
    {
        private readonly SlimHost _host = new();

        private readonly TextBlock _tabletLine = new();
        private readonly TextBlock _outputLine = new();
        private readonly TextBlock _wintabLine = new();
        private readonly ToggleSwitch _autoStart = new();
        private readonly ContentControl _pageHost = new();
        private readonly StackPanel _nav = new();

        private readonly Dictionary<string, Control> _pages = new();
        private readonly Dictionary<string, Border> _navItems = new();

        private bool _outputStarted;
        /// <summary>首次显示才算真正完成初始化（从托盘唤回不算）。</summary>
        private bool _bootstrapped;
        private bool _installing;
        private TrayIcon? _tray;
        /// <summary>自己实现的托盘项（优先用它）。</summary>
        private NativeTray? _ntray;
        /// <summary>托盘菜单里的“退出”才让它真的走 Closing 的退出路径。</summary>
        private bool _quitting;

        public MainWindow()
        {
            Title = "OTD Slim";
            Width = 660;
            Height = 720;
            MinWidth = 640;
            MinHeight = 600;
            CanResize = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Palette.WindowBrush;

            if (Program.StartupHidden)
            {
                // 静默启动：窗口一次都不显示（不 Show，所以不会闪），只在托盘里活着。
                // 真正被叫出来时（托盘/双击 exe）先摆到屏幕中央再 Show。
                WindowStartupLocation = WindowStartupLocation.Manual;
                _needsReposition = true;
            }

            // 窗口和托盘共用同一张图：有随包 data\tray.ico 就用它，单文件部署时退回内嵌那份
            var icon = AppIcon();
            if (icon != null)
                Icon = icon;

            // 全局热键钩子要在建页面之前起来，页面拿的是同一份配置
            // 自启项的路径永远跟当前 exe 走，换版本后不会还指向旧目录
            StartupAuto.EnsurePath();
            HotkeyEngine.Start();

            Content = BuildShell();
            ShowPage(Program.StartupPage ?? "输入");
            EnsureTrayIconPromoted();
            CreateTray();

            // 托盘见不着的时候，再双击一次 exe 也能把窗口叫回来：那份实例监听这个管道，
            // 收到请求就 ShowFromTray（本进程是后开的，由它自己去退出）。
            Instances.StartShowListener(() => Dispatcher.UIThread.Post(ShowFromTray));
            Instances.StartShowRequestWatcher(() => Dispatcher.UIThread.Post(ShowFromTray));

            // Explorer 是"托盘项注册之后"才写 NotifyIconSettings 的，启动那一刻通常还没有记录，
            // 所以单次检查经常扑空；这里按 1s / 4s / 10s 补三刀，一旦改成常显就把图标重挂一次。
            _ = SchedulePromotion(1000);
            _ = SchedulePromotion(4000);
            _ = SchedulePromotion(10000);

            _host.StateChanged += () => Dispatcher.UIThread.Post(Refresh);

            Activated += (_, _) =>
            {
                WindowTheme.ApplyTitleBar(PlatformHandle());
                ApplyNativeWindowIcon(PlatformHandle());
            };

            Opened += (_, _) =>
            {
                // 标题栏颜色要在窗口真正显示后设一次，Avalonia 应用主题时可能在 Created 阶段改回去，
                // 所以再挂一个延迟回调补一刀。
                WindowTheme.ApplyTitleBar(PlatformHandle());
                ApplyNativeWindowIcon(PlatformHandle());
                Avalonia.Threading.DispatcherTimer.RunOnce(
                    () => WindowTheme.ApplyTitleBar(PlatformHandle()),
                    TimeSpan.FromMilliseconds(250));

                // 初始化只做一次。静默启动时窗口根本没显示过，初始化由 App 主动调 Bootstrap() 完成；
                // 从托盘唤回会再触发一次 Opened，这里就什么都不用做。
                Bootstrap();
            };

            // 关闭必须保证进程真的退出：释放设备可能卡住（USB 读阻塞），
            // 一旦卡住就变成"关不掉的后台进程"，所以 300ms 后无条件强退。
            Closing += (_, e) =>
            {
                // 点 X 只是收进托盘：驱动、全局钩子和设备都得继续跑，
                // 真正退出只有托盘菜单里的“退出”。
                if (!_quitting)
                {
                    if (_ntray != null || _tray != null)
                    {
                        e.Cancel = true;
                        Hide();
                        return;
                    }

                    // 托盘没建起来就别藏了：藏了就再也没法把窗口叫回来，
                    // 用户会看到"点 X 之后进程还在"
                    _quitting = true;
                }

                try { _tray?.Dispose(); } catch { }
                try { _ntray?.Dispose(); } catch { }

                new System.Threading.Thread(() =>
                {
                    Program.Trace("quit", "托盘退出 / 关闭窗口");
                    System.Threading.Thread.Sleep(300);
                    Environment.Exit(0);
                })
                {
                    IsBackground = true
                }.Start();

                try
                {
                    _host.Dispose();
                }
                catch
                {
                    // 释放失败不影响退出
                }
            };

            var tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            tick.Tick += (_, _) => Refresh();
            tick.Start();

            Refresh();
        }

        /// <summary>
        /// 延迟再补一次"常显"。改成常显之后要把托盘项关掉再打开，
        /// 因为 Explorer 只在注册托盘项的那一刻读 IsPromoted，光改注册表它不会立刻重排。
        /// </summary>
        private bool SchedulePromotion(int delayMs)
        {
            try
            {
                DispatcherTimer.RunOnce(() =>
                {
                    // 自己实现的托盘不经过 Avalonia，没有"重挂一次"的开关，只补注册表
                    var native = _ntray != null;
                    if ((!native && _tray == null) || _promotionDone)
                        return;

                    if (!EnsureTrayIconPromoted())
                        return;

                    _promotionDone = true;

                    if (native)
                    {
                        NoteTray("promoted: 已把托盘项设为常显（下次 Explorer 读到即生效）");
                        return;
                    }

                    try
                    {
                        _tray!.IsVisible = false;
                        DispatcherTimer.RunOnce(() =>
                        {
                            if (_tray != null)
                                _tray.IsVisible = true;
                        }, TimeSpan.FromMilliseconds(350));
                    }
                    catch
                    {
                        // 重挂失败就算了，图标还在（只是可能躺在"隐藏的图标"里）
                    }
                }, TimeSpan.FromMilliseconds(delayMs));

                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool _promotionDone;

        /// <summary>
        /// Win11 默认把新出现的托盘图标塞进"隐藏的图标"里（任务栏上一个空位，看不到图）。
        /// 系统在第一次注册托盘项后会在 HKCU\Control Panel\NotifyIconSettings 下按 exe 路径建一条记录，
        /// 把 IsPromoted 置 1 就是"显示在任务栏上"。
        /// 返回值：这次有没有真的改到东西（调用方据此决定要不要把图标重挂一次）。
        /// </summary>
        private static bool EnsureTrayIconPromoted()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            var changed = false;

            try
            {
                var exe = Environment.ProcessPath;
                if (exe == null)
                    return false;

                using var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Control Panel\NotifyIconSettings", writable: true);
                if (settings == null)
                    return false;

                foreach (var name in settings.GetSubKeyNames())
                {
                    using var entry = settings.OpenSubKey(name, writable: true);
                    var path = entry?.GetValue("ExecutablePath") as string;
                    if (path == null || !string.Equals(path, exe, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var promoted = entry!.GetValue("IsPromoted");
                    if (promoted is int value && value == 1)
                        continue;

                    entry.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    changed = true;
                }
            }
            catch
            {
                // 注册表动不了就算了，图标顶多落在"隐藏的图标"里
            }

            return changed;
        }

        /// <summary>窗口/托盘图标：优先读随包的 data\tray.png，没有就用代码画一个。</summary>
        /// <remarks>
        /// 这里刻意不再读 .ico：Avalonia 解码图片走 Skia，而 Skia 不支持 ICO 这种 Windows 专用格式，
        /// `new WindowIcon("data\\tray.ico")` 会直接抛异常。旧实现把异常吞掉、返回 null，
        /// 于是 TrayIcon 虽然建出来了但没有图标 —— Windows 里就是一个看不见的空托盘项，
        /// 表现就是"缩到托盘之后哪都找不到"。
        /// </remarks>
        internal static WindowIcon? AppIcon()
        {
            try
            {
                var path = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "tray.png");
                if (System.IO.File.Exists(path))
                {
                    LastIconSource = "data/tray.png";
                    return new WindowIcon(path);
                }
            }
            catch
            {
                // 文件坏了就往下走，用代码画的
            }

            try
            {
                LastIconSource = "generated";
                using var png = DrawGlyph();
                return new WindowIcon(png);
            }
            catch (Exception ex)
            {
                LastIconSource = "none: " + ex.GetType().Name;
                return null;
            }
        }

        /// <summary>最近一次用的图标来源，写进 data\tray.log 便于下次排查。</summary>
        internal static string LastIconSource = "none";

        /// <summary>代码画出来的托盘图标（32×32 PNG）：深色圆角底 + 一支斜放的笔。</summary>
        private static System.IO.Stream DrawGlyph()
        {
            const int size = 32;
            var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new PixelSize(size, size),
                new Vector(96, 96));

            using (var ctx = bitmap.CreateDrawingContext())
            {
                ctx.DrawRectangle(
                    new SolidColorBrush(Color.FromRgb(0x24, 0x27, 0x2E)),
                    null,
                    new Rect(1, 1, size - 2, size - 2),
                    7,
                    7);

                // 笔杆（白）+ 笔尖（浅蓝），斜着放，16px 缩小后也能认出是一支笔
                var shaft = new Pen(Brushes.White, 3.4);
                ctx.DrawLine(shaft, new Point(7.5, 24.5), new Point(19.5, 12.5));
                var nib = new Pen(new SolidColorBrush(Color.FromRgb(0x8F, 0xD3, 0xFF)), 3.4);
                ctx.DrawLine(nib, new Point(19.5, 12.5), new Point(24.5, 7.5));
            }

            var png = new System.IO.MemoryStream();
            bitmap.Save(png);
            png.Position = 0;
            return png;
        }

        /// <summary>
        /// 窗口图标交给 Windows 自己解 .ico（Avalonia 那条路解不动 ICO），
        /// 和托盘、资源管理器里看到的保持同一张图。成功后就不再重复设。
        /// </summary>
        private void ApplyNativeWindowIcon(object? platformHandle)
        {
            if (_windowIconApplied)
                return;

            try
            {
                if (platformHandle is not Avalonia.Platform.IPlatformHandle handle)
                    return;

                var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "tray.ico");
                if (!System.IO.File.Exists(ico))
                    ico = Environment.ProcessPath ?? string.Empty;

                if (WindowIconNative.Apply(handle.Handle, ico))
                    _windowIconApplied = true;
            }
            catch
            {
                // 设不上就用 Avalonia 那个（或系统默认），不影响功能
            }
        }

        private bool _windowIconApplied;

        /// <summary>托盘诊断：每次启动都留一行，出现"看不到图标"时先看这里。</summary>
        internal static void NoteTray(string text)
        {
            try
            {
                var log = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "tray.log");
                System.IO.File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss") + " " + text + Environment.NewLine);
            }
            catch
            {
                // 连日志都写不出来就算了
            }
        }

        /// <summary>
        /// 自己实现的托盘项。图标直接用随包的 data\tray.ico —— .ico 是 Windows 原生格式，
        /// LoadImage 解得动，不经过 Skia；注册完还会回读一次图标矩形验证。
        /// </summary>
        private bool CreateNativeTray()
        {
            var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "tray.ico");
            if (!System.IO.File.Exists(ico))
                ico = Environment.ProcessPath ?? string.Empty;

            try
            {
                var tray = new NativeTray(ico);
                tray.Open += () => Dispatcher.UIThread.Post(ShowFromTray);
                tray.Restart += () => Dispatcher.UIThread.Post(RestartDriver);
                tray.Quit += () => Dispatcher.UIThread.Post(QuitFromTray);

                if (tray.Start())
                {
                    _ntray = tray;
                    NoteTray("tray(native): " + tray.Status + " ico=" + ico);
                    return true;
                }

                NoteTray("tray(native) 没挂上：" + tray.Status + " → 退回 Avalonia");
                tray.Dispose();
            }
            catch (Exception ex)
            {
                NoteTray("tray(native) 异常：" + ex.GetType().Name + " → 退回 Avalonia");
            }

            return false;
        }

        private void CreateTray()
        {
            // 先上自己实现的那份（Shell_NotifyIcon）：能回读图标矩形，出了问题有话说。
            // Avalonia 的 TrayIcon 在这台机器上"建得出来、托盘里没有"，且不留任何线索，只作退路。
            if (CreateNativeTray())
                return;

            try
            {
                // 图标要在 IsVisible 之前给：Windows 是先 Add 一次托盘项再改图标，
                // 顺序反过来会出现"托盘有个空位但看不见图"的情况
                var windowIcon = AppIcon();
                if (windowIcon == null)
                {
                    // 没有图标就干脆不建托盘项：建了也只是一个看不见的空位，
                    // 用户点不到、也关不掉。此时点 X 走直接退出，再双击 exe 重新打开。
                    NoteTray("tray skipped: 没有可用图标");
                    return;
                }

                _tray = new TrayIcon { ToolTipText = "OTD Slim" };
                _tray.Icon = windowIcon;

                var open = new NativeMenuItem("打开面板");
                open.Click += (_, _) => ShowFromTray();
                var restart = new NativeMenuItem("重启驱动");
                restart.Click += (_, _) => RestartDriver();
                var quit = new NativeMenuItem("退出");
                quit.Click += (_, _) => QuitFromTray();

                var menu = new NativeMenu();
                menu.Add(open);
                menu.Add(restart);
                menu.Add(new NativeMenuItemSeparator());
                menu.Add(quit);
                _tray.Menu = menu;

                // 左键单击直接开窗口。以前只有右键菜单，用户点了图标没反应，
                // 就会觉得"缩到托盘之后彻底找不回来了"。
                try
                {
                    _tray.Clicked += (_, _) => ShowFromTray();
                }
                catch
                {
                    // 不同 Avalonia 版本事件签名有差异，挂不上就只留右键菜单
                }

                _tray.IsVisible = true;

                bool iconSet;
                try { iconSet = _tray.Icon != null; } catch { iconSet = false; }

                NoteTray($"tray: icon={LastIconSource} iconSet={iconSet} isVisible={_tray.IsVisible}");
            }
            catch (Exception ex)
            {
                // 托盘建不出来不影响主功能，只是点 X 之后没法再唤回窗口；
                // 把原因留在 data\tray.log 里，省得下次又只能猜
                _tray = null;
                NoteTray("tray FAILED: " + ex);
            }
        }

        private void ShowFromTray()
        {
            // 静默启动的窗口还从没显示过，这时改回"屏幕居中"跟普通启动的观感完全一致
            if (_needsReposition)
            {
                _needsReposition = false;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            // 原生库不全时 Show() 会在文本排版里抛 DllNotFoundException（HarfBuzzSharp），
            // 窗口一个像素都出不来。先补齐再显示，补不上也要在 tray.log 里留下原因。
            if (!NativeBootstrap.EnsureLoaded())
                NoteTray("open: 原生库仍缺失，窗口可能显示不出来（用 --nativecheck 看详情）");

            try
            {
                Show();

                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;

                // 从隐藏/托盘回来时窗口常常"显示了但没到前台"（Windows 的前台锁），
                // 上下一拨 Topmost 是最省事的抢焦点办法，比反复 Activate 有效。
                try
                {
                    Topmost = true;
                    Topmost = false;
                }
                catch
                {
                    // 个别平台不支持 Topmost 就算了
                }

                Activate();

                try { WindowTheme.ApplyTitleBar(PlatformHandle()); } catch { }

                NoteTray($"open: shown visible={IsVisible} state={WindowState} bounds={Bounds}");
            }
            catch (Exception ex)
            {
                NoteTray("open FAILED: " + ex.GetType().Name + ": " + ex.Message);

                // 显示到一半被打断时 Avalonia 已经把窗口标成可见，先收回去，
                // 下一次点托盘还能干净地重来一遍
                try { Hide(); } catch { }
            }
        }

        /// <summary>
        /// 初始化（检测设备 + 起输出）。正常启动由第一次 Opened 触发；
        /// 静默启动时窗口不显示、Opened 也不会来，由 App 主动调一次。
        /// 幂等：从托盘唤回窗口会再触发 Opened，不会重复检测（重开 HID 流会让笔断一拍）。
        /// </summary>
        internal void Bootstrap()
        {
            if (_bootstrapped)
                return;

            _bootstrapped = true;
            _ = BootstrapCore();
        }

        private async System.Threading.Tasks.Task BootstrapCore()
        {
            try
            {
                // 旧版 OTD 的自启项会和这套驱动打架，检测到就清掉
                if (StartupAuto.HasLegacy())
                    StartupAuto.CleanLegacy();

                await _host.DetectAsync();
                if (!_outputStarted)
                {
                    _outputStarted = true;
                    _host.StartOutput();
                }
            }
            catch (Exception ex)
            {
                Program.Trace("bootstrap", ex.ToString());
            }

            Refresh();
        }

        private void QuitFromTray()
        {
            _quitting = true;
            Close();
        }

        /// <summary>
        /// 托盘菜单"重启驱动"：放掉设备重新接上，进程和窗口都不动。
        /// 重活（重新枚举 + 重开 HID 流）扔到后台线程，别把界面卡住。
        /// </summary>
        private void RestartDriver()
        {
            if (_restarting)
            {
                NoteTray("重启驱动：上一次还没跑完，忽略");
                return;
            }

            _restarting = true;
            NoteTray("重启驱动：开始");

            System.Threading.Tasks.Task.Run(() =>
            {
                var state = "失败";
                try
                {
                    state = _host.RestartDriver();
                }
                catch (Exception ex)
                {
                    state = "异常：" + ex.GetType().Name;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    _restarting = false;
                    NoteTray("重启驱动：完成（" + state + "）");
                    Refresh();
                });
            });
        }

        private bool _restarting;
        /// <summary>静默启动时窗口还没摆过位置，第一次被叫出来时要先摆到屏幕中央。</summary>
        private bool _needsReposition;

        private Control BuildShell()
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("176,*") };
            grid.Children.Add(BuildSidebar());

            // 原生滚动条不要：改成自绘的圆角细条（无箭头、不缩窄、宽 6 = 最宽的一半、离右边 10）
            var scroll = new ScrollViewer
            {
                Content = _pageHost,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden
            };

            // 正文右侧仍留 58，滚动条本身占掉 6 + 10
            _pageHost.Margin = new Thickness(0, 0, 42, 0);

            var thumb = new Border
            {
                Width = 6,
                CornerRadius = new CornerRadius(3),
                Background = Palette.InkDimBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var bar = new Panel
            {
                Width = 6,
                Margin = new Thickness(0, 0, 10, 0),
                ClipToBounds = true
            };
            bar.Children.Add(thumb);

            var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            body.Children.Add(scroll);
            Grid.SetColumn(bar, 1);
            body.Children.Add(bar);

            void SyncBar()
            {
                var extent = scroll.Extent.Height;
                var viewport = scroll.Viewport.Height;
                thumb.IsVisible = extent > viewport + 0.5 && viewport > 0;
                if (!thumb.IsVisible)
                    return;

                var track = bar.Bounds.Height;
                var height = Math.Max(28, track * viewport / extent);
                thumb.Height = height;

                var max = extent - viewport;
                var travel = Math.Max(0, track - height);
                var y = max > 0 ? scroll.Offset.Y / max * travel : 0;
                thumb.Margin = new Thickness(0, y, 0, 0);
            }

            scroll.ScrollChanged += (_, _) => SyncBar();
            bar.SizeChanged += (_, _) => SyncBar();
            scroll.LayoutUpdated += (_, _) => SyncBar();

            var dragging = false;
            var dragStartY = 0.0;
            var dragStartOffset = 0.0;

            thumb.PointerPressed += (_, e) =>
            {
                dragging = true;
                dragStartY = e.GetPosition(bar).Y;
                dragStartOffset = scroll.Offset.Y;
                e.Pointer.Capture(thumb);
                e.Handled = true;
            };
            thumb.PointerMoved += (_, e) =>
            {
                if (!dragging)
                    return;

                var max = scroll.Extent.Height - scroll.Viewport.Height;
                var travel = bar.Bounds.Height - thumb.Bounds.Height;
                if (max <= 0 || travel <= 0)
                    return;

                var y = dragStartOffset + (e.GetPosition(bar).Y - dragStartY) / travel * max;
                scroll.Offset = new Vector(scroll.Offset.X, Math.Clamp(y, 0, max));
            };
            thumb.PointerReleased += (_, e) =>
            {
                dragging = false;
                e.Pointer.Capture(null);
            };
            thumb.PointerEntered += (_, _) => thumb.Background = Palette.InkSoftBrush;
            thumb.PointerExited += (_, _) => thumb.Background = Palette.InkDimBrush;

            var content = new Border
            {
                Background = Palette.WindowBrush,
                Padding = new Thickness(50, 20, 0, 16),
                Child = body
            };
            Grid.SetColumn(content, 1);
            grid.Children.Add(content);

            return grid;
        }

        private Control BuildSidebar()
        {
            _nav.Spacing = 2;
            _nav.Margin = new Thickness(12, 14, 12, 0);

            foreach (var name in new[] { "输入", "区域映射", "按键", "附加", "设备", "关于" })
            {
                var item = NavItem(name, name is "输入" or "区域映射" or "按键" or "附加");
                _navItems[name] = item;
                _nav.Children.Add(item);
            }

            // 侧栏底部：开机自启开关 + Wintab32.dll 安装状态
            var extras = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(22, 0, 16, 12)
            };
            extras.Children.Add(BuildAutoStartRow());
            extras.Children.Add(BuildWintabRow());

            _tabletLine.FontSize = 11;
            _tabletLine.Foreground = Palette.InkDimBrush;
            _tabletLine.TextTrimming = TextTrimming.CharacterEllipsis;

            _outputLine.FontSize = 11;
            _outputLine.Foreground = Palette.InkDimBrush;

            var status = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(22, 0, 16, 16)
            };
            status.Children.Add(_tabletLine);
            status.Children.Add(_outputLine);

            var dock = new DockPanel();
            DockPanel.SetDock(status, Dock.Bottom);
            dock.Children.Add(status);
            DockPanel.SetDock(extras, Dock.Bottom);
            dock.Children.Add(extras);
            dock.Children.Add(_nav);

            return new Border
            {
                Background = Palette.SidebarBrush,
                BorderBrush = Palette.SeparatorBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Child = dock
            };
        }

        private Control BuildAutoStartRow()
        {
            var label = new TextBlock
            {
                Text = "开机自启",
                FontSize = 11,
                Foreground = Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center
            };

            _autoStart.IsChecked = StartupAuto.IsEnabled();
            _autoStart.OnContent = string.Empty;
            _autoStart.OffContent = string.Empty;
            _autoStart.MinWidth = 36;
            _autoStart.VerticalAlignment = VerticalAlignment.Center;
            _autoStart.HorizontalAlignment = HorizontalAlignment.Right;

            _autoStart.PropertyChanged += (_, e) =>
            {
                if (e.Property != ToggleSwitch.IsCheckedProperty)
                    return;

                StartupAuto.SetEnabled(_autoStart.IsChecked == true);
            };

            var row = new DockPanel();
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            row.Children.Add(_autoStart);
            return row;
        }

        private Control BuildWintabRow()
        {
            _wintabLine.FontSize = 11;
            _wintabLine.TextWrapping = TextWrapping.Wrap;
            _wintabLine.Cursor = new Cursor(StandardCursorType.Hand);

            var item = new Border
            {
                Background = Brushes.Transparent,
                Child = _wintabLine
            };
            item.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                if (WintabSetup.Detect() == WintabState.Ours)
                    return;

                _wintabLine.Text = "正在安装… 请在系统弹窗里允许";
                _wintabLine.Foreground = Palette.AccentBrush;
                _installing = true;

                // 提权复制要等 UAC，放后台跑；完成后无论成败都把这一行刷成真实状态
                System.Threading.Tasks.Task.Run(() => WintabSetup.Install())
                    .ContinueWith(task => Dispatcher.UIThread.Post(() =>
                    {
                        _installing = false;
                        Refresh();

                        if (WintabSetup.Detect() != WintabState.Ours)
                        {
                            _wintabLine.Text = task.Result.Message;
                            _wintabLine.Foreground = Palette.AccentBrush;
                        }

                        // 强制重排一次，避免文本变了但这一行没重画
                        _wintabLine.InvalidateMeasure();
                        _wintabLine.InvalidateVisual();
                    }));
            };

            return item;
        }

        private Border NavItem(string name, bool enabled)
        {
            var text = new TextBlock
            {
                Text = name,
                FontSize = 13,
                Foreground = enabled ? Palette.InkSoftBrush : Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };

            var item = new Border
            {
                Height = 34,
                CornerRadius = new CornerRadius(6),
                Background = Brushes.Transparent,
                Child = text
            };

            if (enabled)
            {
                item.Cursor = new Cursor(StandardCursorType.Hand);
                item.PointerPressed += (_, e) =>
                {
                    ShowPage(name);
                    e.Handled = true;
                };
            }

            return item;
        }

        private IntPtr PlatformHandle() => TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        private void ShowPage(string name)
        {
            // 旧命令行参数/旧界面文案还可能传「压力」，统一归到「输入」
            if (name == "压力")
                name = "输入";

            foreach (var pair in _navItems)
            {
                var enabled = pair.Key is "输入" or "区域映射" or "按键" or "附加";
                var selected = pair.Key == name;
                pair.Value.Background = selected ? Palette.SelectedBrush : Brushes.Transparent;

                if (pair.Value.Child is TextBlock label)
                {
                    label.Foreground = selected
                        ? Palette.InkBrush
                        : enabled ? Palette.InkSoftBrush : Palette.InkDimBrush;
                }
            }

            _pageHost.Content = PageFor(name);
        }

        private Control PageFor(string name)
        {
            if (_pages.TryGetValue(name, out var cached))
                return cached;

            Control page = name switch
            {
                "输入" => new InputPage(_host),
                "压力" => new InputPage(_host), // 旧参数别名，内容与「输入」页相同
                "区域映射" => new MappingPage(_host),
                "绘制区域" => new MappingPage(_host), // 旧名字保留
                "映射" => new MappingPage(_host), // 旧参数别名
                "按键" => new ButtonsPage(_host),
                "附加" => new TweaksPage(_host),
                _ => Placeholder(name)
            };

            _pages[name] = page;
            return page;
        }

        private static Control Placeholder(string name) => new TextBlock
        {
            Text = $"「{name}」这一页还没做",
            FontSize = 13,
            Foreground = Palette.InkDimBrush,
            Margin = new Thickness(0, 4, 0, 0)
        };

        private void Refresh()
        {
            _tabletLine.Text = _host.TabletName;
            _outputLine.Text = _host.OutputState.Split('·')[0].Trim();

            try
            {
                if (_installing)
                    return;

                var state = WintabSetup.Detect();
                _wintabLine.Text = WintabSetup.Describe(state);
                _wintabLine.Foreground = state == WintabState.Ours ? Palette.InkDimBrush : Palette.AccentBrush;
            }
            catch
            {
                // 检测出错（比如文件被占用）不该拖垮整个刷新
            }

            if (_autoStart.IsChecked != StartupAuto.IsEnabled())
                _autoStart.IsChecked = StartupAuto.IsEnabled();
        }
    }
}
