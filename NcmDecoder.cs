using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AMS;

/// <summary>
/// 网易云音乐 .ncm 解密（对应开源 ncmdump 的算法）。
/// 结构：CTENFDAM 头 → RC4 加密的 AES 密钥 → AES 加密的元信息 JSON → 音频数据。
/// 解密后得到原始的 mp3 / flac，可直接交给 audio 元素播放。
/// </summary>
public static class NcmDecoder
{
    private static readonly byte[] Magic = { 0x43, 0x54, 0x45, 0x4E, 0x46, 0x44, 0x41, 0x4D }; // CTENFDAM
    private static readonly byte[] AesKey = Encoding.ASCII.GetBytes("hzHRAmso5kInbaxW");
    private static readonly byte[] MetaPrefix = { 0x6D, 0x75, 0x73, 0x69, 0x63 };
    private const string MetaKeyPrefix = "163 key(Don't modify):";                 // "music"
    private static readonly byte[] KeyPrefix = Encoding.ASCII.GetBytes("neteasecloudmusic");

    public sealed class Info
    {
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public string Format = "";
        public byte[] Audio = Array.Empty<byte>();
    }

    public static bool IsNcm(string path)
    {
        try
        {
            if (!path.EndsWith(".ncm", StringComparison.OrdinalIgnoreCase)) return false;
            using var fs = File.OpenRead(path);
            var head = new byte[8];
            return fs.Read(head, 0, 8) == 8 && head.AsSpan().SequenceEqual(Magic);
        }
        catch { return false; }
    }

    /// <summary>只读元信息（歌名/歌手/专辑/格式），不解密音频体。扫描目录时用。</summary>
    public static Info? ReadInfo(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            var magic = br.ReadBytes(8);
            if (magic.Length < 8 || !magic.AsSpan().SequenceEqual(Magic)) return null;

            br.ReadBytes(2);
            var keyLen = br.ReadInt32();
            if (keyLen <= 0 || keyLen > 1024) return null;
            br.ReadBytes(keyLen);

            var metaLen = br.ReadInt32();
            if (metaLen <= 0 || metaLen > 1024 * 1024) return null;
            var metaData = br.ReadBytes(metaLen);
            var metaJson = MetaJsonFrom(metaData);
            if (metaJson == null) return null;

            var info = new Info();
            ParseMeta(metaJson, info);
            return info;
        }
        catch { return null; }
    }

    /// <summary>解密一个 .ncm 文件；失败返回 null。</summary>
    public static Info? Decode(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            var magic = br.ReadBytes(8);
            if (magic.Length < 8 || !magic.AsSpan().SequenceEqual(Magic)) return null;

            br.ReadBytes(2);                                  // gap

            // ---- RC4 保护的 AES 密钥 ----
            var keyLen = br.ReadInt32();
            var keyData = br.ReadBytes(keyLen);
            for (var i = 0; i < keyData.Length; i++) keyData[i] ^= 0x64;
            keyData = AesDecrypt(keyData);
            // 去掉 "neteasecloudmusic" 前缀
            var key = new byte[keyData.Length - KeyPrefix.Length];
            Buffer.BlockCopy(keyData, KeyPrefix.Length, key, 0, key.Length);

            // ---- 元信息 ----
            var metaLen = br.ReadInt32();
            if (metaLen <= 0 || metaLen > 1024 * 1024) return null;
            var metaData = br.ReadBytes(metaLen);
            var metaJson = MetaJsonFrom(metaData);
            if (metaJson == null) return null;

            var info = new Info();
            ParseMeta(metaJson, info);

            // ---- CRC + 封面 ----
            br.ReadBytes(4);                                  // crc
            br.ReadBytes(5);                                  // gap（含 0x1A）
            var imgLen = br.ReadInt32();
            if (imgLen < 0 || imgLen > fs.Length) return null;
            br.ReadBytes(imgLen);

            // ---- 音频体 ----
            var audio = br.ReadBytes((int)(fs.Length - fs.Position));
            var box = BuildKeyBox(key);
            for (var i = 0; i < audio.Length; i++)
            {
                var j = (i + 1) & 0xFF;
                audio[i] ^= box[(box[j] + box[(box[j] + j) & 0xFF]) & 0xFF];
            }

            info.Audio = audio;
            if (string.IsNullOrEmpty(info.Format)) info.Format = GuessFormat(audio);
            return info.Audio.Length > 0 ? info : null;
        }
        catch (Exception ex)
        {
            LoginWindow.Log("ncm decode failed: " + path + " -> " + ex.Message);
            return null;
        }
    }

    private static string GuessFormat(byte[] audio)
    {
        if (audio.Length > 4)
        {
            if (audio[0] == 0x66 && audio[1] == 0x4C && audio[2] == 0x61 && audio[3] == 0x43) return "flac"; // fLaC
            if (audio[0] == 0x49 && audio[1] == 0x44 && audio[2] == 0x33) return "mp3";                     // ID3
            if (audio[0] == 0xFF && (audio[1] & 0xE0) == 0xE0) return "mp3";                                // frame sync
            if (audio[0] == 0x4F && audio[1] == 0x67 && audio[2] == 0x67 && audio[3] == 0x53) return "ogg";
        }
        return "mp3";
    }


    private static string? MetaJsonFrom(byte[] metaData)
    {
        try
        {
            for (var i = 0; i < metaData.Length; i++) metaData[i] ^= 0x63;
            var text = Encoding.UTF8.GetString(metaData).Trim();
            if (text.StartsWith(MetaKeyPrefix)) text = text.Substring(MetaKeyPrefix.Length);
            var bytes = Convert.FromBase64String(text);
            bytes = AesDecrypt(bytes);
            var start = MetaPrefix.Length;
            while (start < bytes.Length && bytes[start] != (byte)'{') start++;
            if (start >= bytes.Length) return null;
            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }
        catch (Exception ex)
        {
            LoginWindow.Log("ncm meta parse failed: " + ex.Message);
            return null;
        }
    }

    private static void ParseMeta(string json, Info info)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("musicName", out var n)) info.Title = n.GetString() ?? "";
            if (r.TryGetProperty("album", out var a)) info.Album = a.GetString() ?? "";
            if (r.TryGetProperty("artist", out var ar) && ar.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var item in ar.EnumerateArray())
                {
                    // 网易云的 artist 是 [["名字", id], ...]
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Array && item.GetArrayLength() > 0)
                        names.Add(item[0].GetString() ?? "");
                    else if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                        names.Add(item.GetString() ?? "");
                }
                info.Artist = string.Join(" / ", names);
            }
            if (r.TryGetProperty("format", out var f)) info.Format = (f.GetString() ?? "").ToLowerInvariant();
        }
        catch { }
    }

    private static byte[] AesDecrypt(byte[] data)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = AesKey;
        using var dec = aes.CreateDecryptor();
        // 数据可能不是 16 的整数倍，截断到整块
        var usable = data.Length - data.Length % 16;
        return dec.TransformFinalBlock(data, 0, usable);
    }

    private static byte[] BuildKeyBox(byte[] key)
    {
        var box = new byte[256];
        var keyBox = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            box[i] = (byte)i;
            keyBox[i] = key[i % key.Length];
        }

        byte swap = 0;
        for (var i = 0; i < 256; i++)
        {
            swap = box[i];
            var idx = (swap + keyBox[i]) & 0xFF;
            box[i] = box[idx];
            box[idx] = swap;
        }
        return box;
    }
}
