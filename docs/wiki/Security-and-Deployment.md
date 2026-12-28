# Security & Deployment

> 适用于 **v2 服务端**（`XingYu-Launcher-Server/`，v0.2.0；自研 Web 层 `XingYu.Web.Server`，**不用 ASP.NET Core/Kestrel**）。
> 内置自检页 `/admin/security` 会把本节每一项的实际状态标成 `ok` / `warn` / `err`（**10 项**）。
> 旧 C# 服务端（`src/server-cs/`）已 deprecated；其安全说明见 [HANDOFF](../HANDOFF.md) 与 `docs/SECURITY.md`（历史），本文以 v2 实现为准。

## 已实现的安全能力（v2）

| 能力 | 状态 | 说明 |
|---|---|---|
| **无出厂口令 + 首启随机口令** | ✅ | v2 不再含 `adminpw-test`；`server.json` 无管理员凭据时首启生成随机口令 → 写 `admin.password`（收紧权限）并**只在控制台一次性打印**（日志文件不含口令）。旧出厂值出现时启动 WARN |
| 管理员密码**哈希存储** | ✅ | PBKDF2-SHA256 / 120k 轮 / 16 字节盐，`pbkdf2-sha256$...` 前缀；明文仅作兼容但启动会 WARN |
| 密码独立文件 | ✅ | `adminPasswordFile` 指向只含密码/哈希的文件，配置里不再出现凭据 |
| HTTPS 监听 | ✅ | 自研 Web 层 `SslStream` 直听第二个端口，**强制只提供 TLS 1.2**；`--gen-cert` 生成自签 PFX；启动后做真实握手自检：**预热 300ms → 单次超时 10s → 失败隔 500ms 最多重试 1 次（共 2 次尝试）**，只有 TLS 1.2 握手成功才通过（fail-closed，不静默降级；结果写入 `/admin/security` 的 `tls`/`https-protocol`）。R3b 冷启动已验证第 1/2 次尝试即通过，E-05 关闭 |
| **`X-Forwarded-For` 信任边界** | ✅ | 默认**完全忽略**该头；只有 `trustedProxies` 白名单里的对端发来的才采信 → 伪造该头无法绕过限流 |
| 登录失败限流 | ✅ | 4 条受保护 POST 路径（`/api/v1/auth/login`、`/api/v1/admin/login`、`/api/yggdrasil/authserver/authenticate`、`/api/v1/user/password`，按 IP 共用桶）；失败判定 = 响应状态 >=400 且 !=429，成功清桶；达到阈值 → 429 + `Retry-After`（默认 5 次/60 秒，运行期可调：`MaxFailures` 1–100 / `WindowSeconds` 10–3600）。**桶状态与阈值都落盘 `ratelimit.json`**（PascalCase additive；重启先恢复阈值再裁桶/续桶；阈值缺省或越界回退 5/60、JSON 损坏回退默认并清桶，均记 WARN；G5b） |
| 安全响应头 | ✅ | CSP / X-Frame-Options / nosniff / Referrer-Policy / Permissions-Policy；HTTPS 下加 HSTS（`securityHeaders` 开关） |
| 管理员令牌 TTL 可配 | ✅ | `adminTokenMinutes`（5–1440，默认 120）；运行期改密立即吊销全部管理员令牌 |
| 证书到期预警 | ✅ | `/admin/cert` 看剩余天数（<30 天标红、<90 天标黄）+ 启动时真实 TLS 1.2 握手自检 |
| 弱口令体检 | ✅ | `/admin/pwcheck` 在内存里比对内置候选集，**只报类型不报明文** |
| 审计 sha 链 | ✅ | `audit.jsonl` 每行追加 sha 链（G5c，additive）；2MB 轮转 ×1；由 feat.observe 经 `IStore` 写；容忍旧无链行与回滚窗口的 trailing legacy 行（不重置 prev） |
| 日志留存 | ✅ | `server.json` 的 `logRetentionDays`（默认 30；`0`=永久；负数/非法→30+WARN）；部署根顶层 `server-*.log` 在启动与跨天 rollover 时清理，不删当天/非匹配文件（文件名日期与 mtime 均早于截止才删，保守）；日志目录仍在部署根（迁 `logs/` 为 backlog） |

---

## 操作步骤

### 1. 管理员凭据（推荐首启随机或哈希）

- 首次启动未配置 `adminPassword` / `adminPasswordFile`：自动生成随机口令写 `admin.password` 并在控制台显示一次（**不会写进 `server-*.log` 或环形日志**）。登录后在 `/admin` 修改口令（**仅本进程生效**，见残余风险 2）并同步改配置。
- 自行生成哈希：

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
"https": { "enabled": true, "port": 7011, "certPath": "cert.pfx", "certPassword": "证书口令", "allowLegacyTls": false }
```

启动后检查：

1. 启动日志出现 `xyl_server 就绪，监听 127.0.0.1:7010 与 https:7011`（HTTPS 激活）且无「HTTPS 自检未通过」ERROR；
2. `/admin/security` 的 `tls` 与 `https-protocol` 均为 `ok`；
3. 客户端侧 TLS 由 **WinINet** 校验证书（Win7 的 `winhttp.dll` 不支持 TLS 1.2），自签证书需先让系统信任，或改用受信任证书。

> 自签证书默认不被浏览器/系统信任。公网请用正规 CA，或由反向代理终结 TLS。
> `allowLegacyTls` 必须保持 `false`（只提供 TLS 1.2，fail-closed）；原因见 [Troubleshooting](Troubleshooting)。

### 3. 反向代理（推荐给公网）

只让服务监听 `127.0.0.1`，由代理暴露 443。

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

否则限流与日志看到的是代理地址——**所有用户共用一个桶**，限流等于失效。
面板的 `/admin/deploy` 会按当前配置直接生成上面的片段，并把这条警告标红。

---

## 回滚到旧版（v0.1.1，R2 实测注意）

v2 是 **x64 self-contained** 目录发布（部署目录多出约 187 个 x64 运行时文件：`hostfxr.dll` / `coreclr.dll` / `System.*.dll` / `createdump.exe` 等）；旧 v0.1.1 是 **x86 apphost**（框架依赖，需 `DOTNET_ROOT`）。因此**不能只换回旧 exe/dll**：

```text
1. 停 v2 服务
2. 移除 v2 自包含新增的 x64 运行时文件（保留旧部署原有文件、XingYu.* 框架 dll、plugins/、wwwroot/、状态与数据文件）
3. 换回旧 xyl_server.exe（0.1.1）+ 旧 dll/deps/runtimeconfig
4. 设 DOTNET_ROOT=D:\Backup\dotnet（或官方 .NET 10 运行时）后启动旧二进制
5. 验证 /api/v1/health（0.1.0）+ 管理员登录 200
```

- 若不先移除 v2 运行时文件：旧 x86 exe 加载同目录 x64 `hostfxr.dll` 失败（`HRESULT: 0x800700C1 ... process architecture: x86`）。R2 A5 演练：原样回滚失败，移除后成功。
- **数据无需删除**：旧版忽略 v2 新字段/新文件（`ratelimit.json`、`plugins/`、`plugins-state.json`、`XingYu.*`）；v2 创建的新用户与审计行在旧版可见/可读。
- **回滚期间旧版追加的无链审计行**：再切回 v2 时按 trailing legacy 容忍（只计 `chainLegacy`、不重置 prev，`chainOk` 仍 true）；真正链篡改/断链仍报 `broken`。
- 若 v2 改为单文件或框架依赖发布，则不需要"移除 x64 运行时"步骤（当前**发布**形态仍为目录 self-contained）。**开发/多开**另有 FDD（`build-server.cmd fdd` → `build\out-fdd`，同样用 `D:\Backup\dotnet` 构建、关键 `-r win-x64`，运行需 x64 .NET 10 runtime；**不替代发布**；FDD 目录混入 app-local 运行时/自包含经 dotnet host/非 x64 进程会被守卫拒绝，stderr + 退出码 2，见 06 §2）——回滚说明针对交付的自包含发布目录，不涉及 FDD 开发产物。

---

## 密码存储：两端强度不同（务必知道）

| 主体 | 算法 | 原因 |
|---|---|---|
| **管理员** | PBKDF2-SHA256，120k 轮（哈希或首启随机口令） | 可自由换算法 |
| **玩家** | `sha256(salt_hex + password)`，单轮 | 为与早期 C++ 版 `users.json` **逐位兼容** |

推论：`users.json` 一旦泄露可低成本离线爆破；叠加允许 **1 位**密码，风险更高。建议至少提高密码最小长度；若要换哈希算法，需与客户端侧同步（属跨端改动）。

`/api/v1/auth/login` 对**不存在的用户名会自动注册**——这是离线服语义，也是"弱口令体检"和
"访问控制（`/admin/access`）"这两个功能存在的原因。给别人用之前建议切到 `closed` 或 `whitelist`。

---

## 残余风险（自检页会标 warn，代码未消除）

1. **管理员令牌存在 `localStorage`**：面板若被 XSS 攻破，令牌可被读走。页面用 `textContent` + CSP 限制注入面，但没有改成 HttpOnly Cookie（涉及面板鉴权方式，属较大重构；v2 升级项 U2）。
2. **运行期改密不回写 `server.json`/`admin.password`**：仅本进程生效，重启后恢复配置文件里的值；改密后请同步改配置（成功响应 append-only 带 `persistent:false` 与提示 `message`）。
3. **限流状态（桶 + 阈值）落盘但仍是单实例语义**：`ratelimit.json` 让重启后续桶并恢复 `MaxFailures`/`WindowSeconds`，但不做多实例共享；多实例部署各算各的。
4. **审计文件本地可篡改**：`audit.jsonl` 是普通文件，sha 链可验但文件能改就能删；需要合规审计请外送日志系统。2MB 轮转 ×1，留存上限约 4MB。
5. **面板无 CSRF token**：管理接口走 Bearer（非 Cookie），天然不受 CSRF 影响；点击劫持已用 `X-Frame-Options: DENY` + CSP `frame-ancestors 'none'` 挡住。
6. **插件信任边界**：v1 的 `plugins\` 只放本项目自研的 9 个插件包（第一方），不开放第三方插件市场/签名沙箱（N3）；不要往 `plugins\` 放来历不明的包。

---

## 错误文案语言协商（N1 Phase 0，简述）

- API 错误文案默认 `zh-CN`；请求头 `X-XYL-Lang` 优先（当前支持 `zh-CN` / `en`，接受前缀归一），否则按 `Accept-Language` 的 q 值取首个受支持语言，否则 `zh-CN`；不受支持的 `X-XYL-Lang` 回落 `Accept-Language`。
- **只本地化 `error.message`**（以及 429 的 Yggdrasil `errorMessage`）：`error.code`、HTTP 状态码、信封结构均不变；Yggdrasil 协议 `error` 字段保持英文。CORS `Access-Control-Allow-Headers` 仍冻结为 `Content-Type, Authorization`（**不**加 `X-XYL-Lang`）。
- 覆盖：Web 管线 404/500/429、宿主内建（含插件操作与 401）、Platform 账号/皮肤路由、Feat.Admin 部分 401，以及 **6 个插件的管理员 401**（R3b：Security/Observe/Data/Tools/Content → en `Admin token is missing, malformed, or expired`；Ops → en `Admin token required`；zh 文案不变，状态码/信封不变）。**未逐条审计**：插件内其它非管理员 401/403/503 等文案仍可能为中文（N1 后续扩面，以实现为准）。界面 i18n（用户显式切换语言）与 API 错误文案语言相互独立（[API](API)、设计 03 §1.1）。

---

## 自检清单（`/admin/security`）

```
default-admin-password   管理员密码不是出厂默认值
admin-enabled            管理台已启用
bind-wildcard            监听地址不是通配地址
login-rate-limit         登录失败限流已启用
admin-token-ttl          管理员令牌有效期不过长（≤240 分钟）
secret-storage           凭据不以明文保存
tls                      使用 TLS 加密传输
https-protocol           HTTPS 协议版本符合现代要求（仅 HTTPS 启用时出现）
trusted-proxies          X-Forwarded-For 只在受信代理下采信
security-headers         已附加安全响应头
```

全绿即达到当前代码能提供的最高强度。
