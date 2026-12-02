using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AMS;

/// <summary>
/// 内嵌的网易云登录窗口。用户在这里正常登录（扫码或密码都行），
/// 窗口轮询 WebView2 的 Cookie 管理器，一旦出现 MUSIC_U 就把值交出去。
/// 走的是真浏览器环境，不会触发扫码接口那套风控。
/// </summary>
public sealed class LoginWindow : Form
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "login.log");

    private readonly WebView2 _web = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 900 };
    private readonly CoreWebView2Environment _env;
    private readonly string _dataDir;
    private bool _found;

    public event EventHandler<string>? CookieFound;

    internal static void Log(string s)
    {
        try
        {
            File.AppendAllText(LogPath,
                DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine);
        }
        catch { }
    }

    public LoginWindow(CoreWebView2Environment env, string dataDir)
    {
        _env = env;
        _dataDir = dataDir;
        Text = "登录网易云音乐 · AMS";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(520, 700);
        BackColor = Color.White;

        _web.Dock = DockStyle.Fill;
        Controls.Add(_web);

        _poll.Tick += async (_, _) => await CheckCookieAsync();

        Log("---- LoginWindow constructed, dataDir=" + dataDir);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Log("OnShown enter");
        try
        {
            Directory.CreateDirectory(_dataDir);
            Log("mkdir ok -> " + _dataDir + ", reusing main env");

            await _web.EnsureCoreWebView2Async(_env);
            Log("ensure done");

            var core = _web.CoreWebView2;
            Log("core is null? " + (core == null));
            if (core == null)
            {
                Log("FATAL: CoreWebView2 still null after EnsureCoreWebView2Async");
                return;
            }

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            core.NavigationStarting += (_, a) => Log("nav-start " + a.Uri);
            core.NavigationCompleted += (_, a) =>
            {
                Log("nav-done ok=" + a.IsSuccess + " err=" + a.WebErrorStatus);
                if (a.IsSuccess) _ = GoToLoginEntryAsync();
            };
            core.DOMContentLoaded += (_, _) => Log("dom-ready title=" + core.DocumentTitle);
            core.ProcessFailed += (_, a) => Log("process-failed " + a.ProcessFailedKind);
            core.WebResourceResponseReceived += (_, a) =>
            {
                if (a.Response.StatusCode >= 400)
                    Log("http " + a.Response.StatusCode + " " + a.Request.Uri);
            };

            Log("navigating...");
            core.Navigate("https://music.163.com/");
            _poll.Start();
            Log("poll started, window " + Width + "x" + Height + " visible=" + Visible);

            BeginInvoke(new Action(() =>
            {
                var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
                Log("centered to " + Location);
            }));
        }
        catch (Exception ex)
        {
            Log("INIT FAIL: " + ex);
            MessageBox.Show(this, "登录窗口初始化失败：" + ex.Message, "AMS",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
        }
    }

    /// <summary>
    /// 页面加载完后自动落到登录入口：优先点页面上的「登录」，找不到就跳 #/login 路由。
    /// </summary>
    private async Task GoToLoginEntryAsync()
    {
        var core = _web.CoreWebView2;
        if (core == null) return;
        try
        {
            await Task.Delay(900);   // 等 SPA 渲染导航栏

            const string js = @"
(function () {
  try {
    var links = Array.prototype.slice.call(document.querySelectorAll('a, .u-btn, .s-fc7'));
    for (var i = 0; i < links.length; i++) {
      var el = links[i];
      var t = (el.textContent || '').trim();
      if (t === '登录' || t === '登录/注册' || t === '立即登录') {
        el.click();
        return 'clicked:' + t;
      }
    }
    if (location.hash.indexOf('/login') < 0) { location.hash = '#/login'; return 'hash'; }
    return 'none';
  } catch (e) { return 'err:' + e.message; }
})()";

            var r = await core.ExecuteScriptAsync(js);
            Log("login-entry -> " + r);
        }
        catch (Exception ex)
        {
            Log("login-entry fail: " + ex.Message);
        }
    }

    private async Task CheckCookieAsync()
    {
        if (_found) return;
        var core = _web.CoreWebView2;
        if (core == null) return;
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync("https://music.163.com");
            var parts = new System.Collections.Generic.List<string>();
            var hasLogin = false;
            foreach (var c in cookies)
            {
                if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Value)) continue;
                parts.Add(c.Name + "=" + c.Value);
                if (c.Name == "MUSIC_U") hasLogin = true;
            }
            if (hasLogin)
            {
                _found = true;
                _poll.Stop();
                Log("cookies captured: " + parts.Count + " entries");
                CookieFound?.Invoke(this, string.Join("; ", parts));
                Close();
            }
        }
        catch (Exception ex)
        {
            Log("cookie poll err: " + ex.Message);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        Log("LoginWindow closed");
        _poll.Stop();
        _poll.Dispose();
    }
}
