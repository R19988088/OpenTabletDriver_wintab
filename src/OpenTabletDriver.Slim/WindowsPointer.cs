using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using OpenTabletDriver.Native.Windows.Input;
using OpenTabletDriver.Plugin.Platform.Pointer;
using Win32 = OpenTabletDriver.Native.Windows.Windows;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 精简版内置的 Windows 指针：把管线算出的屏幕坐标用 SendInput 注入，
    /// 同时实现压力/按键接口，供 Wintab 输出模式透传。
    ///
    /// 注入不能跑在报文线程上：SendInput 在目标程序忙着、或者系统整体满载时会卡住，
    /// 实测满载下 p50 11ms、p95 74ms、最坏 324ms（见 docs/versions.md 7.16）。
    /// 所以所有 SendInput 都交给一条独立的发送线程，报文线程只往队列里放"最新一个点"。
    ///
    /// 旧版虽然也开了发送线程，但 SendInput 是在 <c>lock (sendSync)</c> 里面调的，
    /// 报文线程入队时要拿同一把锁 —— 发送线程一卡，报文线程就跟着卡，
    /// 内核里的报文越堆越多，表现就是"笔先僵住、然后一波补发"。
    /// 现在这把锁只保护几十个字段的读写，任何一次系统调用都不在锁内。
    /// </summary>
    public sealed class WindowsPointer : IAbsolutePointer, IMouseButtonHandler, IPressureHandler,
        ITiltHandler, ISynchronousPointer
    {
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        public WindowsPointer()
        {
            RefreshScreen();
        }

        public Vector2 ScreenSize { get; private set; }
        private Vector2 Origin { get; set; }

        /// <summary>
        /// 重新读虚拟桌面尺寸和原点。显示器热插拔之后必须重读，否则注入坐标还按旧桌面
        /// 归一化，笔会只覆盖屏幕的一部分（拔掉一块屏后正好“板子只能用一半”）。
        /// </summary>
        public void RefreshScreen()
        {
            var width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            var height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (width <= 0) width = GetSystemMetrics(SM_CXSCREEN);
            if (height <= 0) height = GetSystemMetrics(SM_CYSCREEN);
            if (width <= 0) width = 1920;
            if (height <= 0) height = 1080;

            ScreenSize = new Vector2(width, height);
            Origin = new Vector2(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN));
        }

        // ---- 报文线程独占：待送点、压力 ----
        private Vector2 pending;
        private bool hasPending;
        private float pressure;
        private int lastSentX = int.MinValue;
        private int lastSentY = int.MinValue;

        // ---- 发送线程：只有"最新一个待送点"有效，中间的全丢 ----
        private struct ButtonEvent
        {
            public MouseButton Button;
            public bool Down;
        }

        private readonly object gate = new();
        private readonly Queue<ButtonEvent> pendingButtons = new(16);
        private readonly AutoResetEvent signal = new(false);
        private Thread? sendThread;
        private int queuedX;
        private int queuedY;
        private bool queuedHasPos;

        public float Pressure => pressure;

        public void SetPosition(Vector2 pos)
        {
            pending = pos;
            hasPending = true;
        }

        public void SetPressure(float percentage) => pressure = percentage;

        public void SetTilt(Vector2 tilt)
        {
            // Wintab 输出模式自己会把倾斜写进共享内存，这里不需要再注入
        }

        public void MouseDown(MouseButton button) => EnqueueButton(button, down: true);

        public void MouseUp(MouseButton button) => EnqueueButton(button, down: false);

        public void Flush()
        {
            if (!hasPending)
                return;
            hasPending = false;
            MoveTo(pending);
        }

        public void Reset()
        {
            hasPending = false;
            pressure = 0;

            lock (gate)
            {
                queuedHasPos = false;
                pendingButtons.Clear();
            }
        }

        /// <summary>
        /// 只算坐标和过滤，真正的 SendInput 交给发送线程。
        /// 这样目标程序再忙也堵不住报文线程。
        /// </summary>
        private void MoveTo(Vector2 pos)
        {
            var locked = HotkeyEngine.ClampAxis(pos.X, pos.Y);
            var x = Normalize(locked.X - Origin.X, ScreenSize.X);
            var y = Normalize(locked.Y - Origin.Y, ScreenSize.Y);

            EnsureSendThread();
            lock (gate)
            {
                queuedX = x;
                queuedY = y;
                queuedHasPos = true;
            }
            signal.Set();
        }

        private void EnqueueButton(MouseButton button, bool down)
        {
            if (button == MouseButton.None)
                return;

            EnsureSendThread();
            lock (gate)
            {
                pendingButtons.Enqueue(new ButtonEvent { Button = button, Down = down });
            }
            signal.Set();
        }

        private void EnsureSendThread()
        {
            if (sendThread != null)
                return;

            Thread thread;
            lock (gate)
            {
                if (sendThread != null)
                    return;

                thread = new Thread(SendLoop)
                {
                    IsBackground = true,
                    Name = "OtdPointerSender",
                    Priority = ThreadPriority.Highest
                };
                sendThread = thread;
            }

            // 线程创建放到锁外：Start() 本身要几百微秒，别让报文线程陪着等。
            // 双重检查保证只会有一条；即使两个线程同时进来，后一个也会看到 sendThread 已赋值。
            thread.Start();
        }

        private void SendLoop()
        {
            // 注入线程也要进 MMCSS：它被饿住的时候坐标还算得出来，但鼠标就是不动，
            // 表现和"笔卡"一模一样。和报文线程分开登记，各拿各的配额。
            var mmcss = OpenTabletDriver.Native.Windows.Avrt.Enter("Games", OpenTabletDriver.Native.Windows.Avrt.PriorityCritical);
            OpenTabletDriver.Native.Windows.ProcessQos.ApplyToCurrentThread();

            try
            {
                while (true)
                {
                    signal.WaitOne(100);

                    while (true)
                    {
                        int x = 0, y = 0;
                        bool hasPos = false, hasButton = false;
                        ButtonEvent button = default;

                        lock (gate)
                        {
                            if (queuedHasPos)
                            {
                                hasPos = true;
                                x = queuedX;
                                y = queuedY;
                                queuedHasPos = false;
                            }

                            if (pendingButtons.Count > 0)
                            {
                                button = pendingButtons.Dequeue();
                                hasButton = true;
                            }
                        }

                        if (!hasPos && !hasButton)
                            break;

                        // 同一次循环里先送位置再送按键：点击一定落在最新位置上
                        if (hasPos)
                            EmitPosition(x, y);
                        if (hasButton)
                            EmitButton(button);
                    }
                }
            }
            finally
            {
                OpenTabletDriver.Native.Windows.Avrt.Leave(mmcss);
            }
        }

        /// <summary>真的把当前待送点送出去；位置没变就跳过（重复注入没有意义）。</summary>
        private void EmitPosition(int x, int y)
        {
            // 只有发送线程会碰这两个字段，不需要锁
            if (x == lastSentX && y == lastSentY)
                return;

            lastSentX = x;
            lastSentY = y;
            Send(MOUSEEVENTF.ABSOLUTE | MOUSEEVENTF.MOVE | MOUSEEVENTF.VIRTUALDESK, x, y);
        }

        private void EmitButton(ButtonEvent button)
        {
            var flag = button.Button switch
            {
                MouseButton.Left => button.Down ? MOUSEEVENTF.LEFTDOWN : MOUSEEVENTF.LEFTUP,
                MouseButton.Right => button.Down ? MOUSEEVENTF.RIGHTDOWN : MOUSEEVENTF.RIGHTUP,
                MouseButton.Middle => button.Down ? MOUSEEVENTF.MIDDLEDOWN : MOUSEEVENTF.MIDDLEUP,
                _ => default(MOUSEEVENTF)
            };
            if (flag == 0)
                return;

            Send((MOUSEEVENTF)flag);
        }

        private int Normalize(float value, float extent)
        {
            if (extent <= 0)
                return 0;
            var ratio = Math.Clamp(value / extent, 0f, 1f);
            return (int)Math.Round(ratio * 65535);
        }

        private static void Send(MOUSEEVENTF flags, int dx = 0, int dy = 0)
        {
            var input = new INPUT { type = INPUT_TYPE.MOUSE_INPUT };
            input.U.mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = 0,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = UIntPtr.Zero
            };
            Win32.SendInput(1, [input], INPUT.Size);
        }
    }
}
