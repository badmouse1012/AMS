# AMS 公告服务部署 + 安全指南

> 面向：把自己的云服务器用来给 AMS 发公告，同时把代码开源到 GitHub 的人。

---

## 零、先想清楚一件事

**AMS 客户端只需要「读」一个 JSON 文件。**

```
AMS 客户端  ──GET──▶  https://你的域名/ams-notice.json
                            ▲
                            │ 只有读权限
                    你手动更新这个文件
```

所以最安全的架构是：**服务器上只有一个静态文件，没有任何写接口。**

不要给客户端塞 "发布公告" 的 API key —— 一旦有人反编译客户端，就能往你的公告里写任意内容。

---

## 一、三种托管方式（按省心程度排序）

> **面向国内用户请直接看 [OSS-NOTICE.md](OSS-NOTICE.md)**：
> 对象存储默认域名免备案、国内速度快、月成本几毛钱。
> Cloudflare Pages / GitHub Pages 在国内会被墙或极慢，只适合海外用户。

### 方案 A：对象存储 / 静态托管（最推荐）

零运维、零攻击面、通常免费额度够用：

| 服务 | 特点 |
|---|---|
| **Cloudflare Pages** | 免费、自带 HTTPS + CDN、连 Git 仓库自动部署 |
| **阿里云 OSS / 腾讯云 COS** | 国内速度快，可绑自定义域名 |
| **GitHub Pages** | 免费，但国内访问不稳 |

做法就是上传一个 `ams-notice.json`，拿到它的公网 URL，填进 AMS 设置。

**优点**：不需要管服务器、不用担心被入侵、没有可以攻击的接口。

---

### 方案 B：自己的 VPS + Nginx（你现在的情况）

#### 1. 建目录

```bash
sudo mkdir -p /var/www/ams
sudo chown -R www-data:www-data /var/www/ams   # Debian/Ubuntu
```

#### 2. 放公告文件

```bash
sudo nano /var/www/ams/ams-notice.json
```

内容参考 `docs/notice.sample.json`。

#### 3. Nginx 配置

`/etc/nginx/sites-available/ams`：

```nginx
server {
    listen 443 ssl http2;
    server_name ams.example.com;          # 换成你的域名

    ssl_certificate     /etc/letsencrypt/live/ams.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/ams.example.com/privkey.pem;

    # 只允许读这一个 JSON，其他路径一律 404
    location = /ams-notice.json {
        root /var/www/ams;
        default_type application/json;

        # 关键：不缓存，保证每次启动拿到最新的
        add_header Cache-Control "no-cache, no-store, must-revalidate";
        add_header Access-Control-Allow-Origin "*";

        # 禁止任何脚本执行
        add_header X-Content-Type-Options "nosniff";
    }

    location / {
        return 404;
    }
}
```

```bash
sudo ln -s /etc/nginx/sites-available/ams /etc/nginx/sites-enabled/
sudo nginx -t && sudo systemctl reload nginx
```

#### 4. 申请证书（免费）

```bash
sudo apt install certbot python3-certbot-nginx
sudo certbot --nginx -d ams.example.com
```

#### 5. 验证

```bash
curl -I https://ams.example.com/ams-notice.json
# 期望：200 + content-type: application/json
```

#### 6. 填进 AMS

设置 → 公告地址 → 粘贴 `https://ams.example.com/ams-notice.json` → 保存。

之后**改文件即生效**，不用重新发版。

---

### 方案 C：带后台在线编辑（不推荐，除非你清楚风险）

需要一个带鉴权的写接口。攻击面立刻变大：

- 要防爆破、防 CSRF、防注入
- token 会存在服务器上，也可能被日志打出来
- 一旦泄露，别人可以往你所有用户的弹窗里塞内容

**如果你确实需要**，最低要求：

- 写接口只监听 `127.0.0.1`，通过 SSH 隧道或 VPN 访问
- 用 HTTP Basic + 强密码 + fail2ban
- 公告内容写入前做 HTML 白名单过滤

---

## 二、把 AMS 开源到 GitHub 的安全清单

### 1. 绝不能进版本库的东西

已经在 `.gitignore` 里排除了：

```
dist/     ← 含你的 Cookie 会话、WebView2 配置、解密缓存
*.log     ← 运行日志（可能含账号、路径）
bin/ obj/ ← 编译产物
preview/  ← 开发截图
```

**再加这几条**（如果你以后引入配置）：

```gitignore
# 本地配置（含服务器地址、token）
.env
.env.*
config.local.json
*.pem
*.key
*.pfx

# 数据库
*.db
*.sqlite
```

### 2. 不要硬编码服务器信息

AMS 已经把公告地址做成**设置项**（`settings.noticeUrl`），这是对的：

- 代码里不要写死你的域名 / IP
- 不要把服务器 IP 写进注释、README
- 用户的 `settings.json` 存在 `dist\data\`，已被 gitignore

### 3. 提交前自查

```powershell
# 搜一下有没有残留的密钥/域名/IP
git grep -n -E "(password|secret|token|api[_-]?key|BEGIN .*PRIVATE KEY)" --cached
git grep -n -E "[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}"
```

### 4. 开启 GitHub 的自动扫描

仓库 Settings → **Code security and analysis**：

- **Secret scanning**：推送含密钥的内容会被拦
- **Dependabot alerts**：依赖漏洞提醒
- **Push protection**：直接阻止提交密钥

### 5. 万一已经泄露了

1. **立刻轮换**：改密码、换 token、重新签证书
2. 从 git 历史里删（`git filter-repo`），光删文件不够——历史记录里还在
3. 检查服务器日志有没有异常访问

---

## 三、服务器本身的安全（最低限度）

| 项目 | 做法 |
|---|---|
| **SSH** | 禁用密码登录，只用密钥；改默认 22 端口 |
| **防火墙** | 只开 22 / 80 / 443，其余全关 |
| **系统更新** | `unattended-upgrades` 自动打安全补丁 |
| **Nginx** | 只服务静态文件，`location /` 直接 404 |
| **文件权限** | `www-data` 只读，别给根目录写权限 |
| **日志** | 定期看 `/var/log/nginx/access.log` 有没有异常路径扫描 |
| **fail2ban** | 装一个，自动封暴力破解 |

```bash
# 最简防火墙
sudo ufw default deny incoming
sudo ufw allow 22/tcp
sudo ufw allow 80,443/tcp
sudo ufw enable
```

---

## 四、AMS 客户端侧的注意点

### 1. 公告内容会被当 HTML 渲染

`body` 字段是 `innerHTML` 插入的。如果公告源被篡改，可以在客户端执行脚本。

**缓解**：
- 公告源只部署在你控制的服务器/对象存储
- 如果以后接入第三方内容，在客户端做 HTML 白名单过滤

### 2. 客户端永远只读

AMS 对服务器只有 `GET`。没有登录、没有上传、没有写接口。

即使有人反编译 `AMS.exe`，他能拿到的只有一个公开的 JSON 地址 —— 没有任何权限。

### 3. 请求超时和兜底

`FetchNoticeAsync` 是 6 秒超时，失败回退本地缓存，缓存也没有就用内置公告。**你的服务器挂了，用户这边不会白屏。**

---

## 五、最省事的组合（我的建议）

如果你只是偶尔发个更新公告：

1. **Cloudflare Pages** 托管 `ams-notice.json`（免费 + 全球 CDN + 自动 HTTPS）
2. 改内容 = 改文件 + push 到仓库，30 秒后生效
3. **VPS 什么都不用装**，留着干别的

如果坚持用自己的服务器：

1. Nginx 静态托管 + Let's Encrypt
2. 不开任何写接口
3. 防火墙只放 443
4. 一个月 `apt upgrade` 一次

---

## 附：公告 JSON 模板

见 `docs/notice.sample.json`。
