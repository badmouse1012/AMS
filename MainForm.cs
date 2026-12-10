using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AMS;

public sealed class MainForm : Form
{
    private readonly WebView2 _web = new();
    private readonly NeteaseAuth _netease = new();
    private CoreWebView2Environment? _env;

    // 托盘 + 关闭行为：使用 WinForms 官方组件，避免手写 Shell_NotifyIcon 被拦截。
    private NotifyIcon? _tray;
    private Icon? _trayIcon;   // 持有引用，防止 GC 回收图标句柄
    private TrayMenu? _trayMenu;
    private bool _forceExit;
    private Rectangle _normalBounds;
    private bool _islandMode;
    private System.Windows.Forms.Timer? _morphTimer;
    private FramePump? _fadePump;
    private double _fadeFrom, _fadeTarget;
    private int _fadeMs;
    private System.Diagnostics.Stopwatch? _fadeSw;
    private Action? _fadeDone;
    private const int WM_FADEFRAME = 0x8003;
    private IslandForm? _island;
    private IslandConfig _islandCfg = new();
    private string _appTheme = "light";          // 页面当前主题：light | dark | pink（由 app-theme 命令更新）
    private System.Windows.Forms.Timer? _fullscreenTimer;
    private bool _islandHiddenByFullscreen;

    /// <summary>灵动岛外观与行为设置（settings.json 的 island 段）。</summary>
    private sealed class IslandConfig
    {
        public string Theme = "auto";          // auto | black | white | pink
        public string Position = "top";        // top | bottom | topLeft | topRight
        public string Size = "medium";         // small | medium | large
        public bool HoverExpand = false;       // 默认关：展开要靠点击
        public bool ClickExpand = true;
        public int IdleSeconds = 5;
        public bool HideOnFullscreen = false;
    }
    private readonly StringBuilder _log = new();

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_BORDER_COLOR = 34;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static string? _dataDir;

    private static string AppDataDir
    {
        get
        {
            if (_dataDir != null) return _dataDir;

            // keep the profile OUTSIDE the install folder: publishing a new
            // build replaces dist\, which used to wipe the cookie/profile
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AMSPlayer"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AMSPlayer"),
                Path.Combine(Path.GetTempPath(), "AMSPlayer"),
                Path.Combine(AppContext.BaseDirectory, "data")
            };

            foreach (var c in candidates)
            {
                try
                {
                    Directory.CreateDirectory(c);
                    _dataDir = c;
                    return c;
                }
                catch { }
            }

            _dataDir = Path.GetTempPath();
            return _dataDir;
        }
    }

    public MainForm()
    {
        Text = "AMS";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        // NOTE: WebView2 cannot create its controller on a layered/transparent
        // parent (fails with E_UNEXPECTED), so the window stays opaque and the
        // rounded corners come from DWM instead of a transparency key.
        BackColor = Color.FromArgb(238, 244, 251);
        DoubleBuffered = true;
        KeyPreview = true;

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(238, 244, 251);
        Controls.Add(_web);

        // paint a small still of the intro card on the form so the 1-2s while
        // WebView2 boots already looks like the splash, not an empty window
        try
        {
            var still = Path.Combine(AppContext.BaseDirectory, "app", "startup.png");
            if (File.Exists(still))
            {
                BackgroundImage = Image.FromFile(still);
                BackgroundImageLayout = ImageLayout.Center;
            }
        }
        catch { }

        // 窗口/任务栏图标用 exe 里嵌入的那张（粉色爱心）
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        SetupTray();

        // initialization is driven from Program.Main so the splash window can
        // own the screen while WebView2 boots in the background
    }

    /// <summary>托盘专用图标：优先读 ams.ico 文件，退回 exe 内嵌。</summary>
    private Icon GetTrayIcon()
    {
        if (_trayIcon != null) return _trayIcon;
        try
        {
            var p = Path.Combine(AppContext.BaseDirectory, "ams.ico");
            if (File.Exists(p))
            {
                _trayIcon = new Icon(p, 32, 32);
                return _trayIcon;
            }
        }
        catch { }
        try
        {
            var i = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (i != null) return i;
        }
        catch { }
        return SystemIcons.Application;
    }

    /// <summary>托盘图标：双击恢复窗口，右键菜单可显示/彻底退出。</summary>
    private void SetupTray()
    {
        try
        {
            if (_tray != null) return;

            // 菜单外观自绘（方案 B：粉色品牌卡），行为与原来一致：显示 / 播放控制 / 进岛 / 退出
            _trayMenu = new TrayMenu(
                onShow: RestoreFromTray,
                onPrev: () => SendToPage("pill-prev"),
                onToggle: () => SendToPage("pill-play"),
                onNext: () => SendToPage("pill-next"),
                onIsland: EnterIslandFromTray,
                onQuit: ExitApp);
            var menu = _trayMenu.Menu;

            var tray = new NotifyIcon
            {
                Icon = GetTrayIcon(),
                Text = "AMS · 双击显示窗口",
                ContextMenuStrip = menu,
                Visible = false
            };
            tray.DoubleClick += (_, _) => RestoreFromTray();
            _tray = tray;
            Note("managed NotifyIcon created");
        }
        catch (Exception ex)
        {
            Note("tray setup FAILED: " + ex.Message);
        }
    }

    private void HideToTray()
    {
        try
        {
            if (_tray == null) SetupTray();
            if (_tray == null)
            {
                Note("hide to tray aborted: NotifyIcon unavailable");
                MessageBox.Show(this, "托盘图标初始化失败，AMS 仍保持打开。", "AMS",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // NotifyIcon 会处理外壳重启后的图标恢复，以及双击/右键消息。
            _tray.Visible = true;
            if (!_tray.Visible)
                throw new InvalidOperationException("Windows 没有接受托盘图标。");

            Hide();
            Note("hidden to tray with managed NotifyIcon");
        }
        catch (Exception ex)
        {
            Note("hide to tray failed: " + ex);
            if (!Visible) Show();
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            MessageBox.Show(this, "AMS 无法进入系统托盘，窗口已恢复。\r\n" + ex.Message,
                "AMS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // 任务栏按钮、Win+Down 等原生最小化也统一进入托盘。
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && !_forceExit && !_islandMode)
            HideToTray();
    }

    private void RestoreFromTray()
    {
        try
        {
            DeleteTrayIcon();
            Show();
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            Activate();
            Note("restored from tray");
        }
        catch { }
    }

    private void ExitApp()
    {
        _forceExit = true;
        DeleteTrayIcon();
        Close();
    }

    /// <summary>
    /// 托盘菜单 → 进入灵动岛。
    /// 先把主窗口以 Opacity = 0 显示出来（不能 Hide：Hide 会让 WebView2 挂起渲染管线），
    /// 再走正常的 EnterIslandMode，这样既不会闪现主界面，也不会白屏。
    /// </summary>
    private void EnterIslandFromTray()
    {
        try
        {
            DeleteTrayIcon();
            Opacity = 0;
            Show();
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            EnterIslandMode();
            Note("entered island from tray");
        }
        catch (Exception ex)
        {
            Note("enter island from tray failed: " + ex.Message);
            try { Opacity = 1; } catch { }
        }
    }

    private void DeleteTrayIcon()
    {
        if (_tray == null) return;
        _tray.Visible = false;
        Note("managed NotifyIcon hidden");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Note($"form-closing reason={e.CloseReason} force={_forceExit}");

        // 关机 / 任务管理器强杀 直接放行
        var skipAsk = e.CloseReason == CloseReason.WindowsShutDown
                   || e.CloseReason == CloseReason.TaskManagerClosing;

        if (_forceExit || skipAsk) return;

        // 其余情况先取消关闭，交给页面里的自定义弹窗决定
        e.Cancel = true;

        try
        {
            if (_web.CoreWebView2 != null)
            {
                // 让窗口回到前台，保证用户能看到弹窗
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                Post(new { cmd = "ask-close" });
                return;
            }
        }
        catch { }

        AskCloseFallback();
    }

    /// <summary>页面不可用时的兜底：系统对话框。</summary>
    private void AskCloseFallback()
    {
        var trayBtn = new TaskDialogButton("最小化到托盘");
        var exitBtn = new TaskDialogButton("完全退出");
        var page = new TaskDialogPage
        {
            Caption = "AMS",
            Heading = "要退到哪里？",
            Text = "AMS 可以留在托盘继续运行，也可以完全退出。",
            Icon = TaskDialogIcon.Information,
            Buttons = { trayBtn, exitBtn },
            DefaultButton = trayBtn
        };
        try
        {
            var result = TaskDialog.ShowDialog(this, page);
            if (result == trayBtn) HideToTray();
            else if (result == exitBtn) ExitApp();
        }
        catch { ExitApp(); }
    }

    private void Note(string s)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff}  {s}";
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "diag.txt"),
                line + Environment.NewLine);
        }
        catch { }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var round = DWMWCP_ROUND;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            // drop the 1px system border the thick frame paints around the window
            int noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));
        }
        catch { }
    }

    /// <summary>变形期间通知页面冻结动画，减少每帧重排。</summary>
    private void SetMorphing(bool on)
    {
        try
        {
            var core = _web.CoreWebView2;
            if (core == null) return;
            core.PostWebMessageAsJson("{\"cmd\":\"morphing\"," + "\"on\":" + (on ? "true" : "false") + "}");
        }
        catch { }
    }

    /// <summary>窗口 bounds 的平滑过渡（带回弹）。</summary>
    private void AnimateBounds(Rectangle to, int durationMs)
    {
        try
        {
            _morphTimer?.Stop();
            _morphTimer?.Dispose();
            _morphTimer = null;

            var from = Bounds;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timer = new System.Windows.Forms.Timer { Interval = 15 };
            _morphTimer = timer;

            timer.Tick += (_, _) =>
            {
                if (!IsHandleCreated) { timer.Stop(); return; }
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                // easeOutBack：末尾轻微过冲，进去时更"弹"
                var e = 1.0 + 2.4 * Math.Pow(t - 1, 3) + 1.4 * Math.Pow(t - 1, 2);
                var x = (int)Math.Round(from.X + (to.X - from.X) * e);
                var y = (int)Math.Round(from.Y + (to.Y - from.Y) * e);
                var w = Math.Max(80, (int)Math.Round(from.Width + (to.Width - from.Width) * e));
                var h = Math.Max(50, (int)Math.Round(from.Height + (to.Height - from.Height) * e));
                try { Bounds = new Rectangle(x, y, w, h); } catch { }
                if (t >= 1.0)
                {
                    timer.Stop();
                    try { Bounds = to; } catch { }
                    SetMorphing(false);
                }
            };
            timer.Start();
        }
        catch (Exception ex) { Note("animate bounds failed: " + ex.Message); }
    }

    /// <summary>
    /// 进入灵动岛：主窗口淡出，岛窗口淡入 + 自底边上滑。
    /// 主窗口尺寸完全不变、不 Hide()（Hide 会让 WebView2 挂起渲染，恢复白屏几秒），
    /// 淡出到 0 后保持透明，渲染管线继续运行。
    /// </summary>
    public void EnterIslandMode(int cssW = 680, int cssH = 150)
    {
        if (_islandMode) return;
        try
        {
            _islandMode = true;
            _normalBounds = Bounds;
            // 注意：不要切换 ShowInTaskbar！该属性会重建窗口句柄，WebView2 子窗口随之丢失，
            // 返回时整页白屏数秒。窗口全透明期间任务栏缩略图本就是空白，保留按钮无副作用。

            if (_island == null)
            {
                _island = new IslandForm();
                _island.ExpandRequested += (_, _) => ExitIslandMode();
                _island.PlayPauseRequested += (_, _) => SendToPage("pill-play");
                _island.PrevRequested += (_, _) => SendToPage("pill-prev");
                _island.NextRequested += (_, _) => SendToPage("pill-next");
                _island.SeekRequested += p =>
                    SendToPageRaw("{\"cmd\":\"pill-seek\",\"p\":" + p.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + "}");
                _island.LikeRequested += (_, _) => SendToPage("pill-like");
                _island.LoopRequested += (_, _) => SendToPage("pill-loop");
                _island.VolumeRequested += v =>
                    SendToPageRaw("{\"cmd\":\"pill-volume\",\"v\":" + v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "}");
                _island.NoticeActionRequested += (_, _) => SendToPage("pill-focus-rest");
            }

            // 岛窗口自己取 DPI 不可靠（Show 之前 GetDpiForWindow 返回 96），用主窗口的
            var dpi = GetDpiForWindow(Handle);
            if (dpi == 0) dpi = (uint)DeviceDpi;
            _island.SetDpi(dpi);

            // 尺寸 / 位置 / 配色 / 交互全部由 IslandForm 自己按设置算，宿主不再手动摆 Bounds
            ApplyIslandConfig();

            _island.TopMost = true;
            _island.Show();
            _island.Place();          // Show() 会应用 StartPosition，显示之后必须再定位一次
            _island.BringToFront();
            _island.AnimateIn();

            StartFullscreenWatch();
            FadeMain(0, 280, null);
            Note($"enter island: {_island.Bounds} pos={_islandCfg.Position} theme={_islandCfg.Theme}");
        }
        catch (Exception ex) { Note("enter island failed: " + ex.Message); }
    }

    // ---------------- 灵动岛设置 ----------------

    private IslandConfig ReadIslandConfig()
    {
        var cfg = new IslandConfig();
        try
        {
            if (!File.Exists(SettingsPath)) return cfg;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsPath));
            if (!doc.RootElement.TryGetProperty("island", out var isl)) return cfg;

            if (isl.TryGetProperty("theme", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String)
                cfg.Theme = v.GetString() ?? cfg.Theme;
            if (isl.TryGetProperty("position", out v) && v.ValueKind == System.Text.Json.JsonValueKind.String)
                cfg.Position = v.GetString() ?? cfg.Position;
            if (isl.TryGetProperty("size", out v) && v.ValueKind == System.Text.Json.JsonValueKind.String)
                cfg.Size = v.GetString() ?? cfg.Size;
            if (isl.TryGetProperty("hoverExpand", out v) && (v.ValueKind == System.Text.Json.JsonValueKind.True || v.ValueKind == System.Text.Json.JsonValueKind.False))
                cfg.HoverExpand = v.GetBoolean();
            if (isl.TryGetProperty("clickExpand", out v) && (v.ValueKind == System.Text.Json.JsonValueKind.True || v.ValueKind == System.Text.Json.JsonValueKind.False))
                cfg.ClickExpand = v.GetBoolean();
            if (isl.TryGetProperty("idleSeconds", out v) && v.ValueKind == System.Text.Json.JsonValueKind.Number)
                cfg.IdleSeconds = (int)Math.Clamp(v.GetDouble(), 0, 600);
            if (isl.TryGetProperty("hideOnFullscreen", out v) && (v.ValueKind == System.Text.Json.JsonValueKind.True || v.ValueKind == System.Text.Json.JsonValueKind.False))
                cfg.HideOnFullscreen = v.GetBoolean();
        }
        catch { }
        return cfg;
    }

    /// <summary>auto 配色跟随应用本体主题：浅色 → 白，深色 → 黑，粉色 → 粉。</summary>
    private static string MapAppTheme(string app) => app switch
    {
        "dark" => "black",
        "pink" => "pink",
        _ => "white"
    };

    private void ApplyIslandConfig()
    {
        _islandCfg = ReadIslandConfig();
        var theme = _islandCfg.Theme == "auto" ? MapAppTheme(_appTheme) : _islandCfg.Theme;
        _island?.Configure(_islandCfg.Position, _islandCfg.Size, theme,
                           _islandCfg.HoverExpand, _islandCfg.ClickExpand, _islandCfg.IdleSeconds);
    }

    // ---------------- 全屏检测（设置里可关，默认不隐藏） ----------------

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private bool IsForegroundFullscreen()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle) return false;
            if (!GetWindowRect(fg, out var r)) return false;
            var wa = Screen.FromHandle(fg).Bounds;
            // 铺满整块屏幕（不是工作区）就当作全屏
            return r.Left <= wa.Left && r.Top <= wa.Top
                && r.Right >= wa.Right && r.Bottom >= wa.Bottom;
        }
        catch { return false; }
    }

    private void StartFullscreenWatch()
    {
        _fullscreenTimer ??= new System.Windows.Forms.Timer { Interval = 1000 };
        _fullscreenTimer.Tick -= OnFullscreenTick;
        _fullscreenTimer.Tick += OnFullscreenTick;
        _fullscreenTimer.Start();
    }

    private void StopFullscreenWatch()
    {
        _fullscreenTimer?.Stop();
        _islandHiddenByFullscreen = false;
    }

    private void OnFullscreenTick(object? sender, EventArgs e)
    {
        if (!_islandMode || _island == null) return;
        var shouldHide = _islandCfg.HideOnFullscreen && IsForegroundFullscreen();
        if (shouldHide == _islandHiddenByFullscreen) return;
        _islandHiddenByFullscreen = shouldHide;
        try
        {
            if (shouldHide) _island.Hide();
            else { _island.Show(); _island.Place(); _island.BringToFront(); }
        }
        catch { }
    }

    public void ExitIslandMode()
    {
        if (!_islandMode) return;
        try
        {
            Note("exit-island called from: " + new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.GetMethod()?.Name);
            _islandMode = false;

            // 先恢复主窗口几何（此时仍透明），等岛退场完成再淡入，避免两个窗口同时抢视觉。
            // 注意：WindowState 赋值即使值相同也会发 SW_SHOWNORMAL，触发 WebView2 重建
            // 渲染表面 → 返回瞬间新旧画面半透明重影。只在确实不同时才赋值。
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            if (_normalBounds.Width > 0 && Bounds != _normalBounds)
                SetBounds(_normalBounds.X, _normalBounds.Y, _normalBounds.Width, _normalBounds.Height);

            void Restore()
            {
                // 通知页面退出 island-mode（独立岛窗口的返回按钮不经过页面 setPill，
                // 不通知的话主内容保持隐藏 → 返回后整页白屏）。
                // immediate：独立窗口方案下主窗口几何不变，无需旧变形设计的 290ms 等待
                SendToPageRaw("{\"cmd\":\"exit-island\",\"immediate\":true}");
                FadeMain(1, 300, null);
                Activate();
                Note("exit island mode: main window restored");
            }

            if (_island != null && _island.Visible) _island.AnimateOut(Restore);
            else Restore();

            StopFullscreenWatch();
        }
        catch (Exception ex) { Note("exit island failed: " + ex.Message); }
    }

    /// <summary>主窗口透明度渐变（ease-in-out）。不能改用 Hide()，见 EnterIslandMode 注释。
    /// 用 FramePump 驱动：WM_TIMER 在 WebView2 繁忙队列下会被饿死，掉帧严重。</summary>
    private void FadeMain(double target, int ms, Action? done)
    {
        _fadePump?.Stop();
        _fadeFrom = Opacity;
        _fadeTarget = target;
        _fadeMs = ms;
        _fadeDone = done;
        _fadeSw = System.Diagnostics.Stopwatch.StartNew();
        _fadePump ??= new FramePump(Handle, WM_FADEFRAME, 300);
        _fadePump.Start();
    }

    private void FadeStep()
    {
        if (_fadeSw == null) return;
        var t = Math.Min(1, _fadeSw.Elapsed.TotalMilliseconds / _fadeMs);
        var e = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
        Opacity = _fadeFrom + (_fadeTarget - _fadeFrom) * e;
        if (t >= 1)
        {
            _fadePump?.Stop();
            _fadeSw = null;
            Opacity = _fadeTarget;
            var cb = _fadeDone;
            _fadeDone = null;
            cb?.Invoke();
        }
    }

    /// <summary>给页面发一条原始 JSON 命令（必须 AsString，页面做 JSON.parse）。</summary>
    private void SendToPageRaw(string json)
    {
        try { _web.CoreWebView2?.PostWebMessageAsString(json); } catch { }
    }

    /// <summary>给页面发一条命令（岛窗口的按钮用）。</summary>
    private void SendToPage(string cmd)
    {
        try
        {
            var core = _web.CoreWebView2;
            if (core == null) return;
            // 必须用 AsString：页面处理器是 JSON.parse(ev.data)，
            // AsJson 送达的是对象，parse 会抛异常被吞 → 消息静默丢失
            core.PostWebMessageAsString("{\"cmd\":\"" + cmd + "\"}");
        }
        catch { }
    }

    /// <summary>窗口 bounds 平滑过渡（尺寸和位置一起变）。</summary>
    private void AnimateTo(Rectangle to, int durationMs)
    {
        try
        {
            _morphTimer?.Stop();
            _morphTimer?.Dispose();
            _morphTimer = null;

            var from = Bounds;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timer = new System.Windows.Forms.Timer { Interval = 12 };
            _morphTimer = timer;

            timer.Tick += (_, _) =>
            {
                if (!IsHandleCreated) { timer.Stop(); return; }
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                // easeOutBack：末尾轻微过冲
                var e = 1.0 + 2.4 * Math.Pow(t - 1, 3) + 1.4 * Math.Pow(t - 1, 2);
                var x = (int)Math.Round(from.X + (to.X - from.X) * e);
                var y = (int)Math.Round(from.Y + (to.Y - from.Y) * e);
                var w = Math.Max(120, (int)Math.Round(from.Width + (to.Width - from.Width) * e));
                var h = Math.Max(60, (int)Math.Round(from.Height + (to.Height - from.Height) * e));
                try { Bounds = new Rectangle(x, y, w, h); } catch { }
                if (t >= 1.0)
                {
                    timer.Stop();
                    try { Bounds = to; } catch { }
                }
            };
            timer.Start();
        }
        catch (Exception ex) { Note("animate location failed: " + ex.Message); }
    }

    private void LayoutWindow()
    {
        // 灵动岛模式下窗口位置/尺寸是受控的，绝不能被重新居中
        if (_islandMode) return;

        var wa = Screen.PrimaryScreen!.WorkingArea;
        var dpi = GetDpiForWindow(Handle);
        if (dpi == 0) dpi = (uint)DeviceDpi;
        var scale = dpi / 96.0;

        // design target in CSS px
        var cssW = 1500.0;
        var cssH = 930.0;

        var w = (int)Math.Round(cssW * scale);
        var h = (int)Math.Round(cssH * scale);

        // never exceed the work area (leave a small breathing margin)
        w = Math.Min(w, (int)(wa.Width * 0.97));
        h = Math.Min(h, (int)(wa.Height * 0.96));

        Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);

        Note($"workArea={wa} dpi={dpi} scale={scale:F2} window={Bounds}");
    }

    /// <summary>Raised once the page has finished its first navigation.</summary>
    public event EventHandler? Ready;

    /// <summary>Boot the WebView2 side without showing the window yet.</summary>
    public async void Initialize()
    {
        try
        {
            LayoutWindow();
            Directory.CreateDirectory(AppDataDir);
            var dataDir = Path.Combine(AppDataDir, "WebView2");
            Note($"userDataFolder={dataDir}");

            CoreWebView2Environment env;
            try
            {
                // 只保留必要的参数。之前那批 GPU 强制开关在部分显卡上会退回软件渲染，反而更卡。
                var envOpts = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                env = await CoreWebView2Environment.CreateAsync(null, dataDir, envOpts);
                await _web.EnsureCoreWebView2Async(env);
            }
            catch (Exception exEnv)
            {
                // a broken profile can make the controller fail with E_UNEXPECTED;
                // retry once with a fresh folder, then with the default one
                Note("first webview init failed: " + exEnv.Message);
                var altDir = Path.Combine(AppDataDir, "WebView2-" + Environment.TickCount);
                try
                {
                    env = await CoreWebView2Environment.CreateAsync(null, altDir);
                    await _web.EnsureCoreWebView2Async(env);
                    Note("retried with " + altDir);
                }
                catch (Exception ex2)
                {
                    Note("retry failed: " + ex2.Message + " — using default profile");
                    env = await CoreWebView2Environment.CreateAsync();
                    await _web.EnsureCoreWebView2Async(env);
                }
            }
            Note("controller ready");
            try { _netease.LoadSession(Path.Combine(AppDataDir, "netease.session")); } catch { }
            _env = env;   // 登录窗口复用同一个环境，避免第二个浏览器进程卡死

            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            var appDir = Path.Combine(AppContext.BaseDirectory, "app");
            Note($"appDir={appDir} exists={Directory.Exists(appDir)}");
            core.SetVirtualHostNameToFolderMapping("ams.local", appDir, CoreWebView2HostResourceAccessKind.Allow);

            core.WebMessageReceived += OnWebMessage;
            // cache-bust: WebView2 caches virtual-host pages, which would keep
            // serving a previous build after the app is updated
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess) Ready?.Invoke(this, EventArgs.Empty);
            };
            core.Navigate("https://ams.local/index.html?v=" + DateTime.Now.Ticks);
            Note("navigated");
        }
        catch (Exception ex)
        {
            Note("FATAL " + ex);
            ShowFatal(ex);
            Ready?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ApplyZoom();

        // 句柄就绪后再确保一次托盘对象
        if (_tray == null) SetupTray();
    }

    /// <summary>Clip the window to a 24px rounded rectangle. Works together with the
    /// transparent WebView2 background + CSS corner radius in the page.</summary>
    private void ApplyRoundedRegion()
    {
        if (!IsHandleCreated) return;
        if (WindowState == FormWindowState.Maximized)
        {
            Region = null;
            _regionSize = Size.Empty;
            return;
        }

        // resizing fires this a lot — rebuilding the GDI region every pixel is wasteful
        if (Width == _regionSize.Width && Height == _regionSize.Height) return;
        _regionSize = new Size(Width, Height);

        var dpi = GetDpiForWindow(Handle);
        if (dpi == 0) dpi = 96;

        var radius = 24f * dpi / 96f;
        var w = Width;
        var h = Height;
        if (w <= 4 || h <= 4) return;

        var path = new GraphicsPath();
        path.AddArc(0, 0, radius, radius, 180, 90);
        path.AddArc(w - radius, 0, radius, radius, 270, 90);
        path.AddArc(w - radius, h - radius, radius, radius, 0, 90);
        path.AddArc(0, h - radius, radius, radius, 90, 90);
        path.CloseFigure();

        var old = Region;
        Region = new Region(path);
        old?.Dispose();
        path.Dispose();
    }

    private Size _regionSize = Size.Empty;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // keep the *caption* style even though we draw our own title bar:
            // Windows only paints the Win11 rounded corners for windows it
            // recognises as captioned, and the client area is expanded to the
            // full window in WM_NCCALCSIZE below so no system title bar shows.
            cp.Style |= 0x00C00000;   // WS_CAPTION
            cp.Style |= 0x00040000;   // WS_THICKFRAME (resize + shadow)
            return cp;
        }
    }

    private void ApplyZoom()
    {
        try
        {
            var dpi = GetDpiForWindow(Handle);
            if (dpi == 0) dpi = 96;
            var scale = dpi / 96.0;
            var cssWidth = _web.Width / scale;
            var zoom = Math.Clamp(cssWidth / 1440.0, 0.62, 1.0);
            _web.ZoomFactor = zoom;
            Note($"web={_web.Width}x{_web.Height} dpi={dpi} cssWidth={cssWidth:F0} zoom={zoom:F3}");
        }
        catch (Exception ex) { Note("zoom fail " + ex.Message); }
    }

    private void ShowFatal(Exception ex)
    {
        _web.Visible = false;
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(248, 245, 245), Padding = new Padding(28) };
        var tb = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = panel.BackColor,
            Font = new Font("Segoe UI", 10f),
            Text = "AMS 启动失败\r\n\r\n" + ex
        };
        panel.Controls.Add(tb);
        Controls.Add(panel);
        panel.BringToFront();
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string msg;
        try { msg = e.TryGetWebMessageAsString(); }
        catch { return; }

        if (msg.Length > 0 && msg[0] == '{')
        {
            HandleCommand(msg);
            return;
        }

        switch (msg)
        {
            case "close": Close(); break;
            case "min": HideToTray(); break;
            case "max":
                WindowState = WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal : FormWindowState.Maximized;
                break;
            case "drag":
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                break;
        }
    }

    /* ---------------- settings / local music bridge ---------------- */

    private static readonly string[] AudioExt =
        { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".wma", ".ape", ".opus", ".ncm" };

    private string SettingsPath => Path.Combine(AppDataDir, "settings.json");

    private void Post(object payload)
    {
        // WebView2 不是线程安全的：后台任务必须回到 UI 线程再发消息，
        // 否则后台线程里的 PostWebMessageAsString 会静默失败
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => Post(payload))); } catch { }
            return;
        }
        try
        {
            _web.CoreWebView2?.PostWebMessageAsString(
                System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    private void HandleCommand(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("cmd", out var cmdEl)) return;
            var cmd = cmdEl.GetString();

            switch (cmd)
            {
                case "get-settings":
                    Post(new
                    {
                        cmd = "settings",
                        settings = ReadSettingsObject()
                    });
                    break;

                case "pick-folder":
                    {
                        using var dlg = new FolderBrowserDialog
                        {
                            Description = "选择本地音乐下载目录",
                            UseDescriptionForTitle = true,
                            ShowNewFolderButton = true
                        };
                        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                        {
                            Post(new { cmd = "folder-picked", path = dlg.SelectedPath });
                        }
                        else
                        {
                            Post(new { cmd = "folder-cancel" });
                        }
                    }
                    break;

                case "scan":
                    {
                        var path = root.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                        // 把音乐目录映射成 music.local，audio 元素才能读到本地文件
                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        {
                            try
                            {
                                _web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                                    "music.local", path,
                                    Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
                                Note("music.local -> " + path);
                            }
                            catch (Exception ex) { Note("music mapping failed: " + ex.Message); }
                        }
                        Post(new
                        {
                            cmd = "scan-result",
                            path,
                            files = ScanAudio(path)
                        });
                    }
                    break;

                case "save-settings":
                    {
                        var settings = root.TryGetProperty("settings", out var sEl)
                            ? sEl.GetRawText() : "{}";
                        try
                        {
                            Directory.CreateDirectory(AppDataDir);
                            File.WriteAllText(SettingsPath, settings);
                        }
                        catch { }
                        Post(new { cmd = "settings-saved" });
                        // 设置可能改了灵动岛外观 / 位置：立即重新应用
                        ApplyIslandConfig();
                    }
                    break;

                /* ---- 网易云扫码登录（真实接口，宿主代理） ---- */
                case "qr-create":
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var (key, png) = await _netease.CreateQrAsync();
                                Post(new { cmd = "qr", key, png });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "qr-error", message = ex.Message });
                            }
                        });
                    }
                    break;

                case "qr-poll":
                    {
                        var key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() : null;
                        if (string.IsNullOrEmpty(key)) break;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var (code, raw) = await _netease.PollAsync(key);
                                Note("qr-poll code=" + code + " hasLogin=" + _netease.HasLogin() + " raw=" + (raw.Length > 160 ? raw.Substring(0, 160) : raw));
                                Post(new { cmd = "qr-status", code, raw });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "qr-status", code = -1, raw = ex.Message });
                            }
                        });
                    }
                    break;

                case "open-login-window":
                    {
                        if (_env == null) { Note("login-window: env not ready"); break; }
                        var lw = new LoginWindow(_env, Path.Combine(AppDataDir, "login"));
                        lw.CookieFound += (_, cu) =>
                        {
                            Note("login-window got MUSIC_U len=" + cu.Length);
                            _netease.SetCookies(cu);
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var data = await _netease.UserDataAsync();
                                    try { _netease.SaveSession(Path.Combine(AppDataDir, "netease.session")); } catch { }
                                    Note("login-window user-data len=" + data.Length);
                                    try
                                    {
                                        File.WriteAllText(
                                            Path.Combine(AppContext.BaseDirectory, "userdata.json"), data);
                                    }
                                    catch { }
                                    Post(new { cmd = "user-data", data });
                                }
                                catch (Exception ex)
                                {
                                    Post(new { cmd = "user-data", data = "{\"ok\":false,\"error\":\"" + ex.Message + "\"}" });
                                }
                            });
                        };
                        lw.Show(this);   // 非模态：ShowDialog 会阻塞 WebView2 的初始化
                    }
                    break;

                case "island-state":
                    {
                        var t = root.TryGetProperty("title", out var tv) ? tv.GetString() : "";
                        var sb = root.TryGetProperty("sub", out var sv) ? sv.GetString() : "";
                        var pl = root.TryGetProperty("playing", out var pv) && pv.ValueKind == System.Text.Json.JsonValueKind.True;
                        var pg = root.TryGetProperty("progress", out var gv) && gv.ValueKind == System.Text.Json.JsonValueKind.Number ? gv.GetDouble() : 0;
                        var tm = root.TryGetProperty("time", out var mv) ? mv.GetString() : "00:00";
                        var tt = root.TryGetProperty("total", out var ov) ? ov.GetString() : "--:--";
                        // 展开态额外内容：当前歌词、专注计时、环境混音
                        var lyric = root.TryGetProperty("lyric", out var lyEl) ? lyEl.GetString() : "";
                        var focusText = root.TryGetProperty("focusText", out var fEl) ? fEl.GetString() : "";
                        var focusRunning = root.TryGetProperty("focusRunning", out var frEl)
                                           && frEl.ValueKind == System.Text.Json.JsonValueKind.True;
                        var mixText = root.TryGetProperty("mixText", out var mxEl) ? mxEl.GetString() : "";
                        var cover = root.TryGetProperty("cover", out var cvEl) ? cvEl.GetString() : "";
                        // 2.0 新增：三行歌词 / 喜欢 / 循环模式 / 音量 / 音质
                        var lyricNext = root.TryGetProperty("lyricNext", out var lnEl) ? lnEl.GetString() : "";
                        var lyricPrev = root.TryGetProperty("lyricPrev", out var lpEl) ? lpEl.GetString() : "";
                        var liked = root.TryGetProperty("liked", out var lkEl)
                                    && lkEl.ValueKind == System.Text.Json.JsonValueKind.True;
                        var loopMode = root.TryGetProperty("loop", out var lmEl) ? lmEl.GetString() : "list";
                        var volume = root.TryGetProperty("volume", out var vEl)
                                     && vEl.ValueKind == System.Text.Json.JsonValueKind.Number ? vEl.GetDouble() : 0.6;
                        var quality = root.TryGetProperty("quality", out var qEl) ? qEl.GetString() : "";
                        _island?.ApplyState(t ?? "", sb ?? "", pl, pg, tm ?? "00:00", tt ?? "--:--",
                                            lyric ?? "", focusText ?? "", focusRunning, mixText ?? "", cover ?? "",
                                            lyricNext ?? "", lyricPrev ?? "", liked, loopMode ?? "list", volume, quality ?? "");
                        // 托盘菜单头部也用同一份状态（页面无条件每 600ms 推送，不限于岛模式）
                        _trayMenu?.SetState(t ?? "", sb ?? "", pl, pg, tm ?? "00:00", tt ?? "--:--");
                    }
                    break;

                case "island-notice":
                    {
                        // 页面通知灵动岛临时换个形态（切歌预告 / 专注完成）
                        var kind = root.TryGetProperty("kind", out var kEl) ? kEl.GetString() : "";
                        var nTitle = root.TryGetProperty("title", out var ntEl) ? ntEl.GetString() : "";
                        var nSub = root.TryGetProperty("sub", out var nsEl) ? nsEl.GetString() : "";
                        _island?.ShowNotice(kind ?? "", nTitle ?? "", nSub ?? "");
                        Note($"island notice kind={kind} title={nTitle}");
                    }
                    break;

                case "app-theme":
                    {
                        // 页面主题切换：灵动岛 auto 配色要跟着变
                        var next = root.TryGetProperty("theme", out var thEl) ? thEl.GetString() : null;
                        if (!string.IsNullOrEmpty(next) && next != _appTheme)
                        {
                            _appTheme = next;
                            if (_islandMode) ApplyIslandConfig();
                            Note("app theme -> " + next);
                        }
                    }
                    break;

                case "song-lyric":
                    {
                        var songId = root.TryGetProperty("id", out var sidEl) ? sidEl.GetString() : null;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var lrc = await _netease.LyricAsync(songId ?? "");
                                Post(new { cmd = "song-lyric", id = songId, lrc });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "song-lyric", id = songId, lrc = "", error = ex.Message });
                            }
                        });
                    }
                    break;

                case "enter-island":
                    {
                        var iw = root.TryGetProperty("w", out var iwEl) && iwEl.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? iwEl.GetInt32() : 680;
                        var ih = root.TryGetProperty("h", out var ihEl) && ihEl.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? ihEl.GetInt32() : 150;
                        EnterIslandMode(iw, ih);
                    }
                    break;

                case "exit-island":
                    ExitIslandMode();
                    break;

                case "tray":
                    HideToTray();
                    break;

                case "quit":
                    ExitApp();
                    break;

                case "get-notice":
                    {
                        _ = Task.Run(async () =>
                        {
                            var json = await FetchNoticeAsync();
                            Post(new { cmd = "notice", data = json });
                        });
                    }
                    break;

                case "clean-cache":
                    {
                        _ = Task.Run(() =>
                        {
                            long freed = 0;
                            var count = 0;
                            try
                            {
                                var dir = Path.Combine(AppContext.BaseDirectory, "app", "decoded");
                                if (Directory.Exists(dir))
                                {
                                    foreach (var f in Directory.GetFiles(dir))
                                    {
                                        try
                                        {
                                            freed += new FileInfo(f).Length;
                                            File.Delete(f);
                                            count++;
                                        }
                                        catch { }
                                    }
                                }
                            }
                            catch { }
                            Post(new { cmd = "cache-cleaned", count, freed });
                        });
                    }
                    break;

                case "cache-size":
                    {
                        long total = 0;
                        var count = 0;
                        try
                        {
                            var dir = Path.Combine(AppContext.BaseDirectory, "app", "decoded");
                            if (Directory.Exists(dir))
                                foreach (var f in Directory.GetFiles(dir))
                                {
                                    try { total += new FileInfo(f).Length; count++; } catch { }
                                }
                        }
                        catch { }
                        Post(new { cmd = "cache-size", count, bytes = total });
                    }
                    break;

                case "decode-ncm":
                    {
                        var file = root.TryGetProperty("file", out var fEl) ? fEl.GetString() : null;
                        var dir = root.TryGetProperty("dir", out var dEl) ? dEl.GetString() : null;
                        if (string.IsNullOrEmpty(file)) break;
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                var full = Path.Combine(dir ?? "", file!);
                                var ncm = NcmDecoder.Decode(full);
                                if (ncm == null || ncm.Audio.Length == 0)
                                {
                                    Post(new { cmd = "decode-ncm", file, ok = false, error = "解密失败" });
                                    return;
                                }
                                var outDir = Path.Combine(AppContext.BaseDirectory, "app", "decoded");
                                Directory.CreateDirectory(outDir);
                                var hash = Convert.ToHexString(
                                    System.Security.Cryptography.MD5.HashData(
                                        System.Text.Encoding.UTF8.GetBytes(full + ncm.Audio.Length))).Substring(0, 16);
                                var outName = hash + "." + (ncm.Format is { Length: > 0 } fmt ? fmt : "mp3");
                                var outPath = Path.Combine(outDir, outName);
                                if (!File.Exists(outPath) || new FileInfo(outPath).Length != ncm.Audio.Length)
                                    File.WriteAllBytes(outPath, ncm.Audio);

                                Post(new
                                {
                                    cmd = "decode-ncm",
                                    file,
                                    ok = true,
                                    url = "https://ams.local/decoded/" + outName,
                                    title = ncm.Title,
                                    artist = ncm.Artist,
                                    format = ncm.Format
                                });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "decode-ncm", file, ok = false, error = ex.Message });
                            }
                        });
                    }
                    break;

                case "song-url":
                    {
                        // 参数必须在 using(doc) 释放前取好，不能把 root 带进 Task.Run
                        var sid = root.TryGetProperty("id", out var sidEl) ? sidEl.GetString() : null;
                        if (string.IsNullOrEmpty(sid)) break;
                        var lvq = root.TryGetProperty("level", out var lvEl) ? lvEl.GetString() : "exhigh";
                        var brq = root.TryGetProperty("br", out var brEl) &&
                                  brEl.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? brEl.GetInt32() : 320000;
                        Note($"song-url cmd sid={sid} level={lvq} br={brq}");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var data = await _netease.SongUrlAsync(sid!, lvq ?? "exhigh", brq);
                                Post(new { cmd = "song-url", id = sid, data });
                            }
                            catch (Exception ex)
                            {
                                Note("song-url failed: " + ex.Message);
                                Post(new { cmd = "song-url", id = sid, data = "{\"ok\":false,\"error\":\"" + ex.Message + "\"}" });
                            }
                        });
                    }
                    break;

                case "login-cookie":
                    {
                        var cu = root.TryGetProperty("cookie", out var cEl) ? cEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(cu)) break;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                _netease.SetCookies(cu!);
                                Note("login-cookie hasLogin=" + _netease.HasLogin());
                                var data = await _netease.UserDataAsync();
                                Note("login-cookie result len=" + data.Length);
                                try { _netease.SaveSession(Path.Combine(AppDataDir, "netease.session")); } catch { }
                                Post(new { cmd = "user-data", data });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "user-data", data = "{\"ok\":false,\"error\":\"" + ex.Message + "\"}" });
                            }
                        });
                    }
                    break;

                case "user-data":
                    {
                        // 页面启动时用已有会话静默刷新（带 silent + platform），扫码登录成功时也走这里
                        var silent = root.TryGetProperty("silent", out var slEl)
                                     && slEl.ValueKind == System.Text.Json.JsonValueKind.True;
                        var platform = root.TryGetProperty("platform", out var pfEl)
                                       && pfEl.ValueKind == System.Text.Json.JsonValueKind.String
                            ? pfEl.GetString() : null;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                Note("user-data begin, hasLogin=" + _netease.HasLogin() + " silent=" + silent);
                                var data = await _netease.UserDataAsync();
                                Note("user-data result len=" + data.Length + " -> " +
                                     (data.Length > 160 ? data.Substring(0, 160) : data));
                                try { _netease.SaveSession(Path.Combine(AppDataDir, "netease.session")); } catch { }
                                Post(new { cmd = "user-data", data, silent, platform });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "user-data", data = "{\"ok\":false,\"error\":\"" + ex.Message + "\"}", silent, platform });
                            }
                        });
                    }
                    break;

                case "pl-tracks":
                    {
                        var pid = root.TryGetProperty("id", out var pidEl) ? pidEl.GetString() : null;
                        if (string.IsNullOrEmpty(pid)) break;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var tracks = await _netease.PlaylistTracksAsync(pid);
                                Note("pl-tracks id=" + pid + " len=" + tracks.Length + " head=" +
                                     (tracks.Length > 240 ? tracks.Substring(0, 240) : tracks));
                                Post(new { cmd = "pl-tracks", id = pid, data = tracks });
                            }
                            catch (Exception ex)
                            {
                                Post(new { cmd = "pl-tracks", id = pid, data = "{\"ok\":false,\"error\":\"" + ex.Message + "\"}" });
                            }
                        });
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Note("command failed: " + ex.Message);
        }
    }

    private object ReadSettingsObject()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var raw = File.ReadAllText(SettingsPath);
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                return doc.RootElement.Clone();
            }
        }
        catch { }
        return new { };
    }

    private List<object> ScanAudio(string? dir)
    {
        var list = new List<object>();
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return list;
            var files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => Array.IndexOf(AudioExt, f.Extension.ToLowerInvariant()) >= 0)
                .OrderBy(f => f.Name)
                .Take(300);
            foreach (var f in files)
            {
                var ext = f.Extension.TrimStart('.').ToLowerInvariant();
                if (ext == "ncm")
                {
                    var meta = NcmDecoder.ReadInfo(f.FullName);
                    list.Add(new
                    {
                        name = meta?.Title is { Length: > 0 } t ? t : Path.GetFileNameWithoutExtension(f.Name),
                        file = f.Name,
                        ext,
                        size = f.Length,
                        ncm = true,
                        title = meta?.Title ?? "",
                        artist = meta?.Artist ?? "",
                        album = meta?.Album ?? ""
                    });
                }
                else
                {
                    list.Add(new
                    {
                        name = Path.GetFileNameWithoutExtension(f.Name),
                        file = f.Name,
                        ext,
                        size = f.Length,
                        ncm = false
                    });
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 拉公告：settings.noticeUrl 优先（远程实时更新），失败回退本地缓存。
    /// 返回原始 JSON 字符串，前端自己解析。
    /// </summary>
    private async Task<string?> FetchNoticeAsync()
    {
        var cachePath = Path.Combine(AppDataDir, "notice.json");
        string? url = null;

        try
        {
            if (File.Exists(SettingsPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsPath));
                if (doc.RootElement.TryGetProperty("noticeUrl", out var u))
                    url = u.GetString();
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(url))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "AMS/" + Application.ProductVersion);
                var json = await http.GetStringAsync(url);
                if (!string.IsNullOrWhiteSpace(json) && json.Length < 200_000)
                {
                    try { Directory.CreateDirectory(AppDataDir); File.WriteAllText(cachePath, json); } catch { }
                    Note("notice fetched from " + url);
                    return json;
                }
            }
            catch (Exception ex)
            {
                Note("notice fetch failed: " + ex.Message);
            }
        }

        try
        {
            if (File.Exists(cachePath))
            {
                var cached = File.ReadAllText(cachePath);
                if (!string.IsNullOrWhiteSpace(cached)) return cached;
            }
        }
        catch { }

        return null;
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCCALCSIZE = 0x0083;

        if (m.Msg == WM_FADEFRAME) { FadeStep(); return; }

        // expand the client area over the whole window so the system title bar
        // disappears, while the WS_CAPTION style still gives us rounded corners
        if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        if (m.Msg == WM_GETMINMAXINFO)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(m.LParam);
            var wa = Screen.FromControl(this).WorkingArea;
            mmi.ptMaxPosition.x = wa.X;
            mmi.ptMaxPosition.y = wa.Y;
            mmi.ptMaxSize.x = wa.Width;
            mmi.ptMaxSize.y = wa.Height;
            Marshal.StructureToPtr(mmi, m.LParam, false);
            return;
        }
        base.WndProc(ref m);
    }
}
