# 国内公告托管：阿里云 OSS / 腾讯云 COS

> 场景：用户主要在国内，需要公告接口快、稳、便宜。
> 结论：用**对象存储**，不要用 GitHub Pages / Cloudflare Pages（国内慢或不通）。

---

## 一、为什么选对象存储

| 方案 | 国内速度 | 备案 | 成本 | 适合 |
|---|---|---|---|---|
| **阿里云 OSS（默认域名）** | 快 | **不需要** | 几乎为零 | ✅ 首选 |
| 腾讯云 COS（默认域名） | 快 | **不需要** | 几乎为零 | ✅ 备选 |
| OSS + 自定义域名 | 快 | **需要** | +域名 | 有品牌需求时 |
| Cloudflare Pages | 慢/被墙 | 不需要 | 免费 | ❌ 国内不推荐 |
| GitHub Pages | 慢/被墙 | 不需要 | 免费 | ❌ |

关键点：**对象存储的默认域名不需要备案**，只有绑定自己的域名才需要。

---

## 二、阿里云 OSS 操作步骤

### 1. 开通

- 注册阿里云账号（https://www.aliyun.com）
- **完成实名认证**（个人身份证，几分钟）
- 控制台搜索「对象存储 OSS」→ 开通（免费）

### 2. 创建 Bucket

| 配置项 | 填什么 |
|---|---|
| Bucket 名称 | `ams-notice`（全局唯一，可以加后缀） |
| 地域 | 离你/用户近的，如 `华东1（杭州）` |
| 存储类型 | 标准存储 |
| **读写权限** | **公共读** ← 关键，否则 AMS 拿到 403 |
| 版本控制 | 不开 |

创建后会得到访问域名，形如：

```
https://ams-notice.oss-cn-hangzhou.aliyuncs.com
```

### 3. 上传公告文件

进入 Bucket → 文件管理 → 上传文件 → 选 `ams-notice.json`

上传后设置两个属性（点文件 → 更多 → 设置 HTTP 头）：

| Header | 值 | 作用 |
|---|---|---|
| `Content-Type` | `application/json` | 让客户端按 JSON 解析 |
| `Cache-Control` | `no-cache` | 每次启动都拿最新的 |

### 4. 拿到地址

```
https://ams-notice.oss-cn-hangzhou.aliyuncs.com/ams-notice.json
```

### 5. 验证

```powershell
curl.exe -I "https://ams-notice.oss-cn-hangzhou.aliyuncs.com/ams-notice.json"
```

期望：

```
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-cache
```

### 6. 填进 AMS

设置 → 公告地址 → 粘贴 → 保存 → 重启。

---

## 三、⚠️ 一个必须知道的坑

阿里云的**默认域名**在浏览器里访问 JSON 时，会**强制下载**文件（响应头带 `Content-Disposition: attachment`）。

**但是：AMS 用的是 C# 的 HttpClient，不看这个头，照常读到内容。所以对功能没有影响。**

只是**你自己在浏览器里点开链接时会变成下载文件**，别以为配错了。要验证内容用 `curl` 或直接在 AMS 里看公告。

> 如果你介意这个行为（比如想给别人直接看链接），就得绑定自定义域名，但那需要备案。

---

## 四、以后怎么改公告

1. OSS 控制台 → Bucket → 文件管理
2. 找到 `ams-notice.json` → 上传新版本（覆盖）
3. 完成，**下次启动即生效**（因为带 `no-cache`）

不需要动客户端，不需要发版。

---

## 五、成本

| 项目 | 单价 | 你的用量 | 月成本 |
|---|---|---|---|
| 存储 | 0.12 元/GB/月 | 几 KB | ≈ 0 |
| 外网流量 | 0.50 元/GB | 每次几 KB × 用户数 | 几毛钱 |
| 请求次数 | 0.01 元/万次 | 低频 | ≈ 0 |

**实际一个月几毛钱，甚至因为免费额度完全为 0。**

---

## 六、腾讯云 COS（备选）

步骤几乎一样：

1. 开通 COS → 创建 Bucket（**权限：公有读私有写**）
2. 上传 `ams-notice.json`
3. 设置 `Content-Type: application/json`、`Cache-Control: no-cache`
4. 地址形如：

```
https://ams-notice-1250000000.cos.ap-guangzhou.myqcloud.com/ams-notice.json
```

---

## 七、安全提醒

1. **Bucket 只放公告文件**，不要放别的东西，避免误公开
2. 权限只给「公共读」，**绝对不要给「公共读写」**——否则任何人都能改你的公告
3. 别把 AccessKey 写进任何客户端代码
4. 公告 JSON 里**不要写服务器 IP、内网地址、密钥**

---

## 八、如果以后想绑定自己的域名

需要：

1. 域名（几十块/年）
2. **ICP 备案**（国内服务器，通常 7~20 天）
3. 在 OSS 里绑定域名 + 配置 CNAME

**好处**：链接好看、浏览器不会强制下载、可以上 CDN。

**但不是必须的** —— 默认域名对 AMS 完全够用。
