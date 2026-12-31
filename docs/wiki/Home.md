# XYL · Minecraft 启动器与自研 Yggdrasil 服务端

XYL 是一个**自包含的 Minecraft 外置登录方案**：一个 C++/CEF 启动器，加一个自己实现的
Yggdrasil / authlib-injector 服务端，附带一个 37 个功能的内置 Web 管理面板。

不需要 Mojang 账号，不需要第三方登录服务——账号体系、皮肤、元数据代理、管理面板全部在你自己的机器上。

> **服务端权威入口（v2，当前唯一支持）**：`XingYu-Launcher-Server/`，版本 **v0.2.0**，运行
> `XingYu-Launcher-Server\build\out\xyl_server.exe`。架构 = 最小宿主 + 自研 `XingYu.Web.Server`（不用 ASP.NET Core/Kestrel）+
> **运行时插件**（9 个插件包：`platform` / `panelcore` / `feat.*`，每包独立 ALC，支持热重载与停用/路由注销）。
> 设计基线：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md`；源码说明：`XingYu-Launcher-Server/README.md`。
> **已 deprecated**：旧 C# 服务端（`src/server-cs/`、`build-server-cs.cmd`）与旧 C++ 服务端（`src/server/`，0.1.0）；旧交接材料归档在 [HANDOFF](../HANDOFF.md)。

---

## 它长什么样

| 部分 | 技术栈 | 产物 |
|---|---|---|
| 启动器 | C++17 + CEF 109，UI 用 HTML/CSS/JS 承载在自定义协议 `xyl-app://` 下 | `build\out\XYL.exe`（根目录唯一产物）+ `XYLData/`（`bin/` 5 个 DLL + CEF 运行时 + 插件运行时 `pkhost.exe`/`XingYu.Plugin.System.dll`、`WebUI/`、`Tools/`、`Config/`、`Chromium/`、`Plugins/` 插件目录） |
| 服务端（v2） | .NET 10，自研 Web 层（TCP + SslStream，TLS 1.2）+ 运行时插件（9 包） | `XingYu-Launcher-Server\build\out\xyl_server.exe` + `XingYu.*.dll` + `wwwroot/` + `plugins/` |
| 管理面板 | 插件化面板（PanelCore + 7 个特性插件），零外部依赖、离线可用；导航由 `panel.js` 读 `/panel/nav` 渲染 | `/admin`、`/admin/plugins`、`/admin/*` 等 37 功能页面 |

两端的连接方式：启动器把内置的 `XYLData\Tools\authlib-injector.jar` 以 `-javaagent` 形式注入 Minecraft，
指向你的服务端；服务端对外提供 `/api/yggdrasil/*` 的 Yggdrasil 协议端点（**没有**根路径 `/authserver/*`）。

---

## 五分钟上手

```bat
rem 服务端（v2，先建，客户端要连它）
cd XingYu-Launcher-Server
build-server.cmd
build\out\xyl_server.exe
rem 首次启动会生成随机管理员口令（写入 admin.password，仅控制台显示一次）

rem 客户端
cd ..
build.cmd
build\out\XYL.exe
```

- 服务端默认 `127.0.0.1:7010`（HTTP）；HTTPS 7011 可选：`xyl_server.exe --gen-cert cert.pfx "<口令>" localhost 127.0.0.1` 后配 `server.json` 的 `https` 节（TLS 1.2 fail-closed）。
- v2 **发布产物**是 **self-contained**（含 .NET 运行时），**不需要 `DOTNET_ROOT`**；默认构建用本机 `.NET 10.0.404`（`D:\Backup\dotnet`）。开发/多开另有 FDD：`build-server.cmd fdd` → `build\out-fdd`（同样用 `D:\Backup\dotnet` 构建、关键 `-r win-x64`；**不替代发布**；运行需 x64 .NET 10 runtime，本机用 `D:\Backup\dotnet-x64`；见 `XingYu-Launcher-Server/README.md`）。FDD 与自包含运行期测试留给用户。
- 登录地址栏只填**服务端根地址**（如 `http://127.0.0.1:7010/`），不要带 `/api/yggdrasil/` 后缀。
- 客户端新布局（v2/S7）：`build\out\` 根目录只有 `XYL.exe`；DLL/CEF 在 `XYLData\bin`、前端在 `XYLData\WebUI`、内置 jar 在 `XYLData\Tools`、CEF 数据在 `XYLData\Chromium`；配置/日志仍在 `XYLData\Config`，游戏根仍为 exe 同级 `.minecraft`。旧布局（≤v0.1.0）升级请 `build.cmd clean`（`docs/CLIENT-LAYOUT.md` §8）。

细节见 [Getting Started](Getting-Started)，包括 Win7 上的工具链要求。

---

## 文档导航

- **[Getting Started](Getting-Started)** —— 构建、运行、目录布局、Win7 注意事项（v2 服务端入口）
- **[Client](Client)** —— 启动器架构、模块拆分（`XingYu.*` 新名）、v2 新布局/加载链、`/xyl/*` 命令、UI 五区、只读 CLI（设计权威 `docs/CLIENT-LAYOUT.md`）
- **[Server](Server)** —— v2 服务端结构、插件/热重载、`server.json` 全部配置项
- **[Panel Features](Panel-Features)** —— 37 个面板功能索引（按用途分组）
- **[API](API)** —— 对外协议：`/api/v1/*`、`/api/yggdrasil/*` 与 v2 新增管理端点
- **[Third-Party Launchers](Third-Party-Launchers)** —— HMCL / PCL2 等第三方启动器接入 Yggdrasil v2（外置登录/authlib-injector、基址与 ALI、皮肤、边界与 curl 验证清单）
- **[Integrator Guide](Integrator-Guide)** —— 外部对接总览：公开/内部面边界、认证模型（玩家/管理员/OAuth2 评估）、错误/语言/CORS/限流、版本与弃用政策、变更同步规则
- **[Security & Deployment](Security-and-Deployment)** —— 密码哈希、HTTPS、反向代理、限流、自检清单
- **[Troubleshooting](Troubleshooting)** —— 常见故障与坑（含 Win7 特有）
- **[Development](Development)** —— v2 插件/功能开发、测试约定、并行协作
- **[PLUGIN-SYSTEM](PLUGIN-SYSTEM)** —— 客户端插件系统首版：PluginKit v1 移植、out-of-process、C ABI、目录/构建、托管、安全边界与未实现项

v2 服务端设计基线（权威）：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md`；
协议字段级契约：v2 以设计基线 `03-api-contract.md` 与 `docs/openapi/xyl-v2.yaml` 为准（`docs/API.md` 为 v0.1 历史对照）；构建/发布与已知缺口：`XingYu-Launcher-Server/README.md` 与 `XingYu-Launcher-Server/gaps/`。

---

## 当前状态（最近更新 2026-12-30）

| 项 | 值 |
|---|---|
| 面板功能 | 37 个（由 7 个 `feat.*` 插件经 `ctx.Feature()` 登记；`/api/v1/admin/features` 返回 37 条） |
| 服务端 | v2（v0.2.0）；9 个插件包由宿主装载（`platform` / `panelcore` + 7 个 `feat.*`）；构建/发布与最近验证记录以 `XingYu-Launcher-Server/README.md` 与根 `README.md` 为准 |
| 服务端构建 | `build-server.cmd` 默认自包含；开发/多开用 `build-server.cmd fdd` → `build/out-fdd`（不替代发布）；本机构建环境与已知 CLR 偶发错误见服务端 README |
| 客户端 | 新布局构建通过（2026-12-28）；**第一版下载 / 服务器 / 设置 / 更多已落地**（2026-12-29，四页假 DOM 自测 53/53）；内嵌 bin 构建通过（2026-12-31 12:58 最终重建，非 clean EXIT=0，`XYL.exe`=111,328,256 B、`rc.zip`=111,139,590 B、30 条目）；**插件运行时（首版）**：真实 XYL 加载直接 C ABI 的 hello（日志 `exe_dir=build/out`）、优雅关闭、无残留、KV 状态目录已实测（无服务端/游戏）；嵌入路径 smoke 22/22 PASS（独立 harness，无 CEF）；UI 假 DOM 73/73 PASS；**缺 bin 首次解包、真实 CEF 插件页点击/滚动、CEF 集成、沙箱、崩溃重启、插件自带页面/通用插件页面 UI、业务能力宿主 API、真实 GUI 点击/一键进服未实测**（详见 [Client](Client)、[PLUGIN-SYSTEM](PLUGIN-SYSTEM) 与根 README §7） |
| 回归测试 | `XingYu-Launcher-Server/tests/` 已入树（A1/A2 脚本副本 + `DIFFS.md` + 基线日志）；最近记录见 `tests/README.md`（R3b 终验 2026-12-25：A2 38 PASS、A1 465 PASS/0 FAIL/3 SKIP）；**A3 卸载/泄漏断言、插件单测、Web 协议套件与 CI 尚未入库/接入**（见 [Development](Development) 已知未做） |
| 目标系统 | Windows 7 SP1 x64 起（开发与验证环境就是 Win7） |

未实现/已知边界见 [Troubleshooting](Troubleshooting) 与 `XingYu-Launcher-Server/README.md`「已知缺口」。

---

## 设计取舍（先说清楚，避免误会）

1. **面板不联网**：所有页面零外部资源、零 CDN、不做"检查更新"。所以离线部署不会白屏，也不会暴露部署方 IP。
2. **玩家密码沿用 `sha256(salt_hex + password)`**：为了与早期 C++ 版 `users.json` 逐位兼容。**管理员密码**则用 PBKDF2-SHA256/120k。两者强度不同，见 [Security](Security-and-Deployment)。
3. **配置改动需重启**：`server.json` 在启动时一次性加载；面板里的生效配置页会明确标注哪些项改了要重启（**插件**则可经 `/admin/plugins` 热重载，无需重启宿主）。
4. **面板默认只监听回环**：默认 `bind=127.0.0.1`。要对外请启用 v2 HTTPS（直连）或加 HTTPS 反向代理并配置 `trustedProxies`，见 [Security](Security-and-Deployment)。
5. **插件化与隔离**：业务全部是运行时插件（独立 ALC）；热重载为影子路由表原子切换（失败保留旧版）；停用即摘除该属主全部路由/钩子/任务/命令/服务/功能（随后 404）。A 级路径属主（feat.content/feat.tools/feat.admin）缺包或路由缺失 = 启动失败，显式停用需二次确认。
6. **i18n 已纳入范围**：默认 `zh-CN`，显式切换语言（不按 `Accept-Language` 自动切换）；切换只改界面文案与 `<html lang>`，API 路径/状态码/错误码不变。

---

## 关于旧版本（历史）

v0.1.1 及更早的旧服务端（C#/ASP.NET Core Kestrel 单程序集）已完成使命：37 个面板功能与客户端联调在旧实现上验证，
其交接材料见 [HANDOFF](../HANDOFF.md)（**历史归档**，其中的 `build-server-cs` / `DOTNET_ROOT` / 出厂口令 `adminpw-test` 说明不再适用）。
旧服务端没有 `/api/yggdrasil/` 前缀，**新客户端不兼容旧服务端**；v2 服务端也不提供根路径 `/authserver/*`，**旧客户端不兼容 v2 服务端**。请配套使用 v2 服务端 + 当前源码树构建的新客户端。
