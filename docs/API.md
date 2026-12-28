# XYL 项目 · 内部协议契约 v0.1

> ⚠️ **v0.1 历史契约（已归档）** —— 本文是旧版 v0.1.x 服务端（`src/server-cs/`，已 deprecated）与客户端之间的字段级契约，保留作历史参考与兼容性对照。
> **v2 服务端（v0.2.0，权威实现：`XingYu-Launcher-Server/`）的契约基线见 `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`**（配套 01/04/05/06/07 与 `XingYu-Launcher-Server/README.md`；当前实现以 03 与源码为准）。
>
> 阅读 v2 时请以以下差异为准（**与本文冲突处一律以 v2 03/实现为准**）：
> - **传输**：v2 支持 **HTTPS / TLS 1.2**（`7011`，`allowLegacyTls=false` fail-closed；`--gen-cert`），默认仍只监听 `127.0.0.1`；不再是"仅明文 HTTP"。本文 §0 的「传输：HTTP/1.1，明文」仅描述 v0.1。
> - **版本**：health 与 Yggdrasil 元数据的 `version` / `implementationVersion` 为 **`0.2.0`**（本文示例中的 `0.1.0` 为历史值）；health 为统一信封 `{"ok":true,"data":{"server":"xyl","version":"0.2.0","uptimeSec":n}}`。
> - **错误文案语言协商（v2 新增）**：默认 zh-CN；`X-XYL-Lang` → `Accept-Language`（按 q）→ zh-CN；`error.code` / HTTP 状态码 / 信封结构不变；Yggdrasil 协议 `error` 字段保持英文，仅 429 的 `errorMessage` 随语言；CORS `Access-Control-Allow-Headers` 仍冻结为 `Content-Type, Authorization`（不含 `X-XYL-Lang`）；覆盖范围与缺口见 03 §1.1。
> - **登录限流（v2）**：4 条受保护 POST 路径共用按 IP 桶；失败 = 响应状态 ≥400 且 ≠429；429 + `Retry-After`；桶与阈值（`MaxFailures` / `WindowSeconds`）落盘 `ratelimit.json`（重启恢复）。
> - **插件与宿主（v2 新增）**：`/admin/plugins`、`GET /api/v1/admin/plugins`、`POST /api/v1/admin/plugins/{reload,enable,disable}`（仅 T3 可启停重载；A 级属主停用未确认 → 409 `CONFIRMATION_REQUIRED`，确认带 `confirm:true`）；`/auth/login` 是**玩家登录**，管理员登录在 `/admin` 卡片（`POST /api/v1/admin/login`）；`/admin` 始终注册。
> - **日志留存**：日志仍在部署根 `server-yyyyMMdd.log`；`server.json` 的 `logRetentionDays` 控制留存（默认 30；0=永久；负数/非法回退 30+WARN）。
> - **数据**：`audit.jsonl` 行尾追加 sha 链（容忍旧无链行与回滚 trailing legacy）；`plugins/`、`plugins-state.json`、`ratelimit.json` 为 v2 新增；`cache/` 由 platform 经 `IStore` 自管。皮肤上传 API（`/api/v1/user/skin*`）已实现（本文 §8.2 已有）。
> - **Yggdrasil 前缀**：v2 仅 `/api/yggdrasil/*`（与本文 2026-12-10 迁移后一致）；**不提供根路径 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`**；新旧客户端/服务端不交叉兼容。
> - 其他 v2 契约（A 级冻结集、B 级路由全表、`/panel/nav`、`/panel/asset`、health 信封、i18n 等）见 v2 03 文档；本文其余字段与语义在 2026-12-10 迁移后与 v2 大体兼容，可作对照。

> 本文档是 **v0.1 时期 Server 端与客户端之间的契约**。两端实现必须完全服从本文档，
> 不得自行增删字段或改变语义。任何变更须先改本文档并通知对方。

## 0. 基本约定

| 项 | 值 |
|---|---|
| 传输 | HTTP/1.1，明文，绑定 `127.0.0.1`（**v0.1 历史**；v2 支持 HTTPS/TLS 1.2，见顶部横幅） |
| 默认端口 | `7010` |
| 字符编码 | 请求与响应正文统一 UTF-8，无 BOM |
| Content-Type | 请求 `application/json`；响应 `application/json; charset=utf-8` |
| 认证方式 | `Authorization: Bearer <token>` |

### 统一响应信封

**成功**

```json
{ "ok": true, "data": { } }
```

**失败**

```json
{ "ok": false, "error": { "code": "STRING_CODE", "message": "人类可读说明" } }
```

错误码表：

| code | HTTP | 含义 |
|---|---|---|
| `BAD_REQUEST` | 400 | 请求体不是合法 JSON，或缺必需字段 |
| `BAD_CREDENTIALS` | 401 | 用户名或密码错误 |
| `UNAUTHORIZED` | 401 | token 缺失、格式错或已失效 |
| `NOT_FOUND` | 404 | 路径或查询对象不存在 |
| `UPSTREAM_ERROR` | 502 | 访问 Mojang 元数据失败 |
| `INTERNAL` | 500 | 服务端内部错误 |

> 无论成功失败，响应都必须带 `Content-Length` 与 `Connection: close`。
> 非 `OPTIONS` 请求一律**不得**依赖 keep-alive。

### CORS

所有响应统一附加：

```
Access-Control-Allow-Origin: *
Access-Control-Allow-Headers: Content-Type, Authorization
Access-Control-Allow-Methods: GET, POST, OPTIONS
```

`OPTIONS` 请求返回 `204` + 上述头，无正文。

---

## 1. 健康检查

```
GET /api/v1/health
```

**200**

```json
{ "ok": true, "data": { "server": "xyl", "version": "0.1.0", "uptimeSec": 12 } }
```

---

## 2. 登录

```
POST /api/v1/auth/login
```

请求：

```json
{ "username": "Steve", "password": "hunter2" }
```

校验规则：`username` 长度 3–16，仅允许 `[A-Za-z0-9_]`；`password` 长度 1–64。

**200**

```json
{
  "ok": true,
  "data": {
    "token": "64位小写hex",
    "uuid": "8-4-4-4-12 带横线小写",
    "username": "Steve",
    "accessToken": "同 token",
    "userType": "legacy"
  }
}
```

- `uuid` **必须**按 Java `UUID.nameUUIDFromBytes(("OfflinePlayer:" + username).getBytes(UTF_8))` 算法生成，
  即 MD5 后置位：`b[6] = (b[6] & 0x0f) | 0x30`，`b[8] = (b[8] & 0x3f) | 0x80`。
  这决定玩家在 MC 存档里的身份，算错会导致存档玩家数据丢失。
- `token`/`accessToken` 用于离线模式启动参数，由服务端随机生成，重启后失效即可。
- 首次出现的用户名**自动注册**（离线模式语义），已知用户名则校验密码。

**401**：`BAD_CREDENTIALS`

---

## 3. 注销 / 当前身份

```
POST /api/v1/auth/logout      Authorization: Bearer <token>
GET  /api/v1/auth/me          Authorization: Bearer <token>
```

`logout` → `{ "ok": true, "data": { "loggedOut": true } }`
`me` → `{ "ok": true, "data": { "username": "Steve", "uuid": "...", "issuedAt": 1700000000 } }`

无有效 token → **401** `UNAUTHORIZED`

---

## 4. 版本元数据（服务端代理 Mojang）

### 4.1 版本清单

```
GET /api/v1/meta/versions
```

服务端负责向上游 `https://piston-meta.mojang.com/mc/game/version_manifest_v2.json`
取数据并缓存（建议 10 分钟），**并把每个版本条目里的 `url` 重写为本服务地址**，
使客户端无需直连 Mojang。

**200**

```json
{
  "ok": true,
  "data": {
    "latest": { "release": "1.20.1", "snapshot": "23w31a" },
    "versions": [
      {
        "id": "1.20.1",
        "type": "release",
        "url": "http://127.0.0.1:7010/api/v1/meta/version/1.20.1",
        "time": "2023-06-12T12:00:00+00:00",
        "releaseTime": "2023-06-12T12:00:00+00:00"
      }
    ]
  }
}
```

`versions` 保持上游原有顺序（新→旧）。建议只保留最近 40 条以减小体积。

上游失败时 **502** `UPSTREAM_ERROR`。

### 4.2 单版本详情

```
GET /api/v1/meta/version/{id}
```

返回**上游 version json 的原文**（不套信封，因为客户端要按 Mojang 官方格式解析）。
但必须以 `{ "ok": true, "data": { ...上游 json... } }` 包裹，便于统一错误处理。

关键字段客户端会用到：`id`、`mainClass`、`assetIndex.id`、`assets`、`libraries[]`、
`downloads.client.url/sha1/size`、`javaVersion.majorVersion`、`arguments`（或旧版 `minecraftArguments`）。

按 `id` 永久缓存到 `cache/version_{id}.json`。不存在该版本 → **404** `NOT_FOUND`。

---

## 5. 端口与配置

服务端读取同目录 `server.json`（可选，缺失则用默认值）：

```json
{ "port": 7010, "bind": "127.0.0.1" }
```

---

## 6. 客户端 ↔ 页面 的 RPC 约定（客户端内部，但页面与 native 都须遵守）

页面通过 CEF message router 发起调用，`window.cefQuery` 的 `request` 为 JSON 字符串：

```json
{ "id": 1, "path": "/api/v1/auth/login", "method": "POST", "body": { "username": "Steve", "password": "x" } }
```

- `id`：页面自增整数，用于匹配响应
- `path`：上述 HTTP 接口路径
- `method`：`GET` | `POST`，缺省 `GET`
- `body`：对象，`GET` 时忽略
- native 侧自动附带 `Authorization: Bearer <本地保存的 token>`

native 通过 `onSuccess(响应正文JSON字符串)` / `onFailure(错误码, 错误信息)` 返回。
页面拿到的是**服务端原始响应正文**（即上面的统一信封），由页面自行解析 `ok` 字段。

> 采用 RPC 而非页面直连 HTTP 的原因：`xyl-app://` 是 secure scheme，
> 页面内直接 `fetch("http://...")` 会被 Chromium 按混合内容策略拦截。

---

## 7. 游戏资源下载：客户端直连，不经服务端代理

**实测结论（2026-12-07，本机 Windows 7 SP1）**

| 协议栈 | TLS 1.2 | 结论 |
|---|---|---|
| WinHTTP (`winhttp.dll` 6.1.7600) | ❌ 12175 | **不可用于 https 下载** |
| WinINet (`wininet.dll`) | ✅ | 实测 280945 字节成功落盘 |
| .NET / PowerShell | ✅ | 仅用于开发期脚本 |

因此客户端使用 **WinINet** 直连 Mojang 下载
（`piston-data.mojang.com` / `libraries.minecraft.net` / `piston-meta.mojang.com`），
**不经过本服务的 `/api/v1/mc/proxy` 这类代理接口**（该接口不存在，也不需要）。

服务端只负责：登录、账号、版本元数据（小 JSON）。大文件全部由客户端自行下载。

**理由**
1. 客户端直连可复用 Chromium 之外的稳定 TLS 通道，避免 Win7 的 WinHTTP 缺陷；
2. 服务端不必承受 GB 级流量与磁盘缓存压力（本机 D 盘仅 6.9 GB 可用）；
3. 下载失败可在客户端本地重试、断点续传，语义更清晰。

**本地目录布局（客户端自行管理）**

> **v0.1 历史布局**：`<exe目录>/mc/` 是 v0.1 客户端路径；v1 起游戏根改为 `.minecraft/`，v2（S7）客户端产物/运行目录为 `XYLData/{Config,bin,WebUI,Tools,Chromium,Plugins}`（根目录仅 `XYL.exe`）——见 `docs/CLIENT-LAYOUT.md` v2 与根 `README.md`；本节其余为 v0.1 历史对照。

```
<exe目录>/mc/
  versions/<id>/client.jar
  versions/<id>/natives/            # 1.19+ 由 LWJGL 运行时自解压，仅需目录存在
  libraries/<按 Maven 路径>
  assets/indexes/<assetsId>.json
  assets/objects/                   # 可选，本轮不下载（缺失只会失去音效/部分资源）
  instances/<id>/                   # 工作目录（存档、options.txt）
```

Java 运行时：`<exe目录>/testdata/jdk17/...`（开发期）或正式目录
`<exe目录>/runtime/jdk-17/`；本机使用 **Liberica JDK 17**（官方支持 Windows 7）。

---

## 8. Yggdrasil API（外置登录，供 authlib-injector）

> **2026-12-10 路径迁移**：Yggdrasil 全部端点从根路径迁到 **`/api/yggdrasil/`** 前缀下，
> 把根空间让给内置 Web 面板（`/admin`、`/user`、`/auth/login`）。
> **`GET /` 不再返回 Yggdrasil 元数据**（改为 404 或跳面板）。
> 客户端 authlib-injector 的注入地址相应改为 `http://<host>:<port>/api/yggdrasil/`
> （注意结尾斜杠，injector 会对该地址发 `GET` 取元数据）。
> 响应体格式、状态码、错误语义**完全不变**，仅路径加前缀。

客户端启动时注入 `-javaagent:authlib-injector.jar=http://<host>:<port>/api/yggdrasil/`（**v2 客户端内置 jar 在 `XYLData\Tools\authlib-injector.jar`**；第三方启动器可自备 jar，路径按其实际位置），
injector 会把 MC 的认证请求改写为本节列出的路径。**这些路径在 `/api/yggdrasil/` 前缀下**，
且响应是 **Yggdrasil 原生 JSON，不套 `{ok,data}` 信封**。

### 8.1 ALI：API 地址指示（服务发现）

服务端在**所有 HTML 页面**响应上返回：

```
X-Authlib-Injector-API-Location: /api/yggdrasil/
```

因此注入地址也可以只填**根地址**：

| 注入地址 | 结果 |
|---|---|
| `http://<host>:<port>/api/yggdrasil/` | 直接命中 |
| `http://<host>:<port>/` | injector 请求该地址 → 读 ALI 头 → 自动转到 `/api/yggdrasil/` |

实测（authlib-injector 1.2.8）：
```
[INFO] Authentication server: http://127.0.0.1:7010/
[INFO] Redirect to: http://127.0.0.1:7010/api/yggdrasil/      ← ALI 生效
openjdk version "17.0.21.1"
```

约定：
- **只给 HTML 页面加**（`/`、`/admin`、`/user`、`/auth/login`）
- **不要给 JSON 响应加**（`/api/yggdrasil/*`、`/api/v1/*`）——规范规定"ALI 指向自身会被忽略"，加了反而可能干扰
- ALI 用相对路径，便于将来挂到子路径前缀下

| 方法 | 路径 | 成功 | 失败 |
|---|---|---|---|
| GET | `/api/yggdrasil/` | 200 元数据（`meta` / `skinDomains`） | — |
| POST | `/api/yggdrasil/authserver/authenticate` | 200 accessToken/clientToken/availableProfiles/selectedProfile | 403 `ForbiddenOperationException` |
| POST | `/api/yggdrasil/authserver/refresh` | 200 新令牌（clientToken 保持，不含 availableProfiles） | 403 Invalid token. |
| POST | `/api/yggdrasil/authserver/validate` | 204（无正文） | 403 Invalid token. |
| POST | `/api/yggdrasil/authserver/invalidate` | 204（恒成功） | — |
| POST | `/api/yggdrasil/authserver/signout` | 204 | 403 Invalid credentials. |
| GET | `/api/yggdrasil/sessionserver/session/minecraft/profile/{uuid}` | 200 角色信息 | 角色不存在 **204**（不是 404） |
| POST | `/api/yggdrasil/sessionserver/session/minecraft/join` | 204 | 403 Invalid token. |
| GET | `/api/yggdrasil/sessionserver/session/minecraft/hasJoined` | 200 角色信息 | **204** |
| POST | `/api/yggdrasil/api/profiles/minecraft` | 200 数组（仅已存在的名字） | 400 |

**错误体格式**

```json
{"error":"ForbiddenOperationException","errorMessage":"Invalid token."}
```

**元数据**

```json
{
  "meta": {
    "serverName": "XYL",
    "implementationName": "xyl-server",
    "implementationVersion": "0.1.0",
    "feature.non_email_login": true
  },
  "skinDomains": ["*"]
}
```

`feature.non_email_login: true` 表示允许用**角色名**（非邮箱）登录 —— 本项目的账号就是角色名，此项必须为 true。

**令牌共享**

`/api/v1/auth/login` 与 `/api/yggdrasil/authserver/authenticate` **共用同一套令牌表**：
客户端登录拿到的 token 可以直接作为 MC 的 `--accessToken` 使用，
其有效期/吊销语义在两套 API 之间一致。

**账号与角色映射**

一个账号恰好对应一个角色：角色名 = 用户名，角色 UUID = 离线 UUID
（`UUID.nameUUIDFromBytes("OfflinePlayer:"+name)`），因此与离线验证系统双向兼容、不丢存档数据。

### 8.2 皮肤（XungYuSkins 服务端侧）

角色 profile 在**玩家有皮肤时**返回 `properties`（值为 base64 后的 textures JSON）：

```json
{
  "id": "5627dd98e6be3c21b8a8e92344183641",
  "name": "Steve",
  "properties": [
    {"name": "textures", "value": "eyJ0aW1lc3RhbXAiOjE3OTcyNDI4OTE0MjYsInByb2ZpbGVJZCI6..."}
  ]
}
```

`value` 解码后：

```json
{
  "timestamp": 1797242891426,
  "profileId": "5627dd98e6be3c21b8a8e92344183641",
  "profileName": "Steve",
  "textures": {"SKIN": {"url": "http://<host>:<port>/skins/5627dd98e6be3c21b8a8e92344183641.png"}}
}
```

- 模型为 `slim`（Alex）时额外输出 `"metadata":{"model":"slim"}`；默认 `classic` 不输出 metadata。
- 纹理由本服务端直接提供：**`GET /skins/{uuid}.png`** → `image/png`，
  带 `Cache-Control: public, max-age=60`；不存在返回 404。
- **没有皮肤的玩家行为完全不变**：`properties` 仍为 `[]`（不引入回归）。
- 本项目**不对属性签名**，所以 `properties` 不带 `signature` 字段（Yggdrasil 规范允许省略）。
- 皮肤存放在 `<exe目录>/skins/<uuid>.png` + `<exe目录>/skins.json`（元数据）。
  上传时校验：PNG magic、尺寸必须 `64x64` 或 `64x32`、单文件 ≤ 256KB。

实测（2026-12-14）：

```
GET /skins/5627dd98e6be3c21b8a8e92344183641.png            -> 200 image/png 344 bytes
GET /api/yggdrasil/sessionserver/session/minecraft/profile/{uuid}
    -> properties[0].value 解出正确的 textures JSON，SKIN.url 指向本服务端
GET .../profile/{无皮肤玩家的 uuid}                          -> properties: []
```

**玩家自助上传（已提供）**

面板的「皮肤自助上传」功能提供三个用户侧端点（用**用户令牌**，不是管理员令牌）：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/user/skin` | 查询自己的皮肤状态：`{enabled, username, model, updatedAt, url, uploadedToday, maxPerDay}` |
| POST | `/api/v1/user/skin` | 体 `{model:"classic"\|"slim", pngBase64:"..."}`；返回 `{uploaded, model, bytes}` |
| POST | `/api/v1/user/skin/delete` | 删除自己的皮肤 |

约束（都是硬约束，改实现时别丢）：

- **默认关闭**：`skinupload.json` 未配置即为关闭，上传返回 403 `FEATURE_DISABLED`；管理员在 `/admin/skinupload` 开启
- **用户名只从令牌推导**（`Bearer` → `Accounts.Lookup` → `me.Username`），请求体里**不接受** `username` 字段
- 请求体上限 1MB（base64）；PNG 校验交给 `SkinStore.Set`（magic / 64x64 或 64x32 / ≤256KB）
- 每玩家每日上传次数上限可配（默认 3），超限 429 `TOO_MANY_UPLOADS`
- 删除不受开关限制（关闭时仍允许撤掉自己已有的皮肤）

**仍未实现**

Yggdrasil 标准的材质上传接口（`PUT /api/user/profile/{uuid}/{textureType}`）未实现。

