 该软件完全由AI开发 涉及的AI有: DeepSeekV4.1Flash , MiniMax M4 , Qwen4Max
 目前仅仅支持网易云登录 ， 且二维码登录大概率被风控。以后会逐步完善支持的音乐播放器登录。
 目前软件内存占用较多，因为还没有优化。
 

！！ Release 包已自带 .NET 运行时（self-contained），无需单独安装；从源码构建需要 .NET 10 SDK
！！ 因签名原因，可能会被杀毒软件误杀，请添加信任。

## 许可与声明

- 本项目的代码以 **MIT License** 开源（见 `LICENSE`）。
- **仅供学习交流**。AMS 不提供任何音乐内容，在线播放走的是网易云音乐公开的 web 接口，
  需要用户**用自己的账号**登录，请支持正版。
- `.ncm` 解密的算法参考了开源项目 [taurusxin/ncmdump](https://github.com/taurusxin/ncmdump)（MIT）。
- 项目与网易云音乐、QQ 音乐等平台无任何关联，相关商标归各自所有者。
- 内置的环境音（雨 / 风 / 火）由 Web Audio 程序化合成，不含受版权保护的素材。
---

## 数据存在哪？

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

