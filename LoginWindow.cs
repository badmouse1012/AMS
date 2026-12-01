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
    private readonly WebView2 _web = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 900 };
    private readonly string _dataDir;
    private bool _found;

    public event EventHandler<string>? CookieFound;

    public LoginWindow(string dataDir)
    {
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
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            Directory.CreateDirectory(_dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, _dataDir);
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            var log = Path.Combine(AppContext.BaseDirectory, "login.log");
            void L(string s) { try { File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine); } catch { } }

            core.NavigationStarting += (_, a) => L("nav-start " + a.Uri);
            core.NavigationCompleted += (_, a) => L("nav-done ok=" + a.IsSuccess + " err=" + a.WebErrorStatus);
            core.DOMContentLoaded += (_, _) => L("dom-ready title=" + core.DocumentTitle);
            core.ProcessFailed += (_, a) => L("process-failed " + a.ProcessFailedKind);
            core.WebResourceResponseReceived += (_, a) =>
            {
                if (a.Response.StatusCode >= 400)
                    L("http " + a.Response.StatusCode + " " + a.Request.Uri);
            };

            core.Navigate("https://music.163.com/");
            _poll.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "登录窗口初始化失败：" + ex.Message, "AMS",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
        }
    }

    private async Task CheckCookieAsync()
    {
        if (_found) return;
        try
        {
            var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync("https://music.163.com");
            foreach (var c in cookies)
            {
                if (c.Name == "MUSIC_U" && !string.IsNullOrEmpty(c.Value))
                {
                    _found = true;
                    _poll.Stop();
                    CookieFound?.Invoke(this, c.Value);
                    Close();
                    return;
                }
            }
        }
        catch { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _poll.Stop();
        _poll.Dispose();
    }
}
