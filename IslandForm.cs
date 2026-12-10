using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// 灵动岛窗口：分层窗口 + 逐像素 alpha 自绘。
///
/// 设计要点
/// --------
/// 1. 窗口尺寸固定为「展开态 + 四周留白」，形态变形在窗口内部完成。
///    为什么不直接改窗口尺寸：分层窗口每帧 resize 要重建 DIB / 位图，
///    而且窗口位置会跟着跳；固定窗口 + 内部插值既省掉重建，又是真正的「同一个岛在变形」。
///
/// 2. 三种形态（逻辑像素）：
///      极简 132×36   闲置 / 暂停时：封面缩略 + 波形
///      紧凑 320×44   播放中：封面 + 歌名 / 歌手 + 波形 + 下一首
///      展开 420×176  点击或悬停：封面 + 标题 + 徽标 + 完整控制 + 进度条 + 歌词
///    形态之间用阻尼弹簧插值（欠阻尼，带一点过冲 → Q 弹），内容按形态权重交叉淡入淡出。
///
/// 3. 渲染仍走 FramePump（WM_RENDERFRAME），不依赖 WM_PAINT / WM_TIMER
///    （本机分层窗口的绘制消息不可靠；WM_TIMER 会被繁忙队列饿死）。
///
/// 4. 圆角由逐像素 alpha 保证，不用 Region（GDI 区域是硬锯齿）。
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

    // ---- 形态尺寸（逻辑像素，96dpi）----
    private const float MIN_W = 132f, MIN_H = 36f;
    private const float CMP_W = 320f, CMP_H = 44f;
    private const float EXP_W = 420f, EXP_H = 176f;
    private const float PAD = 28f;          // 窗口四周留给阴影 / 发光的边距
    private const int HOVER_DELAY_MS = 300;

    // ---- 弹簧（质量 = 1）。临界阻尼 = 2*sqrt(STIFF) ≈ 27.6，取 22 → 略欠阻尼，带过冲 ----
    private const double SPRING_STIFF = 190.0;
    private const double SPRING_DAMP = 22.0;

    private FramePump? _pump;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickMs;

    // ---- 配置 ----
    private string _position = "top";      // top | bottom | topLeft | topRight
    private string _sizeName = "medium";   // small | medium | large
    private bool _hoverExpand = true;
    private bool _clickExpand = true;
    private int _idleSeconds = 5;

    // ---- 数据 ----
    private string _title = "";
    private string _sub = "";
    private string _time = "00:00";
    private string _total = "--:--";
    private string _lyric = "";
    private string _focusText = "";
    private string _mixText = "";
    private bool _playing;
    private bool _focusRunning;
    private double _progress;

    // ---- 形态 ----
    private double _curW = CMP_W, _curH = CMP_H;
    private double _velW, _velH;
    private bool _pinned;                  // 点击锁定的展开
    private bool _hovering;
    private bool _dragging;
    private long _hoverSinceMs;
    private long _lastActivityMs;
    private long _lastPaintMs;

    // ---- 交互 ----
    private Point _downPoint;
    private bool _mouseDown;
    private string? _pressed;
    private Point _dragOrigin;
    private Point _winOrigin;
    private double _seekPreview = -1;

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

    // 命中区域（每帧按当前形态更新）
    private Rectangle _hitPlay, _hitPrev, _hitNext, _hitBack, _hitBar;
    private bool _hitPlayOn, _hitPrevOn, _hitNextOn, _hitBackOn, _hitBarOn;

    public event EventHandler? ExpandRequested;      // 回到主界面
    public event EventHandler? PlayPauseRequested;
    public event EventHandler? PrevRequested;
    public event EventHandler? NextRequested;
    public event Action<double>? SeekRequested;

    public IslandForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        // 关键：关掉自动缩放，否则逻辑尺寸会被 DPI 比例再除一次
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

    /// <summary>应用外观与行为设置。position / size / theme 变更会重新摆放窗口。</summary>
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

    public void ApplyState(string title, string sub, bool playing, double progress,
                           string time, string total, string lyric, string focusText, bool focusRunning, string mixText,
                           string coverUrl = "")
    {
        var trackChanged = _title != title || _playing != playing;
        _title = title ?? "";
        _sub = sub ?? "";
        _playing = playing;
        _progress = Math.Clamp(progress, 0, 1);
        _time = time ?? "";
        _total = total ?? "";
        _lyric = lyric ?? "";
        _focusText = focusText ?? "";
        _focusRunning = focusRunning;
        _mixText = mixText ?? "";
        if (trackChanged)
        {
            // 切歌 / 播放状态变化：重置闲置计时，别刚切歌就缩成极简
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

    // ---------------- 封面 ----------------

    private static readonly HttpClient _imgClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, Bitmap> _coverCache = new();
    private readonly object _coverLock = new();
    private string _coverUrl = "";
    private string _loadingUrl = "";
    private Bitmap? _cover;

    /// <summary>
    /// 封面下载 + 缓存。下载在后台线程，拿到后回到 UI 线程再换图
    /// （Render 在 UI 线程跑，不能让后台线程直接改 _cover）。
    /// </summary>
    private void LoadCover(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _cover = null;
            _contentDirty = true;
            Kick();
            return;
        }

        lock (_coverLock)
        {
            if (_coverCache.TryGetValue(url, out var cached))
            {
                _cover = cached;
                _contentDirty = true;
                Kick();
                return;
            }
        }

        if (_loadingUrl == url) return;
        _loadingUrl = url;

        _ = Task.Run(async () =>
        {
            try
            {
                // 网易云 CDN 支持 ?param=宽y高，直接要小图，省流量也省内存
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
                    // 缓存别无限涨：超过 24 张就丢最早的几张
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

                // 回到 UI 线程换图；期间可能已经切歌了，要再核对一次 URL
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (_coverUrl != url) return;
                        _cover = bmp;
                        _contentDirty = true;
                        Kick();
                    }));
                }
                catch { }
            }
            catch { /* 封面拿不到就继续用渐变 + 爱心占位 */ }
            finally { _loadingUrl = ""; }
        });
    }

    public void AnimateIn()
    {
        _closing = false;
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

    /// <summary>逻辑像素 → 物理像素的系数（DPI × 尺寸档位）。</summary>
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

    private uint? _dpiOverride;
    private RectangleF _islandRect;      // 当前岛在窗口内的矩形（命中判断用）

    /// <summary>
    /// 由宿主传入主窗口的 DPI。
    /// 必须这样做：岛窗口在 Show() 之前 GetDpiForWindow 会返回 96，
    /// 导致窗口尺寸在 476 / 714 物理像素之间来回跳，展开态会被窗口裁掉。
    /// </summary>
    public void SetDpi(uint dpi)
    {
        if (dpi == 0) return;
        _dpiOverride = dpi;
        if (IsHandleCreated) Place();
    }

    /// <summary>把窗口摆到目标位置（窗口本身是固定尺寸，岛在其内部按锚点变形）。</summary>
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
            default: // top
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

    private enum Shape { Minimal, Compact, Expanded }

    private Shape TargetShape()
    {
        var now = Environment.TickCount64;
        if (_pinned) return Shape.Expanded;
        if (_hovering && _hoverExpand && !_dragging && now - _hoverSinceMs >= HOVER_DELAY_MS) return Shape.Expanded;
        var idle = _idleSeconds > 0 && !_hovering && !_dragging
                   && now - _lastActivityMs > _idleSeconds * 1000L;
        return idle ? Shape.Minimal : Shape.Compact;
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
            Shape.Expanded => (EXP_W, EXP_H),
            _ => (CMP_W, CMP_H)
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
        // 波形只在播放时动，播放中按 ~60fps 重绘即可
        var waveTick = _playing && nowMs - _lastPaintMs >= 16;
        var needPaint = animating || _contentDirty || waveTick || _slide != _lastSlide;

        if (needPaint)
        {
            _lastPaintMs = (long)nowMs;
            var w = ClientSize.Width;
            var h = ClientSize.Height;
            if (w > 0 && h > 0)
            {
                EnsureSurface(w, h);
                if (_contentDirty || animating || waveTick)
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

        // ---- 泵的启停：只有需要动画时才跑，静止时省 CPU ----
        var keepRunning = animating || _playing || _hovering || _closing;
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

    private void PaintContent(Graphics g, int winW, int winH, float k, double nowMs)
    {
        var th = _theme;

        // ---- 岛在窗口内的矩形（按锚点）----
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

        // ---- 形态权重 ----
        // 展开态内容是纵向铺开的（进度条 / 歌词 / 徽标都在下面），
        // 所以展开权重必须看「高度」而不是宽度：宽度涨得比高度快，
        // 按宽度算会让内容在岛还没长高时就淡入，露在圆角矩形外面。
        var t1 = Math.Clamp((_curW - MIN_W) / (CMP_W - MIN_W), 0, 1);
        var t2 = Math.Clamp((_curH - CMP_H) / (EXP_H - CMP_H), 0, 1);
        var wMin = 1 - t1;
        var wCmp = t1 * (1 - t2);
        var wExp = t1 * t2;

        // 展开态元素的纵向坐标按当前岛高比例缩放（展开态满高时等于原始坐标），
        // 这样变形途中它们始终待在岛内，而不是先出现在岛外再被"接住"。
        var hRatio = hPx / (EXP_H * k);
        float Y(float yExp) => iy + yExp * k * hRatio;

        var radius = hPx < 60 * k ? hPx / 2f : Math.Min(40 * k, hPx / 2f);

        // ---- 外发光（三层，代替模糊阴影，代价极低）----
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
        {
            g.FillPath(brush, path);
        }
        using (var path = RoundedF(RectangleF.Inflate(island, -0.5f, -0.5f), radius))
        using (var pen = new Pen(th.Border, Math.Max(1f, k)))
        {
            g.DrawPath(pen, path);
        }

        // ---- 内容全部裁剪到岛圆角矩形内：即使坐标算错也不会画到岛外 ----
        var savedClip = g.Clip;
        using (var clipPath = RoundedF(island, radius))
            g.SetClip(clipPath, CombineMode.Replace);

        // ---- 封面（尺寸随形态插值）----
        var coverSize = (float)Mix(24, 32, 84, wMin, wCmp, wExp) * k;
        var coverX = ix + (float)Mix(29, 6, 16, wMin, wCmp, wExp) * k;
        var coverY = iy + (float)Mix(6, 6, 16, wMin, wCmp, wExp) * k;
        var coverR = (float)Mix(12, 16, 22, wMin, wCmp, wExp) * k;
        DrawCover(g, new RectangleF(coverX, coverY, coverSize, coverSize), coverR, k);

        // ---- 波形（极简 + 紧凑）----
        var waveA = wMin + wCmp;
        if (waveA > 0.02)
        {
            var waveX = ix + (float)Mix(73, 212, 212, wMin, wCmp, wExp) * k;
            var waveY = iy + (float)Mix(18, 22, 22, wMin, wCmp, wExp) * k;
            var waveH = (float)Mix(14, 16, 16, wMin, wCmp, wExp) * k;
            DrawWave(g, waveX, waveY, waveH, k, WithAlpha(th.Accent, waveA), nowMs);
        }

        // ---- 歌名 / 歌手（紧凑 + 展开）----
        var textA = wCmp + wExp;
        if (textA > 0.02)
        {
            var tx = ix + (float)Mix(46, 46, 114, wMin, wCmp, wExp) * k;
            var ty1 = iy + (float)Mix(10, 10, 20, wMin, wCmp, wExp) * k;
            var ty2 = iy + (float)Mix(26, 26, 42, wMin, wCmp, wExp) * k;
            var titleSize = t2 > 0.5 ? 16f : 12f;
            var subSize = t2 > 0.5 ? 11f : 10f;
            // 紧凑态文字右边界要停在波形左侧（波形从 x=212 起），留 8px 间隙；
            // 之前按 CMP_W-46-80=194 算，文字能占到 x=240，和波形叠在一起。
            // 展开态文字右边没有东西（按钮在第二行），可以一直用到右边距。
            var maxTextW = (float)Mix(158, 158, EXP_W - 114 - 16, wMin, wCmp, wExp) * k;
            DrawTextClipped(g, string.IsNullOrWhiteSpace(_title) ? "未播放" : _title, titleSize, true,
                new RectangleF(tx, ty1 - 4 * k, maxTextW, (titleSize + 8) * k), WithAlpha(th.Text, textA));
            DrawTextClipped(g, _sub, subSize, false,
                new RectangleF(tx, ty2 - 3 * k, maxTextW, (subSize + 6) * k), WithAlpha(th.Sub, textA));
        }

        // ---- 下一首（紧凑 + 展开）----
        var nextA = wCmp + wExp;
        if (nextA > 0.02)
        {
            var nx = ix + (float)Mix(CMP_W - 22, CMP_W - 22, EXP_W - 16 - 50, wMin, wCmp, wExp) * k;
            // 紧凑态在岛中部，展开态要跟播放键同一行（rowY 随岛高缩放），按展开权重混合
            var nyCmp = iy + 22 * k;
            var ny = (float)(nyCmp * (1 - wExp) + Y(82) * wExp);
            DrawGlyph(g, "next", nx, ny, 16 * k, WithAlpha(th.Text, nextA));
            _hitNext = new Rectangle((int)(nx - 16 * k), (int)(ny - 16 * k), (int)(32 * k), (int)(32 * k));
            _hitNextOn = nextA > 0.5;
        }
        else _hitNextOn = false;

        // ---- 展开态专属：上一首 / 播放 / 返回 / 徽标 / 进度 / 歌词 ----
        _hitPrevOn = _hitPlayOn = _hitBackOn = _hitBarOn = false;
        if (wExp > 0.02)
        {
            var a = wExp;
            var rowY = Y(82);
            var bx = ix + (EXP_W - 16) * k;

            // 返回主界面
            DrawGlyph(g, "back", bx - 14 * k, rowY, 15 * k, WithAlpha(th.Sub, a));
            _hitBack = new Rectangle((int)(bx - 30 * k), (int)(rowY - 16 * k), (int)(32 * k), (int)(32 * k));
            _hitBackOn = a > 0.5;

            // 播放键（圆形）
            var playR = 19 * k;
            var playX = bx - 86 * k;
            using (var b = new SolidBrush(WithAlpha(th.PlayBg, a)))
                g.FillEllipse(b, playX - playR, rowY - playR, playR * 2, playR * 2);
            DrawGlyph(g, _playing ? "pause" : "play", playX, rowY, 16 * k, WithAlpha(th.PlayFg, a));
            _hitPlay = new Rectangle((int)(playX - 22 * k), (int)(rowY - 22 * k), (int)(44 * k), (int)(44 * k));
            _hitPlayOn = a > 0.5;

            // 上一首
            var prevX = bx - 122 * k;
            DrawGlyph(g, "prev", prevX, rowY, 16 * k, WithAlpha(th.Text, a));
            _hitPrev = new Rectangle((int)(prevX - 16 * k), (int)(rowY - 16 * k), (int)(32 * k), (int)(32 * k));
            _hitPrevOn = a > 0.5;

            // 徽标：专注计时 / 环境混音
            var chipX = ix + 114 * k;
            if (!string.IsNullOrEmpty(_focusText))
            {
                chipX = DrawChip(g, chipX, rowY, _focusText, "timer", k, WithAlpha(th.ChipBg, a), WithAlpha(th.ChipFg, a)) + 6 * k;
            }
            if (!string.IsNullOrEmpty(_mixText))
            {
                DrawChip(g, chipX, rowY, _mixText, "rain", k, WithAlpha(th.ChipBg, a), WithAlpha(th.ChipFg, a));
            }

            // 进度条
            var barX = ix + 16 * k;
            var barW = (EXP_W - 32) * k;
            var barY = Y(118);
            var barH = Math.Max(2f, 4 * k);
            var shown = _seekPreview >= 0 ? _seekPreview : _progress;
            using (var b = new SolidBrush(WithAlpha(th.Track, a)))
                g.FillRoundedRect(b, new RectangleF(barX, barY, barW, barH), barH / 2f);
            using (var b = new SolidBrush(WithAlpha(th.Accent, a)))
                g.FillRoundedRect(b, new RectangleF(barX, barY, (float)(barW * shown), barH), barH / 2f);
            var knobR = 5 * k;
            using (var b = new SolidBrush(WithAlpha(th.Accent, a)))
                g.FillEllipse(b, barX + (float)(barW * shown) - knobR, barY + barH / 2f - knobR, knobR * 2, knobR * 2);
            _hitBar = new Rectangle((int)(barX - 4 * k), (int)(barY - 10 * k), (int)(barW + 8 * k), (int)(barH + 20 * k));
            _hitBarOn = a > 0.5;

            // 时间
            using (var f = new Font("Microsoft YaHei UI", 7.5f * k / 1.5f, GraphicsUnit.Point))
            using (var b = new SolidBrush(WithAlpha(th.Sub, a)))
            {
                g.DrawString(_time, f, b, barX, barY + 9 * k);
                var tw = g.MeasureString(_total, f).Width;
                g.DrawString(_total, f, b, barX + barW - tw, barY + 9 * k);
            }

            // 歌词
            if (!string.IsNullOrWhiteSpace(_lyric))
            {
                using var f = new Font("Microsoft YaHei UI", 8.2f * k / 1.5f, GraphicsUnit.Point);
                using var b = new SolidBrush(WithAlpha(th.Sub, a));
                var size = g.MeasureString(_lyric, f);
                var maxW = barW;
                if (size.Width > maxW)
                {
                    // 超长歌词截断加省略号
                    var cut = _lyric;
                    while (cut.Length > 2 && g.MeasureString(cut + "…", f).Width > maxW) cut = cut[..^1];
                    _lyricShown = cut + "…";
                    size = g.MeasureString(_lyricShown, f);
                }
                else _lyricShown = _lyric;
                g.DrawString(_lyricShown, f, b, ix + island.Width / 2f - size.Width / 2f, Y(EXP_H - 30));
            }
        }

        // 恢复裁剪（内容之外的发光 / 背景不受影响）
        g.Clip = savedClip;
    }

    private string _lyricShown = "";

    private void DrawCover(Graphics g, RectangleF r, float radius, float k)
    {
        using var path = RoundedF(r, radius);
        var img = _cover;
        if (img != null && img.Width > 0 && img.Height > 0)
        {
            // 真实封面：按 cover 方式等比裁剪填满圆角框
            var clip = g.Clip;
            g.SetClip(path, CombineMode.Replace);
            var scale = Math.Max(r.Width / img.Width, r.Height / img.Height);
            var dw = img.Width * scale;
            var dh = img.Height * scale;
            g.DrawImage(img, new RectangleF(r.X + (r.Width - dw) / 2f, r.Y + (r.Height - dh) / 2f, dw, dh));
            g.Clip = clip;
            // 轻微高光，和占位封面保持一致的质感
            using var sheen = new LinearGradientBrush(r,
                Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
            g.FillPath(sheen, path);
            return;
        }

        using (var brush = new LinearGradientBrush(r, Color.FromArgb(255, 150, 178), Color.FromArgb(255, 196, 214), 60f))
            g.FillPath(brush, path);
        // 白色爱心（AMS 品牌）：心形整体宽度取封面的 0.46，之前直接用封面边长会撑满并被裁
        var s = Math.Min(r.Width, r.Height) * 0.46f;
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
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
        using var white = new SolidBrush(Color.FromArgb(235, 255, 255, 255));
        g.FillPath(white, heart);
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

    private void DrawTextClipped(Graphics g, string s, float size, bool bold, RectangleF r, Color color)
    {
        if (string.IsNullOrEmpty(s)) return;
        using var f = new Font("Microsoft YaHei UI", size * 0.75f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
        using var b = new SolidBrush(color);
        var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(s, f, b, r, sf);
    }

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
            case "back":   // 房子：回到主界面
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

    // ====================================================== 交互

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        // 注意：窗口比岛大一圈（四周留白 + 岛下方空白），真正进入岛矩形才算悬停
        _hovering = _islandRect.Contains(PointToClient(Cursor.Position));
        if (_hovering) _hoverSinceMs = Environment.TickCount64;
        _lastActivityMs = Environment.TickCount64;
        Kick();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovering = false;
        _lastActivityMs = Environment.TickCount64;
        _seekPreview = -1;
        Kick();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _lastActivityMs = Environment.TickCount64;

        var inside = _islandRect.Contains(e.Location);
        if (inside && !_hovering)
        {
            _hovering = true;
            _hoverSinceMs = Environment.TickCount64;
            Kick();
        }
        else if (!inside && _hovering && !_mouseDown)
        {
            _hovering = false;
            Kick();
        }

        if (_mouseDown && !_dragging)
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

        // 展开态：拖进度条预览
        if (_mouseDown && _pressed == "bar" && _hitBarOn)
        {
            _seekPreview = Math.Clamp((e.X - _hitBar.X - 4 * K) / (float)Math.Max(1, _hitBar.Width - 8 * K), 0, 1);
            Kick();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = true;
        _downPoint = e.Location;
        _lastActivityMs = Environment.TickCount64;

        _pressed = null;
        if (_hitPlayOn && _hitPlay.Contains(e.Location)) _pressed = "play";
        else if (_hitPrevOn && _hitPrev.Contains(e.Location)) _pressed = "prev";
        else if (_hitNextOn && _hitNext.Contains(e.Location)) _pressed = "next";
        else if (_hitBackOn && _hitBack.Contains(e.Location)) _pressed = "back";
        else if (_hitBarOn && _hitBar.Contains(e.Location))
        {
            _pressed = "bar";
            _seekPreview = Math.Clamp((e.X - _hitBar.X - 4 * K) / (float)Math.Max(1, _hitBar.Width - 8 * K), 0, 1);
        }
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

        switch (_pressed)
        {
            case "play": PlayPauseRequested?.Invoke(this, EventArgs.Empty); break;
            case "prev": PrevRequested?.Invoke(this, EventArgs.Empty); break;
            case "next": NextRequested?.Invoke(this, EventArgs.Empty); break;
            case "back": ExpandRequested?.Invoke(this, EventArgs.Empty); break;
            case "bar":
                if (_seekPreview >= 0) SeekRequested?.Invoke(_seekPreview);
                _seekPreview = -1;
                break;
            default:
                // 空白处：点击展开 / 收起（只有点在岛矩形内才算，窗口四周的留白不算）
                if (_clickExpand && _islandRect.Contains(e.Location))
                {
                    _pinned = !_pinned;
                    if (!_pinned) _hoverSinceMs = Environment.TickCount64;
                }
                break;
        }
        _pressed = null;
        Kick();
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

    /// <summary>black / white / pink，其它值按 black 处理（调用方应先解析 auto）。</summary>
    public static IslandTheme FromName(string? name) => (name ?? "").ToLowerInvariant() switch
    {
        "white" => White,
        "pink" => Pink,
        _ => Black
    };
}
