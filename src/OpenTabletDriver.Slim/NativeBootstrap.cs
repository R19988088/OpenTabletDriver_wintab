using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 单文件发布时，libHarfBuzzSharp / libSkiaSharp / av_libglesv2 是由 apphost 释放到
    /// %TEMP%\.net\OpenTabletDriver.Slim\&lt;hash&gt;\ 之后才装得进来的。那一步只要没发生
    /// （打包时漏了 IncludeNativeLibrariesForSelfExtract，或者 %TEMP% 被清理软件删除），
    /// 第一次 Show() 做文本排版就会抛 HarfBuzzSharp DllNotFoundException ——
    /// 典型症状就是"托盘双击、右键菜单都不出窗口"，而且进程还活着、什么提示都没有。
    ///
    /// 这里做两件事：
    ///   1. 启动时先把三个库提前装进来（早点失败，日志里能看见，不用等点托盘才发现）；
    ///   2. 把它们的实际文件拷一份到 data\native\，之后就算 %TEMP% 被清了也能从那里兜回来。
    /// </summary>
    internal static class NativeBootstrap
    {
        private static readonly string[] Names =
        {
            "libHarfBuzzSharp.dll",
            "libSkiaSharp.dll",
            "av_libglesv2.dll"
        };

        private static bool _warmed;

        /// <summary>兜底副本目录：跟其它用户数据放在一起，不会被当成临时文件清掉。</summary>
        private static string SnapshotDir => Path.Combine(AppContext.BaseDirectory, "data", "native");

        /// <summary>启动时调一次。</summary>
        internal static void Warmup()
        {
            if (_warmed)
                return;

            _warmed = true;

            var state = new List<string>();
            var paths = new List<string>();

            foreach (var name in Names)
            {
                var path = Load(name);
                state.Add(name + "=" + (path ?? "missing"));
                if (path != null && Path.IsPathRooted(path))
                    paths.Add(path);
            }

            var snapshot = Snapshot(paths);
            MainWindow.NoteTray("native: " + string.Join(" ", state) + " | snapshot=" + snapshot);
        }

        /// <summary>Show 之前再确认一次；缺的从 data\native 里按绝对路径补装。</summary>
        internal static bool EnsureLoaded()
        {
            var ok = true;

            foreach (var name in Names)
            {
                if (Load(name) != null)
                    continue;

                var path = Path.Combine(SnapshotDir, name);
                if (File.Exists(path) && LoadAbsolute(path) != null)
                    continue;

                ok = false;
            }

            return ok;
        }

        /// <summary>--nativecheck 的自检报告。</summary>
        internal static string Report()
        {
            var text = new StringBuilder();
            text.AppendLine("程序      : " + (Environment.ProcessPath ?? "?"));
            text.AppendLine("目录      : " + AppContext.BaseDirectory);
            text.AppendLine("兜底副本  : " + SnapshotDir + (Directory.Exists(SnapshotDir) ? "（有）" : "（没有）"));

            foreach (var name in Names)
            {
                var path = Load(name);
                text.AppendLine(name + " -> " + (path ?? "加载失败（文件没释放 / 不在搜索路径里）"));
            }

            try
            {
                if (Directory.Exists(SnapshotDir))
                {
                    foreach (var file in Directory.GetFiles(SnapshotDir, "*.dll"))
                        text.AppendLine("  副本: " + Path.GetFileName(file) + "  " + new FileInfo(file).Length);
                }
            }
            catch
            {
                // 副本目录读不动就只报上面那些
            }

            return text.ToString();
        }

        private static string? Load(string name)
        {
            try
            {
                // 用"按程序集解析"的这版：它和 DllImport 走同一套搜索规则，
                // 单文件释放出来的原生库才找得到（裸名字的 NativeLibrary.Load 不认那套目录）。
                if (NativeLibrary.TryLoad(name, typeof(NativeBootstrap).Assembly, null, out var handle)
                    && handle != IntPtr.Zero)
                {
                    return ModulePath(handle) ?? name;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string? LoadAbsolute(string path)
        {
            try
            {
                var handle = NativeLibrary.Load(path);
                return ModulePath(handle) ?? path;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把装进来的原生库拷一份到 data\native（大小一致就不重复拷）。</summary>
        private static string Snapshot(List<string> loadedPaths)
        {
            try
            {
                var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in loadedPaths)
                {
                    var dir = Path.GetDirectoryName(path);
                    if (dir != null)
                        dirs.Add(dir);
                }

                if (dirs.Count == 0)
                    return "no-source";

                Directory.CreateDirectory(SnapshotDir);

                var copied = 0;
                foreach (var dir in dirs)
                {
                    foreach (var name in Names)
                    {
                        var src = Path.Combine(dir, name);
                        if (!File.Exists(src))
                            continue;

                        var dst = Path.Combine(SnapshotDir, name);
                        if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length)
                            continue;

                        File.Copy(src, dst, true);
                        copied++;
                    }
                }

                return copied == 0 ? "unchanged" : "copied=" + copied;
            }
            catch (Exception ex)
            {
                return "fail:" + ex.GetType().Name;
            }
        }

        private static string? ModulePath(IntPtr module)
        {
            try
            {
                var buffer = new StringBuilder(1024);
                var len = GetModuleFileNameW(module, buffer, buffer.Capacity);
                return len == 0 ? null : buffer.ToString(0, (int)len);
            }
            catch
            {
                return null;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameW(IntPtr module, StringBuilder name, int size);
    }
}
