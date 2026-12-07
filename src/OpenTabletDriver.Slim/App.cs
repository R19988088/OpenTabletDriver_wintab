using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace OpenTabletDriver.Slim
{
    internal sealed class App : Application
    {
        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Light;
            Styles.Add(new FluentTheme());
        }

        public override void OnFrameworkInitializationCompleted()
        {
            // UI 线程上的异常默认会把进程带走。这个程序是要常驻的
            // （关屏、拔板子、设备重挂都不该让它退出），所以记一条日志后继续跑。
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                Program.Trace("ui-exception", e.Exception?.ToString() ?? "unknown");
            };

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var window = new MainWindow();

                // 点 X 只隐藏到托盘，窗口没了不能顺手把进程带走
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                if (Program.StartupHidden)
                {
                    // 静默启动：不挂成 MainWindow，lifetime 就不会自动 Show 它 —— 开机/看护拉起时
                    // 一个像素的窗口都不出现。窗口对象自己留着（托盘、钩子、设备都在它身上），
                    // 初始化由我们自己叫起来；之后托盘点击 / 双击 exe 再 Show。
                    Hidden = window;
                    Avalonia.Threading.Dispatcher.UIThread.Post(window.Bootstrap);
                }
                else
                {
                    desktop.MainWindow = window;
                }
            }

            base.OnFrameworkInitializationCompleted();
        }

        /// <summary>静默启动时那个"没显示但活着"的主窗口。</summary>
        internal static MainWindow? Hidden;
    }
}
