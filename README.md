# AMS — Ambient Music Studio

> 一个把四个音乐平台、本地曲库和一堆氛围玩法揉在一起的 Windows 桌面播放器。
>
> 名字有两层意思：**AMS = Ambient Music Studio**，也是 **爱弥斯**（鸣潮角色），还谐音 **I MISS**。

---

## 一、这个软件想做什么

普通播放器是「找歌 → 播放」。AMS 想做的是「**营造一个正在听歌的空间**」：

- 歌单在左，播放器在底，中间是当前曲目
- 右侧挂着专注计时、声景、环境混音、色标引擎
- 音乐不是唯一的声源，雨声、风声、炉火可以和歌叠在一起
- 窗口可以在「完整界面」和「一个小岛」之间切换

---

## 二、功能一览

### 播放

| 能力 | 说明 |
|---|---|
| 本地音乐 | mp3 / flac / wav，扫描指定目录 |
| NCM 解密 | 网易云下载的加密文件直接丢进目录就能播 |
| 在线播放 | 登录网易云后浏览真实歌单，点歌直接播放 |
| 音质选择 | 标准 / 较高 / 320k / 无损 / Hi-Res，会员自动选高档 |

### 氛围

| 能力 | 说明 |
|---|---|
| 环境混音 | 雨 / 风 / 火三条独立音轨，滑杆实时调音量 |
| 声景瀑布 | 右侧的 3D 实时波形 |
| 专注计时 | 番茄钟，25 分钟一轮 |
| 9 色标引擎 | 跟随当前曲目渐变的配色条 |

### 界面

| 能力 | 说明 |
|---|---|
| 三主题 | 浅色 / 深色 / 粉色 |
| 公告 | 启动弹窗，纯本地内置（改 `app/index.html` 里的 `NOTICE_FALLBACK` 即可改文案） |
| 粉色彩蛋 | 连点右上角昼夜开关 5 次 |
| 爱心 LOGO | 点击有心跳 + 飘心 + 涟漪 + 随机情话 |
| 灵动岛 | 收成一个悬浮小窗，继续控制播放 |

---

## 三、架构总览

```
┌─────────────────────────────────────────────┐
│  AMS.exe（C# / .NET 10 / WinForms）          │
│                                              │
│  ┌────────────────────────────────────────┐ │
│  │  主窗口（无边框，圆角由 DWM 绘制）       │ │
│  │                                         │ │
│  │  ┌───────────────────────────────────┐ │ │
│  │  │  WebView2                          │ │ │
│  │  │  └─ https://ams.local/index.html   │ │ │
│  │  │     整个界面就是一个 HTML 文件      │ │ │
│  │  └───────────────────────────────────┘ │ │
│  └────────────────────────────────────────┘ │
│                                              │
│  ┌──────────────┐  ┌──────────────────────┐ │
│  │ 灵动岛窗口    │  │ 登录窗口              │ │
│  │ (纯 WinForms  │  │ (内嵌 WebView2)       │ │
│  │  自绘)        │  │                       │ │
│  └──────────────┘  └──────────────────────┘ │
└─────────────────────────────────────────────┘
```

**关键设计：界面不是 WinForms 控件，而是一个网页。**

这样做的好处是：CSS 能做出 WinForms 很难做的视觉效果（毛玻璃、渐变、弹簧动画），改版也只需要改一个 HTML 文件。

代价是：C# 需要提供所有「网页做不到」的能力（读写文件、调 API、解密）。

---

## 四、四个核心流程

### 4.1 启动

```
AMS.exe 启动
   ↓
SplashForm 显示启动动画（分层窗口，930×524 RGBA 帧，右→左溶解）
   ↓ 同时（后台）
MainForm 初始化 WebView2
   ↓
WebView2 加载 https://ams.local/index.html
   ↓
页面发 { cmd: "ready" }
   ↓
SplashForm 关闭，主窗口显示
```

**为什么要启动动画**：WebView2 冷启动要 1~2 秒，这段时间窗口是白的。用动画盖住。

### 4.2 播放本地音乐

```
用户点歌 → 页面发 { cmd: "decode-ncm", path } （如果是 ncm）
   ↓
C# 用 NcmDecoder 解密 → 写到 dist\data\ncmcache\
   ↓
页面拿到路径 → 生成 blob URL 或直接 file:// → <audio> 播放
```

**如果是 mp3/flac**：跳过解密，直接播。

### 4.3 播放在线音乐

```
用户点歌 → 页面发 { cmd: "song-url", id, level, br }
   ↓
C# 调网易云 API：
  /api/song/enhance/player/url?ids=[id]&level=exhigh&br=320000
   ↓
返回真实音频 URL（m704.music.126.net/...）
   ↓
页面把它塞进 <audio id="netAudio"> 的 src
```

**注意**：非加密 API 最高只给 320kbps MP3，即使账号是黑胶会员。真无损要走 `weapi` 加密通道（暂未实现）。

### 4.4 登录网易云

```
用户点「网易云」→ 打开 LoginWindow（内嵌 WebView2）
   ↓
用户在窗口里扫码登录
   ↓
CookieManager 轮询，拿到 MUSIC_U 等 Cookie
   ↓
C# 保存到 dist\data\netease.session
   ↓
页面收到 { cmd: "user-data" }，显示头像和昵称
```

**为什么用内嵌窗口而不是直接调 API**：扫码登录需要真实浏览器环境，而且能绕过风控。

---

## 五、页面 ↔ C# 的通信协议

所有宿主能力都走这一套：

```js
// 页面 → C#
host.postMessage(JSON.stringify({ cmd: 'song-url', id: '123', level: 'exhigh' }));

// C# → 页面
Post(new { cmd = "song-url", id = "...", data = "..." });
```

### 命令表

| cmd | 作用 |
|---|---|
| `get-settings` / `save-settings` | 读写设置 |
| `pick-folder` | 打开文件夹选择器 |
| `scan` | 扫描本地音乐目录 |
| `decode-ncm` | 解密 NCM 文件 |
| `song-url` | 拿网易云歌曲的真实 URL |
| `login-cookie` / `user-data` / `pl-tracks` | 账号相关 |
| `open-login-window` / `qr-create` / `qr-poll` | 登录窗口 |
| `clean-cache` / `cache-size` | 缓存管理 |
| `enter-island` / `exit-island` | 进出灵动岛 |
| `min` / `max` / `close` / `drag` | 窗口控制 |

### 一个必须注意的约束

`Post()` 负责把消息封送到 UI 线程——**WebView2 不能在后台线程直接调用**。

---

## 六、数据存在哪

| 数据 | 位置 |
|---|---|
| 设置 | `%LOCALAPPDATA%\AMSPlayer\settings.json` |
| 网易云会话 | `%LOCALAPPDATA%\AMSPlayer\netease.session` |
| WebView2 缓存 | `%LOCALAPPDATA%\AMSPlayer\WebView2\` |
| NCM 解密缓存 | `dist\app\decoded\` |
| 平台账号（四平台） | 浏览器 `localStorage` |
| 环境混音音量 | `localStorage['ams.mix']` |
| 播放音量 | `localStorage['ams.vol']` |

用户数据目录 `AppDataDir` 依次尝试：`%LOCALAPPDATA%\AMSPlayer` → `%APPDATA%\AMSPlayer` → `%TEMP%\AMSPlayer` → `dist\data`。
**注意**：`dist\` 是发布产物，重新构建会被覆盖，不要往里放用户数据。

---

## 七、几个技术细节

### NCM 解密

网易云的 .ncm 是自家加密格式，解密流程：

1. 读文件头，验证 `CTENFDAM` 魔数
2. 读 meta 区（含歌名/歌手/封面）
3. 用 `#14ljk_!\]&0U<'( ` 作为 AES-128-ECB 的 key 解开 meta
4. 用 keybox（基于 `last_byte` 累加生成）做 XOR 流解密音频数据

移植自开源项目 taurusxin/ncmdump。

### 环境混音

没有音频文件，全靠 Web Audio 合成：

| 音轨 | 合成方式 |
|---|---|
| 雨 | 白噪声 + 高通 2400Hz |
| 风 | 棕噪声 + 带通 520Hz + 0.07Hz LFO |
| 火 | 棕噪声 + 带通 420Hz + 随机噼啪脉冲 |

噼啪声是随机生成的短脉冲：3~11ms，指数衰减，频段 900~3500Hz 随机，间隔 25~260ms 随机。

### 灵动岛

不是把主窗口缩小，而是**另一个独立窗口**：

- 主窗口透明（`Opacity = 0`），但渲染继续
- `IslandForm` 显示在屏幕右下角，纯 WinForms 自绘
- 状态由页面每 600ms 推一次

**为什么不用缩放主窗口**：WebView2 在窗口尺寸变化时要重建渲染表面，单次卡顿 100ms 左右。

---

## 八、目录结构

```
C:\DSH\AMS\
├─ Program.cs          入口
├─ MainForm.cs         主窗口 + 命令分发
├─ IslandForm.cs       灵动岛窗口（自绘）
├─ SplashForm.cs       启动动画
├─ LoginWindow.cs      登录窗口
├─ NeteaseAuth.cs      网易云 API 封装
├─ NcmDecoder.cs       NCM 解密
├─ FramePump.cs        高精度帧泵（灵动岛渲染用）
├─ TrayMenu.cs         托盘右键菜单
├─ build.ps1           构建脚本
├─ app/index.html      全部界面
├─ ams.ico / brand/    图标
└─ dist/               发布产物（已 gitignore）
```

---

## 九、怎么构建

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\DSH\AMS\build.ps1
```

会依次：编译 → 发布到 `dist\` → 用自签名证书签名。

**三条约束**：

1. `build.ps1` 必须保存为 UTF-8 **带 BOM**（否则中文注释会语法错）
2. 用户数据在 `%LOCALAPPDATA%\AMSPlayer`，`dist\` 可以重新构建
3. 只改 `app\index.html`，`dist\app\` 会被覆盖

---

## 十、设计取舍

| 选择 | 理由 | 代价 |
|---|---|---|
| 界面用 HTML 而不是 WinForms | 视觉效果和动画好做太多 | 需要 WebView2，内存增加 |
| 单文件 HTML | 没有构建步骤，改完刷新就能看 | 6000+ 行，维护靠自觉 |
| 无边框窗口 | 能做出圆角和自定义标题栏 | 拖拽、缩放全要自己实现 |
| 程序化合成环境音 | 不需要版权素材，文件体积为零 | 音色不如采样真实 |

---

## 许可与声明

- 本项目的代码以 **MIT License** 开源（见 `LICENSE`）。
- **仅供学习交流**。AMS 不提供任何音乐内容，在线播放走的是网易云音乐公开的 web 接口，
  需要用户**用自己的账号**登录，请支持正版。
- `.ncm` 解密的算法参考了开源项目 [taurusxin/ncmdump](https://github.com/taurusxin/ncmdump)（MIT）。
- 项目与网易云音乐、QQ 音乐等平台无任何关联，相关商标归各自所有者。
- 内置的环境音（雨 / 风 / 火）由 Web Audio 程序化合成，不含受版权保护的素材。
