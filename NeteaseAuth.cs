using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using QRCoder;

namespace AMS;

/// <summary>
/// 网易云扫码登录：生成二维码 → 轮询扫码状态 → 用 Cookie 拉用户资料和歌单。
/// 全部走宿主进程的 HttpClient，绕开页面的 CORS 限制，密码不经过本程序。
/// </summary>
public sealed class NeteaseAuth : IDisposable
{
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();

    public NeteaseAuth()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
    }

    /// <summary>取一个 unikey 并渲染成二维码，返回 base64 的 PNG。</summary>
    public async Task<(string key, string pngBase64)> CreateQrAsync()
    {
        var resp = await _http.PostAsync("https://music.163.com/api/login/qrcode/unikey?type=1", null);
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("unikey", out var k))
            throw new InvalidOperationException("unikey missing: " + json);

        var key = k.GetString() ?? throw new InvalidOperationException("empty unikey");
        var url = "https://music.163.com/login?codekey=" + key;

        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(6);
        return (key, Convert.ToBase64String(png));
    }

    /// <summary>
    /// 轮询扫码状态：801 等待扫码 / 802 已扫码待确认 / 803 成功 / 800 过期。
    /// 803 之后 Cookie 已经在 _cookies 里。
    /// </summary>
    public async Task<(int code, string raw)> PollAsync(string key)
    {
        var resp = await _http.PostAsync(
            "https://music.163.com/api/login/qrcode/client/login?type=1&key=" + Uri.EscapeDataString(key), null);
        var json = await resp.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : 0;
            return (code, json);
        }
        catch
        {
            return (0, json);
        }
    }

    /// <summary>用已登录的 Cookie 取账号资料 + 歌单列表。</summary>
    public async Task<string> UserDataAsync()
    {
        var account = await _http.GetStringAsync("https://music.163.com/api/nuser/account/get");
        string uid = "";
        string nickname = "";
        string avatar = "";
        try
        {
            using var doc = JsonDocument.Parse(account);
            if (doc.RootElement.TryGetProperty("profile", out var prof) && prof.ValueKind == JsonValueKind.Object)
            {
                if (prof.TryGetProperty("userId", out var id)) uid = id.ToString();
                if (prof.TryGetProperty("nickname", out var nn)) nickname = nn.GetString() ?? "";
                if (prof.TryGetProperty("avatarUrl", out var av)) avatar = av.GetString() ?? "";
            }
            else if (doc.RootElement.TryGetProperty("account", out var acc) && acc.ValueKind == JsonValueKind.Object)
            {
                if (acc.TryGetProperty("id", out var id2)) uid = id2.ToString();
            }
        }
        catch { }

        if (string.IsNullOrEmpty(uid))
            return "{\"ok\":false,\"error\":\"no profile\"}";

        var listJson = await _http.GetStringAsync(
            "https://music.163.com/api/user/playlist?uid=" + uid + "&limit=100&offset=0");

        var playlists = new System.Collections.Generic.List<string>();
        var created = new System.Collections.Generic.List<string>();
        try
        {
            using var doc = JsonDocument.Parse(listJson);
            if (doc.RootElement.TryGetProperty("playlist", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var i2) ? i2.ToString() : "";
                    var name = item.TryGetProperty("name", out var n2) ? (n2.GetString() ?? "") : "";
                    var cover = item.TryGetProperty("coverImgUrl", out var cv) ? (cv.GetString() ?? "") : "";
                    var count = item.TryGetProperty("trackCount", out var tc) ? tc.ToString() : "0";
                    var mine = item.TryGetProperty("creator", out var cr) &&
                               cr.TryGetProperty("userId", out var cuid) && cuid.ToString() == uid;
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                    var obj = "{\"id\":\"" + Esc(id) + "\",\"name\":\"" + Esc(name) + "\",\"cover\":\"" +
                              Esc(cover) + "\",\"count\":" + count + "}";
                    (mine ? created : playlists).Add(obj);
                }
            }
        }
        catch { }

        return "{\"ok\":true,\"uid\":\"" + Esc(uid) + "\",\"nickname\":\"" + Esc(nickname) +
               "\",\"avatar\":\"" + Esc(avatar) + "\",\"mine\":[" + string.Join(",", created) +
               "],\"collected\":[" + string.Join(",", playlists) + "]}";
    }

    /// <summary>取某个歌单的曲目（返回前端能直接渲染的数组）。</summary>
    public async Task<string> PlaylistTracksAsync(string playlistId)
    {
        // 旧接口 /api/playlist/detail 已废弃（返回 20001），v3 才是现在能用的
        var json = await _http.GetStringAsync(
            "https://music.163.com/api/v3/playlist/detail?id=" + Uri.EscapeDataString(playlistId) + "&n=1000");

        var sb = new System.Text.StringBuilder();
        sb.Append("{\"ok\":true,\"tracks\":[");
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("playlist", out var pl) &&
                pl.TryGetProperty("tracks", out var tracks) &&
                tracks.ValueKind == JsonValueKind.Array)
            {
                var first = true;
                foreach (var t in tracks.EnumerateArray())
                {
                    var id = t.TryGetProperty("id", out var i2) ? i2.ToString() : "";
                    var name = t.TryGetProperty("name", out var n2) ? (n2.GetString() ?? "") : "";

                    // v3 接口用 dt / ar / al，旧接口用 duration / artists / album
                    var dur = t.TryGetProperty("dt", out var d2) ? d2.GetInt64()
                            : t.TryGetProperty("duration", out var d3) ? d3.GetInt64() : 0;

                    string artist = "";
                    var artistsEl = t.TryGetProperty("ar", out var arEl) && arEl.ValueKind == JsonValueKind.Array
                        ? arEl
                        : (t.TryGetProperty("artists", out var arEl2) && arEl2.ValueKind == JsonValueKind.Array ? arEl2 : default);
                    if (artistsEl.ValueKind == JsonValueKind.Array)
                    {
                        var names = new System.Collections.Generic.List<string>();
                        foreach (var a in artistsEl.EnumerateArray())
                            if (a.TryGetProperty("name", out var an)) names.Add(an.GetString() ?? "");
                        artist = string.Join(" / ", names);
                    }

                    string album = "";
                    if (t.TryGetProperty("al", out var alEl) && alEl.TryGetProperty("name", out var alName))
                        album = alName.GetString() ?? "";
                    else if (t.TryGetProperty("album", out var alb) && alb.TryGetProperty("name", out var an2))
                        album = an2.GetString() ?? "";

                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"id\":\"").Append(Esc(id))
                      .Append("\",\"title\":\"").Append(Esc(name))
                      .Append("\",\"artist\":\"").Append(Esc(artist))
                      .Append("\",\"album\":\"").Append(Esc(album))
                      .Append("\",\"dur\":").Append(dur / 1000).Append('}');
                }
            }
        }
        catch { }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>直接塞入浏览器里拿到的 MUSIC_U，跳过扫码风控。</summary>
    public void SetCookie(string musicU)
    {
        var v = (musicU ?? "").Trim().Trim('"');
        if (v.StartsWith("MUSIC_U=")) v = v.Substring("MUSIC_U=".Length);
        if (v.EndsWith(";")) v = v.TrimEnd(';');
        _cookies.Add(new Uri("https://music.163.com"),
            new Cookie("MUSIC_U", v, "/", "music.163.com"));
        _cookies.Add(new Uri("https://music.163.com"),
            new Cookie("MUSIC_U", v, "/", ".music.163.com"));
    }

    /// <summary>当前是否已拿到登录态的 MUSIC_U。</summary>
    public bool HasLogin()
    {
        foreach (Cookie c in _cookies.GetCookies(new Uri("https://music.163.com")))
            if (c.Name == "MUSIC_U" && !string.IsNullOrEmpty(c.Value)) return true;
        return false;
    }

    private static string Esc(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");

    public void Dispose() => _http.Dispose();
}
