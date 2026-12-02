# Cloudflare Pages 发公告：一步步操作

> 目标：把 `ams-notice.json` 挂到公网，拿到一个 HTTPS 地址，填进 AMS 设置。

---

## 一、5 分钟搞定（直接上传，不用 Git）

### 1. 注册 / 登录

https://dash.cloudflare.com/sign-up

邮箱 + 密码即可，不需要信用卡，不需要域名。

### 2. 建项目

左侧菜单 → **Workers & Pages** → **Create** → 选 **Pages** 标签页 → **Upload assets**

> 界面可能会变，认准「上传静态资源 / Direct Upload」这个入口，不要选「Connect to Git」。

### 3. 起个名字

```
Project name: ams-notice
```

创建后会得到一个默认地址：

```
https://ams-notice.pages.dev
```

### 4. 准备上传文件夹

新建一个空文件夹，比如 `D:\ams-notice\`，里面放一个文件：

`D:\ams-notice\ams-notice.json`

内容用 `docs/notice.sample.json` 那份。

> **注意**：上传的是**文件夹**，不是单个文件。Pages 会把文件夹里的内容当作网站根目录。

### 5. 上传

把整个 `ams-notice` 文件夹拖进上传区域 → **Deploy site**

几秒后完成，地址就是：

```
https://ams-notice.pages.dev/ams-notice.json
```

### 6. 验证

浏览器直接打开上面这个 URL，应该看到 JSON 内容。

或者命令行：

```bash
curl -I https://ams-notice.pages.dev/ams-notice.json
# HTTP/2 200
# content-type: application/json
```

### 7. 填进 AMS

设置 → 公告地址 → 粘贴 → 保存。

重启 AMS，公告就来自你的服务器了。

---

## 二、以后怎么改公告

不用重新建项目：

1. 进 **Workers & Pages** → `ams-notice`
2. 右上角 **Create new deployment**
3. 重新拖入文件夹（内容已改）
4. Deploy

**30 秒内全世界的客户端下次启动就会拿到新内容**（因为 AMS 端请求带了 `no-cache`）。

> 想更省事：用 Git 连接模式。把 JSON 放进一个 GitHub 仓库，Pages 每次 push 自动部署。适合经常改的情况。

---

## 三、⚠️ 国内访问的现实问题

`*.pages.dev` 在国内**经常被墙或很慢**。你的用户如果都在国内，可能出现：

- 启动时 6 秒超时 → 回退到本地缓存（AMS 不会白屏，但公告更新不到）
- 偶尔能通、偶尔不通

### 三个选择

| 选择 | 优点 | 缺点 |
|---|---|---|
| **绑定自定义域名** | 走 Cloudflare CDN，比 pages.dev 稳 | 需要域名 + Cloudflare 托管 DNS；国内仍可能慢 |
| **换阿里云 OSS / 腾讯云 COS** | 国内速度快、便宜（几块钱/月） | 需要实名、绑定域名要备案 |
| **就用 pages.dev** | 零成本 | 国内用户体验一般 |

### 如果用阿里云 OSS

1. 建一个 Bucket，读写权限设为**公共读**
2. 上传 `ams-notice.json`
3. 拿到地址：`https://<bucket>.<region>.aliyuncs.com/ams-notice.json`
4. 设置 Cache-Control 为 `no-cache`
5. 填进 AMS

**比 Pages 简单，而且国内快得多。**

---

## 四、绑定自定义域名（可选）

前提：域名已托管在 Cloudflare（Nameserver 改过去）。

1. 项目 → **Custom domains** → **Set up a custom domain**
2. 输入 `ams.你的域名.com`
3. 按提示加一条 CNAME 记录
4. 等 1~2 分钟生效

之后地址变成：

```
https://ams.你的域名.com/ams-notice.json
```

Cloudflare 会自动签 HTTPS 证书，不用自己配。

---

## 五、免费额度够不够

| 项目 | 免费额度 | 够用吗 |
|---|---|---|
| 请求数 | 无限 | ✅ 完全够 |
| 带宽 | 无限 | ✅ |
| 构建次数 | 500 次/月 | ✅ 手动上传更省 |
| 单文件大小 | 25 MB | ✅ JSON 就几 KB |

**结论：永久免费，不会突然收费。**

---

## 六、常见问题

**Q: 上传后 404？**
A: 检查上传的是**文件夹**、文件名是否叫 `ams-notice.json`、大小写是否一致。URL 区分大小写。

**Q: 改了文件但 AMS 还是旧的？**
A: ① 确认重新部署了；② AMS 有本地缓存兜底，但请求时会带 `no-cache`，正常情况下能拿到新的；③ 可以在设置里重新保存一次公告地址触发拉取。

**Q: 能不能放多个公告？**
A: 可以，`items` 数组里放多条，AMS 目前显示第一条。想按顺序轮播的话需要改客户端逻辑。

**Q: 会不会泄露我的信息？**
A: Pages 上只有你放的文件。**不要**在 JSON 里写服务器 IP、密钥、内网地址。
