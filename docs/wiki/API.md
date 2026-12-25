# API

> 适用于 **v2 服务端**（`XingYu-Launcher-Server/`，v0.2.0）。协议分两套，**响应格式完全不同**，不要混：

| 前缀 | 格式 |
|---|---|
| `/api/v1/*` | 统一信封 `{"ok":true,"data":...}` / `{"ok":false,"error":{"code","message"}}` |
| `/api/yggdrasil/*` | **Yggdrasil 原生 JSON，不套信封**；`204` 表示"无结果/成功无正文" |

- **字段级契约（v2 权威）**：设计基线 `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`（A/B 级最终出处）；OpenAPI 描述见 [`docs/openapi/xyl-v2.yaml`](../openapi/xyl-v2.yaml)（v2，如与 03 冲突以 03 为准）。仓库 `docs/API.md` 为 **v0.1 历史契约**（已归档，仅作旧字段对照，顶部有 v2 差异横幅）。
- 本页只给索引与最容易踩的约定。**第三方启动器（HMCL/PCL2 等）接入步骤见 [Third-Party Launchers](Third-Party-Launchers)**（Yggdrasil 基址/ALI/authlib-injector、令牌/皮肤/错误、不可行边界与 curl 验证清单）；**外部对接总览（公开/内部面、认证模型与 OAuth2 评估、CORS/限流、版本政策）见 [Integrator Guide](Integrator-Guide)**。
- **前缀注意**：v2 只有 `/api/yggdrasil/*` 前缀，**不提供**旧客户端的根路径 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`；新旧客户端/服务端不交叉兼容。

---

## `/api/v1` 核心端点

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/health` | 健康检查：`{"ok":true,"data":{"server":"xyl","version":"0.2.0","uptimeSec":n}}`（version 随发布变） |
| POST | `/api/v1/auth/login` | 账号登录。**用户名不存在会自动注册**（离线服语义）；返回 `token/uuid/username/accessToken/userType` |
| GET | `/api/v1/auth/me` | 当前身份（Bearer 用户令牌） |
| POST | `/api/v1/auth/logout` | 登出 |
| POST | `/api/v1/user/password` | 用户自助改密（成功后该用户全部令牌失效） |
| GET | `/api/v1/meta/versions` | 版本清单（platform 代理 Mojang，`url` 已重写指向本服务；缓存 `cache/` 由 platform 经 `IStore` 自管） |
| GET | `/api/v1/meta/version/{id}` | 单版本 JSON（按 id 缓存；不存在 404） |
| GET | `/api/v1/status` | 公开状态（免鉴权） |
| GET | `/api/v1/notice` | 公开公告（免鉴权） |
| GET | `/api/v1/admin/features` | 已装配功能清单（**管理令牌必需**；完整 37 条 id/title + 只读字段 `tier/depends/version`；插件停用/缺失时其功能不列入） |
| POST | `/api/v1/admin/login` | 管理员登录签发令牌（TTL `adminTokenMinutes`，改密吊销全部） |
| GET | `/api/v1/admin/stats` · `/api/v1/admin/users` · `POST /api/v1/admin/reset` · `POST /api/v1/admin/kick` | 平台·accounts 管理原语（管理令牌必需） |
| GET/POST | `/api/v1/user/skin` · `POST /api/v1/user/skin/delete` | 玩家自助皮肤上传/删除（用户令牌；**默认关闭**，`skinupload.json` 未配置 = 上传 403 `FEATURE_DISABLED`；删除不受开关限制；每日配额默认 3，超限 429 `TOO_MANY_UPLOADS`） |
| GET | `/panel/nav` | 导航数据（免鉴权）：`{"ok":true,"data":{"items":[{group,href,label,owner}],"fixed":[{href,label}]}}`；功能页由 `panel.js` 客户端渲染 |
| GET | `/panel/asset/{owner}/{file}` | 静态资产派发（`owner ∈ {wwwroot} ∪ 插件 id`；穿越/未登记 404） |

管理端点（`/api/v1/admin/*`）由各面板功能自行注册，清单见 [Panel Features](Panel-Features) 与 03 §4.2。

### /api/v1/admin/plugins（v2 新增，管理令牌必需）

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/admin/plugins` | 插件清单：`{"ok":true,"data":{"count":n,"plugins":[{id,name,version,tier,enabled,status,depends,rootDirectory,entry,packageName,packageKind,sha256,loadedAt,lastError,canToggle,routeCount,pageCount,recentLogs,lastLog,aLevelEndpoints}]}}` |
| POST | `/api/v1/admin/plugins/reload` · `/enable` · `/disable` | 请求体 `{"id":"<pluginId>","confirm":true?}`（`confirm` 仅 disable 用）；成功 `{"ok":true,"data":{"id","action","message"}}` |

错误：`BAD_REQUEST`(400，JSON 缺 id 等)、`NOT_SUPPORTED`(400，T1/T2 或此类操作不支持)、`NOT_FOUND`(404)、`UNAUTHORIZED`(401)、`CONFIRMATION_REQUIRED`(409，停用 A 级属主未确认；message 列出受影响端点，随后带 `confirm:true` 重试)。

- **v1 仅 T3 可启用/停用/重载**（T1/T2 为宿主必需包）；重载 = 影子路由表原子切换（零 404 窗口），失败保留旧版；停用后该插件路由 404。
- **A 级属主**（`feat.content`→`/api/v1/notice`、`feat.tools`→`/api/v1/status`、`feat.admin`→`/api/v1/user/skin`、`/api/v1/user/skin/delete`）停用需二次确认；确认后重启跳过其 A 级启动校验；这些插件缺包/损坏/对应路由缺失 = 宿主启动失败。

### 错误码（append-only）

- 基础（冻结）：`BAD_REQUEST`(400)、`BAD_CREDENTIALS`(401)、`UNAUTHORIZED`(401)、`NOT_FOUND`(404)、`UPSTREAM_ERROR`(502)、`INTERNAL`(500)。
- 扩展（SDK `ErrorCodes` + App 使用的 `CONFIRMATION_REQUIRED`）：`FORBIDDEN`、`ACCOUNT_BANNED`、`ACCOUNT_BLOCKED`、`REGISTRATION_CLOSED`、`FEATURE_DISABLED`、`USER_EXISTS`、`ALREADY_EXISTS`、`CONFIRM_MISMATCH`、`PAYLOAD_TOO_LARGE`(413)、`TOO_LARGE`、`TOO_MANY_ENTRIES`、`RATE_LIMITED`(429，带 `Retry-After`)、`TOO_MANY_UPLOADS`(429)、`LIMIT_REACHED`、`BUSY`(409)、`CONFLICT`(409)、`AMBIGUOUS`(409)、`CONFIRMATION_REQUIRED`(409)、`STORE_FAILED`、`MAINTENANCE`(503)、`NOT_SUPPORTED`(400)、`METHOD_NOT_ALLOWED`(405)。
- 旧码语义不变；客户端只认 `code`，不要依赖 `message` 文本（`message` 可随界面语言本地化，`code` 不变）。

---

## Yggdrasil 端点（`/api/yggdrasil/*`）

| 方法 | 路径 | 成功 | 失败 |
|---|---|---|---|
| GET | `/api/yggdrasil/` | 200 元数据（`meta` / `skinDomains`） | — |
| POST | `/api/yggdrasil/authserver/authenticate` | 200 `accessToken`/`clientToken`/`selectedProfile` | 403 `ForbiddenOperationException` |
| POST | `/api/yggdrasil/authserver/refresh` | 200 新令牌 | 403 |
| POST | `/api/yggdrasil/authserver/validate` | **204** | 403 |
| POST | `/api/yggdrasil/authserver/invalidate` | **204**（恒成功） | — |
| POST | `/api/yggdrasil/authserver/signout` | **204** | 403 |
| GET | `/api/yggdrasil/sessionserver/session/minecraft/profile/{uuid}` | 200 角色信息 | 角色不存在 → **204**（不是 404） |
| POST | `/api/yggdrasil/sessionserver/session/minecraft/join` | **204** | 403 |
| GET | `/api/yggdrasil/sessionserver/session/minecraft/hasJoined` | 200 | **204** |
| POST | `/api/yggdrasil/api/profiles/minecraft` | 200 数组 | 400 |

- 已知端点的错误方法返回 405（`MethodNotAllowedException`，由 platform 的 `Pre` 钩子统一处理；路径参数端点也由 Pre 按前缀接管）。
- **错误体**（原生，不套信封）：

```json
{"error":"ForbiddenOperationException","errorMessage":"Invalid token."}
```

**元数据**（`implementationVersion` 随发布为当前版本）：

```json
{
  "meta": {"serverName":"XYL","implementationName":"xyl-server",
           "implementationVersion":"0.2.0","feature.non_email_login":true},
  "skinDomains": ["*"]
}
```

`feature.non_email_login: true` 必须为 true——本项目的账号就是角色名，不是邮箱。

---

## 最容易踩的三条

### 1. ALI（API 地址指示）

所有 **HTML 页面**响应带：

```
X-Authlib-Injector-API-Location: /api/yggdrasil/
```

所以注入地址只填**根地址**也能用：

| 注入地址 | 结果 |
|---|---|
| `http://host:7010/api/yggdrasil/` | 直接命中 |
| `http://host:7010/` | injector 读 ALI 头 → 自动转 `/api/yggdrasil/` |

**只给 HTML 页面加**。`/api/yggdrasil/*`、`/api/v1/*` 的 JSON 响应不加——规范规定"ALI 指向自身会被忽略"，
加了反而可能干扰解析。（启动器地址栏仍建议只填根地址，不要带 `/api/yggdrasil/` 后缀。）

### 2. 账号与角色的映射

一个账号对应一个角色：角色名 = 用户名，角色 UUID = **离线 UUID**
（`UUID.nameUUIDFromBytes("OfflinePlayer:"+name)`）。这样与离线验证系统双向兼容，不丢存档数据。

推论：**改名等于换号**（UUID 会变）。

### 3. 皮肤

玩家有皮肤时，`profile` 会返回 `properties`（base64 后的 textures JSON）：

```json
{"id":"...","name":"Steve",
 "properties":[{"name":"textures","value":"eyJ0aW1lc3RhbXAiOi4uLn0="}]}
```

解码后：

```json
{"timestamp":1797242891426,"profileId":"...","profileName":"Steve",
 "textures":{"SKIN":{"url":"http://host:7010/skins/<uuid>.png"}}}
```

- 无皮肤的玩家 `properties` 仍是 `[]`（不引入回归）
- 模型 `slim` 时额外带 `"metadata":{"model":"slim"}`
- 本项目**不对属性签名**，所以不带 `signature` 字段（规范允许省略）
- 纹理由本服务直接提供：`GET /skins/{uuid}.png`（`Cache-Control: public, max-age=60`，缺失 404）
- 皮肤上传 API 已实现：玩家自助 `GET/POST /api/v1/user/skin`、`POST /api/v1/user/skin/delete`（默认关闭，`/admin/skinupload` 控制开关/配额）；管理员侧 `/admin/skins`、`/admin/skinpool`。写读统一 `skins/{uuid 无横线}.png`。

---

## 令牌共享

`/api/v1/auth/login` 与 `/api/yggdrasil/authserver/authenticate` **共用同一套令牌表**：
界面登录拿到的 token 可以直接当 MC 的 `--accessToken` 用，吊销语义在两套 API 之间一致。

---

## 限流与 i18n

- 登录失败限流：4 条 POST 路径（`/api/v1/auth/login`、`/api/v1/admin/login`、`/api/yggdrasil/authserver/authenticate`、`/api/v1/user/password`）按 IP 共用桶；响应状态 ≥400 且 ≠429 计失败，成功清桶；达到阈值 → 429 + `Retry-After`（`/api/v1/*` 信封 `RATE_LIMITED`，`/api/yggdrasil/*` 为原生 Yggdrasil 错误体）。
- i18n：界面语言默认 `zh-CN`、显式切换；**不改变 API 契约**——路径、方法、状态码、信封结构、错误码 `code` 均不变，`error.message` 可本地化。
- 错误文案语言协商（N1 Phase 0）：默认 `zh-CN`；`X-XYL-Lang`（zh-CN/en，前缀归一）→ `Accept-Language`（按 q）→ zh-CN；不受支持的 `X-XYL-Lang` 回落 `Accept-Language`。只本地化 `error.message`（与 429 的 Yggdrasil `errorMessage`），`error.code`/状态码/信封不变；Yggdrasil 协议 `error` 保持英文；CORS `Access-Control-Allow-Headers` 仍为 `Content-Type, Authorization`（不含 `X-XYL-Lang`）。已覆盖 Web 管线 404/500/429、宿主内建（含插件操作）、Platform 账号/皮肤路由、Feat.Admin 部分 401、6 插件管理员 401（Security/Observe/Data/Tools/Content、Ops；R3b 终验）；插件内其它非管理员 401/403/503 文案未逐条审计（以实现为准）。详见设计 03 §1.1。
