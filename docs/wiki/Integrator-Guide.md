# Integrator Guide（外部对接与集成指南）

> **面向**：第三方启动器、面板/机器人、运维自动化脚本等希望与 XYL Server v2 对接的开发者。
> **性质**：本页是**导航与集成摘要**，不是契约本身。**规范以 `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md` 为准**（配套 00/01/04/06/07 与 `XingYu-Launcher-Server/README.md`）；OpenAPI 描述见 [`docs/openapi/xyl-v2.yaml`](../openapi/xyl-v2.yaml)（v2，如与 03 冲突以 03 为准）。
> 仓库 `docs/API.md` 是 **v0.1 历史契约**（已归档，顶部有 v2 差异横幅），仅供旧字段对照，**不再作为 v2 的权威**。
> 当前版本：**v0.2.0**（代码在 `XingYu-Team/XYL` 的 `server-v2` 分支；旧 C# 服务端 0.1.x 已 deprecated，旧代码归档 `XYL-Server-Legacy`）。

## 1. 公开面 vs 内部面（先划边界）

| 层 | 内容 | 对外承诺 |
|---|---|---|
| **A 级：客户端冻结契约** | `/api/yggdrasil/*`（10 端点 + `GET /api/yggdrasil/` 元数据）、`/api/v1/*` 客户端核心端点（auth/user/status/notice/meta/health/user skin）、`/skins/{uuid}.png`、ALI（HTML 注入）、令牌共享语义、统一信封与错误码基础集 | **逐字节冻结**（客户端 CEF 与 authlib-injector 零改动前提）；变更须单独拍板（本次重写无 A 级改动） |
| **B 级：管理面兼容集** | `/api/v1/admin/*` 下 37 个功能的管理接口（如 `/admin/users/*`、`/admin/backup/*`、`/admin/security`、`/admin/plugins*` 宿主内建）与对应面板页；同路径、同信封、同语义；**字段只增不可删改** | **特征级兼容**，面向 XYL 面板/旧管理脚本；**不承诺作为第三方外部集成的稳定 API**（可随版本增量扩展；管理令牌必需；无 scope/租户隔离） |
| **宿主内建** | `/`、`/api/v1/health`、`/api/v1/admin/features`（37 条功能目录）、`/admin/plugins`、`GET/POST /api/v1/admin/plugins*` | 见 03 §4.1；管理类均需管理员 Bearer |
| **面板前端资源** | `/panel/nav`（免鉴权导航 JSON，供 `panel.js` 渲染 `#xyl-nav`）、`/panel/asset/{owner}/{file}`（静态资产派发） | 面板内部约定；不是第三方集成接口（格式可能随面板演进） |
| **内部实现（不对外）** | 插件 SDK（`XingYu.SDK` 的 `IWebPlugin`/`IPluginContext`/`IStore`/`ReqCtx` 等）、插件包（`platform`/`panelcore`/`feat.*`）、`plugins-state.json`/`manifest.json`/`AssemblyLoadContext` 装载细节、`XingYu.Core.SDK`（FileStore/LogBus/TemplateRenderer）、`XingYu.Web.Server(.Core)`、Command/Task/Down.mgr 系统接口、各插件 `Provide<T>` 的服务实现类 | **不承诺稳定**；仅宿主与第一方插件之间使用；第三方请只依赖 A/B 级 HTTP 接口与 Yggdrasil 协议 |

> 一句话：**要接启动器/登录 → 用 `/api/yggdrasil/`；要调 XYL 自己的管理能力 → 用管理员 Bearer + `/api/v1/admin/*`（接受 B 级语义）；其余一律视为内部实现。**

## 2. 认证模型

### 2.1 玩家令牌（离线账号）

| 项 | 说明 |
|---|---|
| 签发 | `POST /api/v1/auth/login`（`{username,password}`；**未知用户名自动注册**，用户名 3–16 位 `[A-Za-z0-9_]`、密码 1–64）与 `POST /api/yggdrasil/authserver/authenticate` **共用同一张令牌表** |
| 令牌 | 64 位小写 hex；响应含 `token`/`accessToken`（=token）/`uuid`/`username`/`userType:"legacy"`；Yggdrasil 侧另含 `clientToken`/`selectedProfile`/`availableProfiles` |
| 互认 | 界面登录拿到的 token 可直接当 Yggdrasil `accessToken`（`--accessToken`）使用；吊销语义跨两套 API 一致 |
| 生命周期 | **仅内存**，不落盘；**无固定 TTL**（不像管理员令牌有分钟数）；服务端重启/停止即全部失效 |
| 吊销 | `POST /api/v1/auth/logout`（当前 token）；`POST /api/v1/user/password` 成功 → 该用户全部令牌失效；Yggdrasil `refresh` → 旧 token 立即失效；`signout` → 该用户全部令牌失效；`invalidate` 只吊销传入 token；管理员重置密码/踢人（`/api/v1/admin/reset`、`/api/v1/admin/kick`）→ 对应令牌失效 |
| 进服会话 | `join` 记录 `serverId → uuid`（**30 秒有效**）；`hasJoined` **一次性消费**后失效（返回 200 或 204） |
| 角色模型 | 一个用户名 = 一个角色；UUID 为离线 UUID（`UUID.nameUUIDFromBytes("OfflinePlayer:"+name)`）；改名 = 换号 |

### 2.2 管理员令牌

| 项 | 说明 |
|---|---|
| 签发 | `POST /api/v1/admin/login` `{password}` → 返回管理员 Bearer（管理台启用时）；管理员口令为 PBKDF2 哈希或首启随机口令（无出厂默认） |
| TTL | `server.json.adminTokenMinutes`，**5–1440 分钟**（默认 120）；过期自动失效 |
| 存储 | 仅内存；服务端重启即失效 |
| 吊销 | 管理员改密（`POST /api/v1/admin/password`）立即吊销**全部**管理员令牌（注意：运行期改密仅本进程生效、不回写 `server.json`/`admin.password`，重启恢复配置口令）；过期由 TTL 控制；v1 无管理员登出端点，重启/TTL 到期即失效 |
| 权限 | 管理员令牌是**全权限**（无 scope/租户/只读区分）；用于 `/api/v1/admin/*`、`/admin/plugins` 与宿主插件操作 |
| 与玩家令牌关系 | **两套独立令牌空间**：玩家 token 不能访问管理接口，管理员 token 不作为玩家身份使用；请勿混用 |

> 客户端/启动器只需**玩家令牌**（Yggdrasil/auth 登录）；不要把管理员口令或管理员 token 下发到第三方启动器/公开脚本。

### 2.3 OAuth2 / 长期凭据评估结论（当前**不支持**）

**结论：v2 不提供 OAuth2 / OIDC / PAT / API Key 体系，当前也没有计划在 v2 内新增；请勿按 OAuth2 客户端来对接。**

| 能力 | 现状 |
|---|---|
| 授权服务器 / 客户端注册 / consent / scope | **无**；只有“用户名+密码换令牌”的会话式认证（Yggdrasil/auth）与管理员口令换管理员令牌 |
| RFC 6749（OAuth 2.0 core） | 未实现 |
| RFC 7636（PKCE） | 未实现 |
| RFC 8252（原生应用/浏览器外代理） | 未实现 |
| RFC 8628（Device Authorization Grant） | 未实现 |
| RFC 7009（Token Revocation 端点）/ RFC 7662（Token Introspection） | 未实现（吊销通过各登录/登出/改密/刷新语义完成，无标准端点） |
| 持久化 authorization code / refresh token 轮换 | 未实现（令牌仅内存；无 refresh token 概念，Yggdrasil `refresh` 是“换新 accessToken”而非 OAuth refresh token） |
| PAT / API Key（长期机器凭据） | 未实现；管理员令牌有 TTL 且无 scope，不适合作为长期服务凭据 |
| OIDC Discovery / UserInfo / id_token | 明确排除 |

**为什么**：XYL 是“自建离线 Yggdrasil 服务端 + 单管理员自有面板”，令牌模型是**会话级、内存态、无 scope**；引入 OAuth2 需要授权服务器、客户端注册、consent、持久化授权码/刷新令牌、scope 与租户模型，属于产品级重构，不在 v2 范围。

**接入建议**：

- 启动器/游戏客户端 → 用 **Yggdrasil + authlib-injector**（见 [Third-Party Launchers](Third-Party-Launchers)），不要试图用 OAuth2 流程。
- 管理自动化 → 用 `/api/v1/admin/login` 取得短期管理员 Bearer（TTL ≤1440 分钟），接受“全权限、无 scope、重启失效”的边界；不要硬编码管理员口令/令牌到分发物；需要长期机器凭据时先提出需求与安全设计（当前无）。
- 未来如需对外 OAuth2，应按 A/B 级契约变更流程单独立项（本页结论可作为输入，不构成承诺）。

## 3. 玩家自助与管理员入口

| 入口 | 鉴权 | 说明 |
|---|---|---|
| `/auth/login` | 无（玩家登录页） | **玩家登录**（用户名+密码 → `/api/v1/auth/login` → `localStorage[xyl_token]` → `/user`）；**不是**管理员登录 |
| `/user` | 用户 Bearer（页面 JS 读取） | 玩家自助页（改密、皮肤、站内信等，随面板） |
| `/admin` | 管理员 Bearer（页面 JS 从 `localStorage[xyl_admin]` 读取） | 管理台总览；管理员登录卡片（`/api/v1/admin/login`）；**始终注册**（v1 默认启用管理台） |
| `/admin/plugins` | 管理员 Bearer | 宿主内建插件状态/启用/停用/重载页（不计入 37 功能） |
| `GET /api/v1/admin/plugins`、`POST /api/v1/admin/plugins/{reload,enable,disable}` | 管理员 Bearer | 插件清单/操作（仅 T3 可启停重载；A 级属主停用需 `confirm:true`） |
| `/panel/nav` | 无 | 导航 JSON（`items` + `fixed`），供 `panel.js` 渲染 `#xyl-nav`；不是对外集成接口 |
| `/panel/asset/{owner}/{file}` | 无 | 面板静态资产（wwwroot/插件 pages/lib）；穿越/未登记 404 |
| `/api/v1/user/*` | 用户 Bearer | 玩家自助（如 `/api/v1/user/skin*`；默认关闭上传） |
| `/api/v1/admin/*` | 管理员 Bearer | 管理接口（37 功能 + 宿主插件操作；B 级） |

- `/` 返回 **200 + meta refresh** 到 `/admin`（不是 302），并带 ALI 头；API 未授权一律 **401 + JSON 信封**，禁止 302/HTML 替代；面板 JS 收到 401 会清 `xyl_admin` 并 `location.replace('/admin')`。
- 公开免鉴权端点：`GET /`、`/auth/login`、`/status`、`/notice`、`/api/v1/health`、`/api/v1/status`、`/api/v1/notice`、`/api/v1/meta/*`、`/api/yggdrasil/*`、`/skins/{uuid}.png`、`/panel/nav`、`/panel/asset/*`（写操作仍需对应令牌）。

## 4. 错误 / 语言 / CORS / 限流

### 4.1 响应格式与错误码

- `/api/v1/*`：成功 `{"ok":true,"data":…}`；失败 `{"ok":false,"error":{"code","message"}}`。
- `/api/yggdrasil/*`：**原生 Yggdrasil JSON**（不套信封）；`204` = 无结果/成功无正文；错误体 `{"error":"ForbiddenOperationException","errorMessage":"…"}`。
- 基础错误码（冻结）：`BAD_REQUEST`(400)、`BAD_CREDENTIALS`(401)、`UNAUTHORIZED`(401)、`NOT_FOUND`(404)、`UPSTREAM_ERROR`(502)、`INTERNAL`(500)；扩展（append-only，以 SDK `ErrorCodes` 为准）：`FORBIDDEN`、`ACCOUNT_BANNED`、`ACCOUNT_BLOCKED`、`REGISTRATION_CLOSED`、`FEATURE_DISABLED`、`USER_EXISTS`、`ALREADY_EXISTS`、`CONFIRM_MISMATCH`、`PAYLOAD_TOO_LARGE`(413)、`TOO_LARGE`、`TOO_MANY_ENTRIES`、`RATE_LIMITED`(429)、`TOO_MANY_UPLOADS`(429)、`LIMIT_REACHED`、`BUSY`(409)、`CONFLICT`(409)、`AMBIGUOUS`(409)、`CONFIRMATION_REQUIRED`(409)、`STORE_FAILED`、`MAINTENANCE`(503)、`NOT_SUPPORTED`(400)、`METHOD_NOT_ALLOWED`(405)。旧码名称/语义不可改；详见 03 §1.1。
- 客户端只认 `code`，不要依赖 `message` 文本（`message` 可本地化；`code`/状态码/信封不变）。HTTP 状态以各端点实现与 03 §4 为准。
- 未授权陷阱：`/api/v1/*` 管理接口未授权是 **401 信封**（不是 302）；`/api/yggdrasil/` 的错误是 **403 原生体**（凭据/令牌/封禁/注册关闭/维护）。

### 4.2 错误文案语言协商（N1 Phase 0）

- **默认 `zh-CN`**；`X-XYL-Lang`（受支持 `zh-CN`/`en`，前缀归一 `zh*`→zh-CN、`en*`→en）→ `Accept-Language`（按 q 降序取首个受支持）→ 默认 `zh-CN`；不受支持的 `X-XYL-Lang` 继续回落 `Accept-Language`。
- **只本地化 `error.message`**（及 **429 的 Yggdrasil `errorMessage`**）：`error.code`、HTTP 状态码、信封结构不变；Yggdrasil 协议 `error` 字段保持英文（`ForbiddenOperationException`/`IllegalArgumentException`/`MethodNotAllowedException` 等），其余协议错误体保持原样。
- **CORS**：`Access-Control-Allow-Headers` 保持冻结 `Content-Type, Authorization`，**不追加 `X-XYL-Lang`**；同源面板可直接用自定义头；跨域页面用 `Accept-Language` 或同源请求。
- 覆盖：Web 管线 404/500/429、宿主内建（features/plugins 操作与 401）、Platform 账号/皮肤路由、`Feat.Admin` 部分 401、**6 插件管理员 401**（R3b：Security/Observe/Data/Tools/Content → `Admin token is missing, malformed, or expired`；Ops → `Admin token required`；zh 不变）；**未逐条审计**插件内其它非管理员 401/403/503 文案（N1 后续扩面，以实现为准）。
- 界面 i18n（PanelCore/XYL 客户端用户显式切换语言）与 API 错误文案语言**相互独立**（界面语言不按 `Accept-Language` 自动切）。

### 4.3 CORS / OPTIONS / 连接语义

- CORS 响应头（所有响应）：`Access-Control-Allow-Origin: *`、`Access-Control-Allow-Headers: Content-Type, Authorization`、`Access-Control-Allow-Methods: GET, POST, OPTIONS`；`OPTIONS` → **204 无正文**（不走认证/限流）。
- 响应带 `Content-Length` + `Connection: close`；**非 OPTIONS 不保证 keep-alive**（HTTP/1.1 但每连接单请求，请勿复用连接池假设）。
- 安全头：CSP / X-Frame-Options / nosniff / Referrer-Policy / Permissions-Policy（HTTPS 加 HSTS；`securityHeaders` 可关）。HTML 页面带 ALI；JSON 不带 ALI。
- 编码：UTF-8 无 BOM；JSON `application/json; charset=utf-8`。

### 4.4 限流（登录失败）

- **4 条受保护 POST 路径**：`/api/v1/auth/login`、`/api/v1/admin/login`、`/api/yggdrasil/authserver/authenticate`、`/api/v1/user/password`；按 **IP 共用桶**（同一 IP 上的 XYL 客户端与第三方启动器共享失败计数）。
- 失败判定 = **响应状态 ≥400 且 ≠429**（401/403/400/500 等均计）；成功（<400）清桶；429 本身不再计数。
- 默认 **5 次 / 60 秒**；运行期可调（`MaxFailures` 1–100、`WindowSeconds` 10–3600），**阈值与桶状态一起落盘 `ratelimit.json`**（重启恢复；缺省/越界回退 5/60+WARN；JSON 损坏回退默认并清桶）。
- 触发 → **429 + `Retry-After`**（冷却剩余秒数）；`/api/v1/*` 为 `RATE_LIMITED` 信封，`/api/yggdrasil/*` 为原生 Yggdrasil 错误体（`errorMessage` 随语言协商）。
- 单实例语义：`ratelimit.json` 只解决重启续桶，不做多实例共享；反代场景必须配 `trustedProxies`，否则所有用户共用代理地址一个桶（等于限流失效）。

## 5. 版本与弃用政策

- **当前版本**：服务端 **v0.2.0**（`GET /api/v1/health` 的 `data.version`；Yggdrasil 元数据 `implementationVersion`）。客户端项目版本仍为 0.1.0（尚未统一，不影响服务端契约）。
- **代码落点**：`XingYu-Team/XYL` 仓库的 `server-v2` 分支（新服务端 `XingYu-Launcher-Server/`）；旧 C# 服务端（`src/server-cs/`、`build-server-cs.cmd`）与旧 C++ 服务端（`src/server/`，0.1.0）**已 deprecated**，旧代码归档 `XingYu-Team/XYL-Server-Legacy`。
- **兼容性**：v2 服务端**不提供**根路径 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`（只在 `/api/yggdrasil/` 下）；**旧客户端（v0.1.x，含 R1 之前）与 v2 服务端不交叉兼容**；旧服务端没有 `/api/yggdrasil/`，新客户端也不兼容旧服务端。请配套使用同一代服务端与客户端。
- **契约变更规则**（见 03 §3）：任何契约改动先改 03 并标注 A/B 级影响；**A 级 = 逐字节冻结**，需单独拍板（不静默改）；**B 级 = 同路径/同信封/同语义，字段只增不删**；新端点进 03 §4 附录；新错误码只追加进 §1.1；旧错误码语义不可变。
- **版本弃用**：当前没有“v2 内弃用某 A 级字段”的计划；新增能力按 additive 交付。旧 0.1.x 服务端/客户端与旧 `docs/API.md`（v0.1 契约）为历史归档；`docs/API.md` 顶部已标明 v0.1 历史与 v2 权威指向。
- **软/硬版本检查**：客户端应检查 `/api/v1/health` 的形状（`data.server=="xyl"`、`data.version`）并按能力探测，**不要硬编码版本号拒绝未知版本**；Yggdrasil 元数据可用于确认 `feature.non_email_login` 与 `skinDomains`。

## 6. 第三方启动器（HMCL / PCL2 等）

- **仅协议层兼容**：XYL 按 Yggdrasil + ALI + authlib-injector 标准提供认证/皮肤，理论上任何支持“外置登录（authlib-injector）”的启动器都可接入；**未在真实 HMCL/PCL2 客户端上实机验证**（仅本地 API 手测，见 [Third-Party Launchers](Third-Party-Launchers) §6）。
- 关键点：认证基址 `http://<host>:7010/api/yggdrasil/`（或服务端根 + ALI 自动发现）、**无根 `/authserver` 别名**、authlib-injector 读 HTML 页的 ALI 头、令牌共享/离线自动注册、皮肤 `/skins/{uuid}.png`、第三方启动器不能导入 XYL 实例/不支持其皮肤上传按钮（材质 PUT 未实现）。
- 完整步骤、边界与 curl 验证清单见 **[Third-Party Launchers](Third-Party-Launchers)**；服务端部署/HTTPS/自签证书（JVM 信任库）见 [Security & Deployment](Security-and-Deployment)。

## 7. 变更与同步规则

1. **唯一权威**：`D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`（A/B 级契约）；配套 01 架构、04 数据、06 部署、07 迁移。本页是**导航与集成摘要**，与 03 不一致时以 03 为准，并应提 issue/文档修订。
2. **同步范围**：改公开契约 → 先改 03（标注 A/B 级影响）→ 同步本页、Wiki `API.md`、`docs/openapi/xyl-v2.yaml`（OpenAPI）、涉及的 `docs/API.md` 历史差异横幅/历史注记，以及 `XingYu-Launcher-Server/README.md` 的已知缺口（如适用）。
3. **OpenAPI**：`docs/openapi/xyl-v2.yaml` 为 v2 的机器可读描述（当前由 R5 文档提供；与 03 冲突以 03 为准）；新增/修改 B 级端点应同步更新；A 级端点变更须先完成 03 的拍板流程。
4. **内部实现不写入对外契约**：插件 SDK、`Provide<T>` 服务实现、`plugins-state.json` 字段、插件内部类、ALC 装载细节均为内部实现；第三方只依赖 `/api/v1/*`（A/B）、`/api/yggdrasil/*`、`/skins/*`、ALI 与本文档约定。
5. **HMCL/PCL2 等启动器差异**以 [Third-Party Launchers](Third-Party-Launchers) 为主；该页的“未实测”标记在实机验证前不得删除。

## 8. 相关文档

- 设计基线：`00-goals` / `01-architecture` / `03-api-contract` / `04-data-model` / `05-panel` / `06-deployment` / `07-migration`（位于 `D:\Backup\Docs\XingYu-Launcher\server\`）
- Wiki：[API](API)（端点与错误速查）、[Third-Party Launchers](Third-Party-Launchers)（HMCL/PCL2 接入）、[Server](Server)、[Security & Deployment](Security-and-Deployment)、[Troubleshooting](Troubleshooting)、[Development](Development)（插件/内部开发，不对外）、[Client](Client)（XYL 客户端；含只读 CLI `--version`/`--help`/`--diagnose`，第三方启动器无需该 CLI）
- 仓库：[docs/API.md](../API.md)（v0.1 历史）、[docs/openapi/xyl-v2.yaml](../openapi/xyl-v2.yaml)（OpenAPI v2）、`XingYu-Launcher-Server/README.md`、`XingYu-Launcher-Server/tests/README.md`
