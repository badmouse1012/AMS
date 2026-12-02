# 服务器交接文档：为 AMS 部署公告服务

> **收件人**：运行在这台阿里云 Windows 服务器上的 DeepSeek Harness
> **发件人**：AMS 桌面客户端的开发者
> **日期**：2025-12-03
> **目标**：让 AMS 客户端能通过一个固定 URL 读取「公告 JSON」，并且**不降低这台服务器的安全性**

---

## 0. 先看这一节：这台机器的现实约束

| 项目 | 实际情况 | 影响 |
|---|---|---|
| 系统 | Windows 10 | 不能用 Linux 那套 systemd/ufw |
| **内存** | **2 GB** | **极度紧张，任何常驻服务都要按 MB 算** |
| 已运行 | QQ、Snowluma、DeepSeek Harness（你自己） | 剩余可用内存可能只有 100~300 MB |
| 网络 | 阿里云，**未备案** | **不能用 80 / 443**，必须用非标准端口 |
| 权限 | 应有管理员 | 装服务需要 |

**因此：本次任务的目标不是「搭一个网站」，而是「用最小的资源提供一个只读 JSON」。**

如果评估后发现内存不足，**可以拒绝执行并回报**，不要硬上导致整机 OOM。

---

## 1. 背景：AMS 需要什么

AMS 是一个 Windows 桌面音乐播放器（C# + WebView2）。它启动时会做一件事：

```
GET <公告地址>            ← 只需要这一个请求
Headers: User-Agent: AMS/<version>
超时: 6 秒
期望响应: 200 + JSON
```

拿到 JSON 后，客户端解析并弹窗展示。**客户端没有任何写操作、不需要登录、不带 Cookie。**

需要提供的 JSON 格式（这是全部要求）：

```json
{
  "version": 1,
  "items": [
    {
      "id": "2025-12-03-first",
      "title": "欢迎使用 AMS",
      "date": "2025-12-03",
      "body": "<p>支持 <b>HTML</b> 片段：p / b / ul / li / code</p>"
    }
  ]
}
```

字段说明：

| 字段 | 必填 | 说明 |
|---|---|---|
| `version` | 是 | 固定 1，未来扩展用 |
| `items` | 是 | 数组，客户端目前只显示第一条 |
| `items[].id` | 否 | 区分版本用的标识 |
| `items[].title` | 是 | 纯文本标题 |
| `items[].date` | 否 | 显示在左下角，纯文本 |
| `items[].body` | 是 | **HTML 片段**，客户端用 innerHTML 渲染 |

**安全含义**：`body` 会被当 HTML 执行，所以这个文件必须只有你能改。

---

## 2. 推荐方案：Nginx（Windows 版）+ 8080 端口

### 为什么是 Nginx

| 方案 | 内存 | 评价 |
|---|---|---|
| **Nginx for Windows** | ~5~10 MB | ✅ 最省，推荐 |
| Caddy | ~20 MB | 可以，但自动 HTTPS 需要域名 |
| Python `http.server` | ~20 MB | 临时用可以，无守护、性能差 |
| IIS | ~80 MB+ | ❌ 太重，禁止 |
| Node 自写服务 | ~30 MB | 可以，但没必要 |

### 为什么用 8080

阿里云**未备案**的服务器，80/443 端口会被拦截（返回备案提示页）。所以用 **8080**（或 3000、8000 等），这类端口可以直接对外。

**代价**：URL 会带端口号，形如 `http://1.2.3.4:8080/ams-notice.json`。对 AMS 没有影响。

**为什么不配 HTTPS**：公告是**公开只读内容**，没有隐私、没有凭据。HTTPS 需要域名 + 备案 + 证书，收益极低。先用 HTTP。

---

## 3. 执行步骤

### 3.1 准备目录

```powershell
New-Item -ItemType Directory -Force -Path "C:\ams-notice" | Out-Null
```

### 3.2 创建公告文件

`C:\ams-notice\ams-notice.json`（UTF-8 无 BOM）：

```json
{
  "version": 1,
  "items": [
    {
      "id": "2025-12-03-first",
      "title": "AMS 公告服务已上线",
      "date": "2025-12-03",
      "body": "<p>这条公告来自服务器，改文件即可更新。</p>"
    }
  ]
}
```

> ⚠️ 写入时务必用 **UTF-8**。PowerShell 的 `Set-Content -Encoding UTF8` 在 5.1 下会带 BOM，**JSON 带 BOM 可能导致客户端解析失败**。用下面的方式写：
>
> ```powershell
> [System.IO.File]::WriteAllText("C:\ams-notice\ams-notice.json", $json, (New-Object System.Text.UTF8Encoding($false)))
> ```

### 3.3 下载 Nginx for Windows

```powershell
$zip = "C:\ams-notice\nginx.zip"
Invoke-WebRequest -Uri "https://nginx.org/download/nginx-1.24.0.zip" -OutFile $zip
Expand-Archive -Path $zip -DestinationPath "C:\nginx" -Force
```

（版本号可以换，稳定版即可）

### 3.4 Nginx 最小配置

覆盖 `C:\nginx\nginx-1.24.0\conf\nginx.conf`：

```nginx
worker_processes 1;                    # 2GB 内存，1 个就够
worker_rlimit_nofile 256;

events {
    worker_connections 128;            # 公告是低频请求，128 足够
}

http {
    include       mime.types;
    default_type  application/octet-stream;
    access_log    logs/access.log;
    error_log     logs/error.log warn;

    server_tokens off;                 # 不暴露版本号

    server {
        listen 8080;
        server_name _;

        # 只暴露这一个文件，其他路径一律 404
        location = /ams-notice.json {
            root C:/ams-notice;
            default_type application/json;
            charset utf-8;

            add_header Cache-Control "no-cache, no-store, must-revalidate" always;
            add_header Access-Control-Allow-Origin "*" always;
            add_header X-Content-Type-Options "nosniff" always;

            # 限制请求方法，只允许 GET/HEAD
            limit_except GET HEAD {
                deny all;
            }
        }

        location / {
            return 404;
        }
    }
}
```

**这份配置的作用**：

- 只服务 `/ams-notice.json` 一个路径
- 其他任何 URL 都返回 404（爬虫扫不到东西）
- 只允许 GET/HEAD（不能 POST 上传）
- 不缓存，改文件立即生效
- 关闭版本号显示

### 3.5 启动与自检

```powershell
cd C:\nginx\nginx-1.24.0
.\nginx.exe -t          # 测试配置，应输出 syntax is ok
.\nginx.exe             # 启动

# 本机验证
curl.exe -i http://127.0.0.1:8080/ams-notice.json
```

期望：

```
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-cache, no-store, must-revalidate
```

### 3.6 开放端口（**关键的安全步骤**）

**不要**在 Windows 防火墙里「关闭防火墙」，而是**只为 8080 开一条入站规则**，并且**限制来源**。

```powershell
New-NetFirewallRule -DisplayName "AMS Notice 8080" `
  -Direction Inbound -Protocol TCP -LocalPort 8080 `
  -Action Allow -Profile Public
```

同时确认阿里云**安全组**里有一条：

```
入方向 / TCP / 8080 / 授权对象 0.0.0.0/0
```

### 3.7 验证公网可达

```powershell
# 在服务器上查公网 IP
curl.exe https://ipinfo.io/ip
```

然后用这个 IP 访问：

```
http://<公网IP>:8080/ams-notice.json
```

应返回 JSON。

---

## 4. 安全加固清单（按优先级）

### 🔴 P0：必须做

1. **安全组最小化**
   - 只放行：`3389`（RDP，最好限制来源 IP）、`22`（如有）、`8080`
   - **关闭** 1433/3306/6379/27017 等数据库端口（如果有）
   - 关闭任何「所有端口」规则

2. **RDP 3389 限制来源**
   - 安全组里把 3389 的授权对象从 `0.0.0.0/0` 改成你常用的家/公司 IP
   - 如果做不到，至少保证 RDP 密码复杂 + 开启「账户锁定策略」

3. **公告文件权限**
   ```powershell
   # 只给管理员和 SYSTEM 写权限，其他只读
   icacls "C:\ams-notice\ams-notice.json" /inheritance:r /grant:r "Administrators:(R,W)" "SYSTEM:(R,W)" "Users:(R)"
   ```

4. **不要给 OSS/服务器开「公共写」**
   - 公告只能由你（管理员）改

### 🟡 P1：应该做

5. **关闭不必要的服务**
   - 不装 IIS、不装数据库、不装 Docker（内存不够也没必要）

6. **禁用 SMB / NetBIOS 对外**
   - 445 端口绝不要暴露公网（永恒之蓝）

7. **开启 Windows 自动更新**（安全补丁）
   ```powershell
   Set-Service -Name wuauserv -StartupType Automatic
   ```

8. **监控内存**
   - 2GB 机器加 Nginx 后要观察：
   ```powershell
   Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 6 Name, @{n='MB';e={[math]::Round($_.WorkingSet64/1MB)}}
   ```
   - 如果可用内存长期 < 100MB，考虑停掉 Nginx，改用「按需启动」

### 🟢 P2：可选

9. **日志轮转**
   - Nginx 的 `access.log` 会慢慢变大，定期清空：
   ```powershell
   Clear-Content C:\nginx\nginx-1.24.0\logs\access.log
   ```

10. **Nginx 崩溃自启**
    - 不建议用「Windows 服务」包装器（多占内存）
    - 可以写个计划任务，每 5 分钟检查进程是否存在：
    ```powershell
    if (-not (Get-Process nginx -ErrorAction SilentlyContinue)) {
        Start-Process "C:\nginx\nginx-1.24.0\nginx.exe" -WorkingDirectory "C:\nginx\nginx-1.24.0"
    }
    ```

---

## 5. 🚫 禁止事项（这些会让服务器变危险）

| 禁止 | 原因 |
|---|---|
| 关闭 Windows 防火墙 | 等于裸奔 |
| 安全组开放「所有端口 0.0.0.0/0」 | 被扫描后全暴露 |
| 把 RDP 密码设成简单密码 | 暴力破解几分钟就进 |
| 把 AccessKey / 密码写进任何文件 | 泄露即失守 |
| 在公告 JSON 里写服务器 IP、内网地址、密钥 | 会分发给所有用户 |
| 安装 IIS / 数据库 / Docker | 2GB 内存扛不住，且增加攻击面 |
| 给 `C:\ams-notice` 目录「Everyone 完全控制」 | 任何进程都能改公告 |
| 用 `http.server` 长期跑 | 无守护、无线程限制、易被打挂 |
| 在服务器上运行 AMS 客户端 | 没必要，客户端在用户机器上 |

---

## 6. 交付验收标准

完成后请回报以下内容：

1. **公告 URL**（形如 `http://x.x.x.x:8080/ams-notice.json`）
2. **本机 curl 结果**（HTTP 状态码 + Content-Type）
3. **公网 curl 结果**（在另一台机器或在线工具验证）
4. **内存占用**：`nginx` 进程的 WorkingSet64（MB）
5. **当前安全组规则**（脱敏后的端口列表）
6. **是否发现现有配置有风险**（比如 3389 对全网开放）

---

## 7. 更新公告的方法（告诉你自己，也写给用户）

```powershell
# 1. 编辑文件
notepad C:\ams-notice\ams-notice.json

# 2. 保存后立即生效（Nginx 带 no-cache）
# 不需要重启 Nginx

# 3. 验证
curl.exe http://127.0.0.1:8080/ams-notice.json
```

**客户端下次启动就会拿到新内容。**

---

## 8. 回滚方案

如果 Nginx 出问题或内存告急：

```powershell
cd C:\nginx\nginx-1.24.0
.\nginx.exe -s stop
```

然后通知用户：公告地址暂时不可用，客户端会自动回退到**本地缓存**或**内置公告**，不会白屏、不会报错。

---

## 9. 一个替代方案（如果内存实在太紧）

如果加 Nginx 后系统明显卡顿，改用**按需服务**：

用 Harness 自己的 HTTP 能力（如果支持）临时提供一个地址，或者用 Python 的一次性服务：

```powershell
# 只在需要时启动，用完关掉
cd C:\ams-notice
python -m http.server 8080
```

**缺点**：没有进程守护，进程一关就没了；性能差；不适合长期跑。

**建议顺序**：先试 Nginx（~8MB），不行再用这个。

---

## 10. 参考：客户端会怎么请求

供你排查问题时对照：

```
GET /ams-notice.json HTTP/1.1
Host: <你的服务器>:8080
User-Agent: AMS/1.0.0.0
（没有 Cookie，没有 Authorization，没有 Body）
```

超时 6 秒。失败时客户端会：

1. 读本地缓存 `%LOCALAPPDATA%\AMSPlayer\node...` 或 `dist\data\nice.json`
2. 缓存也没有 → 显示内置公告

**所以你的服务短暂不可用不会影响用户使用。**

---

## 附：完整 JSON 示例（可直接用）

```json
{
  "version": 1,
  "items": [
    {
      "id": "2025-12-03-launch",
      "title": "AMS 公告服务已上线",
      "date": "2025-12-03",
      "body": "<p>这条公告来自服务器，修改 <code>C:\\ams-notice\\ams-notice.json</code> 即可更新。</p><ul><li>客户端只读，无写接口</li><li>失败自动回退本地缓存</li></ul>"
    }
  ]
}
```
