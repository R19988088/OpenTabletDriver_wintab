using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Devices;
using OpenTabletDriver.Plugin.Tablet;

namespace OpenTabletDriver.Devices
{
    public class DeviceReader<T> : IDisposable where T : class, IDeviceReport
    {
        public DeviceReader(IDeviceEndpoint endpoint, IReportParser<T> reportParser)
        {
            Endpoint = endpoint;
            Parser = reportParser ?? throw new ArgumentNullException(nameof(reportParser));
            workerThread = new Thread(Main)
            {
                Name = "OpenTabletDriver Device Reader",
                IsBackground = true,
                // Highest 只是兜底；真正有用的是 Main() 里的 MMCSS 登记。
                // 两者叠加：MMCSS 负责"满载时按周期拿到 CPU"，Highest 负责
                // 配置文件之外的普通抢占（例如别的进程开了一堆 AboveNormal 线程）。
                Priority = ThreadPriority.Highest
            };
        }

        private readonly Thread workerThread;
        private bool initialized, connected;

        /// <summary>
        /// The device endpoint in which is reporting data in the <see cref="ReportStream"/>.
        /// </summary>
        public IDeviceEndpoint Endpoint { protected set; get; }

        /// <summary>
        /// The raw device endpoint report stream.
        /// </summary>
        public IDeviceEndpointStream? ReportStream { protected set; get; }

        /// <summary>
        /// The <see cref="IReportParser{T}"/> in which the device reports will be parsed with.
        /// </summary>
        public IReportParser<T> Parser { private set; get; }

        /// <summary>
        /// Whether to make an extra cloned report with data left unmodified.
        /// </summary>
        public bool RawClone { set; get; }

        /// <summary>
        /// Invoked when a new report comes in from the device.
        /// </summary>
        public event EventHandler<T>? Report;

        /// <summary>
        /// Invoked when a new report comes in from the device.
        /// </summary>
        /// <remarks>
        /// This will only be invoked when <see cref="RawClone"/> is set to true.
        /// This report is not meant in any way to be modified, as it is supposed to represent the original data.
        /// </remarks>
        public event EventHandler<T>? RawReport;

        /// <summary>
        /// Whether the device is actively emitting reports and being parsed.
        /// </summary>
        public bool Connected
        {
            protected set
            {
                connected = value;
                ConnectionStateChanged?.Invoke(this, Connected);
            }
            get => connected;
        }

        /// <summary>
        /// Invoked when <see cref="Connected"/> is changed.
        /// </summary>
        public event EventHandler<bool>? ConnectionStateChanged;

        [MemberNotNullWhen(true, nameof(ReportStream))]
        protected virtual bool Initialize()
        {
            try
            {
                ReportStream = Endpoint.Open();
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                return false;
            }
        }

        /// <summary>
        /// 最近一次真正读到报文的时刻（Environment.TickCount64）。
        /// 睡眠/无线断链后句柄会变成"能读但永远超时"的僵尸，Read() 只返回空数组、
        /// <see cref="Connected"/> 一直是 true，Disconnected 永远不会触发；
        /// 上层只能靠这个时间戳判死。
        /// </summary>
        public long LastReportTicks => System.Threading.Interlocked.Read(ref _lastReportTicks);

        private long _lastReportTicks = Environment.TickCount64;

        protected virtual void Start()
        {
            if (!initialized)
                initialized = Initialize();

            if (initialized)
                workerThread.Start();
        }

        protected void Main()
        {
            byte[]? data = null;

            // 报文线程是整条链路的"起跑线"：它被 CPU 抢占耽误 10ms，笔就晚 10ms 才动。
            // 只靠 AboveNormal 在满载时排不上队，所以登记 MMCSS（多媒体调度类，见 Avrt），
            // 拿一份受保护的 CPU 配额。取不到也没关系，退回原来的普通优先级。
            var mmcss = OpenTabletDriver.Native.Windows.Avrt.Enter();

            // 线程级再关一次 EcoQoS：系统把这支常驻程序当"后台"时，会单独给线程降速，
            // 进程级设置不一定跟着线程走。失败无所谓，只是少一层保险。
            OpenTabletDriver.Native.Windows.ProcessQos.ApplyToCurrentThread();

            try
            {
                Connected = true;
                while (Connected)
                {
                    var started = Environment.TickCount64;
                    data = ReportStream!.Read();
                    RawTrace(data, Environment.TickCount64 - started);

                    // 空数组代表"这次超时没数据"，不是错误，继续等下一包。
                    if (data.Length == 0) continue;

                    System.Threading.Interlocked.Exchange(ref _lastReportTicks, Environment.TickCount64);

                    TrackRate();

                    T? parsed;

                    try
                    {
                        parsed = Parser.Parse(data);
                    }
                    catch (IndexOutOfRangeException e)
                    {
                        Log.Write("Device", $"Unable to parse tablet data {Extensions.PrettyPrintHex(data)}", LogLevel.Warning);
                        Log.Exception(e);
                        parsed = new DeviceReport(data) as T;
                    }

                    if (parsed is not { } report) continue;

                    if (RawClone)
                        OnRawReport(report);
                    OnReport(report);
                }
            }
            catch (ObjectDisposedException dex)
            {
                Log.Debug("Device", $"{(string.IsNullOrWhiteSpace(dex.ObjectName) ? "A device stream" : dex.ObjectName)} was disposed.");
            }
            catch (IOException ioex) when (ioex.Message == "I/O disconnected." || ioex.Message == "Operation failed after some time.")
            {
                Log.Write("Device", "Device disconnected.");
            }
            catch (ArgumentOutOfRangeException)
            {
                Log.Write("Device", "Not enough report data returned by the device. Was it disconnected?");
            }
            catch (Exception ex)
            {
                WriteReadError(ex);
                Log.Exception(ex);

                string formattedTabletData = data != null ? Extensions.PrettyPrintHex(data) : "<null>";
                Log.Write("Device", $"Last report read from tablet: {formattedTabletData}");
            }
            finally
            {
                Connected = false;
                OpenTabletDriver.Native.Windows.Avrt.Leave(mmcss);
            }
        }

        private static long _rawLines;

        /// <summary>
        /// 读取层取证：每次 Read() 返回都记一行（耗时 + 长度 + 前 12 字节）。
        /// 用来区分"卡在 Read 里"和"设备根本不发数据"。
        ///
        /// 默认关闭：每包落盘实测 0.38ms/次，200pps 下等于每秒有 75ms 卡在磁盘 I/O 上，
        /// 会把真实上报率压到 120pps 左右（旧版 hiddump 就是被自己写日志拖慢的）。
        /// 需要时把环境变量 OTD_RAW_TRACE 设为 1 再启动。
        /// </summary>
        private static long _rawEmpty;

        private static readonly bool RawTraceEnabled =
            Environment.GetEnvironmentVariable("OTD_RAW_TRACE") == "1";

        private static void RawTrace(byte[]? data, long elapsedMs)
        {
            if (!RawTraceEnabled)
                return;

            // 300ms 超时会让"空读"非常密集，只抽样记一条，避免把有数据的行挤出日志。
            if (data is { Length: 0 })
            {
                if (System.Threading.Interlocked.Increment(ref _rawEmpty) % 50 != 1)
                    return;
            }

            if (System.Threading.Interlocked.Increment(ref _rawLines) > 400)
                return;

            try
            {
                var dir = DataDir();
                System.IO.Directory.CreateDirectory(dir);

                var text = data == null || data.Length == 0
                    ? $"{DateTime.Now:HH:mm:ss.fff} len=0 elapsed={elapsedMs}ms (timeout, no report)"
                    : $"{DateTime.Now:HH:mm:ss.fff} len={data.Length} elapsed={elapsedMs}ms head={Extensions.PrettyPrintHex(System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Take(data, 12)))}";

                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dir, $"raw-{Environment.ProcessId}.log"),
                    text + Environment.NewLine);
            }
            catch
            {
            }
        }

        private static string? _dataDir;

        /// <summary>主程序通过 OTD_DATA_DIR 指定唯一的用户数据目录。</summary>
        private static string DataDir()
        {
            if (_dataDir != null)
                return _dataDir;

            _dataDir = Environment.GetEnvironmentVariable("OTD_DATA_DIR");
            if (string.IsNullOrEmpty(_dataDir))
            {
                _dataDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
            }

            return _dataDir;
        }

        private long _statWindowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _statCount;
        private long _statTotal;
        private long _statLastTicks;
        private long _statMaxUs;
        private bool _statDirReady;
        // 0..64 = 每 0.25ms 一格（覆盖 0~16ms），65 = ≥16ms
        private readonly int[] _statBins = new int[66];

        /// <summary>
        /// 每 3 秒记一行真实上报率（rate-&lt;pid&gt;.log）：pps、平均间隔、p95、最大间隔。
        ///
        /// 计时必须用 QPC（Stopwatch），不能用 Environment.TickCount64：
        /// 后者的分辨率就是 15.6ms，5ms 一个的包会被量化成"0ms/16ms"两档，
        /// 于是 p95 永远显示 16 —— 那不是抖动，是尺子太粗。这一版之前正是因为
        /// 用了 TickCount，才把"看起来 16ms"当成真抖动，白查了一轮。
        ///
        /// 直方图每个窗口清零：旧的 256 个间隔是环形复用的，笔停一会儿以后
        /// 里面全是 2s 的待机心跳，真正的抖动会被这些旧值盖掉。
        /// </summary>
        private void TrackRate()
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var frequency = System.Diagnostics.Stopwatch.Frequency;

            if (_statLastTicks > 0)
            {
                var deltaTicks = now - _statLastTicks;
                if (deltaTicks > 0 && deltaTicks < frequency * 5)
                {
                    var us = deltaTicks * 1_000_000L / frequency;
                    if (us > 0)
                    {
                        var bin = us <= 16_000 ? (int)(us / 250) : 65;
                        _statBins[bin]++;
                        if (us > _statMaxUs)
                            _statMaxUs = us;
                    }
                }
            }

            _statLastTicks = now;
            _statCount++;
            _statTotal++;

            var windowUs = (now - _statWindowTicks) * 1_000_000L / frequency;
            if (windowUs < 3_000_000)
                return;

            try
            {
                var samples = 0;
                for (var i = 0; i < _statBins.Length; i++)
                    samples += _statBins[i];

                var avg = samples > 0 ? windowUs / 1000.0 / samples : 0;
                var p95 = 0.0;
                if (samples > 0)
                {
                    var target = samples * 95 / 100;
                    var cumulative = 0;
                    for (var i = 0; i < _statBins.Length; i++)
                    {
                        cumulative += _statBins[i];
                        if (cumulative >= target)
                        {
                            p95 = i < 65 ? (i + 1) * 0.25 : 16.0;
                            break;
                        }
                    }
                }

                var line = $"{DateTime.Now:HH:mm:ss} rate={_statCount * 1_000_000.0 / windowUs:F1}/s " +
                           $"avg={avg:F2}ms p95={p95:F2}ms max={_statMaxUs / 1000.0:F2}ms total={_statTotal}";

                var dir = DataDir();
                if (!_statDirReady)
                {
                    Directory.CreateDirectory(dir);
                    _statDirReady = true;
                }

                AsyncFileLog.Append(Path.Combine(dir, $"rate-{Environment.ProcessId}.log"), line + Environment.NewLine);
            }
            catch
            {
            }

            Array.Clear(_statBins, 0, _statBins.Length);
            _statMaxUs = 0;
            _statWindowTicks = now;
            _statCount = 0;
        }

        private static void WriteReadError(Exception ex)
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetEnvironmentVariable("LOCALAPPDATA")
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OTDWintab");
                Directory.CreateDirectory(dir);
                File.AppendAllText(
                    Path.Combine(dir, "device-read-error.log"),
                    $"{DateTime.Now:HH:mm:ss.fff}{Environment.NewLine}{ex}{Environment.NewLine}");
            }
            catch
            {
                // Diagnostics must never break the read loop.
            }
        }

        protected virtual void OnReport(T report) => Report?.Invoke(this, report);
        protected virtual void OnRawReport(T report) => RawReport?.Invoke(this, report);

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private bool _isDisposed;

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed) return;

            if (disposing)
            {
                Connected = false;
                ReportStream?.Dispose();
            }

            _isDisposed = true;
        }
    }
}
