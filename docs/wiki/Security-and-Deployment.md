# Security & Deployment

> 内置自检页 `/admin/security` 会把本节每一项的实际状态标成 `ok` / `warn` / `err`（**10 项**）。

## 已实现的安全能力

| 能力 | 状态 | 说明 |
|---|---|---|
| 管理员密码**哈希存储** | ✅ | PBKDF2-SHA256 / 120k 轮 / 16 字节盐，`pbkdf2-sha256$...` 前缀；明文仅作兼容但启动会 WARN |
| 密码独立文件 | ✅ | `adminPasswordFile` 指向只含密码/哈希的文件，配置里不再出现凭据 |
| HTTPS 监听 | ✅ | Kestrel 直听第二个端口，**强制只提供 TLS 1.2**；证书可用 `--gen-cert` 生成自签 PFX |
| **`X-Forwarded-For` 信任边界** | ✅ | 默认**完全忽略**该头；只有 `trustedProxies` 白名单里的对端发来的才采信 → 伪造该头无法绕过限流 |
| 登录失败限流 | ✅ | 429 + `Retry-After`，阈值可运行期调整（默认 5 次/60 秒） |
| 安全响应头 | ✅ | CSP / X-Frame-Options / nosniff / Referrer-Policy / Permissions-Policy；HTTPS 下加 HSTS |
| 管理员令牌 TTL 可配 | ✅ | `adminTokenMinutes`（5–1440，默认 120）；运行期改密立即吊销全部令牌 |
| 证书到期预警 | ✅ | `/admin/cert` 看剩余天数（<30 天标红、<90 天标黄）+ 启动时真实 TLS 1.2 握手自检 |
| 弱口令体检 | ✅ | `/admin/pwcheck` 在内存里比对内置候选集，**只报类型不报明文** |

---

## 操作步骤

### 1. 生成管理员密码哈希

```bat
xyl_server.exe --hash-password "你的密码"
rem 输出形如：pbkdf2-sha256$120000$xxxx$yyyy
```

把整行填进 `server.json` 的 `adminPassword`，或写进 `admin.password`（配 `adminPasswordFile`）并收紧权限：

```bat
icacls admin.password /inheritance:r /grant:r "%USERNAME%":R
```

### 2. 启用 HTTPS（直连方案）

```bat
xyl_server.exe --gen-cert cert.pfx "证书口令" localhost 127.0.0.1 192.168.1.10
```

```json
"https": { "enabled": true, "port": 7011, "certPath": "cert.pfx", "certPassword": "证书口令" }
```

启动日志应出现：

```
HTTPS 已启用: https://127.0.0.1:7011（证书 ...，协议 仅 TLS 1.2）
HTTPS 自检通过：本机可用 Tls12（Aes256/256 位）
```

> 自签证书默认不被浏览器信任（访问会提示）。公网请用正规 CA，或由反向代理终结 TLS。

### 3. 反向代理（推荐给公网）

只让 Kestrel 监听 `127.0.0.1`，由代理暴露 443。

**Caddy**

```
xyl.example.com {
    reverse_proxy 127.0.0.1:7010
}
```

**nginx**

```nginx
server {
    listen 443 ssl;
    server_name xyl.example.com;
    ssl_certificate     /etc/ssl/fullchain.pem;
    ssl_certificate_key /etc/ssl/privkey.pem;
    location / {
        proxy_pass http://127.0.0.1:7010;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header Host $host;
    }
}
```

此时 `server.json` **必须**有：

```json
"trustedProxies": ["127.0.0.1"]
```

否则限流与会话分桶看到的是代理地址——**所有用户共用一个桶**，限流等于失效。
面板的 `/admin/deploy` 会按当前配置直接生成上面的片段，并把这条警告标红。

---

## 密码存储：两端强度不同（务必知道）

| 主体 | 算法 | 原因 |
|---|---|---|
| **管理员** | PBKDF2-SHA256，120k 轮 | 可自由换算法 |
| **玩家** | `sha256(salt_hex + password)`，单轮 | 为与早期 C++ 版 `users.json` **逐位兼容** |

推论：`users.json` 一旦泄露可低成本离线爆破；叠加 `IsValidPassword` 允许 **1 位**密码，
风险更高。建议至少提高密码最小长度；若要换哈希算法，需与客户端侧同步（属跨端改动）。

`/api/v1/auth/login` 对**不存在的用户名会自动注册**——这是离线服语义，也是"弱口令体检"和
"访问控制（`/admin/access`）"这两个功能存在的原因。给别人用之前建议切到 `closed` 或 `whitelist`。

---

## 残余风险（自检页会标 warn，代码未消除）

1. **管理员令牌存在 `localStorage`**：面板若被 XSS 攻破，令牌可被读走。当前所有页面用
   `textContent` + CSP 限制了注入面，但没有改成 HttpOnly Cookie（涉及 8 个页面与 `Panel.cs` 的鉴权方式，属较大重构）。
2. **运行期改密不回写 `server.json`**：重启后回到配置文件里的值，改密后请同步改配置。
3. **限流状态只存内存**：进程重启即清空；多实例部署时各算各的。
4. **审计文件可被篡改**：`audit.jsonl` 是普通文件，能改就能删；需要合规审计请外送日志系统。
   另：审计自身每 2MB 轮转一次，只保留一份 `.1`，留存上限约 4MB。
5. **面板无 CSRF token**：管理接口走 Bearer（非 Cookie），天然不受 CSRF 影响；
   点击劫持已用 `X-Frame-Options: DENY` + CSP `frame-ancestors 'none'` 挡住。

---

## 自检清单（`/admin/security`）

```
default-admin-password   密码不是出厂值
admin-enabled            管理台已启用
bind-wildcard            未绑定 0.0.0.0
login-rate-limit         登录失败限流已启用
admin-token-ttl          令牌 TTL ≤ 240 分钟
secret-storage           凭据不以明文保存
tls                      使用 TLS
https-protocol           实测协商协议 TLS1.2（仅 HTTPS 启用时出现）
trusted-proxies          XFF 只在受信代理下采信
security-headers         已附加安全响应头
```

全绿即达到当前代码能提供的最高强度。
