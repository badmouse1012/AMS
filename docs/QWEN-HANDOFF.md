# AMS 项目交接（给千问）

> 2026-12-07
> 重点在 **第二章：托盘问题**——那部分踩了很多坑，请先看完再动手。

---

## 一、项目是什么

**AMS**（Ambient Music Studio）是一个 Windows 桌面音乐播放器。

- 品牌：`AMS = 爱弥斯（鸣潮角色）` / `AMS = I MISS`，主色粉色，LOGO 是粉色爱心
- 四平台账号面板（QQ 音乐 / 网易云 / 汽水 / 酷我），实际打通的是**网易云**
- 本地音乐：mp3 / flac / wav，以及网易云 **.ncm 加密文件**（内置解密）
- 仓库：`C:\DSH\AMS`

### 技术栈

| 层 | 技术 |
|---|---|
| 外壳 | C# / .NET 10 / WinForms（`net10.0-windows`） |
| 界面 | 单个 `app/index.html`（HTML + CSS + 原生 JS，无框架，6000+ 行） |
| 渲染 | WebView2（Microsoft.Web.WebView2 1.0.3351.48） |
| 通信 | `window.chrome.webview.postMessage` ↔ `CoreWebView2.WebMessageReceived` |

窗口无边框（`WM_NCCALCSIZE` 返回 0），圆角由 DWM 绘制。
页面通过 `SetVirtualHostNameToFolderMapping("ams.local", appDir, Allow)` 加载。

---

## 二、托盘问题（重点）

### 2.1 现象

所有尝试创建系统托盘图标的代码，**`Shell_NotifyIcon(NIM_ADD, ...)` 一律返回 `FALSE`**，`GetLastWin32Error()` 返回 **`5`（ACCESS_DENIED）**。

```
Shell_NotifyIcon NIM_ADD result=False error=5 cbSize=976 hwnd=786972
Shell_NotifyIcon legacy NIM_ADD result=False error=5 cbSize=976 hwnd=786972
```

（`legacy` 指不带 GUID 的传统注册方式，同样失败。）

### 2.2 已经排除的原因（都验证过，不要再重复）

| 怀疑点 | 验证方式 | 结论 |
|---|---|---|
| **AMS 代码写错** | 写了一个 70 行的独立 WinForms 程序，只做 NotifyIcon | **同样失败** → 不是 AMS 的 bug |
| **进程权限/完整性级别** | `whoami /groups` 显示 Medium（`S-1-16-8192`），与 Explorer 同级 | 不是 UIPI |
| **结构体定义错误** | `cbSize=976`，x64 V4 标准值；字段顺序、`CharSet=Unicode`、GUID、`hBalloonIcon` 全部核对过 | 结构正确 |
| **图标句柄无效** | `hIcon=65579`，有效句柄；字段持有引用防 GC | 不是句柄问题 |
| **Explorer 挂了** | `IsHungAppWindow(Shell_TrayWnd)` = False；`SendMessageTimeout(WM_NULL)` 返回 1 | Explorer 健康 |
| **组策略禁用** | 检查 `HKCU/HKLM\...\Policies\Explorer`，只有 ActiveDesktop 相关项 | 无相关策略 |
| **托盘数据库损坏** | 备份并删除 `HKCU\Control Panel\NotifyIconSettings`（66 条），重启 Explorer 重建出 11 条系统图标 | 系统图标正常，**新注册仍然失败** |
| **Explorer 状态** | 重启 Explorer 后**立即**注册 | 仍然失败 |
| **第三方 DLL hook** | 枚举进程模块，最小程序只加载 .NET 运行时和系统 DLL | 无第三方注入 |
| **火绒拦截** | 加信任区（`C:\DSH\AMS` 整个目录）后重试；查看火绒防护日志 | **未见拦截记录**，加信任也无效 |
| **代码时序问题** | 延迟 1.5 秒，重试 3 次 | 三次全失败 |

### 2.3 关键结论

**这台机器上，Explorer 启动之后，任何程序都无法新增托盘图标。**

- 系统启动时注册的图标（OneDrive / Steam / 火绒等 11 个）**显示正常**
- 运行期任何新注册（AMS、最小测试程序、PowerShell 的 NotifyIcon）**全部被拒**
- 错误码固定为 `5`（ACCESS_DENIED），但 `Shell_NotifyIcon` 的文档**并不保证** `GetLastError` 有意义，所以 `5` 只能当作“被拒绝”的信号，不能深究具体原因

**这不是代码能解决的问题。** 继续在 P/Invoke 层面折腾（结构调整、GUID 换法、`NIM_SETVERSION`、`WM_TASKBARCREATED` 重注册）都不会成功。

### 2.4 当前采用的替代方案：独立灵动岛窗口

既然托盘 API 被系统封死，就**不再依赖托盘**，改用**独立的岛窗口**（`IslandForm.cs`）：

```
主窗口（1500×930，WebView2）
   ↓ 关闭时选「进入灵动岛」
   Opacity = 0          ← 注意：不是 Hide()！
   IslandForm.Show()    ← 680×150 的独立窗口，屏幕底部居中、置顶
   ↓ 点岛上的 ⤢ 按钮
   IslandForm.Hide()
   Opacity = 1
```

**为什么用 `Opacity = 0` 而不是 `Hide()`**：

`Hide()` 会让 WebView2 判定窗口不可见 → **挂起渲染管线** → 再 `Show()` 时要重建合成器，**白屏几秒**。改成 `Opacity = 0` 后窗口仍在渲染，只是不显示，恢复是瞬时的。

**`IslandForm` 是用 `Graphics` 手绘的**（不是 WebView2），所以显示/隐藏零开销：

- 圆角：`Region = new Region(GraphicsPath)`，四角圆角 26px
- 可拖动：空白处 `ReleaseCapture()` + `SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)`
- 右上角返回按钮：点击 → `ExpandRequested` → 主窗口恢复
- 播放控制：上一首/播放暂停/下一首
- 进度条 + 时间
- 状态由页面每 600ms 推一次：`{ cmd: 'island-state', title, sub, playing, progress, time, total }`

**一个必须知道的坑**：`IslandForm` 的构造函数里必须写

```csharp
AutoScaleMode = AutoScaleMode.None;
```

否则 WinForms 默认的 `AutoScaleMode.Font` 会把坐标和尺寸整体除以 DPI 比例（这台机器是 1.5），导致 `1020×225 @ 770,1303` 被缩成 `680×150 @ 513,869`，窗口跑到屏幕中间。

### 2.5 托盘遗留代码

`MainForm.cs` 里还留着完整的托盘实现，**但已经没有任何地方调用**：

- `NOTIFYICONDATA` 结构体
- `Shell_NotifyIcon` P/Invoke
- `CreateTrayData()` / `AddTrayIcon()` / `DeleteTrayIcon()`
- `SetupTray()` / `ContextMenuStrip _trayMenu`
- `WM_TRAYICON` / `WM_TASKBARCREATED` 常量
- `HideToTray()`（内部调用 `AddTrayIcon`，失败会弹 MessageBox 并保留窗口）

**这些可以安全删除**，但要连同关闭弹窗里已经改名的按钮一起检查（现在叫「进入灵动岛」，`id="closeIsland"`，不再发 `tray` 命令）。

`MainForm.HandleCommand` 里还有 `case "tray": HideToTray()` 的分支，也可以删。

### 2.6 如果以后想再试托盘

按优先级：

1. **换一台机器试**——先确认是这台机器的环境问题还是普遍问题
2. **在干净的用户账户下试**（新建本地账户，不用 Microsoft 账户登录）
3. **检查是否有其他安全软件**（Defender 被火绒接管了，`Get-MpPreference` 返回 `0x800106ba`）
4. **`sfc /scannow` + `DISM /RestoreHealth`**（系统文件修复）
5. 实在不行就接受现状——**独立岛窗口的体验其实比托盘更好**（能显示歌曲信息、控制按钮）

---

## 三、构建与发布

### 唯一正确的构建方式

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\DSH\AMS\build.ps1
```

编译 → 发布到 `dist\` → 自签名（证书 `CN=AMS Studio`，装在 `LocalMachine\Root`）。

**不要**直接 `dotnet publish`（会丢签名和图标）。

### 三条硬性约束

1. **`build.ps1` 必须保存为 UTF-8 with BOM**（否则 PowerShell 5.1 按 ANSI 解析中文注释会语法错误）
2. **`dist\` 绝对不能删**（含 Cookie 会话 `dist\data\netease.session`、设置、WebView2 缓存、NCM 解密缓存）
3. **只改 `app\index.html`**，`dist\app\index.html` 是副本，会被覆盖

---

## 四、目录结构

```
C:\DSH\AMS\
├─ AMS.csproj
├─ Program.cs              # 入口：SplashForm → WebView2 初始化
├─ MainForm.cs             # 主窗口 + HandleCommand 命令分发（1200 行）
├─ IslandForm.cs           # 灵动岛独立窗口（纯 WinForms 自绘）
├─ SplashForm.cs           # 启动动画（930×524 RGBA 帧，右→左溶解）
├─ LoginWindow.cs          # 内嵌 WebView2 登录窗口（非模态！）
├─ NeteaseAuth.cs          # 网易云：扫码/用户信息/歌单/播放URL/会话
├─ NcmDecoder.cs           # .ncm 解密（移植自 taurusxin/ncmdump）
├─ build.ps1               # 构建+发布+签名（UTF-8 BOM）
├─ ams.ico                 # 爱心图标（exe 内嵌）
├─ app/index.html          # 全部界面
├─ dist/                   # 发布产物（gitignore，含用户数据，勿删）
└─ docs/                   # 部署文档
```

---

## 五、已实现功能

### 播放
- 本地：mp3 / flac / wav / ncm（自动解密，缓存到 `dist\data\ncmcache\`）
- 在线：网易云歌单 → `trackIds` 拿全量 → `/api/song/detail` 分批补元信息 → `/api/song/enhance/player/url` 拿真实 URL
- 音质：设置里可选 标准/较高/320k/无损/Hi-Res，登录后按 `vipType` 自动选档
- 环境混音：雨/风/火三段**程序化合成**（Web Audio，无音频文件），滑杆实时控制
  - 雨：白噪声 + 高通 2400Hz
  - 风：棕噪声 + 带通 520Hz + 0.07Hz LFO
  - 火：棕噪声 + 带通 420Hz + 随机噼啪脉冲（3~11ms 指数衰减，间隔 25~260ms）

### 界面
- 三主题（浅色/深色/粉色），连点昼夜开关 5 次触发粉色彩蛋
- 公告系统：启动弹窗（1.02s 五段 spring）+ 顶栏喇叭按钮；地址从 `settings.noticeUrl` 读
- 关闭弹窗：最小化到任务栏 / 进入灵动岛 / 完全退出
- 爱心 LOGO：点击有心跳 + 飘心 + 涟漪 + 随机情话
- 灵动岛：独立窗口，深色/灰白配色、可拖动、播放控制、实时进度

---

## 六、已知坑（踩过的）

### ⚠️ 1. `JsonDocument.RootElement` 不能跨线程

```csharp
using var doc = JsonDocument.Parse(json);
var root = doc.RootElement;
_ = Task.Run(async () => {
    var x = root.GetProperty("x");   // ❌ ObjectDisposedException
});
```

`using` 结束就释放了。**必须在 Task 外把参数取出来**。这个 bug 曾导致「点歌单里的歌没反应」，异常被 catch 吞了，查了很久。

### ⚠️ 2. PowerShell 转义

- 单引号字符串里 `` `r`n `` 是**字面量**，不会变回车
- `@"..."@` 会展开 `$()`，写 Python/JS 代码时改用 `@'...'@`
- 用 Python 改 C# 文件时，`\$` 和换行容易被吞 → **优先用 `edit` 工具**

### ⚠️ 3. WebView2 初始化不能在 ShowDialog 里

`EnsureCoreWebView2Async` 在模态对话框的阻塞消息循环里永远不返回（白屏）。`LoginWindow` 用 `Show()` 而不是 `ShowDialog()`。

### ⚠️ 4. 页面白屏的典型原因

`renderRailPlaylists` 里读 `pl.ids.length`，真实歌单没有 `ids` 字段 → 抛异常 → 整个 init 中断 → 卡在启动画面。
**所有渲染函数都要容错，一个字段缺失不该拖垮整个启动。**

### ⚠️ 5. 标题栏拖拽会吞点击

```js
bar.addEventListener('pointerdown', (e) => {
  if (isControl(e.target)) return;
  bridge.postMessage('drag');
});
```

`isControl` 白名单必须包含所有可点击元素（`.brand` 曾漏过，导致点 LOGO 变成拖窗口）。

### ⚠️ 6. 图标文件

- `dist\ams.ico` 曾被污染成像素头像（`AMS.csproj` 没配复制，是历史残留）。已加 `<None Update="ams.ico"><CopyToOutputDirectory>Always</CopyToOutputDirectory></None>`
- **独立 `.ico` 文件在 Shell 里可能读不出来**：同一个图标嵌进 exe 能正常显示，作为独立 ico 给快捷方式用就是白板。试过 Pillow 原生 / 手写 BMP 帧 / alpha 掩码 / 纯 BMP，Shell 全不认。**快捷方式图标直接用 `<exe路径>,0`**

### ⚠️ 7. 窗口变形动画的本质问题

窗口 resize 会让 WebView2 每帧重建渲染表面（实测**单次 104ms** 卡顿）。这就是为什么灵动岛最终采用**独立窗口**而不是让主窗口变形。

### ⚠️ 8. 本机自绘窗口不能靠 WM_PAINT 驱动（2026-12-07 实测）

这台机器上，分层窗口的 `OnPaint`/WM_PAINT 可能**完全不触发**（计时器 Invalidate 也救不了），
整窗不显示，主窗口淡出后看起来像「程序崩溃」（进程其实活着）。
正确模式照抄 `SplashForm`：**计时器 Tick 直接调 Render()** → 画到 32bppArgb 位图 →
**预乘 alpha** → `UpdateLayeredWindow`。`IslandForm` 已按此重构。
圆角也别用 `Region`（GDI 硬锯齿、本机裁不干净，圆角外漏直角底色），逐像素 alpha 才是真圆角。

---

## 七、当前状态

```
分支：master
最近提交：
  c8021be  灵动岛窗口：圆角/可拖动/返回按钮；主窗口改用透明度隐藏
  ...
```

**能跑，功能完整。已知的界面瑕疵**：
- 托盘不可用（系统级问题，已改用独立窗口）
- 灵动岛是 WinForms 自绘，视觉比 HTML 版简单（没有波形、没有圆角封面图）

**待办**：
- 公告服务部署（`docs/SERVER-HANDOFF.md`，等用户在阿里云服务器上跑 Nginx）
- AI 分轨工作台（侧栏卡片，三个按钮目前是死的）
- 播放队列管理（底部显示「队列 1/6」，但没有真正的队列 UI）

---

## 八、测试方法

没有单元测试。验证靠 Chrome DevTools Protocol：

```powershell
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=9222"
Start-Process C:\DSH\AMS\dist\AMS.exe
# 然后 node 脚本连 http://127.0.0.1:9222/json/list
```

常用断言：

```js
await ev("document.querySelectorAll('#mixList [data-mix]').length")   // 3
await ev("document.getElementById('noticeModal').classList.contains('open')")
await ev("document.body.classList.contains('island-mode')")
```

**日志**：
- `dist\diag.txt` —— 宿主侧（命令、窗口、错误）
- `dist\login.log` —— 登录流程

**排查任何「点了没反应」，第一步永远是看这两个文件里有没有对应记录。**

---

## 九、约定

### 提交

每个小改动单独 commit，消息用中文：

```
fix: 歌单曲目无法播放 —— JsonDocument.RootElement 被跨线程访问已释放
feat: 环境混音真实化，雨/风/火三段程序化噪声
docs: 服务器交接文档
```

### 不要做的事

- ❌ 不要删 `dist\`
- ❌ 不要直接 `dotnet publish`
- ❌ 不要改 `dist\app\index.html`
- ❌ 不要在标题栏加可点击元素而不改 `isControl`
- ❌ **不要在托盘上继续折腾**（见第二章，这是系统级拒绝，不是代码问题）
- ❌ 不要用 `Hide()` 隐藏含 WebView2 的窗口（会挂起渲染，恢复时白屏几秒，用 `Opacity = 0`）

---

## 十、一句话总结

**C# 外壳 + 单个 HTML 文件的桌面播放器。托盘在这台机器上被系统拒绝，已改用独立的灵动岛窗口替代。改代码前先跑一遍 build.ps1，改完看 diag.txt。遇到「点不动」先查事件拦截和日志，不要先怀疑逻辑。**
