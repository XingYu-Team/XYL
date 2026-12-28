# Server（服务端）

> **权威实现（v2）**：`XingYu-Launcher-Server/` —— .NET 10（`net10.0`）+ **自研 Web 层**（`XingYu.Web.Server`，原始 TCP + `SslStream`，**不用 ASP.NET Core / Kestrel**）+ **运行时插件**（每插件一个可收集 `AssemblyLoadContext`）。当前版本 **v0.2.0**。
> 设计基线：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md`；构建/发布见 `XingYu-Launcher-Server/README.md`。
> 旧 C# 服务端（`src/server-cs/`，ASP.NET Core/Kestrel）与旧 C++ 服务端（`src/server/`，0.1.0）**已 deprecated**：默认构建不再产出，不再与新客户端配套；旧 C# 交接材料见 [HANDOFF](../HANDOFF.md)（历史归档）。

## 结构（v2）

```text
XingYu-Launcher-Server/
├─ xyl_server.exe（入口 = XingYu.Server.App）   进程锁 / server.json / 装配 / 内建路由 / 双监听
├─ XingYu.SDK / XingYu.Core.SDK               插件契约（IWebPlugin/IPluginContext/ReqCtx/IStore…）与默认实现（FileStore/日志/COW 路由表/模板渲染）
├─ XingYu.Web.Server(.Core)                   自研 HTTP/TLS 服务与管线（CORS/ALI/安全头/限流/trustedProxies）
├─ XingYu.Plugin.System                       插件宿主：ALC/manifest/拓扑/热重载/注销/plugins-state.json
├─ XingYu.Command.System + XingYu.Console     指令框架 + XingYu> 交互式控制台（reload/enable/disable 经 App 适配）
├─ XingYu.Down.mgr / XingYu.Task.System       下载网络原语（IMetaDownloader）/ 计划任务（ITaskScheduler）
├─ plugins/                                   9 个运行时插件包：platform(T1) · panelcore(T2) · feat.*(T3 × 7 = 37 功能)
└─ wwwroot/                                   面板静态资产（panel.css / panel.js / 共享 partial）
```

- **宿主零业务**：内建路由只有 `/`、`/api/v1/health`、`/api/v1/admin/features`、`/admin/plugins`、`GET /api/v1/admin/plugins` 与 `POST /api/v1/admin/plugins/{reload,enable,disable}`；业务全部在插件里。
- **插件只引用 `XingYu.SDK`**（+ BCL），不引用 Web 层/主进程/其他插件内部类型；跨插件取数只经 `ctx.Resolve<T>()`（SDK 接口，如 `IAccountStore`/`ISkinStore`/`IBanStore`/`IAdminAuth`）。
- 插件工程程序集名固定 `Main`；`manifest.json`（id/name/version/tier/depends/entry/sha256）随包分发。v1 随包交付 9 包均为**形态 2 目录**；宿主同时支持形态 1 单文件 dll 与形态 3 `.tar.gz/.zip`（解包到 `plugins/.cache/`）。
- 详细架构见基线文档 `D:\Backup\Docs\XingYu-Launcher\server\01-architecture.md`；功能归组见同目录 `02-features.md`。

## 构建形态与启动守卫（FDD / 自包含）

| | 自包含（默认；**唯一发布形态**） | FDD（开发/多开） |
|---|---|---|
| 构建 | `build-server.cmd` / `build-server.cmd clean` | `build-server.cmd fdd` / `build-server.cmd fdd clean` |
| 输出 | `build\out\` | `build\out-fdd\` |
| 构建 SDK | `D:\Backup\dotnet` | **`D:\Backup\dotnet`（同一 x86 SDK，不要求 x64 SDK；关键 `-r win-x64`）** |
| 运行 runtime | 自带（无需 `DOTNET_ROOT`） | x64 .NET 10 runtime（本机 `D:\Backup\dotnet-x64` 的 host/shared 完好；SDK/packs 本机损坏不可构建） |
| 运行 | `build\out\xyl_server.exe`（直接运行） | `D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll` 或 `build\out-fdd\xyl_server.exe`（x64 .NET 10 runtime；必要时 `DOTNET_ROOT=D:\Backup\dotnet-x64`） |
| 形态 | x64 apphost + 应用自包含运行时（无需 `DOTNET_ROOT`） | x64 apphost + `xyl_server.dll` + framework `runtimeconfig`；**无** app-local `hostfxr/hostpolicy/coreclr/clrjit/System.Private.CoreLib` |

- `build-server.cmd clean` 语义不变（先删整个 `build\`）；`fdd clean` 同理；`clean fdd` 不支持，未知参数打印 usage 后非零退出。两种输出互不写入；非 clean 的 FDD 构建先清 `build\out-fdd`，不删 `build\out`/`build\package`。
- **FDD 构建与自包含同样用 `D:\Backup\dotnet`**（不要求 x64 SDK；`-r win-x64` 决定 x64 apphost）。**本机环境事实**：`D:\Backup\dotnet-x64` 的 SDK/packs 多文件为全 NUL（损坏、不能构建），host/shared 完好可作 x64 运行 host；不带 `-r win-x64` 的 FDD 构建会得到 x86 apphost（现 `bin\Release\net10.0\xyl_server.exe` 即 x86，守卫会拒绝）。这是 RID 选择，不是所有机器必然。
- **不要用 dotnet 运行自包含 DLL**：.NET Host 会拒绝自包含/混搭启动（Host 层行为，不是应用层问题）。**发布仍只用 `build\out`**（`package-server.cmd` 只按 06 §4 白名单从 `build\out` 取件）。
- **启动守卫 `RuntimeFormGuard`**（`Program.Main` 里 baseDir 之后、离线参数之前；不启动服务/不写日志/不建目录）：读取同目录 `runtimeconfig` 判定形态（`framework`=FDD、`includedFrameworks`=自包含；两者同时/都无/损坏 ⇒ fail-closed）。以下情况向 **stderr 输出中文原因，退出码 2**，不启动服务：
  1. FDD 目录混入 app-local 运行时文件（`hostfxr.dll`、`hostpolicy.dll`、`coreclr.dll`、`clrjit.dll`、`System.Private.CoreLib.dll` 任一，大小写不敏感；列出命中名，提示重建 `build\out-fdd`）；
  2. 自包含形态经 .NET Host 启动（进程为 `dotnet`/`dotnet.exe`；应用层纵深防御，Host 通常更早拒绝）；
  3. 非 x64 进程（两种形态都适用；产品仅支持 win-x64）。
  合法 x64 自包含 apphost 与干净 x64 FDD（apphost 或 dotnet host）放行；通过后启动日志记录进程架构/runtime 形态/启动宿主。
- **验证边界（2026-12-28）**：**FDD 构建通过**（`build-server.cmd fdd` → `build\out-fdd`），产物与守卫已完成**静态校验**（framework runtimeconfig、x64 apphost PE `0x8664`、无 app-local 运行时、9 插件 manifest sha256 复算 9/9 一致、静态资产齐备；`build\out` 仍自包含且未被污染；守卫代码评审通过）。**运行期与卡顿表现仍未实测**（运行测试留给用户），**不宣称卡顿根因已证实/已解决**。详见 `XingYu-Launcher-Server/README.md` 与 06 §2。
- **⚠️ 数据丢失提醒**：FDD 非 clean 构建会先清空 `build\out-fdd`（含运行后生成的 `server.json` / `admin.password` / `users.json` / `skins/` / `backups/` / `cache/` 等所有数据）；请先备份，或把实例数据与构建输出分离。

## 插件与热重载

| 项 | 说明 |
|---|---|
| 装载 | 启动时扫描 `plugins\`：T1（platform）/T2（panelcore）缺失或损坏 = **宿主启动失败**；T3 缺失/损坏 = 跳过 + ERROR；**A 级属主**（feat.content→/api/v1/notice、feat.tools→/api/v1/status、feat.admin→/api/v1/user/skin*）缺包/损坏/对应路由缺失 = 启动失败 |
| 校验 | 形态 2：`manifest.sha256 == Main.dll`；形态 3：同左 + 旁路 `<包文件名>.sha256` 校验整包；形态 1：旁路 `<dll 文件名>.sha256` 校验 dll；缺失/不匹配 = 拒载 |
| 热重载 | `/admin/plugins` 手动 / `XingYu> reload <id>` / `POST /api/v1/admin/plugins/reload`；新 ALC + 影子登记 → 路由表原子切换（零 404 窗口、在途请求走完）→ 注销旧 ALC；失败保留旧版 |
| 停用 | `disable <id>`（控制台）/ `POST …/disable`（面板需 `confirm:true`）；摘除该属主全部路由/页面/导航/钩子/任务/命令/服务/功能登记，随后其路由 404；A 级属主未确认 → 409 `CONFIRMATION_REQUIRED`；确认后 `plugins-state.json` 记 `enabled=false`，重启跳过其 A 级校验。**v1 仅 T3 可启停/重载，T1/T2 返回 `NOT_SUPPORTED`** |
| 记账 | `plugins-state.json`（按 manifest.id 记 version/name/tier/enabled/sha256/loadedAt/lastError）；删除 = 重扫重建 |
| 管理面 | `/admin/plugins`（启停/重载/版本/最近日志）、`GET /api/v1/admin/plugins`、`POST /api/v1/admin/plugins/{reload,enable,disable}`（管理令牌必需，body `{"id":"<pluginId>","confirm":true?}`） |
| 兜底 | 重启宿主 = 全插件重载（目录不动、数据不动）；目录监听自动热重载与独立 CLI `--reload` 为 v2 预留 |

> 设计文档中的「重启后跳过 A 级校验」是为避免"确认停用 A 级插件后下次启动必失败"的实现决定，详见 01 §2 / 03 §2。

## `server.json` 全部配置项

放在 exe 同级目录。缺失或非法一律回落默认值（配置改动需重启生效）。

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
| `adminPassword` | 未配置 | 可填**明文**（启动会 WARN）或 `pbkdf2-sha256$...` 哈希（推荐，用 `--hash-password` 生成） |
| `adminPasswordFile` | — | 指向只含密码/哈希的文件，**推荐**。与 `adminPassword` 二选一 |
| （两者都未配置） | 首启生成 | **v2 无出厂口令**：首次启动生成随机管理员口令 → 写 `admin.password` + 控制台一次性打印（不进日志文件）。此后管理台默认启用 |
| `https.enabled` | `false` | 是否同时监听 HTTPS（自研 Web 层 `SslStream`） |
| `https.port` | `7011` | HTTPS 端口 |
| `https.certPath` | — | PFX 路径（相对 exe 目录）。用 `--gen-cert` 生成自签证书 |
| `https.certPassword` | 空 | PFX 口令 |
| `https.allowLegacyTls` | `false` | `false` = **只提供 TLS 1.2**（fail-closed）。Win7 上必须保持 false，见 [Troubleshooting](Troubleshooting) |
| `trustedProxies` | `[]` | 受信反向代理。**空 = 完全忽略 `X-Forwarded-For`**（安全默认）；前置代理时必须填，否则限流/日志看到的是代理地址 |
| `adminTokenMinutes` | `120` | 管理员令牌有效期（5–1440） |
| `securityHeaders` | `true` | 是否发送 CSP / X-Frame-Options / nosniff / Referrer-Policy / Permissions-Policy；HTTPS 下另加 HSTS |
| `plugins`（v2 新增） | `{}` | 每插件自留配置节（`plugins:{id}`）；缺失 = 默认 |

## 离线安全工具（不启动服务）

```bat
xyl_server.exe --hash-password "你的密码"
xyl_server.exe --gen-cert cert.pfx "pfx口令" localhost 127.0.0.1 192.168.1.10
xyl_server.exe --help
```

## 运行时数据文件

都落在 exe 同级目录，全部不入库（`plugins\` 是代码目录，不是数据）：

| 文件/目录 | 内容 | 敏感 |
|---|---|---|
| `users.json` | 账号库（`salt` + `hash` + `createdAt`） | 是（哈希可离线爆破） |
| `server.json` | 配置 | 是（可能含明文密码） |
| `admin.password` | 管理员密码/哈希（首启生成或 `adminPasswordFile` 指向） | 是 |
| `cert.pfx` | TLS 证书（含私钥） | 是 |
| `skins.json` + `skins/` | 皮肤元数据与 PNG（platform·skins，经 `ISkinStore`） | 否 |
| `notices.json` / `bans.json` / `messages.json` / `access.json` | 公告 / 封禁 / 站内信 / 访问控制 | 部分（私信内容） |
| `maintenance.json` / `tasks.json` / `schedule.json` / `skinupload.json` | 各功能状态 | 否 |
| `backups/` | 账号库快照（`users-*.json` 手动 + `auto-users-*.json` 定时）+ 证书备份 | 是 |
| `trash/` | 删号前自动快照（`users-*.json`） | 是 |
| `cache/` | Mojang 版本元数据缓存（platform 经 `IStore` 自管；Down.mgr 只提供 `IMetaDownloader`） | 否 |
| `audit.jsonl`(+`.1`) | 审计落盘（feat.observe 写；每行追加 sha 链；2MB 轮转 ×1） | 否 |
| `report.json` | 小时级报表持久化 | 否 |
| `ratelimit.json` | 登录失败限流桶状态（重启不清空；可删=回退内存语义） | 否 |
| `plugins-state.json` | 插件记账（按 manifest.id） | 否 |
| `plugins/` + `plugins/.cache/` | 9 个插件包与形态 3 解包缓存（**代码**，不进备份/导出/发布包的运行态） | 否 |
| `server-yyyyMMdd.log` | 宿主/插件业务日志（LogBus 按日追加；不含管理员口令） | 否 |

## 端点总览

| 前缀 | 说明 |
|---|---|
| `/` | 200 + meta refresh 跳 `/admin` + ALI |
| `/api/v1/health` · `/api/v1/status` | 健康检查（`{"ok":true,"data":{"server":"xyl","version":"0.2.0","uptimeSec":n}}`）/ 公开状态 |
| `/api/v1/auth/*` | 账号登录、当前身份、登出（A 级） |
| `/api/v1/meta/versions` · `/api/v1/meta/version/{id}` | 版本元数据（platform 代理 Mojang + `cache/` 自管，URL 重写指向本服务） |
| `/api/v1/admin/*` | 管理接口（需管理员 Bearer；含 `features` / `plugins` 与各功能面） |
| `/api/v1/user/*` | 玩家自助（需用户 Bearer；皮肤上传 `GET/POST /api/v1/user/skin`、`POST /api/v1/user/skin/delete`） |
| `/api/yggdrasil/*` | Yggdrasil 协议，authlib-injector 使用（原生 JSON，不套信封） |
| `/skins/{uuid}.png` | 皮肤纹理（公开，A 级） |
| `/panel/nav` · `/panel/asset/{owner}/{file}` | 导航数据（供 panel.js 客户端渲染）与静态资产派发（panelcore） |
| `/` · `/admin` · `/user` · `/auth/login` · `/status` · `/notice` · `/admin/plugins` | 页面（HTML 带 ALI）；`/auth/login` 是**玩家登录**，管理员登录在 `/admin` 登录卡片；`/admin` 始终注册 |

完整契约见 [API](API) 与 `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`；面板功能接口见 [Panel Features](Panel-Features)。

## 关于 `GET /` 与 ALI

`GET /` 返回 **200 + `<meta http-equiv="refresh">` 跳面板**，并在响应头带
`X-Authlib-Injector-API-Location: /api/yggdrasil/`。这样启动器只填**根地址**也能用（injector 会自己发现前缀）。

ALI 只加在 HTML 页面；`/api/yggdrasil/*`、`/api/v1/*` 的 JSON 响应**不加**（规范里"自指会被忽略"，加了反而可能干扰）。
