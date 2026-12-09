using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 托盘右键菜单的自绘部分（方案 B：粉色品牌卡）。
///
/// 现状是原生 ContextMenuStrip 的两项白底黑字菜单。这里只替换"长什么样"，
/// 不改变托盘图标本身的行为（注册、双击恢复、Explorer 重启后自动恢复仍由 NotifyIcon 负责）。
///
/// 结构：
///   TrayMenuTheme      配色
///   TrayIcons          线性图标 + 爱心（GDI 矢量绘制，不依赖图片资源）
///   TrayHeaderControl  菜单头：粉色渐变 + 爱心 LOGO + 当前曲目 + 进度条
///   TrayMenuItem       OwnerDraw 菜单项：hover 变白色圆角卡片
///   TrayMenuRenderer   菜单底色 / 边框 / 分隔线
///   TrayMenu           组装 + DWM 圆角 + 状态刷新
///
/// 已知约束（见 D:\CBSR\README_RULES.md）：
///   - Region 做圆角是二值硬裁剪，没有抗锯齿 → 圆角交给 DWM（Win11 DWMWA_WINDOW_CORNER_PREFERENCE）
///   - 本机 WM_PAINT 不可靠 → 菜单打开期间用计时器直驱 Refresh()，不依赖 OnPaint 的到达时机
/// </summary>
internal static class TrayMenuTheme
{
    public static readonly Color Surface = Color.FromArgb(255, 246, 249);
    public static readonly Color Border = Color.FromArgb(255, 221, 230);
    public static readonly Color HeadTop = Color.FromArgb(255, 150, 178);
    public static readonly Color HeadBottom = Color.FromArgb(255, 198, 214);
    public static readonly Color Accent = Color.FromArgb(255, 140, 172);
    public static readonly Color TrackBarBack = Color.FromArgb(255, 220, 230);
    public static readonly Color HeadText = Color.White;
    public static readonly Color HeadSubText = Color.FromArgb(255, 240, 245);
    public static readonly Color Text = Color.FromArgb(96, 60, 72);
    public static readonly Color TextHover = Color.FromArgb(200, 60, 100);
    public static readonly Color IconIdle = Color.FromArgb(176, 130, 146);
    public static readonly Color Separator = Color.FromArgb(255, 226, 234);
    public static readonly Color CardHover = Color.White;
    public static readonly Color CardBorder = Color.FromArgb(255, 222, 232);
    public static readonly Color Danger = Color.FromArgb(229, 72, 77);

    // ---- 版式常量（逻辑像素）----
    // 左边距按"图标左缘离菜单左边 8"收紧：第一版是 20/48（肉眼明显空一块），
    // 第二版 14/40 用户仍嫌空，这一版 8/32。
    public const float MenuWidth = 236f;   // 菜单整体宽度
    public const float PadX = 8f;          // 头部内容（分割线 / 进度条 / 正在播放）左右边距
    public const float IconX = 8f;         // 菜单项图标左缘
    public const float IconSize = 16f;
    public const float TextX = 32f;        // 文字左缘（头部标题与菜单项文字同一条竖线）
    public const float CardInset = 4f;     // hover 卡片左右留白

    /// <summary>逻辑像素 → 字号（pt）。GDI+ 会按当前 DPI 放大，所以这里与 DPI 无关。</summary>
    public static Font Font(float logicalPx, bool bold = false)
        => new("Microsoft YaHei UI", logicalPx * 0.75f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
}

/// <summary>矢量图标：全部用 GDI 路径画，尺寸随 DPI 缩放，不引入任何图片文件。</summary>
internal static class TrayIcons
{
    public static void DrawHeart(Graphics g, RectangleF box, Color color)
    {
        var s = Math.Min(box.Width, box.Height);
        var cx = box.X + box.Width / 2f;
        var cy = box.Y + box.Height / 2f;
        var r = s * 0.29f;
        using var path = new GraphicsPath { FillMode = FillMode.Winding };
        path.AddEllipse(cx - s * 0.5f, cy - s * 0.42f, 2 * r, 2 * r);
        path.AddEllipse(cx + s * 0.5f - 2 * r, cy - s * 0.42f, 2 * r, 2 * r);
        path.AddPolygon(new[]
        {
            new PointF(cx - s * 0.5f + 0.06f * s, cy - s * 0.14f),
            new PointF(cx + s * 0.5f - 0.06f * s, cy - s * 0.14f),
            new PointF(cx, cy + s * 0.46f)
        });
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    public static void Draw(Graphics g, string kind, RectangleF box, Color color)
    {
        var s = Math.Min(box.Width, box.Height);
        var cx = box.X + box.Width / 2f;
        var cy = box.Y + box.Height / 2f;
        var h = s / 2f;
        var lw = Math.Max(1f, s * 0.1f);
        using var pen = new Pen(color, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        using var path = new GraphicsPath();

        switch (kind)
        {
            case "show":     // 窗口
                path.AddRoundedRect(new RectangleF(cx - h, cy - h * 0.8f, 2 * h, 1.6f * h), s * 0.16f);
                g.DrawPath(pen, path);
                g.DrawLine(pen, cx - h, cy - h * 0.32f, cx + h, cy - h * 0.32f);
                break;

            case "play":     // 播放
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.6f, cy - h * 0.85f),
                    new PointF(cx + h * 0.9f, cy),
                    new PointF(cx - h * 0.6f, cy + h * 0.85f)
                });
                break;

            case "pause":    // 暂停
                var bw = h * 0.44f;
                g.FillRoundedRect(brush, new RectangleF(cx - h * 0.78f, cy - h * 0.8f, bw, 1.6f * h), s * 0.07f);
                g.FillRoundedRect(brush, new RectangleF(cx + h * 0.78f - bw, cy - h * 0.8f, bw, 1.6f * h), s * 0.07f);
                break;

            case "prev":     // 上一首
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.85f, cy - h * 0.75f),
                    new PointF(cx - h * 0.1f, cy),
                    new PointF(cx + h * 0.85f, cy + h * 0.75f)
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.05f, cy - h * 0.75f),
                    new PointF(cx - h * 0.9f, cy),
                    new PointF(cx + h * 0.05f, cy + h * 0.75f)
                });
                break;

            case "next":     // 下一首
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.85f, cy - h * 0.75f),
                    new PointF(cx + h * 0.1f, cy),
                    new PointF(cx - h * 0.85f, cy + h * 0.75f)
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.05f, cy - h * 0.75f),
                    new PointF(cx + h * 0.9f, cy),
                    new PointF(cx - h * 0.05f, cy + h * 0.75f)
                });
                break;

            case "island":   // 灵动岛胶囊
                path.AddRoundedRect(new RectangleF(cx - h, cy - h * 0.55f, 2 * h, 1.1f * h), h * 0.55f);
                g.DrawPath(pen, path);
                g.FillEllipse(brush, cx - h * 0.58f, cy - h * 0.22f, h * 0.44f, h * 0.44f);
                break;

            case "quit":     // 电源
                g.DrawArc(pen, cx - h * 0.8f, cy - h * 0.8f, 1.6f * h, 1.6f * h, -60, 300);
                g.DrawLine(pen, cx, cy - h * 0.95f, cx, cy - h * 0.1f);
                break;

            case "settings": // 齿轮（简化为圆环 + 中心点）
                g.DrawEllipse(pen, cx - h * 0.8f, cy - h * 0.8f, 1.6f * h, 1.6f * h);
                g.FillEllipse(brush, cx - h * 0.28f, cy - h * 0.28f, h * 0.56f, h * 0.56f);
                break;
        }
    }
}

internal static class TrayGraphics
{
    public static void FillRoundedRect(this Graphics g, Brush brush, RectangleF r, float radius)
    {
        using var path = new GraphicsPath();
        path.AddRoundedRect(r, radius);
        g.FillPath(brush, path);
    }

    public static void AddRoundedRect(this GraphicsPath path, RectangleF r, float radius)
    {
        var d = Math.Max(0.5f, Math.Min(radius, Math.Min(r.Width, r.Height) / 2f));
        path.AddArc(r.X, r.Y, 2 * d, 2 * d, 180, 90);
        path.AddArc(r.Right - 2 * d, r.Y, 2 * d, 2 * d, 270, 90);
        path.AddArc(r.Right - 2 * d, r.Bottom - 2 * d, 2 * d, 2 * d, 0, 90);
        path.AddArc(r.X, r.Bottom - 2 * d, 2 * d, 2 * d, 90, 90);
        path.CloseFigure();
    }

    public static void SetupQuality(this Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    }
}

/// <summary>菜单头：粉色渐变 + 爱心 LOGO + 正在播放 + 进度条。</summary>
internal sealed class TrayHeaderControl : Control
{
    public const float LogicalWidth = TrayMenuTheme.MenuWidth;
    public const float LogicalHeight = 96f;

    private string _title = "未播放";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private double _progress;
    private bool _playing;
    private readonly float _scale;

    public TrayHeaderControl(float scale)
    {
        _scale = scale <= 0 ? 1f : scale;
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        Size = new Size((int)Math.Round(LogicalWidth * _scale), (int)Math.Round(LogicalHeight * _scale));
    }

    public void SetState(string title, string sub, bool playing, double progress, string time, string total)
    {
        var changed = _title != title || _sub != sub || _playing != playing
                   || Math.Abs(_progress - progress) > 0.002 || _time != time || _total != total;
        _title = title ?? "";
        _sub = sub ?? "";
        _playing = playing;
        _progress = Math.Clamp(progress, 0, 1);
        _time = time ?? "";
        _total = total ?? "";
        if (changed) Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SetupQuality();
        var s = _scale;
        var w = Width;
        var h = Height;

        // 头部底：自上而下粉色渐变（圆角由 DWM 统一负责，这里铺满即可）
        using (var br = new LinearGradientBrush(new Rectangle(0, 0, w, h),
                   TrayMenuTheme.HeadTop, TrayMenuTheme.HeadBottom, LinearGradientMode.Vertical))
            g.FillRectangle(br, 0, 0, w, h);

        // 爱心 LOGO + 标题（爱心中心与菜单项图标中心对齐，标题与菜单项文字同一条竖线）
        TrayIcons.DrawHeart(g, new RectangleF(6 * s, 19 * s, 22 * s, 22 * s), TrayMenuTheme.HeadText);

        using (var fTitle = TrayMenuTheme.Font(15, true))
        using (var fSub = TrayMenuTheme.Font(10))
        {
            TextRenderer.DrawText(g, "AMS", fTitle,
                new Rectangle((int)(TrayMenuTheme.TextX * s), (int)(12 * s), (int)(90 * s), (int)(22 * s)),
                TrayMenuTheme.HeadText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "I MISS · 爱弥斯", fSub,
                new Rectangle((int)(TrayMenuTheme.TextX * s), (int)(33 * s), (int)(180 * s), (int)(18 * s)),
                TrayMenuTheme.HeadSubText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        // 分割线
        using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), Math.Max(1f, s)))
            g.DrawLine(pen, TrayMenuTheme.PadX * s, 62 * s, w - TrayMenuTheme.PadX * s, 62 * s);

        // 正在播放 + 曲目
        using (var fTag = TrayMenuTheme.Font(9))
        using (var fSong = TrayMenuTheme.Font(11, true))
        {
            TextRenderer.DrawText(g, "正在播放", fTag,
                new Rectangle((int)(TrayMenuTheme.PadX * s), (int)(67 * s), (int)(48 * s), (int)(18 * s)),
                TrayMenuTheme.HeadSubText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            var left = (int)((TrayMenuTheme.PadX + 48) * s);
            var right = (int)(w - TrayMenuTheme.PadX * s);
            TextRenderer.DrawText(g, _title, fSong,
                new Rectangle(left, (int)(66 * s), Math.Max(10, right - left), (int)(20 * s)),
                TrayMenuTheme.HeadText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        // 进度条
        var barX = TrayMenuTheme.PadX * s;
        var barW = w - 2 * TrayMenuTheme.PadX * s;
        var barY = 88 * s;
        var barH = Math.Max(2f, 2 * s);
        using (var back = new SolidBrush(TrayMenuTheme.TrackBarBack))
            g.FillRoundedRect(back, new RectangleF(barX, barY, barW, barH), barH / 2f);
        if (_progress > 0.001)
            using (var fill = new SolidBrush(TrayMenuTheme.Accent))
                g.FillRoundedRect(fill, new RectangleF(barX, barY, (float)(barW * _progress), barH), barH / 2f);
    }
}

/// <summary>
/// 菜单项：自绘 Control。
///
/// 不用 ToolStripMenuItem 的原因：ToolStripItem 没有 OwnerDraw，renderer 的背景绘制
/// 与 OnPaint 的先后顺序不可控，hover 蓝条可能盖住自绘卡片。改用 Control 承载后
/// 绘制完全自控（child window 盖在 ToolStrip 自身绘制之上）。
/// 代价：失去菜单的键盘上下键导航（托盘菜单实际几乎不会用键盘操作）。
/// </summary>
internal sealed class TrayMenuItemControl : Control
{
    public const float LogicalWidth = TrayMenuTheme.MenuWidth;   // 与菜单同宽，左右留白在内部画
    public const float LogicalHeight = 40f;   // 36 内容 + 上下各 2 的卡片留白

    /// <summary>鼠标左键在该项上松开时触发。</summary>
    public event EventHandler? Activated;

    private readonly bool _danger;
    private readonly float _scale;
    private string _icon;
    private bool _hover;

    public TrayMenuItemControl(string text, string icon, float scale, bool danger = false)
    {
        Text = text;
        _icon = icon;
        _danger = danger;
        _scale = scale <= 0 ? 1f : scale;
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        Cursor = Cursors.Hand;
        Size = new Size((int)Math.Round(LogicalWidth * _scale), (int)Math.Round(LogicalHeight * _scale));
    }

    /// <summary>播放/暂停这类图标会随状态变化。</summary>
    public void SetIcon(string icon)
    {
        if (_icon == icon) return;
        _icon = icon;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
            Activated?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SetupQuality();
        var s = _scale;
        var w = Width;
        var h = Height;

        // 铺满菜单底色
        using (var bg = new SolidBrush(TrayMenuTheme.Surface))
            g.FillRectangle(bg, 0, 0, w, h);

        if (_hover)
        {
            var inset = TrayMenuTheme.CardInset * s;
            var card = new RectangleF(inset, 2 * s, w - 2 * inset, h - 4 * s);
            using (var white = new SolidBrush(TrayMenuTheme.CardHover))
                g.FillRoundedRect(white, card, 10 * s);
            using (var pen = new Pen(TrayMenuTheme.CardBorder, Math.Max(1f, s)))
            using (var path = new GraphicsPath())
            {
                path.AddRoundedRect(card, 10 * s);
                g.DrawPath(pen, path);
            }
        }

        var iconColor = _danger
            ? TrayMenuTheme.Danger
            : (_hover ? TrayMenuTheme.TextHover : TrayMenuTheme.IconIdle);
        var textColor = _danger
            ? TrayMenuTheme.Danger
            : (_hover ? TrayMenuTheme.TextHover : TrayMenuTheme.Text);

        var iconSize = TrayMenuTheme.IconSize * s;
        var iconBox = new RectangleF(TrayMenuTheme.IconX * s, (h - iconSize) / 2f, iconSize, iconSize);
        TrayIcons.Draw(g, _icon, iconBox, iconColor);

        var textLeft = (int)(TrayMenuTheme.TextX * s);
        using var font = TrayMenuTheme.Font(12, _hover);
        TextRenderer.DrawText(g, Text, font,
            new Rectangle(textLeft, 0, Math.Max(10, w - textLeft - (int)(16 * s)), h),
            textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>分隔线：同样用 Control 画，避免 renderer 绘制顺序问题。</summary>
internal sealed class TraySeparatorControl : Control
{
    private readonly float _scale;

    public TraySeparatorControl(float scale)
    {
        _scale = scale <= 0 ? 1f : scale;
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        Size = new Size((int)Math.Round(TrayMenuItemControl.LogicalWidth * _scale), (int)Math.Round(11 * _scale));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SetupQuality();
        using (var bg = new SolidBrush(TrayMenuTheme.Surface))
            g.FillRectangle(bg, 0, 0, Width, Height);
        using var pen = new Pen(TrayMenuTheme.Separator, Math.Max(1f, _scale));
        var y = Height / 2f;
        g.DrawLine(pen, TrayMenuTheme.PadX * _scale, y, Width - TrayMenuTheme.PadX * _scale, y);
    }
}

/// <summary>菜单底色 / 边框 / 分隔线。</summary>
internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly float _scale;

    public TrayMenuRenderer(float scale) : base(new TrayColorTable())
    {
        _scale = scale <= 0 ? 1f : scale;
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        var b = e.AffectedBounds;
        using var bg = new SolidBrush(TrayMenuTheme.Surface);
        g.FillRectangle(bg, b);

        // 头部粉色渐变在这里铺满整个窗口宽度。
        // 原因：ToolStripDropDown 窗口比内容区左右各宽出约 1~2px（系统边框区），
        // 只靠 header 控件自己画的话，左侧会露出一条菜单底色（浅粉白）的竖条，
        // 和粉色头部对比非常明显。这里先铺满，header 控件再在同一位置叠自己的内容。
        var headH = (int)Math.Round(TrayHeaderControl.LogicalHeight * _scale);
        if (headH > 0 && b.Width > 0)
            using (var br = new LinearGradientBrush(
                       new Rectangle(b.X, b.Y, b.Width, headH),
                       TrayMenuTheme.HeadTop, TrayMenuTheme.HeadBottom, LinearGradientMode.Vertical))
                g.FillRectangle(br, b.X, b.Y, b.Width, headH);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        // 边框交给 DWM（圆角 + 阴影），这里不再画矩形边框，避免和圆角打架
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.Item.ContentRectangle;
        var inset = 18 * _scale;
        using var pen = new Pen(TrayMenuTheme.Separator, Math.Max(1f, _scale));
        var y = r.Y + r.Height / 2f;
        g.DrawLine(pen, r.X + inset, y, r.Right - inset, y);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        => e.TextColor = TrayMenuTheme.Text;

    private sealed class TrayColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => TrayMenuTheme.Surface;
        public override Color MenuItemSelected => TrayMenuTheme.Surface;
        public override Color MenuItemSelectedGradientBegin => TrayMenuTheme.Surface;
        public override Color MenuItemSelectedGradientEnd => TrayMenuTheme.Surface;
        public override Color MenuItemBorder => TrayMenuTheme.Surface;
        public override Color ImageMarginGradientBegin => TrayMenuTheme.Surface;
        public override Color ImageMarginGradientMiddle => TrayMenuTheme.Surface;
        public override Color ImageMarginGradientEnd => TrayMenuTheme.Surface;
        public override Color SeparatorDark => TrayMenuTheme.Separator;
        public override Color SeparatorLight => TrayMenuTheme.Separator;
        public override Color MenuBorder => TrayMenuTheme.Border;
    }
}

/// <summary>组装托盘菜单，并负责 DWM 圆角与打开期间的状态刷新。</summary>
internal sealed class TrayMenu : IDisposable
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private readonly ContextMenuStrip _menu;
    private readonly TrayHeaderControl _header;
    private readonly TrayMenuItemControl _toggle;
    private readonly System.Windows.Forms.Timer _refresh;

    private string _title = "未播放";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private double _progress;
    private bool _playing;

    public ContextMenuStrip Menu => _menu;

    public TrayMenu(Action onShow, Action onPrev, Action onToggle, Action onNext, Action onIsland, Action onQuit)
    {
        var scale = CurrentScale();

        _header = new TrayHeaderControl(scale);

        _menu = new ContextMenuStrip
        {
            // 注意：不要设 RenderMode = Custom，会抛「属性不能直接设置为 Custom」。
            // 给 Renderer 赋自定义渲染器后 RenderMode 会自动变成 Custom。
            Renderer = new TrayMenuRenderer(scale),
            Font = TrayMenuTheme.Font(12),
            Padding = Padding.Empty,
            Margin = Padding.Empty,
            ShowImageMargin = false,
            ShowCheckMargin = false,
            DropShadowEnabled = true,
            // 关闭自动尺寸：AutoSize 会按内容加出约 29px 的额外宽度，
            // 导致头部和菜单项（固定 264 逻辑宽）右侧露出一条菜单底色。
            AutoSize = false
        };
        _menu.Width = (int)Math.Round(TrayHeaderControl.LogicalWidth * scale);
        _menu.Height = (int)Math.Round((TrayHeaderControl.LogicalHeight
            + TrayMenuItemControl.LogicalHeight * 6      // 6 个菜单项
            + 11                                        // 分隔线
            + 2) * scale);                              // 上下各 1px 的窗口边框

        _menu.Items.Add(Host(_header));

        // 顺序与设计稿一致：显示 → 上一首 → 播放/暂停 → 下一首 → 灵动岛 → 退出
        AddItem("显示 AMS", "show", scale, onShow);
        AddItem("上一首", "prev", scale, onPrev);
        _toggle = AddItem("播放 / 暂停", "pause", scale, onToggle);
        AddItem("下一首", "next", scale, onNext);
        AddItem("进入灵动岛", "island", scale, onIsland);

        _menu.Items.Add(Host(new TraySeparatorControl(scale)));

        AddItem("完全退出", "quit", scale, onQuit, danger: true);

        _refresh = new System.Windows.Forms.Timer { Interval = 300 };
        _refresh.Tick += (_, _) => Apply();

        _menu.Opening += (_, _) => { Apply(); TryRoundCorners(); };
        _menu.Opened += (_, _) => { TryRoundCorners(); _refresh.Start(); };
        _menu.Closed += (_, _) => _refresh.Stop();
    }

    private ToolStripControlHost Host(Control control)
    {
        control.Dock = DockStyle.Fill;
        return new ToolStripControlHost(control)
        {
            AutoSize = false,
            Size = control.Size,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
    }

    private TrayMenuItemControl AddItem(string text, string icon, float scale, Action onClick, bool danger = false)
    {
        var control = new TrayMenuItemControl(text, icon, scale, danger);
        control.Activated += (_, _) =>
        {
            try { _menu.Close(); } catch { }
            onClick();
        };
        _menu.Items.Add(Host(control));
        return control;
    }

    private static float CurrentScale()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            var dpi = g.DpiX;
            return dpi <= 0 ? 1f : dpi / 96f;
        }
        catch { return 1f; }
    }

    /// <summary>宿主每 600ms 收到 island-state 时调用；只在内容变化时重绘。</summary>
    public void SetState(string title, string sub, bool playing, double progress, string time, string total)
    {
        _title = title ?? "";
        _sub = sub ?? "";
        _playing = playing;
        _progress = progress;
        _time = time ?? "";
        _total = total ?? "";
    }

    private void Apply()
    {
        _header.SetState(_title, _sub, _playing, _progress, _time, _total);
        _toggle.SetIcon(_playing ? "pause" : "play");
        // 本机 WM_PAINT 不保证派发，菜单打开期间由计时器直驱重绘
        if (_menu.Visible) _header.Refresh();
    }

    private void TryRoundCorners()
    {
        try
        {
            var hwnd = _menu.Handle;
            if (hwnd == IntPtr.Zero) return;
            var round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }
    }

    public void Dispose()
    {
        _refresh.Stop();
        _refresh.Dispose();
        _menu.Dispose();
        _header.Dispose();
    }
}
