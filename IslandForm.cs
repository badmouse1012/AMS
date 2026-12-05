using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 灵动岛窗口：自绘、带圆角、可拖动、右上角有返回按钮。
/// </summary>
public sealed class IslandForm : Form
{
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;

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
        BackColor = Color.FromArgb(240, 243, 248);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

        _tick = new System.Windows.Forms.Timer { Interval = 250 };
        _tick.Tick += (_, _) => Invalidate();
        _tick.Start();
    }

    public void ApplyState(string title, string sub, bool playing, double progress, string time, string total)
    {
        _title = title;
        _sub = sub;
        _playing = playing;
        _progress = Math.Clamp(progress, 0, 1);
        _time = time;
        _total = total;
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // 窗口本身也做成圆角，否则画出来的圆角会被窗口的直角遮住
        try
        {
            using var path = RoundedTop(new Rectangle(0, 0, Width, Height + 40), 26);
            Region?.Dispose();
            Region = new Region(path);
        }
        catch { }
    }

    private float S => Math.Max(1.0f, Width / 680f);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var w = ClientSize.Width;
        var h = ClientSize.Height;
        var s = S;

        using (var path = RoundedTop(new Rectangle(0, 0, w - 1, h + 40), 26))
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

    // ---- 交互 ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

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

    private static GraphicsPath RoundedTop(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = Math.Max(2, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddLine(r.Right, r.Y + radius, r.Right, r.Bottom);
        p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        p.AddLine(r.X, r.Bottom, r.X, r.Y + radius);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Stop(); _tick.Dispose(); }
        base.Dispose(disposing);
    }
}
