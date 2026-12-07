using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AMS;

/// <summary>
/// 高精度帧节拍器：独立线程按目标 Hz 向窗口 PostMessage 普通优先级消息。
/// 为什么不用 WinForms Timer：WM_TIMER 只在消息队列空闲时派发，WebView2 让队列
/// 持续繁忙时计时器被饿死（实测动画掉到十几帧）。PostMessage 不受此限制。
/// </summary>
internal sealed class FramePump : IDisposable
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly int _msg;
    private readonly double _intervalMs;
    private Thread? _thread;
    private volatile bool _run;

    public FramePump(IntPtr hwnd, int msg, double hz)
    {
        _hwnd = hwnd;
        _msg = msg;
        _intervalMs = 1000.0 / hz;
    }

    public bool Running => _run;

    public void Start()
    {
        if (_run) return;
        _run = true;
        timeBeginPeriod(1);
        _thread = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            var next = 0.0;
            while (_run)
            {
                next += _intervalMs;
                var wait = next - sw.Elapsed.TotalMilliseconds;
                if (wait > 1) Thread.Sleep((int)wait - 1);
                while (_run && sw.Elapsed.TotalMilliseconds < next) Thread.SpinWait(64);
                if (!_run) break;
                PostMessage(_hwnd, _msg, IntPtr.Zero, IntPtr.Zero);
            }
        })
        { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "AMS.FramePump" };
        _thread.Start();
    }

    public void Stop()
    {
        if (!_run) return;
        _run = false;
        _thread?.Join(100);
        _thread = null;
        timeEndPeriod(1);
    }

    public void Dispose() => Stop();
}
