# 服务端第 5 轮 · 对接开发者视角（R5 · research-server-r2）

> 对象：XYL Server v1（`XingYu-Launcher-Server`）。基线：`server-v2` `96b0aad`；本轮按“第三方集成方/对接开发者”视角复核。本机 `git` 不可用，commit 未独立核实；只读，未改源码/gaps，未构建、未启动服务；仅写本文件。
> 说明：`/user` 扩展 task-63 正在做，本报告不把它当缺口。

## 0. 结论

**MORE**。R4 的“已饱和”结论只覆盖了自有客户端/管理面板/契约；从**外部对接者**看，最缺的是**可读、可机器消费、无冲突的对外契约入口**，而不是马上上 OAuth2：
- **A1 [S/M·文档]** 外部 Integrator Guide：Yggdrasil/authlib-injector 与 HMCL/PCL2 边界、令牌生命周期、CORS/限流/版本弃用、公开面 vs 内部管理面；同时修掉 4 处旧指向/过期表述（根 README、wiki README、wiki API、Development）。
- **A2 [S/M·文档]** OpenAPI 3.1 + 示例，只覆盖 A 级公开面 + Yggdrasil，明确 B 级 37 管理接口非公开契约。
- OAuth2/OIDC/PAT/Webhook 等按要求逐项评估，见 §3；A 中不含它们，也不把 backlog 混入。

## 1. 现有基础与证据（不是从零）

- **公开协议面已较完整**：Yggdrasil 10 个端点（`YggdrasilRoutes.cs:52-61`，profile 路径参数由 Pre `:83-92` 处理）；`/api/v1` A 级冻结表 `03-api-contract.md:50-94`；wiki 有对应表 `docs/wiki/API.md:16-90`；`X-Authlib-Injector-API-Location` 在 HTML 上（`03:44-48`）。
- **认证现状（对接者必须先知道）**：玩家/Yggdrasil 共用一张**内存**令牌表（`AccountsCore.cs:19,87-89`；`03:94`），令牌记录只有 `IssuedAt`（`AccountModels.cs:12-13`），**无过期、无 scope、服务重启即失效**；管理员令牌也是内存表 + TTL（`AdminAuthCore.cs:13,21,100`，默认 120 分钟）。没有 refresh / introspect / standard revoke / 持久 PAT。
- **缺口实测**：写报告前，源码（`*.cs`）与 `docs/` 对 `OAuth|oauth2|openid-configuration|Personal Access|API Key|apiKey|OpenAPI|Swagger|webhook` **0 命中**（本报告不计）；无 OpenAPI/Swagger 文件；无 `Dockerfile`/`docker-compose`；`HMCL`/`PCL2` 在 docs 中 0 命中，只有 authlib-injector 1.2.8 实测记录（`docs/API.md:289`）与自有客户端（`Getting-Started.md:114`）。
- **CORS/限流/审计现状**：`Access-Control-Allow-Origin: *`、Allow-Headers 冻结为 `Content-Type, Authorization`（`03:16,38`）；只有 4 条登录/改密 POST 有限流（`RateLimitOptions.cs:28-34`、`03:154`），无通用 API 配额；审计字段只有 `At,Method,Path,Status,Ms,Ip,Action,Result`（`AuditStore.cs:25-26`），**无调用方/应用身份**。
- **已有开发者文档**：`docs/wiki/Development.md`（加功能/插件接口速查/硬约定）、`docs/PANEL.md`（面板功能模板）、`docs/wiki/API.md`（v2 端点、错误码、限流、i18n）；但这是**内部实现者导向**，缺少“外部集成者从零接入”的一页。
- **权威入口冲突（新发现，需修）**：根 `README.md:32` 仍称 `docs/API.md`“服务端 ↔ 客户端协议契约（唯一权威）”，`docs/wiki/README.md:9` 称其“最权威”；但 `docs/API.md:1-4` 已标 **v0.1 历史契约已归档**、v2 以 `03` 为准；`docs/wiki/API.md:10` 同时指向两者；`docs/wiki/Development.md:64` 仍写“旧 A1 尚未在 v2 复跑”（早已 465/0/3）。外部开发者会查错契约。

## 2. A) 现在值得做（2 条，均为最小文档切片，无新运行时契约）

### A1 [P1·M] 外部 Integrator Guide + 权威入口清理
- **类型**：文档 / 对接契约；**是否需新契约：否**（不新增端点、不改令牌、不改状态码）。只写文档 + 修指向。
- **必须覆盖（证据见上）**：
  1. **公开面边界**：Yggdrasil 10 端点 + `/api/v1` A 级（20 行）是稳定面；`/api/v1/admin/*`（37 功能、B 级）、`/panel/*`、插件 SDK 是内部/面板面，**不作为第三方稳定 API**（`03:101-109`）。明确“不提供根 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`；不要再等根别名”（`README.md:156`、`docs/wiki/API.md:12`）。
  2. **Yggdrasil/authlib-injector 与第三方启动器边界**：支持 authlib-injector 的启动器（HMCL/PCL2 以其自身版本为准）填**服务端根地址**，由 ALI 头自动发现 `/api/yggdrasil/`；注入 `-javaagent:authlib-injector.jar=<根地址>`；`skinDomains ["*"]`；`hasJoined/join` 语义；**本项目只在 docs/API.md:289 记录 authlib-injector 1.2.8 实测，未做 HMCL/PCL2 实机矩阵**——guide 必须如实标注“协议层面兼容，未逐版本实测”，不要把未测说成已支持。自签 HTTPS 需导入信任/或反代受信证书；离线模式未知用户名自动注册、离线 UUID 恒定。
  3. **令牌生命周期与吊销**：玩家令牌来自 `/api/v1/auth/login` 或 Yggdrasil `authenticate`，二者共享、可直接互用（`03:94`）；**内存态、重启全部失效、无 scope、无 expiry**；管理员令牌 TTL `adminTokenMinutes`；`logout`/Yggdrasil `invalidate`/改密/重置/踢人的吊销语义；401 必须重新登录。这是对接者最容易踩的坑，现状只有内部 seed 文档说明。
  4. **错误、语言、CORS、限流**：错误码只认 `code`、message 可按 `X-XYL-Lang`/`Accept-Language` 变化；`Access-Control-Allow-Headers` 不含 `X-XYL-Lang`；只有 4 条路径有登录限流、无通用配额；429 带 `Retry-After`。
  5. **版本/弃用**：`/api/v1` 只增不改、错误码 append-only；当前**没有**公开的弃用/日落政策（`03` §3 只是团队内部变更流程；`Deprecation`/`Sunset` 0 命中）；在 guide 中给出“默认 additive、破坏性变更走新主版本/提前公告”的最小政策，注明由 lead 确认。
- **文档范围**：新增 `docs/wiki/Integration.md`（或 `docs/INTEGRATION.md`，需定位置），从 README、wiki `_Sidebar`、`docs/wiki/API.md` 链接；修正 `README.md:32`、`docs/wiki/README.md:9`、`docs/wiki/API.md:10`、`docs/wiki/Development.md:64` 的权威指向（全部指向 `03` 为 v2 字段最终出处 + 新 guide）。
- **价值/工作量**：消除“查旧 v0.1 契约、以为 37 管理接口是公开 API、不知道重启后 token 失效、以为 HMCL/PCL2 已测”四类对接事故；**S/M**（1–2 天文档，不需改代码）。风险：文档与实现漂移（03 为规范，guide 只做入口/边界）；不要承诺未实测的 launcher 版本。
- **对口**：文档负责人（lead/w05）+ 平台插件负责人（Yggdrasil/令牌事实）+ QA（launcher 实测口径）；launcher 实机矩阵如需宣称支持另立 B。

### A2 [P2·M] OpenAPI 3.1 + 示例（只覆盖 A 级公开面）
- **类型**：文档/机器可读契约；**是否需新契约：否**（描述既有 A 级 + Yggdrasil；不改行为、不加端点）。`03` 仍是规范，OpenAPI 是派生入口。
- **范围**：`docs/openapi.yaml`（或 `docs/api/openapi.json`），含 20 行 `/api/v1` A 级 + Yggdrasil 10 端点 + `/skins/{uuid}.png`；securitySchemes：Bearer（玩家/管理员）、Yggdrasil 原生错误体；每端点至少一个成功/失败示例；语言协商头作为可选参数说明；**不包含** `/api/v1/admin/*`、`/panel/*`、插件内部路由。`panel` 管理面要进 spec 必须等“对外管理 API”产品决策。
- **价值**：第三方工具/启动器/监控可用机器规格生成客户端、校验字段；同时把“哪些是公开面”钉死。现状：`docs/wiki/API.md` 是可读表但不是 OpenAPI；全仓无 OpenAPI 文件。
- **风险/工作量**：**S/M**。风险是“第二份事实源”漂移——在文件头和 README 写明“`03` 规范、OpenAPI 派生；契约改动必须同步”，并可在后续 tests/ 加一个路径清单对比；不要一开始就把 37 个管理接口全写进去（会变成大工程，且与 B 级内部定位冲突）。
- **对口**：文档负责人 + 平台/App 路由维护者（`03` §1.3 + YggdrasilRoutes 对表）。

## 3. B/C 逐项评估（按要求点名协议/标准；A 中未列者均不进入 now）

| 项 | 结论 | 证据 / 理由 | 量级 | 对口 |
|---|---|---|---|---|
| **OAuth2 Authorization Code + PKCE（RFC 7636）** | **B·产品决策** | 当前无授权服务器、客户端注册/redirect URI、consent 页面、scope、持久 auth code/refresh token；玩家/Yggdrasil 共用内存表、管理员 TTL 表（`AccountsCore.cs:19,87-89`、`AdminAuthCore.cs:13,21,100`）。这会是独立授权服务器工程，且不替代 Yggdrasil（启动器仍走 authlib-injector）；做之前须先定“是否要做第三方应用平台” | L | 产品/lead + 平台 + 安全 |
| **Device Authorization Grant（RFC 8628）** | **B（OAuth2 之后）** | 适合 CLI/无浏览器设备，但需要 device_authorization/polling、客户端注册与 scope；当前无任何 OAuth2 基础设施 | M/L | 平台 + 产品 |
| **Refresh token rotation** | **B** | 当前玩家令牌无 expiry/无 refresh；管理员令牌 TTL 不续期；Yggdrasil `refresh` 会吊销旧 accessToken 再发新 token（`YggdrasilRoutes.cs:163-174`），那是协议内轮换，不是 OAuth2 refresh；持久 refresh + 重用检测是 OAuth2 的一部分 | M | 平台 + 安全 |
| **Revocation（RFC 7009）** | **B（随 OAuth2）** | 已有自定义吊销：`/api/v1/auth/logout`、Yggdrasil invalidate/signout、改密/重置/踢人；无 RFC 7009 标准端点。无 OAuth2 时加标准端点价值低 | M | 平台 + 安全 |
| **Introspection（RFC 7662）** | **B/C** | 没有第三方 resource server；introspection 需要 client 认证和 scope 语义；本地单实例场景可先不做 | M | 平台 + 安全 |
| **Scope 模型** | **B·前置决策** | 令牌记录无 scope 字段（`AccountModels.cs:12-13`）；所有用户令牌=全量用户权限，管理员令牌=全量管理权限。PAT/OAuth2/配额/审计身份都以 scope 为前提；建议先定义公开 scope（如 user:read / messages:read / skin:write / admin:read）再谈 token 类型 | M | 产品 + 安全 + 平台 |
| **OIDC discovery（`/.well-known/openid-configuration`）** | **C·明确排除（v1/v2）** | XYL 是 Minecraft Yggdrasil 认证服务，不是通用 OIDC IdP；现有 `/api/yggdrasil/` 元数据是 authlib-injector 的发现入口。提供 OIDC discovery 会承诺 issuer/sub/claims/consent 等一套并不存在的能力；若未来做 OAuth2，应使用 RFC 8414 `/.well-known/oauth-authorization-server`，仍不必 OIDC | —（若误做 L） | 产品/lead |
| **Personal Access Token / API Key** | **B·产品决策** | 现状：玩家/管理员令牌内存态、全量权限、无 expiry/scope，重启全失效；PAT 需要持久（建议仅存哈希）数据文件、过期/轮换、范围校验、创建/吊销自助入口、审计标识。`/user` 正在 task-63 扩展，PAT UI 不能与其抢写；且当前玩家 API 只有 me/密码/皮肤/消息（`03:50-94,152`），PAT 的可用面有限。若产品要“自动化/第三方用户态访问”，先定 scope 与数据模型，再做只读 admin 或 user PAT；静态明文 API Key 不建议 | M/L | 产品 + 安全 + 平台/面板 |
| **OpenAPI 3.1 + 示例** | **A2** | 见 §2；无现成 spec（grep 0） | S/M | 文档 + 平台/App |
| **开发者文档/示例插件/SDK 指南** | **A1（外部 guide）/ B（可运行示例插件、SDK 参考）** | 已有 `Development.md`/`PANEL.md`（内部加功能、插件接口速查是够用的）；无独立“外部集成指南”；无可运行 sample plugin 项目；v1 不开放第三方插件（`00 N3`、`Security-and-Deployment.md:142`），示例插件应等 v2 drop-in 设计，不要给 v1 制造“可装第三方”的错觉 | A1=S/M；示例=B/M | 文档 + 插件宿主/平台 |
| **Yggdrasil/authlib-injector 与 HMCL/PCL2** | **A1（边界文档）；B（实机矩阵）** | 协议层面由 authlib-injector 复用；已有记录仅 authlib-injector 1.2.8（`docs/API.md:289`）和自有客户端，无 HMCL/PCL2 实机证据。服务端无需为 launcher 新增根别名或私改协议。实机测试需外部 launcher/网络，作为 B 验证项更合适 | A1=S/M；B=S/M | 文档 + QA/lead |
| **Webhook / 事件** | **B** | 无事件总线/订阅/投递/重试/HMAC/SSRF allowlist；现有 audit/log 是内部留痕，不是对外事件流。做起来是独立工程，且需开发签名/重试/退避/停用；先有对接者需求与 scope 再议 | L | 产品 + 平台/安全 |
| **API 版本/弃用策略** | **A1（写最小政策）** | `/api/v1` 只增不改，错误码 append-only；但只有 `03` §3 的内部变更流程，没有公开 deprecation/sunset 约定；grep `Deprecation\|Sunset` 0 命中。先在 guide 写“additive 默认、破坏性走新主版本/提前公告、Yggdrasil 依协议”即可；无需新建 v2 | S | 产品/lead + 文档 |
| **速率限制/配额** | **B** | 只有 4 条登录/改密 POST 共用桶（`RateLimitOptions.cs:28-34`）；无通用 API 配额/按 token 配额。第三方自动化需要 429 语义与配额管理；加通用配额是 B 级安全改动，需避免误伤面板/A1（`03` 变更流程） | M | 安全 + 平台 |
| **CORS/CSRF/审计** | **现状维持；审计身份 B** | CORS `*` + `Authorization`、无 credentials（`03:16,38`）；当前 Bearer/localStorage 模型下无传统 Cookie CSRF，CORS 不追加 `X-XYL-Lang` 是冻结决定；若未来 OAuth2/Cookie 才需 state+PKCE+CSRF。审计记录只有 ip/action/result，无 actor/app（`AuditStore.cs:25-26`），PAT/OAuth 前需补调用方身份 | 审计 M；CORS 不改 | 安全 + 平台 |
| **沙箱/演示环境** | **B（低优先）** | 无 Docker/Compose；`tests/README.md:22,78` 的“临时部署目录 + 先 A2 后 A1”是当前事实沙箱；可做一键 demo/seed 脚本，但需处理数据隔离/测试账号/网络；不是对接契约缺口 | M | QA/lead |

> OAuth2 的机器对机器场景（client credentials）如要做，也属于上述“授权服务器/客户端注册/scope”决策，不单列为 now；在决策前不要用静态明文 key 代替。

## 4. C) 明确排除项

- **用 OAuth2/OIDC 取代或挂在 Yggdrasil 路径上**：排除；Minecraft 启动器与 authlib-injector 依赖 Yggdrasil/ALI 语义，不能换协议。
- **`/.well-known/openid-configuration` / OIDC IdP 能力**：v1/v2 排除（见 §3）。
- **恢复根路径 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`**：lead 已拍板不做；第三方按 ALI 用前缀，不要为旧启动器加别名（`README.md:156`）。
- **把 37 个 `/api/v1/admin/*` 写进对外稳定契约/OpenAPI**：排除；它们是 B 级管理面/面板内部面（`03:101-109`），公开管理 API 需单独产品/安全决策。
- **第三方插件市场/签名沙箱/drop-in 自动加载**：v1 明确不做（`00 N3`、`01 §5`）；示例插件不得暗示 v1 支持外装。
- **v1 改用 Cookie 会话/CSRF 防护**：`03:104` 已定 v1 不做、v2 才考虑 HttpOnly Cookie；当前 Bearer 模型维持。
- **为少量对接者立即做 Webhook/通用配额/PAT**：排除出 now；进 backlog/产品决策（§3）。

## 5. D) 饱和判断

**MORE**（未饱和）：A1（外部 Integrator Guide + 权威入口清理）与 A2（OpenAPI 3.1 公开面）都是**无新运行时契约、可立即实施**的文档切片，直接补 R4 漏掉的对接开发者视角。OAuth2 全套（含 RFC 7636/8628/7009/7662、refresh rotation、scope）与 OIDC、PAT、Webhook、通用配额属产品决策/大工程，不能混进 A；建议先做 A1/A2，再按真实对接需求决定是否启动 OAuth2 或 PAT。

## 6. 本轮未做（只读边界）

- 未运行构建/服务/门禁；未改源码、gaps、docs、tests、build 产物；未执行 git；仅写本文件。
- 未实际获取 HMCL/PCL2；第三方启动器边界只基于仓库证据（authlib-injector 1.2.8 记录、ALI/协议实现），不宣称已实机验证。
