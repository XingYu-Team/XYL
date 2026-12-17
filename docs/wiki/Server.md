# Server（服务端）

C# / ASP.NET Core net10.0，单进程 Kestrel。源码在 `src/server-cs/`。

> `src/server/` 是早期 C++ 实现，保留作对照与回退，**不是**当前部署目标。

## 结构

| 文件 | 职责 |
|---|---|
| `Program.cs` | 进程入口、Kestrel 装配、CORS/访问日志/指标中间件、`/api/v1/*` 核心路由、`server.json` 解析 |
| `Features.cs` | 面板功能注册表：反射装配 + `Pre`/`OnRequest`/`LogTee` 三个钩子 |
| `Panel.cs` | 三个基础页面（`/auth/login`、`/user`、`/admin`）+ 共用 CSS |
| `Shell.cs` | 页面外壳与格式化工具 |
| `Metrics.cs` | 请求指标（分状态码计数、60 秒序列、最近样本、TOP 路径） |
| `Accounts.cs` | 账号库与令牌表、离线 UUID、密码摘要 |
| `Admin.cs` | 管理员令牌（TTL 可配） |
| `Meta.cs` | Mojang 版本元数据代理 + 缓存 |
| `Yggdrasil.cs` | Yggdrasil 协议端点（`/api/yggdrasil/*`） |
| `SkinStore.cs` | 皮肤库 + 生成 Yggdrasil `textures` 属性 |
| `ServerSecurity.cs` | 密码哈希（PBKDF2）、受信代理、自签证书生成、HTTPS 自检 |
| `Feature*.cs` | 37 个面板功能，每个一个文件、互不依赖 |

## `server.json` 全部配置项

放在 exe 同级目录。缺失或非法一律回落默认值。

```json
{
  "bind": "127.0.0.1",
  "port": 7010,

  "adminPassword": "pbkdf2-sha256$120000$...",
  "adminPasswordFile": "admin.password",

  "https": {
    "enabled": false,
    "port": 7011,
    "certPath": "cert.pfx",
    "certPassword": "",
    "allowLegacyTls": false
  },

  "trustedProxies": [],
  "adminTokenMinutes": 120,
  "securityHeaders": true
}
```

| 字段 | 默认 | 说明 |
|---|---|---|
| `bind` | `127.0.0.1` | 监听地址。改 `0.0.0.0` 会暴露到网络，见 [Security](Security-and-Deployment) |
| `port` | `7010` | HTTP 端口 |
| `adminPassword` | 空 = 管理台关闭 | 可填**明文**（启动会 WARN）或 `pbkdf2-sha256$...` 哈希（推荐，用 `--hash-password` 生成） |
| `adminPasswordFile` | — | 指向只含密码/哈希的文件。与 `adminPassword` 二选一，**推荐这个** |
| `https.enabled` | `false` | 是否额外监听 HTTPS |
| `https.port` | `7011` | HTTPS 端口 |
| `https.certPath` | — | PFX 路径（相对 exe 目录）。用 `--gen-cert` 生成自签证书 |
| `https.certPassword` | 空 | PFX 口令 |
| `https.allowLegacyTls` | `false` | `false` = **只提供 TLS 1.2**。Win7 上必须保持 false，见 [Troubleshooting](Troubleshooting) |
| `trustedProxies` | `[]` | 受信反向代理。**空 = 完全忽略 `X-Forwarded-For`**（安全默认）。前置代理时必须填，否则限流/会话分桶看到的是代理地址，所有用户共用一个桶 |
| `adminTokenMinutes` | `120` | 管理员令牌有效期（5–1440） |
| `securityHeaders` | `true` | 是否发送 CSP / X-Frame-Options / nosniff / Referrer-Policy；HTTPS 下另加 HSTS |

## 离线安全工具（不启动服务）

```bat
xyl_server.exe --hash-password "你的密码"
xyl_server.exe --gen-cert cert.pfx "pfx口令" localhost 127.0.0.1 192.168.1.10
xyl_server.exe --help
```

## 运行时数据文件

都落在 exe 同级目录，全部不入库：

| 文件/目录 | 内容 | 敏感 |
|---|---|---|
| `users.json` | 账号库（`salt` + `hash` + `createdAt`） | 是（哈希可离线爆破） |
| `server.json` | 配置 | 是（可能含明文密码） |
| `admin.password` | 管理员密码/哈希（若使用 `adminPasswordFile`） | 是 |
| `cert.pfx` | TLS 证书（含私钥） | 是 |
| `skins.json` + `skins/` | 皮肤元数据与 PNG | 否 |
| `notices.json` / `bans.json` / `messages.json` / `access.json` | 各功能状态 | 部分（私信内容） |
| `maintenance.json` / `tasks.json` / `schedule.json` / `skinupload.json` | 各功能状态 | 否 |
| `backups/` | 账号库快照（`users-*.json` 手动 + `auto-users-*.json` 定时） | 是 |
| `trash/` | 删号前自动快照（`users-*.json`） | 是 |
| `cache/` | Mojang 版本元数据缓存 | 否 |
| `audit.jsonl`(+`.1`) | 审计落盘 | 否 |
| `report.json` | 小时级报表持久化 | 否 |

## 端点总览

| 前缀 | 说明 |
|---|---|
| `/api/v1/health` · `/api/v1/status` | 健康检查 / 公开状态 |
| `/api/v1/auth/*` | 账号登录、当前身份、登出 |
| `/api/v1/meta/versions` · `/api/v1/meta/version/{id}` | 版本元数据（服务端代理 Mojang，URL 已重写指向本服务） |
| `/api/v1/admin/*` | 管理接口（需管理员 Bearer） |
| `/api/v1/user/*` | 玩家自助（需用户 Bearer，如皮肤上传） |
| `/api/yggdrasil/*` | Yggdrasil 协议，authlib-injector 使用 |
| `/skins/{uuid}.png` | 皮肤纹理（公开） |
| `/` · `/admin` · `/user` · `/auth/login` · `/status` · `/notice` | 页面（HTML 响应带 ALI 头） |

完整契约见 [API](API)。面板功能提供的额外接口见 [Panel Features](Panel-Features)。

## 关于 `GET /` 与 ALI

`GET /` 返回 **200 + `<meta http-equiv="refresh">` 跳面板**，并在响应头带
`X-Authlib-Injector-API-Location: /api/yggdrasil/`。这样启动器只填**根地址**也能用（injector 会自己发现前缀）。

ALI 只加在 HTML 页面；`/api/yggdrasil/*`、`/api/v1/*` 的 JSON 响应**不加**（规范里"自指会被忽略"，加了反而可能干扰）。
