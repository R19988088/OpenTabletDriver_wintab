using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTabletDriver.Slim
{
    /// <summary>助手返回的一条结果。<see cref="Reached"/> 为 false 表示管道都连不上（"没装助手"）。</summary>
    internal readonly struct HelperReply
    {
        public HelperReply(bool reached, bool ok, string message, string detail)
        {
            Reached = reached;
            Ok = ok;
            Message = message;
            Detail = detail;
        }

        public bool Reached { get; }
        public bool Ok { get; }
        public string Message { get; }
        public string Detail { get; }

        public static HelperReply Unreachable => new(false, false, string.Empty, string.Empty);
    }

    /// <summary>
    /// 普通权限这边和特权助手说话的地方。
    ///
    /// 这套东西存在的唯一理由：程序本身改成 asInvoker 之后，日常零 UAC；
    /// 剩下那几件必须管理员才能做的事（写 System32、动 Wacom 服务、清理高权限残留实例）
    /// 交给常驻的 SYSTEM 服务去做，于是**永远不再出现 UAC 窗口**。
    /// </summary>
    internal static class HelperClient
    {
        private const string PipeName = "otd-helper";
        public const string ExeName = "OtdHelper.exe";

        /// <summary>
        /// 助手单独放在 helper\ 子目录：它自己是 self-contained 的，
        /// 和主程序的运行时文件同名（coreclr/hostfxr 之类），混在一个目录里必炸。
        /// </summary>
        public static string ExePath
        {
            get
            {
                var nested = Path.Combine(AppContext.BaseDirectory, "helper", ExeName);
                return File.Exists(nested) ? nested : Path.Combine(AppContext.BaseDirectory, ExeName);
            }
        }

        public static bool ExePresent => File.Exists(ExePath);

        /// <summary>助手在不在跑（管道通不通）。</summary>
        public static bool IsRunning() => Call("ping", 1500).Reached;

        /// <summary>发一条请求。连不上返回 <see cref="HelperReply.Unreachable"/>。</summary>
        public static HelperReply Call(string op, int timeoutMs = 20000)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
                client.Connect(500);

                // 手写 JSON：程序是 trimming 发布的，匿名类型的反射序列化会被裁掉
                var request = "{\"op\":\"" + JsonEncodedText.Encode(op)
                              + "\",\"appDir\":\"" + JsonEncodedText.Encode(AppContext.BaseDirectory)
                              + "\",\"pid\":" + Environment.ProcessId + "}";

                var bytes = Encoding.UTF8.GetBytes(request + "\n");
                client.Write(bytes, 0, bytes.Length);
                client.Flush();

                var reply = Task.Run(() => ReadReply(client));
                if (!reply.Wait(timeoutMs))
                    return new HelperReply(true, false, "特权助手没有在超时前返回", string.Empty);

                return reply.Result;
            }
            catch
            {
                // 服务没装、没启动、或者被安全软件拦了：都当成"够不着"，由调用方走老路
                return HelperReply.Unreachable;
            }
        }

        private static HelperReply ReadReply(Stream stream)
        {
            var buffer = new byte[64 * 1024];
            var total = 0;

            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, Math.Min(4096, buffer.Length - total));
                if (read <= 0)
                    break;

                total += read;
                if (Array.IndexOf(buffer, (byte)'\n', 0, total) >= 0)
                    break;
            }

            if (total == 0)
                return new HelperReply(true, false, "特权助手没有返回内容", string.Empty);

            var text = Encoding.UTF8.GetString(buffer, 0, total).Trim();
            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == JsonValueKind.True;
                var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() ?? string.Empty : string.Empty;
                var detail = root.TryGetProperty("detail", out var detailElement) ? detailElement.GetString() ?? string.Empty : string.Empty;
                return new HelperReply(true, ok, message, detail);
            }
            catch
            {
                return new HelperReply(true, false, text, string.Empty);
            }
        }

        /// <summary>
        /// 装/卸助手。这是**唯一**还会弹 UAC 的动作，而且只在你点这个开关时发生。
        /// 返回是否成功（成功与否以管道通不通为准，不看进程退出码）。
        /// </summary>
        public static bool RunInstaller(string argument, out string message)
        {
            message = string.Empty;

            if (!ExePresent)
            {
                message = "随包里没有 " + ExeName;
                return false;
            }

            try
            {
                var info = new ProcessStartInfo(ExePath)
                {
                    Arguments = argument,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var process = Process.Start(info);
                if (process == null)
                {
                    message = "没能启动助手安装程序";
                    return false;
                }

                process.WaitForExit(60000);
                Thread.Sleep(600);

                var running = IsRunning();
                message = running ? "特权助手已就绪" : "安装没有完成（UAC 被取消，或被安全软件拦下）";
                return running;
            }
            catch (Exception ex)
            {
                var cancelled = ex.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase)
                                || ex.HResult == 1223;
                message = cancelled ? "已取消授权" : ex.Message;
                return false;
            }
        }
    }
}
