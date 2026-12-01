# AMS 开发进度

> 最后更新：2026-12-01 深夜（宿舍断电前）

## 一、当前整体状态

AMS 是一个 **C# (.NET 10) + WebView2 + 单文件 HTML/CSS/JS** 的混合桌面音乐播放器。

| 模块 | 状态 |
|---|---|
| 四平台界面 / 播放器 UI | ✅ 完成（数据是模拟的） |
| 透明启动动画（分层窗口 + 真 alpha） | ✅ 完成 |
| 粉色彩蛋（连点 5 次主题开关） | ✅ 完成 |
| Cookie 会话（7 天） | ✅ 完成 |
| 设置面板 / 本地文件扫描 | ✅ 完成 |
| 用户歌单（登录后同步） | ✅ 完成（前端交互完整） |
| 网易云扫码登录（真实接口） | ⚠️ 被风控拦截，见下文 |
| 内嵌登录窗口自动抓 Cookie | ❌ **白屏 BUG 未解决** |
| 本地文件真实播放 | ❌ 未做 |

---

## 二、今天（12-01）做了什么

### 1. 用户歌单同步（mock 数据）
- 侧栏「我的歌单」改成动态渲染 `#railPlaylists`
- 登录后按 `平台ID + 用户名` 做伪随机，生成 4~5 个歌单（9~30 首）
- 点击歌单切换列表，退出登录清空并回退视图
- commit: `b90878e`

### 2. 网易云扫码登录（真实接口）
- `NeteaseAuth.cs`：`unikey` → 二维码（QRCoder）→ 轮询 `client/login` → Cookie → 拉用户资料和歌单
- 全部走宿主 `HttpClient`，绕开 CORS
- commit: `8683ec3`

**结果：接口能通，但登录被风控拒绝。**

日志证据（`dist/diag.txt`）：
```
801 等待扫码
802 已扫描 (nickname: bAdM0usEeXD)
8821 请切换其他登录方式或升级新版本再试
     redirectUrl: https://qa-yyy.igame.163.com/anquanhuanjingfengxian
```

- `8821` = 网易云安全风控（非官方客户端特征）
- 前端已处理：显示「风控拦截」并自动切到 Cookie 模式

### 3. Cookie 登录入口（手动粘贴）
- 登录框加「扫码不行？用浏览器 Cookie 登录」
- 输入框粘贴 `MUSIC_U` → `login-cookie` 命令 → 设置 Cookie → 拉数据
- 前端提示：浏览器 → F12 → Application → Cookies → `MUSIC_U`

**用户反馈：门槛太高**（不会在 DevTools 里找）。

### 4. 内嵌登录窗口（自动抓 Cookie）—— 当前卡在这里
- `LoginWindow.cs`：新开一个 WinForms 窗口 + WebView2，加载 `music.163.com`
- 用户在里面正常登录（真浏览器环境，绕开风控）
- 每 900ms 轮询 `CookieManager.GetCookiesAsync("https://music.163.com")`
- 抓到 `MUSIC_U` → 关闭窗口 → 回调 → 拉歌单
- commit: `92b6b7c`（WIP）

---

## 三、**白屏 BUG 详细记录**（明天从这里继续）

### 现象
点「打开网易云登录窗口」后：
- 窗口正常弹出（标题 `登录网易云音乐 · AMS`，520×700，居中）
- **内容区全白**，没有加载任何页面
- 不崩溃、不报错、窗口能正常关闭

### 已排查
1. **WebView2 初始化没抛异常** —— 否则 `OnShown` 的 catch 会弹 MessageBox（用户没看到）
2. **加了导航日志**（`NavigationStarting` / `NavigationCompleted` / `DOMContentLoaded` / `ProcessFailed` / HTTP>=400 全写了）
3. **重启后跑了一遍：`dist/login.log` 是空的**

### 关键线索：日志完全为空
这意味着 **连 `NavigationStarting` 都没触发**，说明代码很可能在
```csharp
core.NavigationStarting += ...
core.Navigate("https://music.163.com/");
```
**之前就异常了**，而异常被 catch 吞掉（只弹了 MessageBox，可能被模态主窗口挡住）。

### 最可疑的三个点
1. **`core` 为 null**
   ```csharp
   await _web.EnsureCoreWebView2Async(env);
   var core = _web.CoreWebView2;   // ← 这里可能是 null？
   ```
   `EnsureCoreWebView2Async` 返回了但 `CoreWebView2` 属性还没赋值（时序问题），
   随后 `core.NavigationStarting += ...` 抛 NullReferenceException。

2. **独立 userDataFolder 问题**
   ```csharp
   var env = await CoreWebView2Environment.CreateAsync(null, _dataDir);  // dist/data/login
   ```
   这个目录可能创建失败或权限异常（本机对 `%LOCALAPPDATA%` 的写入一直有问题，
   主窗口就是因为这个才改用 `dist/data`）。

3. **异常被 catch 吞掉但没记录**
   ```csharp
   catch (Exception ex)
   {
       MessageBox.Show(this, "登录窗口初始化失败：" + ex.Message, ...);
       Close();
   }
   ```
   这里**没有写日志**，所以异常信息丢了。

### 明天第一步（按顺序做）
1. **在 `OnShown` 第一行就写日志**，确认方法到底进没进来
   ```csharp
   L("login-window shown, dataDir=" + _dataDir);
   ```
2. **catch 里写日志**（而不是只弹框）
   ```csharp
   catch (Exception ex) { L("INIT FAIL: " + ex); }
   ```
3. **加 null 检查**
   ```csharp
   var core = _web.CoreWebView2;
   if (core == null) { L("CoreWebView2 is null after ensure"); return; }
   ```
4. **检查 `dist/data/login` 目录**是否真的创建了、里面有没有 `EBWebView` 子目录
5. **如果 profile 有问题**：试试直接用主窗口的 WebView2 环境（不新建 env），
   或者把 `_dataDir` 改成 `dist/data/login2` 等干净目录

### 备选方案（如果内嵌窗口搞不定）
- **方案 B**：不内嵌，改用「一键从系统浏览器抓 Cookie」
  - 用 `RBC` 的思路：启动系统浏览器 + 本地 HTTP 回调？
  - 太复杂，不推荐
- **方案 C**：接受手动 Cookie（保留现有输入框），把提示做得更傻瓜
  - 加一张截图指引 + 一键打开 `music.163.com`
  - 用户复制粘贴，虽然麻烦但一定能通
- **方案 D**：放弃真实登录，回到 mock 歌单

---

## 四、已知限制（非 BUG）

| 限制 | 原因 |
|---|---|
| 扫码登录被拦截（8821） | 网易云风控，非官方客户端特征 |
| 在线歌单不能播放 | `song/url` 接口对多数歌曲返回空/403（版权+会员） |
| 只有网易云接了真实接口 | QQ音乐/酷狗/Spotify 的 API 和风控各不相同 |
| 窗口圆角只有 DWM 的 ~8px | WebView2 不支持透明父窗口（E_UNEXPECTED） |
| `%LOCALAPPDATA%` 写不进 | 本机策略，已改用 `dist/data` |

---

## 五、构建与运行

```powershell
cd C:\DSH\AMS
.\build.ps1          # 编译 → 发布 → 签名（自动）
.\build.ps1 -Clean   # 先清产物
.\build.ps1 -NoSign  # 不签名
```

- 输出：`dist\AMS.exe`（已签名 `CN=AMS Studio`）
- 桌面快捷方式：`AMS.lnk` → 直连 exe（首次会弹 SmartScreen，点「仍要运行」）
- 启动动画帧：`app\splashframes\`（96 帧，`make-frames.ps1` 可从 webm 重建）

## 六、关键文件

| 文件 | 作用 |
|---|---|
| `MainForm.cs` | 窗口宿主、命令分发（`HandleCommand`）、WebView2 初始化 |
| `SplashForm.cs` | 透明启动动画（分层窗口 + UpdateLayeredWindow） |
| `LoginWindow.cs` | 内嵌登录窗口（**当前白屏，待修**） |
| `NeteaseAuth.cs` | 网易云接口：扫码 / Cookie / 用户资料 / 歌单 |
| `app/index.html` | 全部 UI（约 5100 行） |
| `build.ps1` | 一键构建 + 签名 |
| `keyframes.py` / `make-frames.ps1` | 启动动画帧处理 |

## 七、Git 记录

```
92b6b7c  WIP: 内嵌网易云登录窗口 (CookieManager 自动抓取) - 存在白屏 BUG
8683ec3  网易云扫码登录：真实接口 + 宿主代理 + 真实歌单同步
b90878e  登录后同步用户歌单：侧栏动态列表、点击切换、退出清除
d4d8e58  AMS v1: 四平台播放器 + 透明启动动画 + 粉色彩蛋
```
