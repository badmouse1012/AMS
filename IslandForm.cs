using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 灵动岛窗口 2.0：分层窗口 + 逐像素 alpha 自绘。
///
/// 形态（逻辑像素，96dpi）
/// ----------------------
///   极简  132×36    闲置 / 暂停：封面 + 波形
///   紧凑  320×44    播放中（没有歌词时）：封面 + 歌名 / 歌手 + 波形 + 下一首
///   歌词  380×46    播放中（有歌词时）：封面 + 当前歌词 + 下一行 + 波形
///   通知  320×54    临时：切歌预告 / 专注完成
///   展开  440×232   点击 / 悬停：封面 + 可视化环 + 标题 + 徽标 + 完整控制 + 进度 + 三行歌词 + 音量
///
/// 关键设计
/// --------
/// 1. 窗口尺寸固定为「展开态 + 四周留白」，形态变形在窗口内部完成
///    （每帧改窗口尺寸要重建 DIB / 位图，而且窗口位置会跳）。
/// 2. 形态之间用阻尼弹簧插值（略欠阻尼 → Q 弹），内容按形态权重交叉淡入。
/// 3. 展开态内容的纵向坐标按「当前岛高比例」缩放，展开权重也按高度算 ——
///    否则内容会在岛还没长高时就淡入，露在圆角矩形外面（1.0 的 bug）。
/// 4. 渲染走 FramePump，不依赖 WM_PAINT / WM_TIMER。
/// 5. 圆角由逐像素 alpha 保证，不用 Region（GDI 区域是硬锯齿）。
/// </summary>
public sealed class IslandForm : Form
{
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx; public int cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

    private const int WM_RENDERFRAME = 0x8002;
    private const int ULW_ALPHA = 0x2;
    private const int WS_EX_LAYERED = 0x80000;

    // ---- 形态尺寸（逻辑像素）----
    private const float MIN_W = 132f, MIN_H = 36f;
    private const float CMP_W = 320f, CMP_H = 44f;
    private const float LYR_W = 380f, LYR_H = 46f;
    private const float NOT_W = 320f, NOT_H = 54f;
    private const float EXP_W = 440f, EXP_H = 232f;
    private const float PAD = 28f;
    private const int HOVER_DELAY_MS = 300;
    private const int NOTICE_MS = 2600;
    private const int FLIP_MS = 420;
    private const int RIPPLE_MS = 460;
    private const int LYRIC_FADE_MS = 300;

    // ---- 弹簧（质量 = 1）。临界阻尼 ≈ 27.6，取 22 → 略欠阻尼，带过冲 ----
    private const double SPRING_STIFF = 190.0;
    private const double SPRING_DAMP = 22.0;

    private FramePump? _pump;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickMs;

    // ---- 配置 ----
    private string _position = "top";
    private string _sizeName = "medium";
    private bool _hoverExpand = true;
    private bool _clickExpand = true;
    private int _idleSeconds = 5;
    private uint? _dpiOverride;

    // ---- 数据 ----
    private string _title = "";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private string _lyric = "";
    private string _lyricNext = "";
    private string _lyricPrev = "";
    // 歌词切换过渡：记住上一组三行，切换时旧行淡出上移、新行淡入
    private string _lyricOld = "", _lyricNextOld = "", _lyricPrevOld = "";
    private long _lyricSwapMs;
    private string _focusText = "";
    private string _mixText = "";
    private string _loop = "list";
    private string _quality = "";
    private bool _playing;
    private bool _focusRunning;
    private double _progress;
    private double _volume = 0.6;

    // ---- 通知 ----
    private string _noticeKind = "";
    private string _noticeTitle = "";
    private string _noticeSub = "";
    private long _noticeUntilMs;
    private double _noticeAlpha;

    // ---- 形态 ----
    private double _curW = CMP_W, _curH = CMP_H;
    private double _velW, _velH;
    private bool _pinned;
    private bool _hovering;
    private bool _dragging;
    private long _hoverSinceMs;
    private long _lastActivityMs;
    private long _lastPaintMs;

    // ---- 互动 ----
    private Point _downPoint;
    private bool _mouseDown;
    private string? _pressed;
    private string? _hoverHit;
    private Point _dragOrigin;
    private Point _winOrigin;
    private double _seekPreview = -1;
    private double _volPreview = -1;
    private readonly List<(float x, float y, long startMs)> _ripples = new();

    // ---- 封面 ----
    private static readonly HttpClient _imgClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, Bitmap> _coverCache = new();
    private readonly object _coverLock = new();
    private string _coverUrl = "";
    private string _loadingUrl = "";
    private Bitmap? _cover;
    private Bitmap? _coverPrev;
    private long _flipStartMs;
    // ---- 渲染 ----
    private Bitmap? _surface;
    private byte[]? _contentPremul;
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _dibBits;
    private int _dibW, _dibH;
    private bool _contentDirty = true;
    private int _slide;
    private int _lastSlide;
    private bool _closing;
    private Action? _afterClose;
    private readonly Stopwatch _sw = new();
    private IslandTheme _theme = IslandTheme.Black;
    private RectangleF _islandRect;
    private string _lyricShown = "";

    // 命中区域（每帧按当前形态更新）
    private Rectangle _hitPlay, _hitPrev, _hitNext, _hitBack, _hitBar, _hitLoop, _hitVol, _hitNoticeBtn;
    private bool _hitPlayOn, _hitPrevOn, _hitNextOn, _hitBackOn, _hitBarOn, _hitLoopOn, _hitVolOn, _hitNoticeBtnOn;

    public event EventHandler? ExpandRequested;      // 回到主界面
    public event EventHandler? PlayPauseRequested;
    public event EventHandler? PrevRequested;
    public event EventHandler? NextRequested;
    public event EventHandler? LoopRequested;
    public event EventHandler? NoticeActionRequested; // 通知里的按钮（专注完成 → 开始休息）
    public event Action<double>? SeekRequested;
    public event Action<double>? VolumeRequested;

    public IslandForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        TopMost = true;
        _lastActivityMs = Environment.TickCount64;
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _pump ??= new FramePump(Handle, WM_RENDERFRAME, 120);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_RENDERFRAME) { Render(); return; }
        base.WndProc(ref m);
    }

    // ====================================================== 对外接口

    public void Configure(string position, string size, string theme, bool hoverExpand, bool clickExpand, int idleSeconds)
    {
        var needPlace = _position != position || _sizeName != size;
        _position = position;
        _sizeName = size;
        _hoverExpand = hoverExpand;
        _clickExpand = clickExpand;
        _idleSeconds = Math.Max(0, idleSeconds);
        _theme = IslandTheme.FromName(theme);
        if (!_clickExpand) _pinned = false;
        if (needPlace && IsHandleCreated) Place();
        _contentDirty = true;
        Kick();
    }

    public void SetTheme(string theme)
    {
        var t = IslandTheme.FromName(theme);
        if (t == _theme) return;
        _theme = t;
        _contentDirty = true;
        Kick();
    }

    /// <summary>宿主把主窗口的 DPI 传进来（岛自己取不可靠：Show 之前 GetDpiForWindow 返回 96）。</summary>
    public void SetDpi(uint dpi)
    {
        if (dpi == 0) return;
        _dpiOverride = dpi;
        if (IsHandleCreated) Place();
    }

    public void ApplyState(string title, string sub, bool playing, double progress,
                           string time, string total, string lyric, string focusText, bool focusRunning,
                           string mixText, string coverUrl = "",
                           string lyricNext = "", string lyricPrev = "", bool liked = false,
                           string loop = "list", double volume = 0.6, string quality = "")
    {
        var trackChanged = _title != title || _playing != playing;
        var lyricChanged = !string.Equals(_lyric, lyric ?? "", StringComparison.Ordinal)
                        || !string.Equals(_lyricNext, lyricNext ?? "", StringComparison.Ordinal)
                        || !string.Equals(_lyricPrev, lyricPrev ?? "", StringComparison.Ordinal);
        if (lyricChanged)
        {
            // 记住切换前的那一组，绘制时做淡出 / 淡入
            _lyricPrevOld = _lyricPrev;
            _lyricOld = _lyric;
            _lyricNextOld = _lyricNext;
            _lyricSwapMs = Environment.TickCount64;
            _contentDirty = true;
        }
        _title = title ?? "";
        _sub = sub ?? "";
        _playing = playing;
        // 正在拖进度条 / 音量条时，不要用推送值覆盖（会导致条弹回原位再跳回来）
        if (_pressed != "bar") _progress = Math.Clamp(progress, 0, 1);
        if (_pressed != "vol") _volume = Math.Clamp(volume, 0, 1);
        _time = time ?? "";
        _total = total ?? "";
        _lyric = lyric ?? "";
        _lyricNext = lyricNext ?? "";
        _lyricPrev = lyricPrev ?? "";
        _focusText = focusText ?? "";
        _focusRunning = focusRunning;
        _mixText = mixText ?? "";
        _loop = loop ?? "list";
        _quality = quality ?? "";

        if (trackChanged)
        {
            _lastActivityMs = Environment.TickCount64;
            _contentDirty = true;
        }
        if (!string.Equals(coverUrl ?? "", _coverUrl, StringComparison.Ordinal))
        {
            _coverUrl = coverUrl ?? "";
            LoadCover(_coverUrl);
        }
        Kick();
    }

    /// <summary>临时通知形态（切歌预告 / 专注完成）。</summary>
    public void ShowNotice(string kind, string title, string sub)
    {
        _noticeKind = kind ?? "";
        _noticeTitle = title ?? "";
        _noticeSub = sub ?? "";
        _noticeUntilMs = Environment.TickCount64 + NOTICE_MS;
        _lastActivityMs = Environment.TickCount64;
        _contentDirty = true;
        Kick();
    }

    public void AnimateIn()
    {
        _closing = false;
        _pinned = false;          // 重新进岛回到默认形态，不继承上次的点击锁定
        _seekPreview = -1;
        _volPreview = -1;
        _contentDirty = true;
        _sw.Restart();
        Kick();
        Render();
    }

    public void AnimateOut(Action done)
    {
        _afterClose = done;
        _closing = true;
        _sw.Restart();
        Kick();
    }

    // ====================================================== 尺寸与摆放

    private float K
    {
        get
        {
            var dpi = _dpiOverride ?? (IsHandleCreated ? GetDpiForWindow(Handle) : 0);
            if (dpi == 0) dpi = (uint)DeviceDpi;
            if (dpi == 0) dpi = 96;
            var size = _sizeName switch
            {
                "small" => 0.85f,
                "large" => 1.15f,
                _ => 1.0f
            };
            return (float)(dpi / 96.0) * size;
        }
    }

    public void Place()
    {
        if (!IsHandleCreated) return;
        var k = K;
        var w = (int)Math.Round((EXP_W + 2 * PAD) * k);
        var h = (int)Math.Round((EXP_H + 2 * PAD) * k);
        var wa = Screen.FromHandle(Handle).WorkingArea;
        var islandW = EXP_W * k;
        var islandH = EXP_H * k;
        var margin = 10 * k;

        float ix, iy;
        switch (_position)
        {
            case "bottom":
                ix = wa.X + (wa.Width - islandW) / 2f;
                iy = wa.Bottom - margin - islandH;
                break;
            case "topLeft":
                ix = wa.X + margin;
                iy = wa.Y + margin;
                break;
            case "topRight":
                ix = wa.Right - margin - islandW;
                iy = wa.Y + margin;
                break;
            default:
                ix = wa.X + (wa.Width - islandW) / 2f;
                iy = wa.Y + margin;
                break;
        }

        var x = (int)Math.Round(ix - PAD * k);
        var y = (int)Math.Round(iy - PAD * k);
        if (Bounds != new Rectangle(x, y, w, h)) SetBounds(x, y, w, h);
        _contentDirty = true;
    }

    // ====================================================== 形态决策

    private enum Shape { Minimal, Compact, Lyric, Notice, Expanded }

    private bool NoticeActive => Environment.TickCount64 < _noticeUntilMs;

    private Shape TargetShape()
    {
        var now = Environment.TickCount64;
        // 通知优先于点击锁定：专注完成 / 切歌预告不能被展开态吞掉
        if (NoticeActive) return Shape.Notice;
        if (_pinned) return Shape.Expanded;
        if (_hovering && _hoverExpand && !_dragging && now - _hoverSinceMs >= HOVER_DELAY_MS) return Shape.Expanded;
        var idle = _idleSeconds > 0 && !_hovering && !_dragging && now - _lastActivityMs > _idleSeconds * 1000L;
        if (idle) return Shape.Minimal;
        return string.IsNullOrWhiteSpace(_lyric) ? Shape.Compact : Shape.Lyric;
    }

    private void Kick()
    {
        if (_pump != null && !_pump.Running && IsHandleCreated && Visible) _pump.Start();
    }

    // ====================================================== 渲染

    private static double EaseOutBack(double t)
    {
        const double c1 = 1.70158, c3 = c1 + 1;
        return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
    }

    private static double EaseInCubic(double t) => t * t * t;

    private void Render()
    {
        if (!IsHandleCreated || !Visible) return;

        var nowMs = _clock.Elapsed.TotalMilliseconds;
        var dt = Math.Clamp((nowMs - _lastTickMs) / 1000.0, 0, 0.034);
        _lastTickMs = nowMs;

        // ---- 弹簧推进形态 ----
        var target = TargetShape();
        var (tw, th) = target switch
        {
            Shape.Minimal => (MIN_W, MIN_H),
            Shape.Compact => (CMP_W, CMP_H),
            Shape.Lyric => (LYR_W, LYR_H),
            Shape.Notice => (NOT_W, NOT_H),
            _ => (EXP_W, EXP_H)
        };
        var accW = SPRING_STIFF * (tw - _curW) - SPRING_DAMP * _velW;
        var accH = SPRING_STIFF * (th - _curH) - SPRING_DAMP * _velH;
        _velW += accW * dt; _curW += _velW * dt;
        _velH += accH * dt; _curH += _velH * dt;
        var morphing = Math.Abs(tw - _curW) > 0.4 || Math.Abs(th - _curH) > 0.4
                       || Math.Abs(_velW) > 2 || Math.Abs(_velH) > 2;
        if (!morphing)
        {
            _curW = tw; _curH = th; _velW = 0; _velH = 0;
        }

        // 通知淡入淡出
        var noticeTarget = NoticeActive ? 1.0 : 0.0;
        _noticeAlpha += (noticeTarget - _noticeAlpha) * Math.Min(1, dt * 14);
        if (Math.Abs(noticeTarget - _noticeAlpha) < 0.01) _noticeAlpha = noticeTarget;

        // ---- 入场 / 退场 ----
        double alpha;
        if (_closing)
        {
            var t = Math.Min(1, _sw.Elapsed.TotalMilliseconds / 240);
            var e = EaseInCubic(t);
            alpha = 1 - e;
            _slide = (int)(40 * K * e);
            if (t >= 1)
            {
                _pump?.Stop();
                Hide();
                var cb = _afterClose;
                _afterClose = null;
                _closing = false;
                _slide = 0;
                cb?.Invoke();
                return;
            }
        }
        else if (_sw.IsRunning && _sw.Elapsed.TotalMilliseconds < 420)
        {
            var t = _sw.Elapsed.TotalMilliseconds / 420;
            alpha = Math.Min(1, t * 2.4);
            _slide = (int)(56 * K * (1 - EaseOutBack(t)));
        }
        else
        {
            alpha = 1;
            _slide = 0;
            if (_sw.IsRunning) _sw.Stop();
        }

        var animating = _closing || _sw.IsRunning || morphing || _dragging;
        var waveTick = _playing && nowMs - _lastPaintMs >= 16;
        var rippleActive = _ripples.Count > 0;
        var flipActive = nowMs - _flipStartMs < FLIP_MS;
        var lyricFading = LyricFade() < 1;
        var needPaint = animating || _contentDirty || waveTick || rippleActive || flipActive || lyricFading
                        || _slide != _lastSlide || Math.Abs(_noticeAlpha - noticeTarget) > 0.01;

        if (needPaint)
        {
            _lastPaintMs = (long)nowMs;
            var w = ClientSize.Width;
            var h = ClientSize.Height;
            if (w > 0 && h > 0)
            {
                EnsureSurface(w, h);
                if (_contentDirty || animating || waveTick || rippleActive || flipActive || lyricFading
                    || Math.Abs(_noticeAlpha - noticeTarget) > 0.01)
                {
                    using (var g = Graphics.FromImage(_surface!))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.Clear(Color.Transparent);
                        PaintContent(g, w, h, K, nowMs);
                    }
                    CachePremul();
                    _contentDirty = false;
                }
                FillFrame((byte)Math.Round(255 * alpha));
                PushLayered();
                _lastSlide = _slide;
            }
        }

        var keepRunning = animating || _playing || _hovering || _closing || rippleActive || flipActive
                           || lyricFading || NoticeActive;
        if (keepRunning) Kick();
        else _pump?.Stop();
    }

    private void EnsureSurface(int w, int h)
    {
        if (_surface != null && _surface.Width == w && _surface.Height == h && _dib != IntPtr.Zero) return;
        _surface?.Dispose();
        _surface = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; }
        if (_memDc == IntPtr.Zero)
        {
            var screen = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
        }
        var bi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };
        _dib = CreateDIBSection(_memDc, ref bi, 0, out _dibBits, IntPtr.Zero, 0);
        SelectObject(_memDc, _dib);
        _dibW = w; _dibH = h;
        _contentDirty = true;
    }

    private void CachePremul()
    {
        if (_surface == null) return;
        var rect = new Rectangle(0, 0, _surface.Width, _surface.Height);
        var data = _surface.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = data.Stride * _surface.Height;
            if (_contentPremul == null || _contentPremul.Length != bytes) _contentPremul = new byte[bytes];
            Marshal.Copy(data.Scan0, _contentPremul, 0, bytes);
            for (var i = 0; i < bytes; i += 4)
            {
                var a = _contentPremul[i + 3];
                if (a == 255) continue;
                if (a == 0) { _contentPremul[i] = 0; _contentPremul[i + 1] = 0; _contentPremul[i + 2] = 0; continue; }
                _contentPremul[i] = (byte)(_contentPremul[i] * a / 255);
                _contentPremul[i + 1] = (byte)(_contentPremul[i + 1] * a / 255);
                _contentPremul[i + 2] = (byte)(_contentPremul[i + 2] * a / 255);
            }
        }
        finally { _surface.UnlockBits(data); }
    }

    private void FillFrame(byte ca)
    {
        if (_contentPremul == null || _dibBits == IntPtr.Zero) return;
        var bytes = _dibW * 4 * _dibH;
        if (ca == 255)
        {
            unsafe { fixed (byte* src = _contentPremul) Buffer.MemoryCopy(src, (byte*)_dibBits, bytes, bytes); }
            return;
        }
        unsafe
        {
            fixed (byte* src = _contentPremul)
            {
                var dst = (byte*)_dibBits;
                for (var i = 0; i < bytes; i += 4)
                {
                    dst[i] = (byte)(src[i] * ca / 255);
                    dst[i + 1] = (byte)(src[i + 1] * ca / 255);
                    dst[i + 2] = (byte)(src[i + 2] * ca / 255);
                    dst[i + 3] = (byte)(src[i + 3] * ca / 255);
                }
            }
        }
    }

    private void PushLayered()
    {
        if (_dib == IntPtr.Zero || _memDc == IntPtr.Zero) return;
        var screenDc = GetDC(IntPtr.Zero);
        try
        {
            var dst = new POINT { x = Left, y = Top + _slide };
            var src = new POINT { x = 0, y = 0 };
            var size = new SIZE { cx = _dibW, cy = _dibH };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally { ReleaseDC(IntPtr.Zero, screenDc); }
    }

    // ====================================================== 绘制

    private static double Mix(double a, double b, double c, double wa, double wb, double wc)
        => a * wa + b * wb + c * wc;

    private static Color WithAlpha(Color c, double a)
        => Color.FromArgb((int)Math.Clamp(Math.Round(c.A * a), 0, 255), c.R, c.G, c.B);

    /// <summary>错峰淡入：展开态元素按各自延迟依次出现（0..1 的展开进度 → 元素自己的 alpha）。</summary>
    private static double Stagger(double wExp, int index)
    {
        var start = index * 0.12;
        return Math.Clamp((wExp - start) / 0.5, 0, 1);
    }

    private void PaintContent(Graphics g, int winW, int winH, float k, double nowMs)
    {
        var th = _theme;

        // ---- 岛在窗口内的矩形 ----
        var wPx = (float)(_curW * k);
        var hPx = (float)(_curH * k);
        var padPx = PAD * k;
        float ix = _position switch
        {
            "topLeft" => padPx,
            "topRight" => winW - padPx - wPx,
            _ => (winW - wPx) / 2f
        };
        float iy = _position == "bottom" ? winH - padPx - hPx : padPx;
        var island = new RectangleF(ix, iy, wPx, hPx);
        _islandRect = island;

        // ---- 形态权重（四段）----
        // 展开权重必须看高度：展开态内容是纵向铺开的，按宽度算会超前。
        var tA = Math.Clamp((_curW - MIN_W) / (CMP_W - MIN_W), 0, 1);   // 极简 → 紧凑
        var tB = Math.Clamp((_curW - CMP_W) / (LYR_W - CMP_W), 0, 1);   // 紧凑 → 歌词
        var tC = Math.Clamp((_curH - LYR_H) / (EXP_H - LYR_H), 0, 1);   // 歌词 → 展开
        var wMin = 1 - tA;
        var wCmp = tA * (1 - tB);
        var wLyr = tA * tB * (1 - tC);
        var wExp = tA * tB * tC;

        // 通知态覆盖紧凑 / 歌词的内容（展开态不受通知影响）
        var wNot = _noticeAlpha * (1 - wExp);
        var wCmpN = wCmp * (1 - _noticeAlpha);
        var wLyrN = wLyr * (1 - _noticeAlpha);

        var hRatio = hPx / (EXP_H * k);
        float Y(float yExp) => iy + yExp * k * hRatio;

        var radius = hPx < 60 * k ? hPx / 2f : Math.Min(40 * k, hPx / 2f);

        // ---- 外发光 ----
        for (var i = 3; i >= 1; i--)
        {
            var grow = i * 5 * k;
            var rect = RectangleF.Inflate(island, grow, grow);
            using var path = RoundedF(rect, radius + grow);
            using var brush = new SolidBrush(Color.FromArgb(th.Glow.A / (i * 2), th.Glow.R, th.Glow.G, th.Glow.B));
            g.FillPath(brush, path);
        }

        // ---- 背景 ----
        using (var path = RoundedF(island, radius))
        using (var brush = new SolidBrush(th.Bg))
            g.FillPath(brush, path);
        using (var path = RoundedF(RectangleF.Inflate(island, -0.5f, -0.5f), radius))
        using (var pen = new Pen(th.Border, Math.Max(1f, k)))
            g.DrawPath(pen, path);

        // ---- 内容全部裁剪到岛圆角矩形内 ----
        var savedClip = g.Clip;
        using (var clipPath = RoundedF(island, radius))
            g.SetClip(clipPath, CombineMode.Replace);

        // ---- 封面（圆形，尺寸随形态插值；播放时随节拍呼吸；换图时翻转）----
        // 注意：内层 Mix 算的是「非展开态」里的插值（极简 / 紧凑 / 歌词 / 通知），
        // 再按 wExp 往展开态的 88 过渡。之前外层写成 Mix(inner, 32, 88, 0, 1-wExp, wExp)，
        // wExp=0 时会取到第二项 32 —— 极简态也跟着用了大封面，直接溢出岛外。
        var covSize0 = Mix(24, 32, 32, wMin, wCmpN, wLyrN);
        var covX0 = Mix(29, 6, 7, wMin, wCmpN, wLyrN);
        var covY0 = Mix(6, 6, 7, wMin, wCmpN, wLyrN);
        var coverSize = (float)(covSize0 * (1 - wExp) + 88 * wExp) * k;
        if (wNot > 0.01 && wExp < 0.01) coverSize = (float)(coverSize * (1 - wNot));
        var coverX = ix + (float)(covX0 * (1 - wExp) + 16 * wExp) * k;
        var coverY = iy + (float)(covY0 * (1 - wExp) + 16 * wExp) * k;
        var breathe = _playing ? 1f + 0.03f * (float)Math.Sin(nowMs / 1000.0 * 5.2) : 1f;
        var cs = coverSize * breathe;
        var coverRect = new RectangleF(coverX - (cs - coverSize) / 2f, coverY - (cs - coverSize) / 2f, cs, cs);
        DrawCover(g, coverRect, cs / 2f, k, nowMs);

        // ---- 封面可视化环（展开态，播放时缓慢旋转）----
        if (wExp > 0.02)
        {
            var ringA = Stagger(wExp, 0);
            var cxr = coverRect.X + coverRect.Width / 2f;
            var cyr = coverRect.Y + coverRect.Height / 2f;
            var rr_ = coverRect.Width / 2f + 6 * k;
            var rot = _playing ? nowMs / 1000.0 * 40 : 0;
            var arcs = new[] { (-70f, 110f, th.Accent), (60f, 90f, Color.FromArgb(255, 160, 150, 255)), (190f, 70f, Color.FromArgb(255, 120, 220, 200)) };
            foreach (var (a0, sweep, col) in arcs)
                using (var pen = new Pen(WithAlpha(col, ringA), Math.Max(1.5f, 3 * k)))
                    g.DrawArc(pen, cxr - rr_, cyr - rr_, rr_ * 2, rr_ * 2, (float)(a0 + rot), sweep);
        }

        // ---- 波形（极简 / 紧凑 / 歌词）----
        // 同样的坑：外层不能再 Mix 到歌词态的值，否则极简态的波形会被推到岛外（看不见）
        var waveA = wMin + wCmpN + wLyrN;
        if (waveA > 0.02)
        {
            var waveX = ix + (float)Mix(73, 212, 332, wMin, wCmpN, wLyrN) * k;
            var waveY = iy + (float)Mix(18, 22, 23, wMin, wCmpN, wLyrN) * k;
            var waveH = (float)Mix(14, 16, 16, wMin, wCmpN, wLyrN) * k;
            DrawWave(g, waveX, waveY, waveH, k, WithAlpha(th.Accent, waveA), nowMs);
        }

        // ---- 歌名 / 歌手（紧凑 + 展开）----
        var textA = wCmpN + wExp;
        if (textA > 0.02)
        {
            var a0 = Stagger(wExp, 0);
            var tx = ix + (float)Mix(46, 46, 118, wCmpN, 0, wExp) * k;
            var ty1 = iy + (float)Mix(10, 10, 26, wCmpN, 0, wExp) * k;
            var ty2 = iy + (float)Mix(26, 26, 47, wCmpN, 0, wExp) * k;
            var titleSize = wExp > 0.5 ? 16f : 12f;
            var subSize = wExp > 0.5 ? 11f : 10f;
            var maxTextW = (float)Mix(158, 158, EXP_W - 118 - 16, wCmpN, 0, wExp) * k;
            DrawTextClipped(g, string.IsNullOrWhiteSpace(_title) ? "未播放" : _title, titleSize, true,
                new RectangleF(tx, ty1 - 4 * k, maxTextW, (titleSize + 8) * k), WithAlpha(th.Text, textA * a0));
            DrawTextClipped(g, _sub, subSize, false,
                new RectangleF(tx, ty2 - 3 * k, maxTextW, (subSize + 6) * k), WithAlpha(th.Sub, textA * a0));
        }

        // ---- 歌词态：当前行 + 下一行（切换时淡出 / 淡入）----
        if (wLyrN > 0.02)
        {
            var lx = ix + 48 * k;
            var lw = (LYR_W - 48 - 62) * k;
            var fade = LyricFade();
            DrawLyricLine(g, _lyricOld, _lyric, 12f, true,
                new RectangleF(lx, iy + 9 * k, lw, 18 * k), th.Text, wLyrN, fade, k);
            DrawLyricLine(g, _lyricNextOld, _lyricNext, 10f, false,
                new RectangleF(lx, iy + 25 * k, lw, 15 * k), th.Sub, wLyrN * 0.85, fade, k);
        }

        // ---- 下一首（紧凑 + 展开）----
        var nextA = wCmpN + wExp;
        if (nextA > 0.02)
        {
            var nx = ix + (float)Mix(CMP_W - 22, CMP_W - 22, EXP_W - 16 - 86, wCmpN, 0, wExp) * k;
            var nyCmp = iy + 22 * k;
            var ny = (float)(nyCmp * (1 - wExp) + Y(104) * wExp);
            var s = HoverScale("next");
            DrawGlyph(g, "next", nx, ny, 16 * k * s, WithAlpha(th.Text, nextA));
            _hitNext = HitBox(nx, ny, 32 * k);
            _hitNextOn = nextA > 0.5;
        }
        else _hitNextOn = false;

        // ---- 通知态 ----
        _hitNoticeBtnOn = false;
        if (wNot > 0.02)
        {
            var a = wNot;
            rr(g, ix + 12 * k, iy + 11 * k, 32 * k, 32 * k, 16 * k, WithAlpha(th.ChipBg, a));
            DrawGlyph(g, _noticeKind == "focus" ? "timer" : "next", ix + 28 * k, iy + 27 * k, 15 * k, WithAlpha(th.Accent, a));
            DrawTextClipped(g, _noticeSub, 10f, false,
                new RectangleF(ix + 56 * k, iy + 12 * k, (NOT_W - 56 - 90) * k, 15 * k), WithAlpha(th.Sub, a));
            DrawTextClipped(g, _noticeTitle, 12f, true,
                new RectangleF(ix + 56 * k, iy + 27 * k, (NOT_W - 56 - 90) * k, 19 * k), WithAlpha(th.Text, a));

            if (_noticeKind == "focus")
            {
                var bx = ix + (NOT_W - 66) * k;
                rr(g, bx, iy + 15 * k, 52 * k, 24 * k, 12 * k, WithAlpha(th.Accent, a));
                DrawTextClipped(g, "开始", 10f, true,
                    new RectangleF(bx, iy + 15 * k, 52 * k, 24 * k), WithAlpha(th.PlayFg, a), center: true);
                _hitNoticeBtn = new Rectangle((int)bx, (int)(iy + 15 * k), (int)(52 * k), (int)(24 * k));
                _hitNoticeBtnOn = a > 0.5;
            }
        }

        // ---- 展开态专属 ----
        _hitPrevOn = _hitPlayOn = _hitBackOn = _hitBarOn = _hitLoopOn = _hitVolOn = false;
        if (wExp > 0.02)
        {
            var a1 = Stagger(wExp, 1);
            var a2 = Stagger(wExp, 2);
            var a3 = Stagger(wExp, 3);
            var rowY = Y(104);
            var bx = ix + (EXP_W - 16) * k;

            // 音质徽标
            if (!string.IsNullOrEmpty(_quality))
                DrawChip(g, ix + 118 * k, Y(70), _quality, "note", k, WithAlpha(th.ChipBg, a1), WithAlpha(th.ChipFg, a1));

            // 返回主界面
            var sBack = HoverScale("back");
            DrawGlyph(g, "back", bx - 14 * k, rowY, 15 * k * sBack, WithAlpha(th.Sub, a1));
            _hitBack = HitBox(bx - 14 * k, rowY, 32 * k);
            _hitBackOn = a1 > 0.5;

            // 循环模式
            var sLoop = HoverScale("loop");
            DrawGlyph(g, _loop == "shuffle" ? "shuffle" : (_loop == "one" ? "repeat1" : "repeat"),
                bx - 50 * k, rowY, 15 * k * sLoop, WithAlpha(_loop == "list" ? th.Sub : th.Accent, a1));
            _hitLoop = HitBox(bx - 50 * k, rowY, 32 * k);
            _hitLoopOn = a1 > 0.5;

            // 下一首
            var sNext = HoverScale("next2");
            DrawGlyph(g, "next", bx - 86 * k, rowY, 16 * k * sNext, WithAlpha(th.Text, a1));

            // 播放键
            var playR = 19 * k * HoverScale("play");
            var playX = bx - 122 * k;
            using (var b = new SolidBrush(WithAlpha(th.PlayBg, a1)))
                g.FillEllipse(b, playX - playR, rowY - playR, playR * 2, playR * 2);
            DrawGlyph(g, _playing ? "pause" : "play", playX, rowY, 16 * k, WithAlpha(th.PlayFg, a1));
            _hitPlay = HitBox(playX, rowY, 44 * k);
            _hitPlayOn = a1 > 0.5;

            // 上一首
            var sPrev = HoverScale("prev");
            DrawGlyph(g, "prev", bx - 158 * k, rowY, 16 * k * sPrev, WithAlpha(th.Text, a1));
            _hitPrev = HitBox(bx - 158 * k, rowY, 32 * k);
            _hitPrevOn = a1 > 0.5;

            // 专注 / 混音徽标
            var chipX = ix + 118 * k;
            var chipY = Y(70);
            if (!string.IsNullOrEmpty(_quality)) chipX += (float)((20 + _quality.Length * 7.2 + 24) * k) + 6 * k;
            if (!string.IsNullOrEmpty(_focusText))
                chipX = DrawChip(g, chipX, chipY, _focusText, "timer", k, WithAlpha(th.ChipBg, a1), WithAlpha(th.ChipFg, a1)) + 6 * k;
            if (!string.IsNullOrEmpty(_mixText))
                DrawChip(g, chipX, chipY, _mixText, "rain", k, WithAlpha(th.ChipBg, a1), WithAlpha(th.ChipFg, a1));

            // 进度条（悬停加粗）
            var barX = ix + 16 * k;
            var barW = (EXP_W - 32) * k;
            var barY = Y(132);
            var barH = Math.Max(2f, (_hoverHit == "bar" || _pressed == "bar" ? 6f : 4f) * k);
            var shown = _seekPreview >= 0 ? _seekPreview : _progress;
            using (var b = new SolidBrush(WithAlpha(th.Track, a2)))
                g.FillRoundedRect(b, new RectangleF(barX, barY, barW, barH), barH / 2f);
            using (var b = new SolidBrush(WithAlpha(th.Accent, a2)))
                g.FillRoundedRect(b, new RectangleF(barX, barY, (float)(barW * shown), barH), barH / 2f);
            var knobR = (_hoverHit == "bar" || _pressed == "bar" ? 7f : 5f) * k;
            var knobX = barX + (float)(barW * shown);
            using (var b = new SolidBrush(WithAlpha(th.Accent, a2)))
                g.FillEllipse(b, knobX - knobR, barY + barH / 2f - knobR, knobR * 2, knobR * 2);
            _hitBar = new Rectangle((int)(barX - 4 * k), (int)(barY - 10 * k), (int)(barW + 8 * k), (int)(barH + 20 * k));
            _hitBarOn = a2 > 0.5;

            // 拖动时的时间气泡
            if (_seekPreview >= 0 && _pressed == "bar")
            {
                var secs = _seekPreview * ParseTotalSeconds(_total);
                var label = $"{(int)(secs / 60):00}:{(int)(secs % 60):00}";
                var bw = 52 * k;
                var bxh = knobX - bw / 2f;
                rr(g, bxh, barY - 30 * k, bw, 20 * k, 9 * k, WithAlpha(th.Accent, 1));
                DrawTextClipped(g, label, 10f, true,
                    new RectangleF(bxh, barY - 30 * k, bw, 20 * k), WithAlpha(th.PlayFg, 1), center: true);
            }

            // 时间
            using (var f = new Font("Microsoft YaHei UI", 7.5f * k / 1.5f, GraphicsUnit.Point))
            using (var b = new SolidBrush(WithAlpha(th.Sub, a2)))
            {
                g.DrawString(_time, f, b, barX, barY + 9 * k);
                var tw = g.MeasureString(_total, f).Width;
                g.DrawString(_total, f, b, barX + barW - tw, barY + 9 * k);
            }

            // 三行歌词（中心对齐 + 固定行高；切换时淡出 / 淡入）
            var ly = Y(180);
            var lw2 = (EXP_W - 32) * k;
            var fade3 = LyricFade();
            DrawLyricLine(g, _lyricPrevOld, _lyricPrev, 10f, false,
                new RectangleF(ix + 16 * k, ly - 26 * k, lw2, 15 * k), th.Sub, a3 * 0.55, fade3, k, center: true);
            DrawLyricLine(g, _lyricOld, _lyric, 12f, true,
                new RectangleF(ix + 16 * k, ly - 10 * k, lw2, 20 * k), th.Text, a3, fade3, k, center: true);
            DrawLyricLine(g, _lyricNextOld, _lyricNext, 10f, false,
                new RectangleF(ix + 16 * k, ly + 10 * k, lw2, 15 * k), th.Sub, a3 * 0.55, fade3, k, center: true);

            // 音量条
            var vy = Y(EXP_H - 18);
            var volShown = _volPreview >= 0 ? _volPreview : _volume;
            var sVol = HoverScale("vol");
            DrawGlyph(g, "volume", ix + 24 * k, vy, 13 * k * sVol, WithAlpha(th.Sub, a3));
            var vx = ix + 42 * k;
            var vw = (EXP_W - 42 - 60) * k;
            using (var b = new SolidBrush(WithAlpha(th.Track, a3)))
                g.FillRoundedRect(b, new RectangleF(vx, vy - 1.5f * k, vw, 3 * k), 1.5f * k);
            using (var b = new SolidBrush(WithAlpha(th.Accent, a3)))
                g.FillRoundedRect(b, new RectangleF(vx, vy - 1.5f * k, (float)(vw * volShown), 3 * k), 1.5f * k);
            if (_hoverHit == "vol" || _pressed == "vol")
            {
                var vr = 5 * k;
                using (var b = new SolidBrush(WithAlpha(th.Accent, a3)))
                    g.FillEllipse(b, vx + (float)(vw * volShown) - vr, vy - vr, vr * 2, vr * 2);
            }
            using (var f = new Font("Microsoft YaHei UI", 7.5f * k / 1.5f, GraphicsUnit.Point))
            using (var b = new SolidBrush(WithAlpha(th.Sub, a3)))
                g.DrawString(((int)Math.Round(volShown * 100)).ToString(), f, b, ix + (EXP_W - 16) * k - 18 * k, vy - 7 * k);
            _hitVol = new Rectangle((int)(vx - 4 * k), (int)(vy - 10 * k), (int)(vw + 8 * k), (int)(20 * k));
            _hitVolOn = a3 > 0.5;
        }

        // ---- 点击涟漪 ----
        if (_ripples.Count > 0)
        {
            var now = Environment.TickCount64;
            for (var i = _ripples.Count - 1; i >= 0; i--)
            {
                var (rx, ry, start) = _ripples[i];
                var t = (now - start) / (double)RIPPLE_MS;
                if (t >= 1) { _ripples.RemoveAt(i); continue; }
                var rad = (float)((8 + 26 * EaseOutCubic(t)) * k);
                var al = (1 - t) * 0.9;
                using var pen = new Pen(WithAlpha(th.Accent, al), Math.Max(1f, 2 * k));
                g.DrawEllipse(pen, rx - rad, ry - rad, rad * 2, rad * 2);
            }
        }

        g.Clip = savedClip;
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private float HoverScale(string id) => _hoverHit == id ? 1.08f : 1f;

    private static Rectangle HitBox(float cx, float cy, float size)
        => new((int)(cx - size / 2f), (int)(cy - size / 2f), (int)size, (int)size);

    private static double ParseTotalSeconds(string total)
    {
        if (string.IsNullOrEmpty(total)) return 0;
        var parts = total.Split(':');
        if (parts.Length != 2) return 0;
        return int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s) ? m * 60 + s : 0;
    }

    private static void rr(Graphics g, float x, float y, float w, float h, float r, Color fill)
    {
        using var b = new SolidBrush(fill);
        g.FillRoundedRect(b, new RectangleF(x, y, w, h), r);
    }

    private void DrawCover(Graphics g, RectangleF r, float radius, float k, double nowMs)
    {
        using var path = RoundedF(r, radius);
        var img = _cover;
        var flipT = (nowMs - _flipStartMs) / (double)FLIP_MS;
        var flipping = flipT >= 0 && flipT < 1;
        if (flipping && flipT >= 0.5) img = _cover;

        if (img != null && img.Width > 0 && img.Height > 0)
        {
            var clip = g.Clip;
            g.SetClip(path, CombineMode.Replace);
            var sx = flipping ? (float)Math.Abs(Math.Cos(Math.PI * flipT)) : 1f;
            if (sx < 0.04f) sx = 0.04f;
            var dw = r.Width * sx;
            var dx = r.X + (r.Width - dw) / 2f;
            var scale = Math.Max(dw / img.Width, r.Height / img.Height);
            var sw = img.Width * scale;
            var sh = img.Height * scale;
            g.DrawImage(img, new RectangleF(dx + (dw - sw) / 2f, r.Y + (r.Height - sh) / 2f, sw, sh));
            g.Clip = clip;
            using var sheen = new LinearGradientBrush(r,
                Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
            g.FillPath(sheen, path);
            return;
        }

        // 占位：渐变 + 白色爱心
        using (var brush = new LinearGradientBrush(r, Color.FromArgb(255, 150, 178), Color.FromArgb(255, 196, 214), 60f))
            g.FillPath(brush, path);
        DrawHeart(g, r.X + r.Width / 2f, r.Y + r.Height / 2f, Math.Min(r.Width, r.Height) * 0.46f,
            Color.FromArgb(235, 255, 255, 255), true);
    }

    private static void DrawHeart(Graphics g, float cx, float cy, float s, Color color, bool filled)
    {
        var rad = s * 0.29f;
        using var heart = new GraphicsPath { FillMode = FillMode.Winding };
        heart.AddEllipse(cx - s * 0.5f, cy - s * 0.42f, 2 * rad, 2 * rad);
        heart.AddEllipse(cx + s * 0.5f - 2 * rad, cy - s * 0.42f, 2 * rad, 2 * rad);
        heart.AddPolygon(new[]
        {
            new PointF(cx - s * 0.5f + 0.06f * s, cy - s * 0.14f),
            new PointF(cx + s * 0.5f - 0.06f * s, cy - s * 0.14f),
            new PointF(cx, cy + s * 0.46f)
        });
        if (filled)
        {
            using var b = new SolidBrush(color);
            g.FillPath(b, heart);
        }
        else
        {
            using var pen = new Pen(color, Math.Max(1f, s * 0.1f));
            g.DrawPath(pen, heart);
        }
    }

    private void DrawWave(Graphics g, float x, float y, float h, float k, Color color, double nowMs)
    {
        var bw = 3.2f * k;
        var gap = 2.6f * k;
        using var b = new SolidBrush(color);
        for (var i = 0; i < 5; i++)
        {
            double v;
            if (_playing)
            {
                var phase = nowMs / 1000.0 * (5.5 + i * 1.3) + i * 1.7;
                v = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(phase));
            }
            else v = 0.28;
            var bh = Math.Max(3f * k, h * (float)v);
            var bx = x + i * (bw + gap);
            g.FillRoundedRect(b, new RectangleF(bx, y - bh / 2f, bw, bh), bw / 2f);
        }
    }

    private void DrawTextClipped(Graphics g, string s, float size, bool bold, RectangleF r, Color color, bool center = false)
    {
        if (string.IsNullOrEmpty(s)) return;
        using var f = new Font("Microsoft YaHei UI", size * 0.75f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
        using var b = new SolidBrush(color);
        var sf = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        if (center)
        {
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
        }
        g.DrawString(s, f, b, r, sf);
    }

    /// <summary>歌词行：切换时旧行淡出上移、新行从下方淡入，避免硬跳。</summary>
    private void DrawLyricLine(Graphics g, string oldText, string newText, float size, bool bold,
                               RectangleF r, Color color, double alpha, double fade, float k, bool center = false)
    {
        if (fade >= 1)
        {
            DrawTextClipped(g, newText, size, bold, r, WithAlpha(color, alpha), center);
            return;
        }
        var shift = 7 * k;
        if (!string.IsNullOrEmpty(oldText))
        {
            var ro = new RectangleF(r.X, r.Y - (float)(shift * fade), r.Width, r.Height);
            DrawTextClipped(g, oldText, size, bold, ro, WithAlpha(color, alpha * (1 - fade)), center);
        }
        if (!string.IsNullOrEmpty(newText))
        {
            var rn = new RectangleF(r.X, r.Y + (float)(shift * (1 - fade)), r.Width, r.Height);
            DrawTextClipped(g, newText, size, bold, rn, WithAlpha(color, alpha * fade), center);
        }
    }

    /// <summary>歌词切换过渡进度（0 = 刚开始，1 = 完成）。</summary>
    private double LyricFade()
        => Math.Clamp((Environment.TickCount64 - _lyricSwapMs) / (double)LYRIC_FADE_MS, 0, 1);

    private float DrawChip(Graphics g, float x, float y, string text, string icon, float k, Color bg, Color fg)
    {
        using var f = new Font("Microsoft YaHei UI", 7.5f * k / 1.5f, GraphicsUnit.Point);
        var tw = g.MeasureString(text, f).Width;
        var w = tw + 34 * k;
        var h = 22 * k;
        using (var b = new SolidBrush(bg))
            g.FillRoundedRect(b, new RectangleF(x, y - h / 2f, w, h), h / 2f);
        DrawGlyph(g, icon, x + 13 * k, y, 11 * k, fg);
        using var tb = new SolidBrush(fg);
        g.DrawString(text, f, tb, x + 24 * k, y - 7.5f * k);
        return x + w;
    }

    private static void DrawGlyph(Graphics g, string kind, float cx, float cy, float size, Color color)
    {
        var h = size / 2f;
        var lw = Math.Max(1f, size * 0.1f);
        using var pen = new Pen(color, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        switch (kind)
        {
            case "play":
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.55f, cy - h * 0.85f),
                    new PointF(cx + h * 0.9f, cy),
                    new PointF(cx - h * 0.55f, cy + h * 0.85f)
                });
                break;
            case "pause":
                var bw = h * 0.42f;
                g.FillRoundedRect(brush, new RectangleF(cx - h * 0.75f, cy - h * 0.8f, bw, 1.6f * h), size * 0.07f);
                g.FillRoundedRect(brush, new RectangleF(cx + h * 0.75f - bw, cy - h * 0.8f, bw, 1.6f * h), size * 0.07f);
                break;
            case "prev":
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.85f, cy - h * 0.75f), new PointF(cx - h * 0.1f, cy), new PointF(cx + h * 0.85f, cy + h * 0.75f)
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.05f, cy - h * 0.75f), new PointF(cx - h * 0.9f, cy), new PointF(cx + h * 0.05f, cy + h * 0.75f)
                });
                break;
            case "next":
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.85f, cy - h * 0.75f), new PointF(cx + h * 0.1f, cy), new PointF(cx - h * 0.85f, cy + h * 0.75f)
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.05f, cy - h * 0.75f), new PointF(cx + h * 0.9f, cy), new PointF(cx - h * 0.05f, cy + h * 0.75f)
                });
                break;
            case "back":
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx, cy - h * 0.85f), new PointF(cx - h * 0.9f, cy - h * 0.05f), new PointF(cx + h * 0.9f, cy - h * 0.05f)
                });
                g.FillRoundedRect(brush, new RectangleF(cx - h * 0.62f, cy - h * 0.1f, 1.24f * h, 0.85f * h), size * 0.08f);
                break;
            case "timer":
                g.DrawEllipse(pen, cx - h * 0.8f, cy - h * 0.8f, 1.6f * h, 1.6f * h);
                g.DrawLine(pen, cx, cy, cx, cy - h * 0.45f);
                g.DrawLine(pen, cx, cy, cx + h * 0.35f, cy + h * 0.1f);
                break;
            case "rain":
                foreach (var (dx, dy) in new[] { (-0.45f, -0.3f), (0.1f, -0.55f), (0.5f, 0.05f) })
                    g.DrawLine(pen, cx + h * dx, cy + h * dy, cx + h * (dx - 0.22f), cy + h * (dy + 0.5f));
                break;
            case "note":
                g.FillEllipse(brush, cx - h * 0.75f, cy + h * 0.15f, h * 0.7f, h * 0.7f);
                g.DrawLine(pen, cx - h * 0.12f, cy + h * 0.5f, cx - h * 0.12f, cy - h * 0.85f);
                g.DrawLine(pen, cx - h * 0.12f, cy - h * 0.85f, cx + h * 0.7f, cy - h * 0.55f);
                break;
            case "volume":
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx - h * 0.85f, cy - h * 0.3f), new PointF(cx - h * 0.4f, cy - h * 0.3f),
                    new PointF(cx + h * 0.05f, cy - h * 0.75f), new PointF(cx + h * 0.05f, cy + h * 0.75f),
                    new PointF(cx - h * 0.4f, cy + h * 0.3f), new PointF(cx - h * 0.85f, cy + h * 0.3f)
                });
                g.DrawArc(pen, cx + h * 0.1f, cy - h * 0.55f, h * 0.85f, h * 1.1f, -55, 110);
                g.DrawArc(pen, cx + h * 0.35f, cy - h * 0.95f, h * 1.15f, h * 1.9f, -50, 100);
                break;
            case "repeat":
            case "repeat1":
                g.DrawArc(pen, cx - h * 0.8f, cy - h * 0.6f, 1.6f * h, 1.2f * h, 200, 320);
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.45f, cy - h * 0.85f), new PointF(cx + h * 0.95f, cy - h * 0.4f), new PointF(cx + h * 0.35f, cy - h * 0.3f)
                });
                if (kind == "repeat1")
                {
                    // "1" 不能压在圆弧上：字号缩小 + 对齐到圆弧内侧中心
                    using var f1 = new Font("Microsoft YaHei UI", size * 0.34f, FontStyle.Bold, GraphicsUnit.Point);
                    var one = "1";
                    var sz = g.MeasureString(one, f1);
                    g.DrawString(one, f1, brush, cx - sz.Width / 2f, cy - sz.Height / 2f + h * 0.02f);
                }
                break;
            case "shuffle":
                g.DrawLine(pen, cx - h * 0.8f, cy - h * 0.5f, cx + h * 0.8f, cy + h * 0.5f);
                g.DrawLine(pen, cx - h * 0.8f, cy + h * 0.5f, cx + h * 0.8f, cy - h * 0.5f);
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.5f, cy - h * 0.75f), new PointF(cx + h * 0.95f, cy - h * 0.5f), new PointF(cx + h * 0.5f, cy - h * 0.25f)
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(cx + h * 0.5f, cy + h * 0.25f), new PointF(cx + h * 0.95f, cy + h * 0.5f), new PointF(cx + h * 0.5f, cy + h * 0.75f)
                });
                break;
        }
    }

    private static GraphicsPath RoundedF(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = Math.Max(2f, Math.Min(radius, Math.Min(r.Width, r.Height) / 2f) * 2f);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ====================================================== 封面下载

    private void LoadCover(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _coverPrev = _cover;
            _cover = null;
            _flipStartMs = (long)_clock.Elapsed.TotalMilliseconds;
            _contentDirty = true;
            Kick();
            return;
        }

        lock (_coverLock)
        {
            if (_coverCache.TryGetValue(url, out var cached))
            {
                SwapCover(cached);
                return;
            }
        }

        if (_loadingUrl == url) return;
        _loadingUrl = url;

        _ = Task.Run(async () =>
        {
            try
            {
                var fetch = url;
                if (fetch.Contains("music.126.net", StringComparison.OrdinalIgnoreCase) &&
                    !fetch.Contains("param=", StringComparison.OrdinalIgnoreCase))
                {
                    fetch += (fetch.Contains('?') ? "&" : "?") + "param=400y400";
                }

                var bytes = await _imgClient.GetByteArrayAsync(fetch);
                using var ms = new MemoryStream(bytes);
                var bmp = new Bitmap(ms);
                lock (_coverLock)
                {
                    if (_coverCache.Count >= 24)
                    {
                        var drop = _coverCache.Keys.Take(8).ToList();
                        foreach (var k in drop)
                        {
                            if (_coverCache.TryGetValue(k, out var old) && !ReferenceEquals(old, _cover)) old.Dispose();
                            _coverCache.Remove(k);
                        }
                    }
                    _coverCache[url] = bmp;
                }

                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (_coverUrl != url) return;
                        SwapCover(bmp);
                    }));
                }
                catch { }
            }
            catch { }
            finally { _loadingUrl = ""; }
        });
    }

    /// <summary>换封面：旧图翻转到新图。</summary>
    private void SwapCover(Bitmap bmp)
    {
        if (ReferenceEquals(bmp, _cover)) return;
        _coverPrev = _cover;
        _cover = bmp;
        _flipStartMs = (long)_clock.Elapsed.TotalMilliseconds;
        _contentDirty = true;
        Kick();
    }

    // ====================================================== 交互

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovering = _islandRect.Contains(PointToClient(Cursor.Position));
        if (_hovering) _hoverSinceMs = Environment.TickCount64;
        _lastActivityMs = Environment.TickCount64;
        Kick();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovering = false;
        _hoverHit = null;
        _lastActivityMs = Environment.TickCount64;
        _seekPreview = -1;
        _volPreview = -1;
        _contentDirty = true;
        Kick();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _lastActivityMs = Environment.TickCount64;

        // 只有按在空白处才允许拖窗口。按在进度条 / 音量条 / 按钮上时不能拖，
        // 否则拖进度条会把整个岛一起拖走，根本拖不动。
        if (_mouseDown && !_dragging && _pressed == null)
        {
            var dx = e.X - _downPoint.X;
            var dy = e.Y - _downPoint.Y;
            if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)
            {
                _dragging = true;
                _dragOrigin = Cursor.Position;
                _winOrigin = Location;
            }
        }

        if (_dragging)
        {
            var cur = Cursor.Position;
            var nx = _winOrigin.X + (cur.X - _dragOrigin.X);
            var ny = _winOrigin.Y + (cur.Y - _dragOrigin.Y);
            if (Location.X != nx || Location.Y != ny) Location = new Point(nx, ny);
            return;
        }

        // 悬停命中（按钮放大 / 进度条加粗）
        var hit = HitAt(e.Location);
        if (hit != _hoverHit)
        {
            _hoverHit = hit;
            _contentDirty = true;
        }

        if (_mouseDown && _pressed == "bar" && _hitBarOn)
        {
            _seekPreview = Math.Clamp((e.X - _hitBar.X - 4 * K) / (float)Math.Max(1, _hitBar.Width - 8 * K), 0, 1);
            Kick();
        }
        else if (_mouseDown && _pressed == "vol" && _hitVolOn)
        {
            _volPreview = Math.Clamp((e.X - _hitVol.X - 4 * K) / (float)Math.Max(1, _hitVol.Width - 8 * K), 0, 1);
            Kick();
        }
    }

    private string? HitAt(Point p)
    {
        if (_hitPlayOn && _hitPlay.Contains(p)) return "play";
        if (_hitPrevOn && _hitPrev.Contains(p)) return "prev";
        if (_hitNextOn && _hitNext.Contains(p)) return "next";
        if (_hitBackOn && _hitBack.Contains(p)) return "back";
        if (_hitLoopOn && _hitLoop.Contains(p)) return "loop";
        if (_hitBarOn && _hitBar.Contains(p)) return "bar";
        if (_hitVolOn && _hitVol.Contains(p)) return "vol";
        if (_hitNoticeBtnOn && _hitNoticeBtn.Contains(p)) return "notice";
        return null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = true;
        _downPoint = e.Location;
        _lastActivityMs = Environment.TickCount64;

        _pressed = HitAt(e.Location);
        if (_pressed == "bar")
            _seekPreview = Math.Clamp((e.X - _hitBar.X - 4 * K) / (float)Math.Max(1, _hitBar.Width - 8 * K), 0, 1);
        else if (_pressed == "vol")
            _volPreview = Math.Clamp((e.X - _hitVol.X - 4 * K) / (float)Math.Max(1, _hitVol.Width - 8 * K), 0, 1);
        Kick();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var wasDragging = _dragging;
        _mouseDown = false;
        _dragging = false;
        _lastActivityMs = Environment.TickCount64;

        if (wasDragging) { _pressed = null; Kick(); return; }

        // 点击涟漪：任何一次有效点击都扩散一圈
        if (_pressed != null || _islandRect.Contains(e.Location))
            _ripples.Add((e.X, e.Y, Environment.TickCount64));

        switch (_pressed)
        {
            case "play": PlayPauseRequested?.Invoke(this, EventArgs.Empty); break;
            case "prev": PrevRequested?.Invoke(this, EventArgs.Empty); break;
            case "next": NextRequested?.Invoke(this, EventArgs.Empty); break;
            case "back": ExpandRequested?.Invoke(this, EventArgs.Empty); break;
            case "loop": LoopRequested?.Invoke(this, EventArgs.Empty); break;
            case "notice": NoticeActionRequested?.Invoke(this, EventArgs.Empty); break;
            case "bar":
                if (_seekPreview >= 0)
                {
                    _progress = _seekPreview;   // 立刻生效，别等 600ms 后的推送
                    SeekRequested?.Invoke(_seekPreview);
                }
                _seekPreview = -1;
                _contentDirty = true;
                break;
            case "vol":
                if (_volPreview >= 0)
                {
                    _volume = _volPreview;
                    VolumeRequested?.Invoke(_volPreview);
                }
                _volPreview = -1;
                _contentDirty = true;
                break;
            default:
                if (_clickExpand && _islandRect.Contains(e.Location))
                {
                    _pinned = !_pinned;
                    if (!_pinned) _hoverSinceMs = Environment.TickCount64;
                }
                break;
        }
        _pressed = null;
        _contentDirty = true;
        Kick();
    }

    /// <summary>滚轮调音量。</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_islandRect.Contains(e.Location)) return;
        var delta = e.Delta > 0 ? 0.05 : -0.05;
        VolumeRequested?.Invoke(Math.Clamp(_volume + delta, 0, 1));
        _lastActivityMs = Environment.TickCount64;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pump?.Dispose();
            _surface?.Dispose();
            lock (_coverLock)
            {
                foreach (var bmp in _coverCache.Values) bmp.Dispose();
                _coverCache.Clear();
            }
            _cover = null;
            _coverPrev = null;
            if (_dib != IntPtr.Zero) DeleteObject(_dib);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        }
        base.Dispose(disposing);
    }
}

/// <summary>灵动岛配色。三套：曜石黑 / 樱花白 / 樱花粉。</summary>
public sealed class IslandTheme
{
    public Color Bg { get; init; }
    public Color Border { get; init; }
    public Color Glow { get; init; }
    public Color Text { get; init; }
    public Color Sub { get; init; }
    public Color Accent { get; init; }
    public Color Track { get; init; }
    public Color PlayBg { get; init; }
    public Color PlayFg { get; init; }
    public Color ChipBg { get; init; }
    public Color ChipFg { get; init; }

    public static readonly IslandTheme Black = new()
    {
        Bg = Color.FromArgb(255, 12, 12, 16),
        Border = Color.FromArgb(255, 46, 46, 54),
        Glow = Color.FromArgb(70, 0, 0, 0),
        Text = Color.White,
        Sub = Color.FromArgb(255, 170, 170, 178),
        Accent = Color.FromArgb(255, 255, 140, 172),
        Track = Color.FromArgb(255, 58, 58, 66),
        PlayBg = Color.White,
        PlayFg = Color.FromArgb(255, 12, 12, 16),
        ChipBg = Color.FromArgb(255, 46, 30, 38),
        ChipFg = Color.FromArgb(255, 255, 170, 194)
    };

    public static readonly IslandTheme White = new()
    {
        Bg = Color.FromArgb(255, 255, 246, 249),
        Border = Color.White,
        Glow = Color.FromArgb(60, 120, 60, 80),
        Text = Color.FromArgb(255, 58, 42, 50),
        Sub = Color.FromArgb(255, 128, 106, 116),
        Accent = Color.FromArgb(255, 255, 107, 154),
        Track = Color.FromArgb(255, 255, 208, 222),
        PlayBg = Color.FromArgb(255, 255, 107, 154),
        PlayFg = Color.White,
        ChipBg = Color.FromArgb(255, 255, 224, 234),
        ChipFg = Color.FromArgb(255, 198, 40, 96)
    };

    public static readonly IslandTheme Pink = new()
    {
        Bg = Color.FromArgb(255, 255, 206, 222),
        Border = Color.FromArgb(255, 255, 236, 242),
        Glow = Color.FromArgb(60, 150, 40, 80),
        Text = Color.FromArgb(255, 104, 36, 62),
        Sub = Color.FromArgb(255, 158, 82, 106),
        Accent = Color.FromArgb(255, 255, 84, 132),
        Track = Color.FromArgb(255, 255, 172, 196),
        PlayBg = Color.FromArgb(255, 255, 84, 132),
        PlayFg = Color.White,
        ChipBg = Color.FromArgb(255, 255, 184, 204),
        ChipFg = Color.FromArgb(255, 140, 30, 70)
    };

    public static IslandTheme FromName(string? name) => (name ?? "").ToLowerInvariant() switch
    {
        "white" => White,
        "pink" => Pink,
        _ => Black
    };
}
