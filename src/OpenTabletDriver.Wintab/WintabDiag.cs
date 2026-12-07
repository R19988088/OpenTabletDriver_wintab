using System;
using System.IO;
using OpenTabletDriver.Plugin;

namespace OpenTabletDriver.Wintab
{
    /// <summary>
    /// Plain-text diagnostics for the pressure chain, written to
    /// <c>%LOCALAPPDATA%\OTDWintab\otd-wintab-&lt;pid&gt;.log</c>.
    ///
    /// The Wintab32 shim already logs what it does with each packet, but nothing recorded
    /// what this plugin received from the tablet or how much pressure it published. Without
    /// both halves, "no pressure in the application" cannot be told apart from "OTD never
    /// saw pressure" or "the shared ring was never created". One small text file per OTD
    /// process is enough to answer all three, and it survives the tab being closed.
    ///
    /// 注意：调用方是报文线程（STAT 每秒一行），所以这里只入队，落盘交给
    /// <see cref="AsyncFileLog"/>。同步 AppendAllText 在磁盘忙的时候会卡住整条笔的链路。
    /// </summary>
    internal static class WintabDiag
    {
        private const long MaxBytes = 4L * 1024 * 1024;

        private static readonly object Gate = new();
        private static string? path;
        private static bool resolved;

        private static string? LogPath()
        {
            lock (Gate)
            {
                if (resolved)
                    return path;

                resolved = true;
                try
                {
                    var dir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                    if (string.IsNullOrEmpty(dir))
                        return path = null;

                    var folder = Path.Combine(dir!, "OTDWintab");
                    Directory.CreateDirectory(folder);
                    path = Path.Combine(folder, $"otd-wintab-{Environment.ProcessId}.log");
                }
                catch
                {
                    path = null;
                }

                return path;
            }
        }

        public static void Write(string message)
        {
            var target = LogPath();
            if (target == null)
                return;

            try
            {
                var stamp = Environment.TickCount64;
                // 4MB 上限由 AsyncFileLog 在后台线程按已写字节数判断，超了就丢后续行
                AsyncFileLog.AppendLimited(target, $"{stamp,10} {message}\n", MaxBytes);
            }
            catch
            {
                // Diagnostics must never break the output path.
            }
        }

        public static void Write(string message, Exception ex) =>
            Write($"{message}: {ex.GetType().Name}: {ex.Message}");
    }
}
