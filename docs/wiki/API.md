# API

对外协议分两套，**响应格式完全不同**，不要混：

| 前缀 | 格式 |
|---|---|
| `/api/v1/*` | 统一信封 `{"ok":true,"data":...}` / `{"ok":false,"error":{"code","message"}}` |
| `/api/yggdrasil/*` | **Yggdrasil 原生 JSON，不套信封**；`204` 表示"无结果/成功无正文" |

完整字段级契约在仓库里：[`docs/API.md`](../API.md)。本页只给索引与最容易踩的约定。

---

## `/api/v1` 核心端点

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/v1/health` | 健康检查 |
| POST | `/api/v1/auth/login` | 账号登录。**用户名不存在会自动注册**（离线服语义） |
| GET | `/api/v1/auth/me` | 当前身份（Bearer 用户令牌） |
| POST | `/api/v1/auth/logout` | 登出 |
| POST | `/api/v1/user/password` | 用户自助改密（成功后该用户全部令牌失效） |
| GET | `/api/v1/meta/versions` | 版本清单（服务端代理 Mojang，`url` 已重写指向本服务） |
| GET | `/api/v1/meta/version/{id}` | 单版本 JSON |
| GET | `/api/v1/status` | 公开状态（免鉴权） |
| GET | `/api/v1/notice` | 公开公告（免鉴权） |
| GET | `/api/v1/admin/features` | 已装配面板功能清单 |

管理端点（`/api/v1/admin/*`）由各面板功能自行注册，清单见 [Panel Features](Panel-Features)。

---

## Yggdrasil 端点（`/api/yggdrasil/*`）

| 方法 | 路径 | 成功 | 失败 |
|---|---|---|---|
| GET | `/api/yggdrasil/` | 200 元数据（`meta` / `skinDomains`） | — |
| POST | `.../authserver/authenticate` | 200 `accessToken`/`clientToken`/`selectedProfile` | 403 `ForbiddenOperationException` |
| POST | `.../authserver/refresh` | 200 新令牌 | 403 |
| POST | `.../authserver/validate` | **204** | 403 |
| POST | `.../authserver/invalidate` | **204**（恒成功） | — |
| POST | `.../authserver/signout` | **204** | 403 |
| GET | `.../sessionserver/session/minecraft/profile/{uuid}` | 200 角色信息 | 角色不存在 → **204**（不是 404） |
| POST | `.../sessionserver/session/minecraft/join` | **204** | 403 |
| GET | `.../sessionserver/session/minecraft/hasJoined` | 200 | **204** |
| POST | `/api/yggdrasil/api/profiles/minecraft` | 200 数组 | 400 |

**错误体**（原生，不套信封）：

```json
{"error":"ForbiddenOperationException","errorMessage":"Invalid token."}
```

**元数据**：

```json
{
  "meta": {"serverName":"XYL","implementationName":"xyl-server",
           "implementationVersion":"0.1.0","feature.non_email_login":true},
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
加了反而可能干扰解析。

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
- 纹理由本服务直接提供：`GET /skins/{uuid}.png`

---

## 令牌共享

`/api/v1/auth/login` 与 `/api/yggdrasil/authserver/authenticate` **共用同一套令牌表**：
界面登录拿到的 token 可以直接当 MC 的 `--accessToken` 用，吊销语义在两套 API 之间一致。
