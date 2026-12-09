using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using QRCoder;

namespace AMS;

/// <summary>
/// 网易云登录与数据接口。所有请求都走宿主进程的 HttpClient，
/// 绕开页面的 CORS 限制，密码不经过本程序（走扫码 / 浏览器 Cookie）。
/// </summary>
public sealed class NeteaseAuth : IDisposable
{
    private static readonly JsonDocumentOptions JsonOpts = new() { AllowTrailingCommas = true };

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
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
    }

    // ================= 扫码登录 =================

    /// <summary>取一个 unikey 并渲染成二维码，返回 base64 的 PNG。</summary>
    public async Task<(string key, string pngBase64)> CreateQrAsync()
    {
        var resp = await _http.PostAsync("https://music.163.com/api/login/qrcode/unikey?type=1", null);
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json, JsonOpts);
        if (!doc.RootElement.TryGetProperty("unikey", out var k))
            throw new InvalidOperationException("unikey missing: " + json);

        var key = k.GetString() ?? throw new InvalidOperationException("empty unikey");
        var url = "https://music.163.com/login?codekey=" + key;

        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(6);
        return (key, Convert.ToBase64String(png));
    }

    /// <summary>轮询扫码状态：801 等扫码 / 802 已扫待确认 / 803 成功 / 800 过期 / 8821 风控。</summary>
    public async Task<(int code, string raw)> PollAsync(string key)
    {
        var resp = await _http.PostAsync(
            "https://music.163.com/api/login/qrcode/client/login?type=1&key=" + Uri.EscapeDataString(key), null);
        var json = await resp.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(json, JsonOpts);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : 0;
            return (code, json);
        }
        catch
        {
            return (0, json);
        }
    }

    // ================= 用户数据 =================

    /// <summary>用已登录的 Cookie 取账号资料（含 VIP 等级）+ 歌单列表。</summary>
    public async Task<string> UserDataAsync()
    {
        var account = await _http.GetStringAsync("https://music.163.com/api/nuser/account/get");
        string uid = "", nickname = "", avatar = "";
        int vipType = 0;

        try
        {
            using var doc = JsonDocument.Parse(account, JsonOpts);
            if (doc.RootElement.TryGetProperty("profile", out var prof) && prof.ValueKind == JsonValueKind.Object)
            {
                if (prof.TryGetProperty("userId", out var id)) uid = id.ToString();
                if (prof.TryGetProperty("nickname", out var nn)) nickname = nn.GetString() ?? "";
                if (prof.TryGetProperty("avatarUrl", out var av)) avatar = av.GetString() ?? "";
                if (prof.TryGetProperty("vipType", out var vt) && vt.ValueKind == JsonValueKind.Number)
                    vipType = vt.GetInt32();
            }
            if (vipType == 0 &&
                doc.RootElement.TryGetProperty("account", out var acc) &&
                acc.ValueKind == JsonValueKind.Object)
            {
                if (acc.TryGetProperty("vipType", out var vt2) && vt2.ValueKind == JsonValueKind.Number)
                    vipType = vt2.GetInt32();
                if (string.IsNullOrEmpty(uid) && acc.TryGetProperty("id", out var id2))
                    uid = id2.ToString();
            }
        }
        catch (Exception ex)
        {
            Log("account parse failed: " + ex.Message);
        }

        if (string.IsNullOrEmpty(uid))
            return "{\"ok\":false,\"error\":\"cookie invalid or expired\"}";

        var listJson = await _http.GetStringAsync(
            "https://music.163.com/api/user/playlist?uid=" + uid + "&limit=1000&offset=0");

        var created = new List<string>();
        var collected = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(listJson, JsonOpts);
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

                    var obj = "{\"id\":\"" + Esc(id) + "\",\"name\":\"" + Esc(name) +
                              "\",\"cover\":\"" + Esc(cover) + "\",\"count\":" + count + "}";
                    (mine ? created : collected).Add(obj);
                }
            }
        }
        catch { }

        Log($"user-data uid={uid} vipType={vipType} playlists={created.Count + collected.Count}");

        return "{\"ok\":true,\"uid\":\"" + Esc(uid) + "\",\"nickname\":\"" + Esc(nickname) +
               "\",\"avatar\":\"" + Esc(avatar) + "\",\"vipType\":" + vipType +
               ",\"mine\":[" + string.Join(",", created) +
               "],\"collected\":[" + string.Join(",", collected) + "]}";
    }

    // ================= 歌词 =================

    /// <summary>
    /// 取歌词（LRC 原文，形如 "[00:12.34]歌词"）。无歌词 / 拿不到时返回空串。
    /// 接口：/api/song/lyric，lv=1 取原文，tv=-1 不要翻译。
    /// </summary>
    public async Task<string> LyricAsync(string songId)
    {
        if (string.IsNullOrWhiteSpace(songId)) return "";
        try
        {
            var json = await _http.GetStringAsync(
                "https://music.163.com/api/song/lyric?id=" + Uri.EscapeDataString(songId) + "&lv=1&kv=1&tv=-1");
            using var doc = JsonDocument.Parse(json, JsonOpts);
            if (doc.RootElement.TryGetProperty("lrc", out var lrc) &&
                lrc.TryGetProperty("lyric", out var ly) &&
                ly.ValueKind == JsonValueKind.String)
            {
                var text = ly.GetString() ?? "";
                Log($"lyric id={songId} len={text.Length}");
                return text;
            }
            Log($"lyric id={songId} empty");
        }
        catch (Exception ex)
        {
            Log("lyric failed id=" + songId + " " + ex.Message);
        }
        return "";
    }

    // ================= 歌单曲目 =================

    /// <summary>
    /// 取某个歌单的曲目。
    /// v3 接口的 <c>tracks</c> 只给前几首，完整列表在 <c>trackIds</c>，
    /// 剩下的用 /api/song/detail 分批补齐，再按 trackIds 顺序输出。
    /// </summary>
    public async Task<string> PlaylistTracksAsync(string playlistId)
    {
        var json = await _http.GetStringAsync(
            "https://music.163.com/api/v3/playlist/detail?id=" + Uri.EscapeDataString(playlistId) + "&n=1000");

        var ordered = new List<string>();
        var byId = new Dictionary<string, string>();

        try
        {
            using var doc = JsonDocument.Parse(json, JsonOpts);
            if (!doc.RootElement.TryGetProperty("playlist", out var pl))
                return "{\"ok\":false,\"error\":\"no playlist (401?)\"}";

            if (pl.TryGetProperty("trackIds", out var tids) && tids.ValueKind == JsonValueKind.Array)
                foreach (var x in tids.EnumerateArray())
                    if (x.TryGetProperty("id", out var tid)) ordered.Add(tid.ToString());

            if (pl.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
                foreach (var t in tracks.EnumerateArray())
                {
                    var piece = MapSong(t);
                    var id = t.TryGetProperty("id", out var i2) ? i2.ToString() : "";
                    if (piece != null && !string.IsNullOrEmpty(id)) byId[id] = piece;
                }
        }
        catch { }

        var missing = new List<string>();
        foreach (var id in ordered)
            if (!byId.ContainsKey(id)) missing.Add(id);

        Log($"playlist {playlistId}: ids={ordered.Count} have={byId.Count} missing={missing.Count}");

        for (var i = 0; i < missing.Count; i += 200)
        {
            var batch = missing.GetRange(i, Math.Min(200, missing.Count - i));
            var idsParam = "[" + string.Join(",", batch) + "]";
            try
            {
                var detail = await _http.GetStringAsync(
                    "https://music.163.com/api/song/detail?ids=" + Uri.EscapeDataString(idsParam) +
                    "&id=" + batch[0]);
                using var ddoc = JsonDocument.Parse(detail, JsonOpts);
                if (ddoc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
                    foreach (var t in songs.EnumerateArray())
                    {
                        var piece = MapSong(t);
                        var id = t.TryGetProperty("id", out var i3) ? i3.ToString() : "";
                        if (piece != null && !string.IsNullOrEmpty(id)) byId[id] = piece;
                    }
            }
            catch (Exception ex)
            {
                Log("song/detail batch failed: " + ex.Message);
            }
        }

        var seq = ordered.Count > 0 ? ordered : new List<string>(byId.Keys);
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"tracks\":[");
        var first = true;
        foreach (var id in seq)
        {
            if (!byId.TryGetValue(id, out var piece)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(piece);
        }
        sb.Append("]}");
        Log($"playlist {playlistId}: emitted {byId.Count} tracks");
        return sb.ToString();
    }

    /// <summary>把一首歌（v3 的 dt/ar/al 与旧接口的 duration/artists/album 都兼容）转成前端结构。</summary>
    private static string? MapSong(JsonElement t)
    {
        try
        {
            var id = t.TryGetProperty("id", out var i2) ? i2.ToString() : "";
            var name = t.TryGetProperty("name", out var n2) ? (n2.GetString() ?? "") : "";
            var dur = t.TryGetProperty("dt", out var d2) ? d2.GetInt64()
                    : t.TryGetProperty("duration", out var d3) ? d3.GetInt64() : 0;

            string artist = "";
            var arEl = t.TryGetProperty("ar", out var a1) && a1.ValueKind == JsonValueKind.Array
                ? a1
                : (t.TryGetProperty("artists", out var a2) && a2.ValueKind == JsonValueKind.Array ? a2 : default);
            if (arEl.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in arEl.EnumerateArray())
                    if (a.TryGetProperty("name", out var an)) names.Add(an.GetString() ?? "");
                artist = string.Join(" / ", names);
            }

            string album = "";
            if (t.TryGetProperty("al", out var alEl) && alEl.TryGetProperty("name", out var alName))
                album = alName.GetString() ?? "";
            else if (t.TryGetProperty("album", out var alb) && alb.TryGetProperty("name", out var an2))
                album = an2.GetString() ?? "";

            // 封面：新接口在 al.picUrl，老接口在 album.picUrl，个别直接在根上
            string cover = "";
            if (t.TryGetProperty("al", out var c1) && c1.TryGetProperty("picUrl", out var p1))
                cover = p1.GetString() ?? "";
            else if (t.TryGetProperty("album", out var c2) && c2.TryGetProperty("picUrl", out var p2))
                cover = p2.GetString() ?? "";
            else if (t.TryGetProperty("picUrl", out var p3))
                cover = p3.GetString() ?? "";

            return "{\"id\":\"" + Esc(id) + "\",\"title\":\"" + Esc(name) +
                   "\",\"artist\":\"" + Esc(artist) + "\",\"album\":\"" + Esc(album) +
                   "\",\"cover\":\"" + Esc(cover) +
                   "\",\"dur\":" + (dur / 1000) + "}";
        }
        catch { return null; }
    }

    // ================= 音源地址 =================

    /// <summary>
    /// 取一首歌的可播放地址。
    /// level: standard|higher|exhigh|lossless|hires。
    /// 注意：非 VIP 账号请求 lossless/hires 会被服务端降级回 320k MP3，
    /// 所以返回里带上实际 level/type，让前端知道到底拿到了什么。
    /// </summary>
    public async Task<string> SongUrlAsync(string songId, string level = "exhigh", int br = 320000)
    {
        try
        {
            var json = await _http.GetStringAsync(
                "https://music.163.com/api/song/enhance/player/url?ids=[" +
                Uri.EscapeDataString(songId) + "]&br=" + br +
                "&level=" + Uri.EscapeDataString(level));

            using var doc = JsonDocument.Parse(json, JsonOpts);
            if (doc.RootElement.TryGetProperty("data", out var arr) &&
                arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                var first = arr[0];
                var url = first.TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(url))
                    return "{\"ok\":false,\"error\":\"no url (版权/会员限制)\"}";

                url = url.Replace("http://", "https://");
                var fee = first.TryGetProperty("fee", out var f) ? f.GetInt32() : 0;
                var realBr = first.TryGetProperty("br", out var b) ? b.GetInt64() : 0;
                var type = first.TryGetProperty("type", out var ty) ? (ty.GetString() ?? "") : "";
                var realLevel = first.TryGetProperty("level", out var lv) ? (lv.GetString() ?? "") : "";

                Log($"song-url {songId}: req={level}/{br} -> br={realBr} type={type} level={realLevel} fee={fee}");
                return "{\"ok\":true,\"url\":\"" + Esc(url) + "\",\"br\":" + realBr +
                       ",\"fee\":" + fee + ",\"type\":\"" + Esc(type) +
                       "\",\"level\":\"" + Esc(realLevel) + "\"}";
            }
        }
        catch (Exception ex)
        {
            Log("song-url failed: " + ex.Message);
        }
        return "{\"ok\":false,\"error\":\"request failed\"}";
    }

    // ================= Cookie / 会话 =================

    /// <summary>塞入浏览器里拿到的整串 Cookie（name=value; name2=value2）。</summary>
    public void SetCookies(string cookieHeader)
    {
        var uri = new Uri("https://music.163.com");
        var count = 0;
        foreach (var raw in (cookieHeader ?? "").Split(';'))
        {
            var part = raw.Trim();
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var name = part.Substring(0, eq).Trim();
            var value = part.Substring(eq + 1).Trim();
            if (name.Length == 0) continue;
            try
            {
                _cookies.Add(uri, new Cookie(name, value, "/", ".music.163.com"));
                count++;
            }
            catch { }
        }
        Log($"cookies injected: {count}, hasLogin={HasLogin()}");
    }

    /// <summary>兼容旧的单 Cookie 入口。</summary>
    public void SetCookie(string musicU) => SetCookies("MUSIC_U=" + (musicU ?? ""));

    public bool HasLogin()
    {
        foreach (Cookie c in _cookies.GetCookies(new Uri("https://music.163.com")))
            if (c.Name == "MUSIC_U" && !string.IsNullOrEmpty(c.Value)) return true;
        return false;
    }

    /// <summary>把当前登录 Cookie 存盘，下次启动自动恢复。</summary>
    public void SaveSession(string path)
    {
        try
        {
            var parts = new List<string>();
            foreach (Cookie cc in _cookies.GetCookies(new Uri("https://music.163.com")))
                if (!string.IsNullOrEmpty(cc.Value)) parts.Add(cc.Name + "=" + cc.Value);
            if (parts.Count == 0) return;
            File.WriteAllText(path, string.Join("; ", parts));
            Log($"session saved ({parts.Count} cookies) -> {path}");
        }
        catch (Exception ex) { Log("save session failed: " + ex.Message); }
    }

    /// <summary>启动时恢复上次的登录 Cookie。</summary>
    public void LoadSession(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var txt = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(txt)) return;
            SetCookies(txt);
            Log("session restored, hasLogin=" + HasLogin());
        }
        catch (Exception ex) { Log("load session failed: " + ex.Message); }
    }

    // ================= 工具 =================

    private static void Log(string s) => LoginWindow.Log("netease: " + s);

    private static string Esc(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");

    public void Dispose() => _http.Dispose();
}
