# 维护与发版指南

## 一、改 bug

1. 改代码
   - 界面 / 交互 / 逻辑：`app/index.html`（单文件，HTML + CSS + JS 都在这）
   - 窗口 / 宿主：根目录 `*.cs`（`MainForm.cs` 是命令分发的那个大 switch）
2. 本地构建并试跑

   ```powershell
   cd C:\DSH\AMS
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
   .\dist\AMS.exe
   ```

   `build.ps1`：编译 → 发布到 `dist\` → 自签名（`Valid CN=AMS Studio`）。
3. 提交 + 推送

   ```powershell
   git add -A
   git commit -m "fix: 一句话说明改了什么"
   git push
   ```

   推送用的是 Windows 凭据管理器里已保存的 GitHub 授权，不会再弹窗。

## 二、发新版本（Release）

1. 改版本号（两处）
   - `AMS.csproj`：`<Version>0.1.0-beta</Version>` → 新值，如 `0.1.1-beta`
   - `app/index.html`：搜 `当前版本` → `<em>v0.1beta</em>` 改成新显示名
2. 提交并推送（`git add -A` → `git commit` → `git push`）
3. 打 tag 并推送

   ```powershell
   git tag -a v0.1.1beta -m "AMS v0.1.1beta"
   git push origin v0.1.1beta
   ```

4. 打包（self-contained，用户不用装 .NET）

   ```powershell
   .\make-release.ps1 -Tag v0.1.1beta
   ```

   产物：`release\AMS-v0.1.1beta-win-x64.zip`（约 95 MB）

5. GitHub → 仓库 → Releases → **Draft a new release**
   - 选 tag `v0.1.1beta`
   - 填标题 / 说明
   - 把 zip 拖进附件区
   - 发布（beta 记得勾 **Pre-release**）

## 三、常用命令

| 想干什么 | 命令 |
|---|---|
| 看当前改了哪些文件 | `git status` |
| 看提交历史 | `git log --oneline -10` |
| 撤销某文件未提交的改动 | `git restore app/index.html` |
| 回退最近一次提交（保留改动） | `git reset --soft HEAD~1` |
| 看远端 / 分支跟踪 | `git remote -v` / `git status -sb` |

## 四、注意

- `build.ps1` 必须是 UTF-8 **带 BOM**（否则中文注释会语法错）
- 只改 `app\index.html`，`dist\app\` 是构建复制出来的
- `dist\`、`release\`、`bin\`、`obj\` 都不进 git（已 gitignore）
- 公告文案在 `app/index.html` 里搜 `NOTICE_FALLBACK`
- 发版前确认 zip 里没有 `data\`、`*.log`、`userdata.json` 之类用户数据
  （`make-release.ps1` 从全新 publish 目录打包，本身就不含这些）
