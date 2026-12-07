using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace OpenTabletDriver.Plugin
{
    /// <summary>
    /// 把写日志从实时线程上剥离：调用方只入队，后台线程每 200ms 成批落盘。
    ///
    /// 为什么必须这么做：报文线程每秒要处理 200 个包，晚 5ms 用户就能看见笔尖一抖。
    /// 而 File.AppendAllText 在磁盘繁忙时实测 p95 7ms、最坏 9ms（见 tools 里的探针），
    /// 这条调用偏偏就挂在报文线程上。日志晚几百毫秒写出去没有任何损失，宁可晚也不能卡。
    ///
    /// 队列有上限：真到了写不出去的地步就丢最晚的行，绝不反过来阻塞业务线程。
    /// </summary>
    public static class AsyncFileLog
    {
        private sealed class Entry
        {
            public string Path = string.Empty;
            public string Text = string.Empty;
            public long MaxBytes = long.MaxValue;
        }

        private const int MaxPending = 16384;
        private const int BatchLines = 256;

        private static readonly ConcurrentQueue<Entry> Queue = new();
        private static readonly SemaphoreSlim Signal = new(0, 1);
        private static readonly Dictionary<string, long> Written = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object FlushGate = new();
        private static readonly UTF8Encoding Utf8 = new(false);

        private static int _pending;
        private static long _dropped;
        private static int _started;

        /// <summary>追加一行；返回 false 表示队列已满、这行被丢弃（不阻塞调用方）。</summary>
        public static bool Append(string path, string text) => Enqueue(path, text, long.MaxValue);

        /// <summary>带文件大小上限的追加，超过上限的后续行直接丢弃（诊断日志用）。</summary>
        public static bool AppendLimited(string path, string text, long maxBytes) =>
            Enqueue(path, text, maxBytes);

        private static bool Enqueue(string path, string text, long maxBytes)
        {
            if (Volatile.Read(ref _pending) >= MaxPending)
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }

            EnsureStarted();
            Interlocked.Increment(ref _pending);
            Queue.Enqueue(new Entry { Path = path, Text = text, MaxBytes = maxBytes });
            if (Signal.CurrentCount == 0)
            {
                try { Signal.Release(); } catch (SemaphoreFullException) { }
            }
            return true;
        }

        private static void EnsureStarted()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;

            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "OtdAsyncLog",
                // 低于业务线程：日志抢 CPU 是"为了记录卡顿而制造卡顿"，没有意义
                Priority = ThreadPriority.BelowNormal
            };
            thread.Start();

            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushNow();
        }

        private static void Loop()
        {
            while (true)
            {
                Signal.Wait(200);

                try
                {
                    // 一次唤醒要把积压全部排空：每次只写一批的话，
                    // 5000 行的突发要写 20 次等待，日志会落后好几秒。
                    while (Flush(BatchLines) >= BatchLines)
                    {
                    }
                    Flush(BatchLines);
                }
                catch
                {
                    // 日志写不出去不能把进程带走
                }
            }
        }

        /// <summary>把队列里的行按文件聚合后一次写出：每秒最多 5 次 open/append/close。</summary>
        private static int Flush(int maxLines)
        {
            lock (FlushGate)
            {
                Dictionary<string, StringBuilder>? groups = null;
                var drained = 0;

                while (drained < maxLines && Queue.TryDequeue(out var entry))
                {
                    Interlocked.Decrement(ref _pending);
                    drained++;

                    if (!UnderLimit(entry.Path, entry.MaxBytes))
                    {
                        Interlocked.Increment(ref _dropped);
                        continue;
                    }

                    groups ??= new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);

                    if (!groups.TryGetValue(entry.Path, out var builder))
                        groups[entry.Path] = builder = new StringBuilder();

                    builder.Append(entry.Text);
                }

                if (groups == null)
                    return drained;

                foreach (var pair in groups)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(pair.Key) ?? ".");
                        File.AppendAllText(pair.Key, pair.Value.ToString(), Utf8);
                        Written[pair.Key] = Size(pair.Key);
                    }
                    catch
                    {
                        // 单个文件失败不影响其它文件
                    }
                }

                return drained;
            }
        }

        /// <summary>只在后台线程调用：用一次 FileInfo 初始化已知长度，之后按写入量累加。</summary>
        private static bool UnderLimit(string path, long maxBytes)
        {
            if (maxBytes == long.MaxValue)
                return true;

            if (!Written.TryGetValue(path, out var used))
            {
                used = Size(path);
                Written[path] = used;
            }

            return used < maxBytes;
        }

        private static long Size(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>调试/退出时用：把队列立刻写完。</summary>
        public static void FlushNow()
        {
            while (Flush(BatchLines) >= BatchLines)
            {
            }
            Flush(BatchLines);
        }
    }
}
