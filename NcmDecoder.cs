using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AMS;

/// <summary>
/// 网易云音乐 .ncm 解密，算法对照 taurusxin/ncmdump 的 ncmcrypt.cpp 实现。
/// 关键点：
///   · 密钥区用 sCoreKey 解密，元信息区用 sModifyKey 解密（两者不同！）
///   · buildKeyBox 里有一个 last_byte 累积项
///   · AES-ECB 解密的最后一块要按 PKCS7 去掉填充
/// </summary>
public static class NcmDecoder
{
    private static readonly byte[] Magic = { 0x43, 0x54, 0x45, 0x4E, 0x46, 0x44, 0x41, 0x4D }; // CTENFDAM

    // "hzHRAmso5kInbaxW"
    private static readonly byte[] CoreKey =
        { 0x68, 0x7A, 0x48, 0x52, 0x41, 0x6D, 0x73, 0x6F, 0x35, 0x6B, 0x49, 0x6E, 0x62, 0x61, 0x78, 0x57 };

    // "#14ljk_!\]&0U<'( " —— 元信息专用
    private static readonly byte[] ModifyKey =
        { 0x23, 0x31, 0x34, 0x6C, 0x6A, 0x6B, 0x5F, 0x21, 0x5C, 0x5D, 0x26, 0x30, 0x55, 0x3C, 0x27, 0x28 };

    private const string MetaKeyPrefix = "163 key(Don't modify):";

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

    /// <summary>只读元信息（扫描目录时用，不解密音频）。</summary>
    public static Info? ReadInfo(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (!ReadHeader(br, out _)) return null;

            var metaJson = ReadMeta(br);
            var info = new Info();
            if (metaJson != null) ParseMeta(metaJson, info);
            return info;
        }
        catch (Exception ex)
        {
            LoginWindow.Log("ncm readinfo failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>完整解密；失败返回 null。</summary>
    public static Info? Decode(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            if (!ReadHeader(br, out var key)) return null;

            var metaJson = ReadMeta(br);
            var info = new Info();
            if (metaJson != null) ParseMeta(metaJson, info);

            // crc(4) + 1 字节，然后是 cover_frame_len / image_len
            br.ReadBytes(5);
            var coverFrameLen = br.ReadUInt32();
            var imgLen = br.ReadInt32();
            if (imgLen < 0 || (long)fs.Position + imgLen > fs.Length) return null;
            if (imgLen > 0) br.ReadBytes(imgLen);

            var rest = (long)coverFrameLen - imgLen;
            if (rest > 0)
            {
                if ((long)fs.Position + rest > fs.Length) return null;
                br.ReadBytes((int)rest);
            }

            var audio = br.ReadBytes((int)(fs.Length - fs.Position));
            if (audio.Length == 0) return null;

            var box = BuildKeyBox(key);
            for (var i = 0; i < audio.Length; i++)
            {
                var j = (i + 1) & 0xFF;
                audio[i] ^= box[(box[j] + box[(box[j] + j) & 0xFF]) & 0xFF];
            }

            info.Audio = audio;
            if (string.IsNullOrEmpty(info.Format)) info.Format = GuessFormat(audio);
            return info;
        }
        catch (Exception ex)
        {
            LoginWindow.Log("ncm decode failed: " + path + " -> " + ex.Message);
            return null;
        }
    }

    private static bool ReadHeader(BinaryReader br, out byte[] key)
    {
        key = Array.Empty<byte>();
        var magic = br.ReadBytes(8);
        if (magic.Length < 8 || !magic.AsSpan().SequenceEqual(Magic)) return false;

        br.ReadBytes(2);                                  // gap

        var keyLen = br.ReadInt32();
        if (keyLen <= 0 || keyLen > 4096) return false;
        var keyRaw = br.ReadBytes(keyLen);
        for (var i = 0; i < keyRaw.Length; i++) keyRaw[i] ^= 0x64;

        var keyDec = AesEcbDecrypt(CoreKey, keyRaw);
        const int prefixLen = 17;                          // "neteasecloudmusic"
        key = keyDec.Length > prefixLen ? keyDec.AsSpan(prefixLen).ToArray() : Array.Empty<byte>();
        return key.Length > 0;
    }

    private static string? ReadMeta(BinaryReader br)
    {
        var metaLen = br.ReadInt32();
        if (metaLen <= 0 || metaLen > 4 * 1024 * 1024) return null;
        var data = br.ReadBytes(metaLen);

        try
        {
            for (var i = 0; i < data.Length; i++) data[i] ^= 0x63;
            var text = Encoding.UTF8.GetString(data).Trim();
            if (text.StartsWith(MetaKeyPrefix)) text = text.Substring(MetaKeyPrefix.Length);

            var cipher = Convert.FromBase64String(text);
            var plain = AesEcbDecrypt(ModifyKey, cipher);

            const int musicPrefix = 6;                     // "music:"
            if (plain.Length <= musicPrefix) return null;
            return Encoding.UTF8.GetString(plain, musicPrefix, plain.Length - musicPrefix);
        }
        catch (Exception ex)
        {
            LoginWindow.Log("ncm meta parse failed: " + ex.Message);
            return null;
        }
    }

    private static string GuessFormat(byte[] audio)
    {
        if (audio.Length > 4)
        {
            if (audio[0] == 0x66 && audio[1] == 0x4C && audio[2] == 0x61 && audio[3] == 0x43) return "flac";
            if (audio[0] == 0x49 && audio[1] == 0x44 && audio[2] == 0x33) return "mp3";
            if (audio[0] == 0xFF && (audio[1] & 0xE0) == 0xE0) return "mp3";
            if (audio[0] == 0x4F && audio[1] == 0x67 && audio[2] == 0x67 && audio[3] == 0x53) return "ogg";
        }
        return "mp3";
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
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Array && item.GetArrayLength() > 0)
                        names.Add(item[0].GetString() ?? "");
                    else if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                        names.Add(item.GetString() ?? "");
                }
                info.Artist = string.Join("/", names);
            }
            if (r.TryGetProperty("format", out var f)) info.Format = (f.GetString() ?? "").ToLowerInvariant();
        }
        catch { }
    }

    /// <summary>AES-128-ECB 解密，最后一块按 PKCS7 去填充（与 ncmdump 一致）。</summary>
    private static byte[] AesEcbDecrypt(byte[] key, byte[] data)
    {
        var usable = data.Length - data.Length % 16;
        if (usable <= 0) return Array.Empty<byte>();

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        var plain = aes.CreateDecryptor().TransformFinalBlock(data, 0, usable);

        var pad = plain[plain.Length - 1];
        var cut = pad > 0 && pad <= 16 ? pad : 0;
        var len = plain.Length - cut;
        if (len <= 0) return plain;

        var result = new byte[len];
        Buffer.BlockCopy(plain, 0, result, 0, len);
        return result;
    }

    /// <summary>对照 ncmdump 的 buildKeyBox（带 last_byte 累积）。</summary>
    private static byte[] BuildKeyBox(byte[] key)
    {
        var box = new byte[256];
        for (var i = 0; i < 256; i++) box[i] = (byte)i;

        byte swap;
        byte c = 0;
        byte lastByte = 0;
        var keyOffset = 0;

        for (var i = 0; i < 256; i++)
        {
            swap = box[i];
            c = (byte)((swap + lastByte + key[keyOffset++]) & 0xFF);
            if (keyOffset >= key.Length) keyOffset = 0;
            box[i] = box[c];
            box[c] = swap;
            lastByte = c;
        }
        return box;
    }
}
