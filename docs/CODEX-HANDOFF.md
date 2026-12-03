# AMS 项目交接文档（给 Codex）

> 写于 2025-12-03。接手前请先通读「三、构建」和「六、已知坑」两节，
> 那两节里的东西踩一次会浪费半天。

---

## 一、这是什么

**AMS**（Ambient Music Studio）是一个 Windows 桌面音乐播放器。

- 品牌：`AMS = 爱弥斯（鸣潮角色）` / `AMS = I MISS`，主色粉色 `#FFB6C1` 系，LOGO 是粉色爱心
- 界面是视频里那种「浅色玻璃 + 柔和渐变 + 大留白」的风格
- 支持四个平台账号（QQ 音乐 / 网易云 / 汽水 / 酷我），实际打通的是**网易云**
- 本地音乐支持 mp3 / flac / wav，以及网易云下载的 **.ncm 加密文件**（内置解密）

仓库：`C:\DSH\AMS`，git 分支 `master`。

---

## 二、技术栈与架构

| 层 | 技术 |
|---|---|
| 外壳 | C# / .NET 10 / WinForms（`net10.0-windows`） |
| 界面 | 单个 `app/index.html`（HTML + CSS + 原生 JS，无框架） |
| 渲染 | WebView2（`Microsoft.Web.WebView2` 1.0.3351.48） |
| 通信 | `window.chrome.webview.postMessage` ↔ `CoreWebView2.WebMessageReceived` |
| 二维码 | QRCoder |

**架构要点**：

- 窗口是无边框的（`WS_CAPTION | WS_THICKFRAME` 去掉，`WM_NCCALCSIZE` 返回 0），圆角由 DWM 绘制
- 页面通过 `SetVirtualHostNameToFolderMapping("ams.local", appDir, Allow)` 加载，地址是 `https://ams.local/index.html`
- 所有宿主能力（文件、网络、解密、二维码）都是「页面发 JSON 命令 → C# `HandleCommand` 分发 → `Post()` 回消息」
- 页面是单文件，5500+ 行，CSS/JS 都在里面，没有构建步骤

---

## 三、构建与发布（⚠️ 必读）

### 唯一正确的构建方式

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\DSH\AMS\build.ps1
```

它会：编译 → 发布到 `dist\` → 用自签名证书重新签名 `AMS.exe`。

**不要**直接 `dotnet publish`，会丢掉签名和图标。

### 三条硬性约束

1. **`build.ps1` 必须保存为 UTF-8 with BOM**
   没有 BOM 时 PowerShell 5.1 会按 ANSI 解析中文注释，直接语法错误。

2. **`dist\` 目录绝对不能删**
   里面有用户的 Cookie 会话（`dist\data\netease.session`）、设置（`settings.json`）、
   WebView2 缓存、解密缓存。删了用户要重新登录。

3. **`dist\app\index.html` 是 `app\index.html` 的副本**
   改代码只改 `app\`，然后跑 build.ps1 覆盖过去。改 dist 里的会被覆盖。

### 签名

自签名证书 `CN=AMS Studio` 装在 `LocalMachine\Root`，build.ps1 每次重新签。
这样 SmartScreen 不拦（用户第一次运行可能还要点一次「仍要运行」）。

---

## 四、目录结构

```
C:\DSH\AMS\
├─ AMS.csproj              # ApplicationIcon=ams.ico, app\** 复制到输出
├─ Program.cs              # 入口：先起 SplashForm，再初始化 WebView2
├─ MainForm.cs             # 主窗口 + HandleCommand 命令分发（~900 行）
├─ SplashForm.cs           # 启动动画（分层窗口，930×524 RGBA 帧，右→左溶解）
├─ LoginWindow.cs          # 内嵌 WebView2 的登录窗口（非模态！）
├─ NeteaseAuth.cs          # 网易云：扫码登录 / 用户信息 / 歌单 / 歌曲 URL / 会话存取
├─ NcmDecoder.cs           # .ncm 解密（移植自 taurusxin/ncmdump）
├─ build.ps1               # 构建+发布+签名（UTF-8 BOM）
├─ ams.ico                 # 爱心图标（exe 内嵌 + 托盘）
├─ app/
│  ├─ index.html           # 全部界面（5500+ 行）
│  ├─ splashframes/        # 启动动画帧（build 时生成，gitignore）
│  └─ startup.png          # 启动静态图
├─ dist/                   # 发布产物（gitignore，含用户数据，勿删）
├─ docs/                   # 部署文档（公告服务等）
├─ brand/                  # 品牌素材（头像 png、爱心 png）
├─ _ref/                   # 参考实现（ncmcrypt.cpp）
├─ make_icons.py           # 生成 ams.ico / avatar.ico
├─ make_heart_icon.py      # 生成爱心图标
└─ PROGRESS.md             # 开发日志（历史决策）
```

---

## 五、已实现的功能

### 5.1 播放

- **本地音乐**：扫描目录（`settings.musicDir`），支持 mp3/flac/wav/ncm
- **NCM 解密**：读 meta（`163 key(Don't modify):` 前缀，AES-128-ECB，
  key 是 `#14ljk_!\]&0U<'( `，不是 core key），keybox 用 `last_byte` 累加，
  解出的文件缓存在 `dist\data\ncmcache\`
- **在线播放**：网易云歌单 → `trackIds` 拿全量 → `/api/song/detail` 分批补全元信息
  （v3 的 `tracks` 字段会截断，只有前 6 首）→ `/api/song/enhance/player/url` 拿真实 URL
- **音质**：设置面板可选 标准/较高/320k/无损/Hi-Res；登录后按 `vipType` 自动选高档
- **环境混音**：雨 / 风 / 火三段程序化合成（Web Audio，无音频文件）
  - 雨：白噪声 + 高通 2400Hz
  - 风：棕噪声 + 带通 520Hz + 0.07Hz LFO
  - 火：棕噪声 + 带通 420Hz + **随机噼啪脉冲**（3~11ms 指数衰减，间隔 25~260ms）
  - 滑杆实时改 gain（`setTargetAtTime` 0.18s 防爆音），音量存 `localStorage['ams.mix']`

### 5.2 账号与歌单

- 四个平台卡片，实际登录走**内嵌 WebView2 窗口**（`LoginWindow`，非模态）
- 网易云扫码登录（`api/login/qrcode/unikey` + `client/login` 轮询）
- 也支持直接注入 Cookie（`ams_sess_<platform>`，max-age 604800）
- 登录后拉真实歌单（`/api/user/playlist` + `/api/v3/playlist/detail`）

### 5.3 界面

- 三主题：浅色 / 深色 / **粉色**（`html[data-theme="pink"]`）
- 彩蛋：连点右上角昼夜开关 5 次 → 粉色主题
- **公告系统**：启动弹窗（1.02s 五段 spring 动画）+ 顶栏喇叭按钮（带未读红点）
  - 地址从 `settings.noticeUrl` 读，失败回退 `dist\data\notice.json` 缓存，再失败用内置
- **关闭选择弹窗**：完全退出 / 收进托盘 / 最小化到任务栏（软件风格，不是系统对话框）
- **爱心 LOGO 互动**：点击 → 心跳脉冲 + 飘心 + 涟漪 + 随机情话；连点 5 次触发大爆发

### 5.4 宿主命令表（`MainForm.HandleCommand`）

```
get-settings / save-settings / pick-folder
scan / clean-cache / cache-size
decode-ncm / song-url / notice / get-notice
login-cookie / user-data / pl-tracks
open-login-window / qr-create / qr-poll
tray / quit / min / max / close / drag
```

**注意**：`Post()` 负责封送到 UI 线程（WebView2 不能在后台线程直接调用）。

---

## 六、已知坑（踩过的，别再踩）

### 🔴 1. `JsonDocument.RootElement` 不能跨线程

```csharp
using var doc = JsonDocument.Parse(json);
var root = doc.RootElement;
_ = Task.Run(async () => {
    var x = root.GetProperty("x");   // ❌ ObjectDisposedException
});
```

`using` 结束就释放了。**必须在 Task 外把参数取出来**再传进去。
这个 bug 导致「点歌单里的歌没反应」查了很久——异常被 catch 吞了，前端只看到无响应。

### 🔴 2. PowerShell 的转义地狱

- 单引号字符串里 `` `r`n `` 是**字面量**，不会变回车
- `@"..."@` 会展开 `$()`，写 Python/JS 代码时改用 `@'...'@`
- 用 Python 改 C# 文件时，`\$` 和换行容易被吞 → **优先用 `edit` 工具而不是脚本替换**

### 🔴 3. Python 写文件会吞注释后的换行

我遇到过一次：`// 注释  const panel = ...` 变成一行，
导致整段代码被注释掉，`panel` 未定义，功能静默失效。
**用 Python 生成代码后，务必用 `node --check` 或 `new Function()` 验证语法。**

### 🔴 4. WebView2 初始化不能在 ShowDialog 里

`EnsureCoreWebView2Async` 在模态对话框的阻塞消息循环里永远不返回（白屏）。
`LoginWindow` 用 `Show()` 而不是 `ShowDialog()`，共享 `CoreWebView2Environment`。

### 🔴 5. 页面白屏的一个典型原因

`renderRailPlaylists` 里读 `pl.ids.length`，真实歌单没有 `ids` 字段 → 抛异常 →
整个 init 中断 → 页面卡在启动画面。
**所有渲染函数都要能容错，一个字段缺失不该拖垮整个启动。**

### 🟡 6. `dist\ams.ico` 会被污染

`AMS.csproj` 原来没配复制，`dist\ams.ico` 是历史残留（曾经是像素头像）。
托盘代码优先读这个文件 → 图标显示成头像。
**已在 csproj 加 `CopyToOutputDirectory=Always` 修复。**

### 🟡 7. 托盘图标不显示 ≠ 代码错

Windows 11 默认**隐藏新注册的托盘图标**，即使 `NotifyIcon.Visible = true`。
判断方法：看 `dist\diag.txt` 里有没有 `hidden to tray, visible=True`。
有就说明注册成功了，让用户去「设置 → 任务栏 → 其他系统托盘图标」手动打开。
**不要在这上面继续改代码。**

### 🟡 8. 独立 .ico 文件在 Shell 里可能读不出来

同一个图标，嵌进 exe 能正常显示，作为独立 `.ico` 给快捷方式用就是白板。
试过 Pillow 原生 / 手写 BMP 帧 / alpha 掩码 / 纯 BMP，Shell 全不认。
**结论：快捷方式图标直接用 `<exe路径>,0`，不要用独立 ico 文件。**

### 🟡 9. 标题栏拖拽会吞点击

```js
bar.addEventListener('pointerdown', (e) => {
  if (isControl(e.target)) return;
  bridge.postMessage('drag');
});
```

`isControl` 白名单必须包含所有可点击元素（`.brand` 就漏过，导致点 LOGO 变成拖窗口）。

### 🟡 10. 图标缓存

改了 exe/ico 后如果界面不更新：
```powershell
taskkill /f /im explorer.exe
Remove-Item "$env:LOCALAPPDATA\IconCache.db" -Force
Get-ChildItem "$env:LOCALAPPDATA\Microsoft\Windows\Explorer" -Filter "iconcache*" | Remove-Item -Force
Start-Process explorer
```

---

## 七、待办 / 可以做的

| 优先级 | 事项 | 说明 |
|---|---|---|
| 高 | **公告服务部署** | 文档写好了（`docs/SERVER-HANDOFF.md`），等用户在阿里云服务器上跑 Nginx |
| 中 | **AI 分轨工作台** | 侧栏卡片，三个按钮目前是死的（人声/鼓/贝斯），需要真做或删掉 |
| 中 | **播放队列管理** | 底部显示「队列 1/6」，但没有真正的队列 UI（拖拽排序、删除） |
| 低 | **无损/Hi-Res 真音频** | 当前非加密 API 最高 320kbps MP3。要真无损得走 `weapi` 加密通道（用户选了以后再说） |
| 低 | **FLAC 格式 NCM** | 解密逻辑支持，但没实测过 FLAC 的 ncm 文件 |
| 低 | **收藏/喜欢同步** | 界面有 ♥ 按钮，没接网易云的 like 接口 |

---

## 八、协作约定

### 提交

每个可完成的小改动单独 commit，消息用中文，格式：

```
fix: 歌单曲目无法播放 —— JsonDocument.RootElement 被跨线程访问已释放
feat: 环境混音真实化，雨/风/火三段程序化噪声
docs: 服务器交接文档
```

### 测试

没有单元测试。验证方式是启动应用 + Chrome DevTools Protocol：

```powershell
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=9222"
Start-Process C:\DSH\AMS\dist\AMS.exe
# 然后 node 脚本连 http://127.0.0.1:9222/json/list
```

常用断言：

```js
await ev("document.querySelectorAll('#mixList [data-mix]').length")   // 3
await ev("document.getElementById('noticeModal').classList.contains('open')")
await ev("audio.src")   // 为空说明没拿到 URL
```

### 日志

- `dist\diag.txt` —— 宿主侧日志（命令、窗口、错误）
- `dist\login.log` —— 登录流程日志

**排查任何「点了没反应」，第一步永远是看这两个文件里有没有对应记录。**

### 不要做的事

- ❌ 不要删 `dist\`
- ❌ 不要直接 `dotnet publish`（丢签名）
- ❌ 不要改 `dist\app\index.html`（会被覆盖）
- ❌ 不要在标题栏加可点击元素而不改 `isControl`
- ❌ 不要假设「图标文件对 = 显示正常」（见坑 7、8）

---

## 九、当前状态快照

```
分支：master
最近提交：
  e34e44f  托盘图标持有引用防 GC；确认 NotifyIcon 注册成功
  2eece28  fix: dist/ams.ico 被污染成像素头像
  cb43bce  关闭选择：新增「最小化到任务栏」
  3d48d72  托盘：强制重注册 + 最小化前提示
  0bb8633  关闭选择改为软件内弹窗
  a122cb8  fix: 副标题文案变化导致搜索栏位移
  969fe94  fix: 点爱心无反应（拖拽区吞点击）
  04e35ab  爱心互动：心跳 + 飘心 + 涟漪 + 情话
  e14d2f4  环境混音真实化
  117e99f  fix: 歌单曲目无法播放
```

**能跑，但有几个已知的界面瑕疵：**
- 托盘图标要用户手动在系统设置里开启才显示
- 桌面快捷方式图标是爱心（想用像素头像做不到，见坑 8）
- AI 分轨面板是装饰

---

## 十、一句话总结

**一个 C# 外壳 + 单个 HTML 文件的桌面播放器，重点在视觉和交互手感，
不是工程规范。改之前先跑一遍 build.ps1 确认能构建，改完看 diag.txt。
遇到「点不动」先查事件拦截和日志，不要先怀疑逻辑。**
