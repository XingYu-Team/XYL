# 安全配置与部署（XYL Server）

> 面向部署者。内置自检页 `/admin/security` 会把本文每一项的实际状态标成 `ok` / `warn` / `err`。

## 1. 已实现的安全能力

| 能力 | 状态 | 说明 |
|---|---|---|
| 管理员密码**哈希存储** | ✅ | PBKDF2-SHA256 / 120k 轮 / 16 字节盐，`pbkdf2-sha256$...` 前缀；明文仅作历史兼容但启动会 WARN |
| 密码独立文件 | ✅ | `adminPasswordFile` 指向只含密码（或哈希串）的文件，配置里不再出现凭据 |
| **HTTPS 监听** | ✅ | Kestrel 直接监听第二个端口；证书用内置 `--gen-cert` 生成自签 PFX，或换正规 CA 证书 |
| **X-Forwarded-For 信任边界** | ✅ | 默认**完全忽略**该头；只有 `trustedProxies` 白名单里的对端发来的才采信 → 伪造该头无法绕过限流 |
| 登录失败限流 | ✅ | 与会话 IP 同一来源；429 + `Retry-After`，阈值可运行期调整 |
| 安全响应头 | ✅ | CSP / X-Frame-Options / X-Content-Type-Options / Referrer-Policy / Permissions-Policy；HTTPS 下加 HSTS |
| 管理员令牌 TTL 可配 | ✅ | `adminTokenMinutes`（5–1440，默认 120）；运行期改密立即吊销全部令牌 |

## 2. 配置项（`server.json`，放在 exe 同级目录）

```json
{
  "bind": "127.0.0.1",
  "port": 7010,

  "adminPasswordFile": "admin.password",

  "https": { "enabled": false, "port": 7011, "certPath": "cert.pfx", "certPassword": "" },

  "trustedProxies": [],
  "adminTokenMinutes": 120,
  "securityHeaders": true
}
```

- `adminPassword` 与 `adminPasswordFile` 二选一；**推荐后者**（或前者填哈希串）。
- `trustedProxies` 留空 = 谁都不信（安全默认）。前置反向代理时填代理的地址，例如 `["127.0.0.1"]`。
- 仓库里的 `src/server-cs/server.example.json` 是同一份模板。

## 3. 操作步骤

### 3.1 生成管理员密码哈希

```bat
xyl_server.exe --hash-password "你的密码"
:: 输出形如 pbkdf2-sha256$120000$xxxx$yyyy
```

把输出整行填进 `server.json` 的 `adminPassword`，或写进 `admin.password`（配 `adminPasswordFile`）并收紧文件权限：

```bat
icacls admin.password /inheritance:r /grant:r "%USERNAME%":R
```

### 3.2 启用 HTTPS

```bat
:: 1) 生成自签证书（SAN 写实际访问用的主机名/IP）
xyl_server.exe --gen-cert cert.pfx "证书密码" localhost 127.0.0.1 192.168.1.10

:: 2) server.json 里打开
::    "https": { "enabled": true, "port": 7011, "certPath": "cert.pfx", "certPassword": "证书密码" }
```

启动后日志会打印 `HTTPS 已启用: https://127.0.0.1:7011`。

> **注意**：自签证书默认不被浏览器信任（访问会提示）。公网部署请用正规 CA 证书，或直接由反向代理终结 TLS。

### 3.3 反向代理部署（推荐给公网）

只让 Kestrel 监听 `127.0.0.1`，由代理暴露 443：

**Caddy**（自动申请证书，最省事）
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

此时 `server.json` 里必须有：

```json
"trustedProxies": ["127.0.0.1"]
```

否则限流与会话分桶看到的是代理地址（全部用户共用一个桶，等于失效）。

## 4. 残余风险（自检页会标 warn，但代码没有消除）

1. **管理员令牌存在 `localStorage`**：若面板被 XSS 攻破，令牌可被读走。当前所有页面用 `textContent` + CSP 限制了注入面，但没有改成 HttpOnly Cookie（涉及 8 个页面与 `Panel.cs` 的鉴权方式，属较大重构）。
2. **运行期改密不回写 `server.json`**：重启后回到配置文件里的值。改密后请同步修改配置文件。
3. **限流状态只存内存**：进程重启即清空；多实例部署时各算各的。
4. **Win7 的 SChannel 密码套件很老**：Windows 客户端可正常握手，但现代 OpenSSL（如 Node.js 默认配置）可能因套件不匹配握手失败 —— 这是**环境限制**，不是服务端配置错误；测 HTTPS 请用 Windows 客户端或浏览器。
5. **无审计防篡改**：`audit.jsonl` 是普通文件，能改就能删；需要合规审计请外送日志系统。
6. **`GET /` 与面板无 CSRF token**：管理接口用 Bearer 令牌（非 Cookie），天然不受 CSRF 影响；但用户在浏览器里手动打开恶意链接仍可能误操作（已用 `X-Frame-Options: DENY` + CSP `frame-ancestors 'none'` 挡住点击劫持）。

## 5. 自检清单（`/admin/security`）

启动后管理员登录 → `/admin/security`，9 项检查，全绿即达到当前代码能提供的最高强度：

```
default-admin-password   密码不是出厂值（哈希存储时判 ok）
admin-enabled            管理台已启用
bind-wildcard            未绑定 0.0.0.0
login-rate-limit         登录失败限流已启用
admin-token-ttl          令牌 TTL ≤ 240 分钟
secret-storage           凭据不以明文保存
tls                      使用 TLS
trusted-proxies          XFF 只在受信代理下采信
security-headers         已附加安全响应头
```
