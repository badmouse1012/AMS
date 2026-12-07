using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 灵动岛窗口：分层窗口 + 逐像素 alpha 自绘，四角真圆角（抗锯齿）、可拖动、右上角有返回按钮。
/// 不用 Region 裁圆角：GDI 区域是硬锯齿，且在本机上裁不干净（圆角外漏直角底色）。
/// </summary>
public sealed class IslandForm : Form
{
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    private const int WS_EX_LAYERED = 0x80000;
    private const int ULW_ALPHA = 0x2;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx; public int cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

    private readonly System.Windows.Forms.Timer _tick;
    private string _title = "";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private double _progress;
    private bool _playing;

    private Rectangle _btnPlay;
    private Rectangle _btnPrev;
    private Rectangle _btnNext;
    private Rectangle _btnExpand;

    private readonly Stopwatch _sw = new();
    private double _fade = 1;
    private double _scaleX = 1;
    private int _slide;
    private bool _closing;
    private Action? _afterClose;
    private Bitmap? _surface;   // 内容缓存：非预乘，仅状态/尺寸变化时重绘
    private Bitmap? _frame;     // 每帧合成：内容×动画透明度，预乘后提交
    private byte[]? _scratch;
    private bool _contentDirty = true;

    public event EventHandler? ExpandRequested;
    public event EventHandler? PlayPauseRequested;
    public event EventHandler? PrevRequested;
    public event EventHandler? NextRequested;

    public IslandForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        // 关键：关掉自动缩放，否则 1020x225 会被除以 DPI 比例变成 680x150
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);

        // 与 SplashForm 同款：计时器直接驱动 Render()，不依赖 WM_PAINT
        // （本机分层窗口的绘制消息不可靠，靠 OnPaint 驱动会整窗不显示）
        _tick = new System.Windows.Forms.Timer { Interval = 16 };
        _tick.Tick += (_, _) => Render();
        _tick.Start();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED;
            return cp;
        }
    }

    /// <summary>入场：弹簧式展开 + 自屏幕底边上滑 + 淡入。</summary>
    public void AnimateIn()
    {
        _closing = false;
        _contentDirty = true;
        _sw.Restart();
        Render();
    }

    /// <summary>退场：淡出 + 下滑，完成后 Hide 并回调（主窗口据此恢复淡入）。</summary>
    public void AnimateOut(Action done)
    {
        _afterClose = done;
        _closing = true;
        _sw.Restart();
        Render();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Render();
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);
    private static double EaseInCubic(double t) => t * t * t;
    private static double EaseOutBack(double t)
    {
        const double c1 = 1.70158, c3 = c1 + 1;
        return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
    }

    public void ApplyState(string title, string sub, bool playing, double progress, string time, string total)
    {
        _title = title;
        _sub = sub;
        _playing = playing;
        _progress = Math.Clamp(progress, 0, 1);
        _time = time;
        _total = total;
        _contentDirty = true;
    }

    private float S => Math.Max(1.0f, Width / 680f);

    private void Render()
    {
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        if (w <= 0 || h <= 0 || !IsHandleCreated || !Visible) return;

        // 动画进度：入场 480ms 弹簧展开+上滑+淡入；退场 260ms 收缩+下滑+淡出
        double alpha;
        if (_closing)
        {
            var t = Math.Min(1, _sw.Elapsed.TotalMilliseconds / 260);
            var eic = EaseInCubic(t);
            alpha = 1 - eic;
            _slide = (int)(46 * S * eic);
            _scaleX = 1 - 0.25 * eic;
            if (t >= 1)
            {
                _tick.Stop();
                Hide();
                var cb = _afterClose;
                _afterClose = null;
                _closing = false;
                _tick.Start();
                cb?.Invoke();
                return;
            }
        }
        else if (_sw.IsRunning && _sw.Elapsed.TotalMilliseconds < 480)
        {
            var t = _sw.Elapsed.TotalMilliseconds / 480;
            alpha = Math.Min(1, t * 2.5);
            _slide = (int)(70 * S * (1 - EaseOutCubic(t)));
            _scaleX = 0.62 + 0.38 * EaseOutBack(t);
        }
        else
        {
            alpha = 1;
            _slide = 0;
            _scaleX = 1;
            if (_sw.IsRunning) _sw.Stop();
        }
        _fade = alpha;

        // 静止且内容没变：不提交，省 CPU（动画期间每帧提交）
        if (!_sw.IsRunning && !_closing && !_contentDirty) return;

        if (_surface == null || _surface.Width != w || _surface.Height != h)
        {
            _surface?.Dispose();
            _surface = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            _frame?.Dispose();
            _frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            _contentDirty = true;
        }
        if (_contentDirty)
        {
            using (var g = Graphics.FromImage(_surface))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                PaintContent(g, w, h, S);
            }
            _contentDirty = false;
        }
        Compose((byte)Math.Round(255 * alpha));
        PushLayered();
    }

    /// <summary>每帧只做 内容×透明度+预乘 的字节级合成，比整幅 GDI+ 重绘便宜一个数量级。</summary>
    private void Compose(byte constAlpha)
    {
        if (_surface == null || _frame == null) return;
        var rect = new Rectangle(0, 0, _surface.Width, _surface.Height);
        var src = _surface.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dst = _frame.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = src.Stride;
            var bytes = stride * _surface.Height;
            if (_scratch == null || _scratch.Length < bytes * 2) _scratch = new byte[bytes * 2];
            Marshal.Copy(src.Scan0, _scratch, 0, bytes);
            for (var i = 0; i < bytes; i += 4)
            {
                var a = _scratch[i + 3] * constAlpha / 255;
                _scratch[bytes + i] = (byte)(_scratch[i] * a / 255);
                _scratch[bytes + i + 1] = (byte)(_scratch[i + 1] * a / 255);
                _scratch[bytes + i + 2] = (byte)(_scratch[i + 2] * a / 255);
                _scratch[bytes + i + 3] = (byte)a;
            }
            Marshal.Copy(_scratch, bytes, dst.Scan0, bytes);
        }
        finally
        {
            _surface.UnlockBits(src);
            _frame.UnlockBits(dst);
        }
    }

    private void PaintContent(Graphics g, int w, int h, float s)
    {
        // 四角真圆角，抗锯齿由逐像素 alpha 保证
        using (var path = Rounded(new Rectangle(0, 0, w - 1, h - 1), (int)(26 * s)))
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(251, 252, 254), Color.FromArgb(237, 241, 247), 90f))
        {
            g.FillPath(brush, path);
        }

        // 封面
        var cs = (int)(64 * s);
        var cover = new Rectangle((int)(22 * s), (h - cs) / 2 - (int)(4 * s), cs, cs);
        using (var path = Rounded(cover, (int)(16 * s)))
        using (var brush = new LinearGradientBrush(cover, Color.FromArgb(208, 218, 230), Color.FromArgb(160, 174, 190), 60f))
        {
            g.FillPath(brush, path);
        }
        using (var path = Rounded(new Rectangle(cover.X, cover.Y, cover.Width, cover.Height / 2), (int)(16 * s)))
        using (var hl = new SolidBrush(Color.FromArgb(38, 255, 255, 255)))
        {
            g.FillPath(hl, path);
        }

        // 文字
        var textX = cover.Right + (int)(16 * s);
        using (var fTitle = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold))
        using (var fSub = new Font("Microsoft YaHei UI", 8f))
        using (var bTitle = new SolidBrush(Color.FromArgb(27, 35, 48)))
        using (var bSub = new SolidBrush(Color.FromArgb(125, 137, 155)))
        {
            g.DrawString(string.IsNullOrEmpty(_title) ? "未播放" : _title, fTitle, bTitle, textX, cover.Top + (int)(11 * s));
            g.DrawString(_sub, fSub, bSub, textX, cover.Top + (int)(39 * s));
        }

        // 控制按钮
        var cy = h / 2;
        var off = (int)(62 * s);
        _btnPrev = new Rectangle(w / 2 - off, cy - (int)(14 * s), (int)(28 * s), (int)(28 * s));
        _btnPlay = new Rectangle(w / 2 - (int)(20 * s), cy - (int)(20 * s), (int)(40 * s), (int)(40 * s));
        _btnNext = new Rectangle(w / 2 + off - (int)(28 * s), cy - (int)(14 * s), (int)(28 * s), (int)(28 * s));

        DrawPrev(g, _btnPrev, s);
        DrawPlay(g, _btnPlay, s);
        DrawNext(g, _btnNext, s);

        // 右上角：回到主界面
        var es = (int)(30 * s);
        _btnExpand = new Rectangle(w - es - (int)(16 * s), (int)(12 * s), es, es);
        using (var bg = new SolidBrush(Color.FromArgb(20, 30, 42, 60)))
        {
            g.FillPath(bg, Rounded(_btnExpand, (int)(9 * s)));
        }
        DrawExpand(g, _btnExpand, s);

        // 进度条
        var barX = (int)(22 * s);
        var barW = w - 2 * barX;
        var barH = Math.Max(2, (int)(3 * s));
        var barY = h - (int)(18 * s);
        using (var bg = new SolidBrush(Color.FromArgb(212, 219, 229)))
        {
            g.FillRectangle(bg, barX, barY, barW, barH);
        }
        using (var fg = new SolidBrush(Color.FromArgb(255, 95, 150)))
        {
            g.FillRectangle(fg, barX, barY, (int)(barW * _progress), barH);
        }

        using (var f = new Font("Microsoft YaHei UI", 7.5f))
        using (var b = new SolidBrush(Color.FromArgb(145, 155, 170)))
        {
            g.DrawString(_time, f, b, barX, barY - (int)(16 * s));
            var tw = g.MeasureString(_total, f).Width;
            g.DrawString(_total, f, b, barX + barW - tw, barY - (int)(16 * s));
        }
    }

    private static void DrawPrev(Graphics g, Rectangle r, float s)
    {
        using var b = new SolidBrush(Color.FromArgb(130, 140, 154));
        var bw = Math.Max(2, (int)(2 * s));
        g.FillRectangle(b, r.X + (int)(4 * s), r.Y + (int)(7 * s), bw, (int)(14 * s));
        g.FillPolygon(b, new[]
        {
            new Point(r.X + (int)(21 * s), r.Y + (int)(7 * s)),
            new Point(r.X + (int)(21 * s), r.Y + (int)(21 * s)),
            new Point(r.X + (int)(9 * s), r.Y + (int)(14 * s))
        });
    }

    private static void DrawNext(Graphics g, Rectangle r, float s)
    {
        using var b = new SolidBrush(Color.FromArgb(130, 140, 154));
        var bw = Math.Max(2, (int)(2 * s));
        g.FillRectangle(b, r.X + (int)(20 * s), r.Y + (int)(7 * s), bw, (int)(14 * s));
        g.FillPolygon(b, new[]
        {
            new Point(r.X + (int)(3 * s), r.Y + (int)(7 * s)),
            new Point(r.X + (int)(3 * s), r.Y + (int)(21 * s)),
            new Point(r.X + (int)(15 * s), r.Y + (int)(14 * s))
        });
    }

    private void DrawPlay(Graphics g, Rectangle r, float s)
    {
        using (var b = new SolidBrush(Color.FromArgb(27, 35, 48)))
        {
            g.FillEllipse(b, r);
        }
        using var fg = new SolidBrush(Color.White);
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;
        if (_playing)
        {
            var bw = Math.Max(2, (int)(3 * s));
            var bh = (int)(13 * s);
            g.FillRectangle(fg, cx - (int)(6 * s) - bw / 2, cy - bh / 2, bw, bh);
            g.FillRectangle(fg, cx + (int)(6 * s) - bw / 2, cy - bh / 2, bw, bh);
        }
        else
        {
            g.FillPolygon(fg, new[]
            {
                new Point(cx - (int)(5 * s), cy - (int)(7 * s)),
                new Point(cx - (int)(5 * s), cy + (int)(7 * s)),
                new Point(cx + (int)(8 * s), cy)
            });
        }
    }

    private void DrawExpand(Graphics g, Rectangle r, float s)
    {
        using var pen = new Pen(Color.FromArgb(118, 130, 146), Math.Max(1.3f, 1.7f * s));
        var m = (int)(8 * s);
        var inner = Rectangle.Inflate(r, -m, -m);
        var len = (int)(5 * s);
        g.DrawLine(pen, inner.Left, inner.Top, inner.Left + len, inner.Top);
        g.DrawLine(pen, inner.Left, inner.Top, inner.Left, inner.Top + len);
        g.DrawLine(pen, inner.Right, inner.Top, inner.Right - len, inner.Top);
        g.DrawLine(pen, inner.Right, inner.Top, inner.Right, inner.Top + len);
        g.DrawLine(pen, inner.Left, inner.Bottom, inner.Left + len, inner.Bottom);
        g.DrawLine(pen, inner.Left, inner.Bottom, inner.Left, inner.Bottom - len);
        g.DrawLine(pen, inner.Right, inner.Bottom, inner.Right - len, inner.Bottom);
        g.DrawLine(pen, inner.Right, inner.Bottom, inner.Right, inner.Bottom - len);
    }

    /// <summary>把位图以逐像素 alpha 提交到分层窗口；_fade/_slide 驱动淡入淡出与滑动。</summary>
    private void PushLayered()
    {
        if (_frame == null) return;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hBmp = _frame.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(memDc, hBmp);
        try
        {
            // 水平缩放动画：表面尺寸不变，靠目标矩形缩放（ULW 自动拉伸）
            var dw = (int)Math.Round(_frame.Width * _scaleX);
            var dst = new POINT { x = Left + (_frame.Width - dw) / 2, y = Top + _slide };
            var src = new POINT { x = 0, y = 0 };
            var size = new SIZE { cx = dw, cy = _frame.Height };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 }; // 透明度已 bake 进 _frame
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ---- 交互 ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        // 入场/退场动画期间表面在缩放，按钮命中会错位，忽略点击
        if (_sw.IsRunning) return;

        if (_btnPlay.Contains(e.Location)) { PlayPauseRequested?.Invoke(this, EventArgs.Empty); return; }
        if (_btnPrev.Contains(e.Location)) { PrevRequested?.Invoke(this, EventArgs.Empty); return; }
        if (_btnNext.Contains(e.Location)) { NextRequested?.Invoke(this, EventArgs.Empty); return; }
        if (_btnExpand.Contains(e.Location)) { ExpandRequested?.Invoke(this, EventArgs.Empty); return; }

        // 空白处：拖窗口
        try
        {
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }
        catch { }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = Math.Max(2, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Stop(); _tick.Dispose(); _surface?.Dispose(); _frame?.Dispose(); }
        base.Dispose(disposing);
    }
}
