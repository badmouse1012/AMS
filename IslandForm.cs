using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 纯 WinForms 自绘的灵动岛窗口。
/// 不承载 WebView2，所以在显示/隐藏时零 resize 开销。
/// </summary>
public sealed class IslandForm : Form
{
    private readonly System.Windows.Forms.Timer _tick;
    private string _title = "";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private double _progress;
    private bool _playing;

    public event EventHandler? ExpandRequested;
    public event EventHandler? PlayPauseRequested;
    public event EventHandler? PrevRequested;
    public event EventHandler? NextRequested;

    public IslandForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(236, 239, 244);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);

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

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var w = ClientSize.Width;
        var h = ClientSize.Height;

        // 背景：顶部圆角卡片
        using (var path = RoundedTop(new Rectangle(0, 0, w - 1, h + 40), 26))
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(247, 249, 252), Color.FromArgb(233, 237, 243), 90f))
        {
            g.FillPath(brush, path);
        }

        using (var pen = new Pen(Color.FromArgb(230, 234, 240), 1))
        {
            g.DrawLine(pen, 0, 0, w, 0);
        }

        // 封面
        var cover = new Rectangle(22, (h - 64) / 2 - 4, 64, 64);
        using (var path = Rounded(cover, 16))
        using (var brush = new LinearGradientBrush(cover, Color.FromArgb(198, 208, 220), Color.FromArgb(150, 165, 182), 60f))
        {
            g.FillPath(brush, path);
        }

        // 标题/副标题
        var textX = cover.Right + 16;
        using (var fTitle = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold))
        using (var fSub = new Font("Microsoft YaHei UI", 8.5f))
        using (var bTitle = new SolidBrush(Color.FromArgb(27, 35, 48)))
        using (var bSub = new SolidBrush(Color.FromArgb(120, 132, 150)))
        {
            g.DrawString(string.IsNullOrEmpty(_title) ? "未播放" : _title, fTitle, bTitle, textX, cover.Top + 12);
            g.DrawString(_sub, fSub, bSub, textX, cover.Top + 40);
        }

        // 右侧控制按钮
        var btnY = h / 2 - 6;
        var cx = w - 250;
        DrawPrev(g, cx, btnY);
        DrawPlay(g, cx + 62, btnY);
        DrawNext(g, cx + 124, btnY);

        // 进度条
        var barX = 22;
        var barW = w - 44;
        var barY = h - 26;
        using (var bg = new SolidBrush(Color.FromArgb(214, 220, 229)))
        {
            g.FillRectangle(bg, barX, barY, barW, 3);
        }
        using (var fg = new SolidBrush(Color.FromArgb(255, 95, 150)))
        {
            g.FillRectangle(fg, barX, barY, (int)(barW * _progress), 3);
        }

        using (var f = new Font("Microsoft YaHei UI", 7.5f))
        using (var b = new SolidBrush(Color.FromArgb(140, 150, 165)))
        {
            g.DrawString(_time, f, b, barX, barY - 16);
            var tw = g.MeasureString(_total, f).Width;
            g.DrawString(_total, f, b, barX + barW - tw, barY - 16);
        }
    }

    private static void DrawPrev(Graphics g, int x, int y)
    {
        using var b = new SolidBrush(Color.FromArgb(120, 130, 145));
        g.FillRectangle(b, x, y + 2, 2, 14);
        g.FillPolygon(b, new[] { new Point(x + 18, y + 2), new Point(x + 18, y + 18), new Point(x + 5, y + 10) });
    }

    private static void DrawNext(Graphics g, int x, int y)
    {
        using var b = new SolidBrush(Color.FromArgb(120, 130, 145));
        g.FillRectangle(b, x + 16, y + 2, 2, 14);
        g.FillPolygon(b, new[] { new Point(x, y + 2), new Point(x, y + 18), new Point(x + 13, y + 10) });
    }

    private void DrawPlay(Graphics g, int cx, int y)
    {
        var r = new Rectangle(cx - 17, y - 8, 40, 40);
        using (var b = new SolidBrush(Color.FromArgb(27, 35, 48)))
        {
            g.FillEllipse(b, r);
        }
        using var fg = new SolidBrush(Color.White);
        if (_playing)
        {
            g.FillRectangle(fg, r.X + 14, r.Y + 13, 4, 14);
            g.FillRectangle(fg, r.X + 22, r.Y + 13, 4, 14);
        }
        else
        {
            g.FillPolygon(fg, new[]
            {
                new Point(r.X + 15, r.Y + 12),
                new Point(r.X + 15, r.Y + 28),
                new Point(r.X + 28, r.Y + 20)
            });
        }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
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
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddLine(r.Right, r.Y + radius, r.Right, r.Bottom);
        p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        p.AddLine(r.X, r.Bottom, r.X, r.Y + radius);
        p.CloseFigure();
        return p;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        ExpandRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Stop(); _tick.Dispose(); }
        base.Dispose(disposing);
    }
}
