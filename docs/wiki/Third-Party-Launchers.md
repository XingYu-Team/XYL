# Third-Party Launchers（HMCL / PCL2 等第三方启动器接入）

> ⚠️ **验证范围**：本页基于 XYL Server **v0.2.0** 的契约/源码与 **本地 API 手测**（见 §6）编写；**未在真实 HMCL / PCL2 / PCL2CE 当前版本上重新实测**。`D:\Backup\PCL2CE` 有 2026-12-21 的 **PCL2CE 历史日志旁证**（曾以 Authlib-Injector 登录对接 `/api/yggdrasil/` 成功，见 §7），但**不是对 v0.2.0 当前服务的实测**；人工复测步骤与前置见 §7.3。启动器菜单名称、按钮位置与认证实现随版本变化，**以启动器实际界面与日志为准**；标「未验证」的步骤请自行确认。
>
> 服务端契约基线：`D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md`（Yggdrasil §1.3）、[API](API)、`docs/API.md`（v0.1 历史字段对照）；服务端部署见 [Server](Server) / [Security & Deployment](Security-and-Deployment)。

## 1. 适用与不适用（先看边界）

**适用**：HMCL、PCL2（含 PCL2 CE）、Prism/MultiMC 等支持 **authlib-injector 外置登录** 的启动器，把 XYL v2 当作**自建 Yggdrasil 认证服务器**（账号、令牌、皮肤、角色 profile）；游戏版本安装/下载由第三方启动器自行负责。

**不适用 / 做不到**：

- **不能导入 XYL 客户端实例**：XYL 客户端的游戏根在 `<XYL.exe 目录>/.minecraft`，工作目录为 `.minecraft/instances/<versionId>/`（`src/main/xyl_launch.cpp` 的 `GameRoot()`；`src/main/xyl_command.cpp` 的 `opt.game_dir`）。XYL **不提供**实例导入/导出，HMCL/PCL2 也不会把 `.minecraft/instances/<id>` 识别为它们的实例/版本；不要指望“把 XYL 的 .minecraft 指给 HMCL/PCL2”就能直接启动。两者的 `.minecraft`、版本、实例、`options.txt`、存档默认**互不共享**（手动拷存档属未支持操作）。
- **没有根路径 `/authserver/*`**：v2 仅在 `/api/yggdrasil/*` 下提供协议；根路径 `/authserver/authenticate` 实测 **404**（v1 信封 `NOT_FOUND`）。**旧客户端（0.1.x，含 R1 之前的旧版）与 v2 服务端不兼容**；v2 服务端也不兼容旧 C++/C# 服务端（旧服务端无 `/api/yggdrasil/` 前缀，新客户端不兼容旧服务端）。
- **第三方启动器的“统一通行证/皮肤上传”等托管功能不能直接当 XYL 用**：「统一通行证」是另一套托管账号体系；除非该入口允许自填 authlib-injector 认证服务器地址，否则不要选它。第三方启动器自带的“上传皮肤”若调用 Yggdrasil 标准材质上传 `PUT /api/user/profile/{uuid}/{type}`，XYL **未实现**（`D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md` §1.4）；请走 XYL 面板（`/admin/skins`、`/admin/skinupload`）或 XYL 客户端的玩家自助接口（`/api/v1/user/skin*`，默认关闭）。
- **账号模型是“一个用户名 = 一个角色”**：角色名 = 用户名，UUID = 离线 UUID（`UUID.nameUUIDFromBytes("OfflinePlayer:"+name)`）；**改名 = 换号**（新 UUID），不支持一个账号下多角色切换（`availableProfiles` 只会是同一角色）。与离线服务端存档兼容，但无法保留改名前的 UUID 数据。
- **服务端不托管游戏文件/Mod/整合包/版本列表管理**：只代理 Mojang 版本元数据（`/api/v1/meta/*`）并提供登录/皮肤/账号；第三方启动器自行选择版本与下载源。XYL 客户端自身的 1.13 之前/26.x 限制**不适用于认证**（认证与 MC 版本无关），但 XYL 客户端不能启动这些版本。

## 2. 服务端接入点（v2）

| 项 | 值 |
|---|---|
| Yggdrasil 基址 | `http://<host>:7010/api/yggdrasil/`（HTTPS 启用时为 `https://<host>:7011/api/yggdrasil/`；**注意结尾斜杠**） |
| 服务端根地址 | `http://<host>:7010/`（**推荐填给支持 ALI 的启动器/injector**；根路径 `GET /` 是 HTML 面板跳转页，带 ALI 头） |
| ALI 响应头 | `X-Authlib-Injector-API-Location: /api/yggdrasil/` —— 所有 **HTML 页面**（`/`、`/admin`、`/user`、`/auth/login` 等）都带；`/api/yggdrasil/*` 与 `/api/v1/*` 的 **JSON 响应不带** |
| 元数据 | `GET /api/yggdrasil/` → 200：`{"meta":{"serverName":"XYL","implementationName":"xyl-server","implementationVersion":"0.2.0","feature.non_email_login":true},"skinDomains":["*"]}` |
| 认证后外置登录 | 启动器注入 `authlib-injector.jar` 作为 `-javaagent`，指向上面的服务端地址；Minecraft 的 `authserver/sessionserver` 请求由 injector 改写为 `/api/yggdrasil/*` |
| 令牌共享 | 与 `/api/v1/auth/login` 共用同一张内存令牌表；XYL 客户端登录与第三方启动器登录是**同一账号库/令牌语义**（吊销互通） |
| 皮肤 | `GET /skins/{uuid 无横线}.png`（A 级，公开；`Cache-Control: public, max-age=60`，缺失 404）；profile 的 `properties` 含 base64 `textures` JSON（`slim` 带 `metadata.model=slim`；无 `signature`，规范允许） |

### 2.1 authlib-injector 用法

- **jar 来源与位置（三种）**：
  1. 仓库源文件：`third_party/authlib-injector.jar`（第三方组件，AGPLv3）；
  2. **XYL 客户端内置份**：构建后位于 `XYLData\Tools\authlib-injector.jar`（客户端启动 MC 时注入该路径）；
  3. **第三方启动器自备**：HMCL/PCL2 通常自带或自动下载 authlib-injector（建议 1.2.8 或更新），也可自备任意路径的 jar。**不要把下面的 `-javaagent` 示例写死为 XYL 的 `XYLData\Tools` 路径**——用启动器自己的 jar 或其配置的路径即可。
- 手动注入形式（`<jar 所在目录>` 按实际替换）：`-javaagent:<jar 所在目录>\authlib-injector.jar=http://<host>:7010/`（填**根地址**，injector 读 `GET /` 的 ALI 头自动转到 `/api/yggdrasil/`）或 `-javaagent:<jar 所在目录>\authlib-injector.jar=http://<host>:7010/api/yggdrasil/`（直接填 API 基址）。XYL 客户端内置份可用 `-javaagent:<exe 目录>\XYLData\Tools\authlib-injector.jar=…`。
- XYL 客户端/旧记录已实测 authlib-injector 1.2.8 走根地址 + ALI 跳转（`[INFO] Authentication server: http://127.0.0.1:7010/` → `Redirect to: .../api/yggdrasil/`；见 `docs/API.md` §8.1）；**本次未重新执行真实 Minecraft/injector 启动**（见 §6 验证范围）。
- **HTTPS 与自签证书**：第三方启动器里的 Java 进程走 **JVM 信任库**（不是 Windows 的 WinINet/系统证书库）。若启用 HTTPS + 自签 `cert.pfx`，需要把证书导入启动器所用 JVM 的 `cacerts`（`keytool -importcert`）或改用受信任 CA/反向代理；否则启动器会报 TLS/证书不受信任（XYL 客户端走 WinINet，需在 **Windows 系统**信任，两者信任来源不同）。客户端/服务端**不提供关闭证书校验的开关**。
- 同机/内网可用 HTTP（默认只监听 `127.0.0.1`）；跨机暴露请走反向代理或启用 HTTPS，并配置 `trustedProxies`（见 [Security & Deployment](Security-and-Deployment)）。

## 3. HMCL / PCL2 配置入口（未在真实客户端实测，菜单名以实际版本为准）

> 以下为常见入口形态，**本次没有启动真实 HMCL/PCL2 完成配置**；不同版本可能叫「外置登录」「Authlib-Injector」「第三方登录」或放在「账户/登录/启动器设置」下。核心只有两件事：选 **外置登录（authlib-injector）** 类型 + 填 **XYL 服务端地址/认证服务器地址**。

**HMCL（典型）**

1. 打开启动器 → 「账户」/左上角账户区域 → **添加账户** → 选择 **外置登录（authlib-injector）**。
2. 「认证服务器」填服务端地址：推荐 `http://<host>:7010/`（根，靠 ALI 自动转）；若该版本要求 API 地址，则填 `http://<host>:7010/api/yggdrasil/`。
3. 输入用户名/密码 → 登录 → 在角色列表选择该角色（只有一个）→ 设为当前账户。
4. 启动器若提示“需要安装 authlib-injector”：允许其下载/使用自带 jar；或手动放一份 jar 到启动器要求的位置——源文件 `third_party/authlib-injector.jar`，XYL 客户端内置份在 `XYLData\Tools\authlib-injector.jar`（不要覆盖 XYL 的安装目录；复制到启动器自己的目录即可）。

**PCL2 / PCL2 CE（典型）**

1. 「启动」页/启动器「设置」→ **账户/登录** → **添加账户** → 选择 **外置登录（Authlib-Injector / 第三方登录）**（不要选「统一通行证」等托管体系，除非它允许自填认证服务器）。
2. 填认证服务器地址：`http://<host>:7010/`（或 `.../api/yggdrasil/`），按界面提示登录；用户名+密码即 XYL 账号。
3. 登录成功后在账户列表选择该角色；版本/下载源由 PCL2 自己管理。
4. 若 PCL2 版本只支持“粘贴 authlib-injector 认证服务器地址”而不带登录 UI：可用 XYL 客户端/面板先确认账号存在（Yggdrasil 认证也支持未知用户名自动注册，前提是访问控制未关闭），或参考启动器文档。

**登录语义（与启动器无关）**

- **未知用户名自动注册**（离线服语义）：`POST /api/yggdrasil/authserver/authenticate` 成功即创建账号；用户名 `3–16` 位 `[A-Za-z0-9_]`，密码 `1–64` 位。
- 若管理员把 `/admin/access` 设为 `closed`/`whitelist`/`blacklist`，未授权用户名会 **403**（注册关闭/被封禁等），需先在 XYL 面板建号/加白名单；参考 [Troubleshooting](Troubleshooting) 中“登录随便填都能成功”的说明。
- 维护模式开启时 Yggdrasil 认证/刷新会 **403 原生 JSON**（维护中）；等管理员关闭维护。
- 令牌表在**内存**：服务端重启/改密/吊销后旧 token 失效，启动器需重新登录（正常现象）。
- 登录限流：`/api/yggdrasil/authserver/authenticate` 是 4 条受保护 POST 路径之一（按 IP 共用桶；失败 = 状态 ≥400 且 ≠429；默认 5 次/60s），触发后返回 **429 + `Retry-After`**，`/api/yggdrasil/*` 为原生错误体。若同 IP 上 XYL 客户端与第三方启动器同时试错，会共用冷却时间。

## 4. 令牌 / 皮肤 / 常见错误速查

**协议端到端（原生 Yggdrasil JSON，不套 `{ok,data}` 信封；`204`=无正文）**

| 操作 | 请求 | 成功 | 失败 |
|---|---|---|---|
| 登录/自动注册 | `POST /api/yggdrasil/authserver/authenticate` `{"username","password","clientToken"?,"requestUser"?}` | 200 `accessToken/clientToken/availableProfiles/selectedProfile`（+可选 `user`） | 403 `ForbiddenOperationException`（凭据错/被封禁/注册关闭/维护）；400 `IllegalArgumentException`（缺字段） |
| 刷新 | `POST .../refresh` `{"accessToken","clientToken"?,"requestUser"?}` | 200 新 `accessToken`（旧 token 立即失效；不含 `availableProfiles`） | 403 `Invalid token.` |
| 校验 | `POST .../validate` `{"accessToken"}` | **204** | 403 |
| 失效 | `POST .../invalidate` `{"accessToken"}`（缺/错 token 也 204） | **204 恒成功** | — |
| 登出 | `POST .../signout` `{"username","password"}` | **204**（吊销该用户全部令牌） | 403 `Invalid credentials.` |
| 查角色 | `GET .../sessionserver/session/minecraft/profile/{uuid}` | 200 角色（无皮肤 `properties:[]`） | 角色不存在 **204**（不是 404） |
| 进服登记 | `POST .../sessionserver/session/minecraft/join` `{"accessToken","selectedProfile","serverId"}` | **204** | 403 `Invalid token.` / 400 缺字段 |
| 进服查询 | `GET .../sessionserver/session/minecraft/hasJoined?username=&serverId=`（`ip` 仅接收不校验） | 200 角色（**一次性**：消费后即失效） | **204** |
| 按名查角色 | `POST /api/yggdrasil/api/profiles/minecraft`（JSON 字符串数组，≤10 个） | 200 数组（仅已存在名字） | 400 |
| 元数据 | `GET /api/yggdrasil/` | 200（见 §2） | — |

**常见错误与排查**

| 现象 | 原因 / 处理 |
|---|---|
| 启动器提示认证服务器不可用 / 连接失败 | 地址写错（漏 `/api/yggdrasil/` 或端口错误）、服务端未监听该 host/port、防火墙/反代、HTTPS 证书不受 Java 信任。先在浏览器/curl 打开 `http://<host>:7010/api/yggdrasil/` 确认 200 |
| 启动器要求 ALI / 无法发现前缀 | 填**根地址**时依赖 HTML 的 ALI 头（`GET /` 200 时返回 `X-Authlib-Injector-API-Location: /api/yggdrasil/`）；若被代理剥离头或填了 JSON 端点，改填完整 `/api/yggdrasil/` |
| 登录 403 `Invalid credentials. Invalid username or password.` | 密码错/用户名不存在且注册关闭/被封禁/维护中。用 `/admin/access`、`/admin/bans`、`/admin/maintenance` 核对 |
| 登录 403 `ROLE|…` / 注册关闭 | `access.json` 为 `closed`/`whitelist`；管理员先建号/加白，或临时改 `open` |
| 登录 429 | 同 IP 失败次数过多（Xyl 客户端与第三方共用桶）；等 `Retry-After` 秒后再试 |
| 请求 `/authserver/authenticate` 等根路径 404 | v2 不提供根别名；改用 `/api/yggdrasil/` 前缀（旧客户端/启动器配置残留） |
| 进服时 hasJoined 失败/204 | join 必须先于 hasJoined，且 `selectedProfile` 与 accessToken 所属 UUID 一致；hasJoined 一次性；服务端重启会清 session |
| 皮肤不显示 | 该玩家无皮肤（`/skins/{uuid}.png` 404）；在 XYL 面板 `/admin/skins` 上传或让管理员开启 `/admin/skinupload` 后由玩家用 XYL 客户端/接口上传；第三方启动器的上传按钮不支持（`PUT ...` 未实现） |
| 令牌突然失效 | 服务端重启/改密/被 signout/refresh 替换；重新登录即可（令牌不落盘） |
| 启动器说“版本不兼容” | 与认证无关：第三方启动器自行管理 MC 版本；服务端不校验 MC 版本。若指 XYL 客户端旧版，则旧客户端与 v2 服务端不兼容（见 §1） |
| 启动器提示 `authlib-injector` 加载失败 | 确认 jar 存在且 Java 版本兼容；检查启动器日志中 `[authlib-injector]` 行；手动注入时参数必须是 `-javaagent:...=服务端地址` |

**错误体示例（原生）**

```json
{"error":"ForbiddenOperationException","errorMessage":"Invalid credentials. Invalid username or password."}
{"error":"ForbiddenOperationException","errorMessage":"Invalid token."}
```

> 协议 `error` 字段始终是英文协议串；`errorMessage` 默认为英文协议文案，**仅 429 登录限流的 `errorMessage` 随请求语言协商**（`X-XYL-Lang`/`Accept-Language`，默认 zh-CN；见 `D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md` §1.1 与 [API](API)）。

## 5. 不可行边界（汇总）

1. **不能导入 XYL 客户端实例/存档/设置**；不要将 XYL 的 `.minecraft` 当作 HMCL/PCL2 的实例目录使用；需要同世界游玩请手动迁移（不支持、不保证）。
2. **没有根 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`**（仅 `/api/yggdrasil/` 下）；旧 0.1.x 客户端/旧启动器配置不兼容。
3. **不支持一个账号多角色/改名保 UUID**；角色名即用户名，改名=新 UUID。
4. **第三方启动器的皮肤上传（Yggdrasil 材质 PUT）未实现**；只能经 XYL 面板/客户端接口上传。
5. **服务端不提供游戏文件/Mod/整合包/版本安装**；第三方启动器自行管理（XYL 客户端自身的版本预检/实例概念与它们无关）。
6. **自签 HTTPS 需 JVM 信任**（不是 Windows 信任）；不提供关闭证书校验。
7. **统一通行证等托管账号体系不是 XYL**；只能用“外置登录/authlib-injector + 自填服务器地址”的入口。

## 6. 接入验证清单（curl / 浏览器手测）

> **本次实测范围（2026-12-25）**：本地临时部署 XYL Server **v0.2.0**（`build/out` 复制到临时目录；HTTP `127.0.0.1:17020`；未启用 HTTPS/管理员口令）；以 PowerShell 7 `Invoke-WebRequest` 等价执行下列 curl 检查（本机 Win7 无 `curl.exe`）。**未测试**：真实 HMCL/PCL2/PCL2CE 客户端（当前版本）、真实 Minecraft + authlib-injector 注入启动、HTTPS 自签证书的 JVM 信任、有皮肤时的 200、注册关闭/封禁/维护/429（这些按契约与 A1/A2 既有记录，不在本次手测）。PCL2CE 仅有**历史日志旁证**（§7），非本次实测。
>
> 实测结果：`GET /` 200 且 ALI=`/api/yggdrasil/`；`GET /api/yggdrasil/` 200 且**无** ALI（meta 字段见 §2）；`POST authenticate` 首次自动注册 200（`availableProfiles` 1 项、`selectedProfile` 一致）；错密码 403 原生错误体；`profiles/minecraft` 200（仅存在名字）；`profile/{uuid}` 200 且 `properties:[]`；`/skins/{uuid}.png` 404（无皮肤）；`refresh` 200 新 token 且旧 token `validate` 403、新 token `validate` 204；`join` 204 → `hasJoined` 第一次 200、第二次 204（一次性）；根 `/authserver/authenticate` 404（v1 信封 `NOT_FOUND`）；`GET /api/v1/health` 200（`version 0.2.0`）。

**检查项（把 `BASE` 换成 `http://<host>:7010`）**

```bash
BASE=http://127.0.0.1:7010

# 1) 根页 + ALI（期望 200；响应头有 X-Authlib-Injector-API-Location: /api/yggdrasil/）
curl -i "$BASE/" | head -20

# 2) Yggdrasil 元数据（期望 200；feature.non_email_login=true；JSON 不带 ALI）
curl -s "$BASE/api/yggdrasil/"

# 3) 健康检查（期望 200，version=0.2.0）
curl -s "$BASE/api/v1/health"

# 4) 登录/自动注册（未知用户名会注册；成功 200 返回 accessToken/selectedProfile）
curl -s -X POST "$BASE/api/yggdrasil/authserver/authenticate" \
  -H "Content-Type: application/json" \
  -d '{"username":"tp68demo","password":"Tp68-Pass-1","clientToken":"t68client"}'

# 5) 校验 / 刷新 / 失效（validate/invalidate 期望 204；refresh 后旧 token 应 403）
curl -s -o /dev/null -w "%{http_code}\n" -X POST "$BASE/api/yggdrasil/authserver/validate" \
  -H "Content-Type: application/json" -d '{"accessToken":"<ACCESS_TOKEN>"}'

# 6) 角色 profile（无皮肤时 properties:[]；不存在角色应为 204 不是 404）
curl -s "$BASE/api/yggdrasil/sessionserver/session/minecraft/profile/<UUID_NO_DASHES>"

# 7) 皮肤纹理（无皮肤 404；有皮肤 200 image/png）
curl -s -o /dev/null -w "%{http_code}\n" "$BASE/skins/<UUID_NO_DASHES>.png"

# 8) 根别名不应存在（期望 404，说明必须用 /api/yggdrasil/）
curl -s -o /dev/null -w "%{http_code}\n" -X POST "$BASE/authserver/authenticate" \
  -H "Content-Type: application/json" -d '{}'
```

**接入后验收（在真实启动器里）**

1. 启动器日志出现 authlib-injector 行，认证服务器指向 `/api/yggdrasil/`（或根 + ALI 跳转）；
2. 能用 XYL 账号登录并看到角色（与 `GET profile` 的 `id`/`name` 一致）；
3. 进入服务器时 hasJoined 正常（XYL 面板 `/admin/online` 或服务端日志可观察进服记录）；
4. 玩家皮肤在第三方启动器中显示（先确认 `GET /skins/{uuid}.png` 为 200）；
5. 服务端重启后重新登录成功（令牌不落盘，属预期）。

## 7. PCL2CE 历史验证线索（非当前版本实测）

> **结论先行**：本机留有 **2026-12-21** 的 PCL2CE 日志，显示其 **Authlib-Injector 登录**曾以 `/api/yggdrasil/authserver/validate` 对接本机 `127.0.0.1:7010` 并**验证成功**。这证明“PCL2CE 的 Authlib-Injector 登录路径 + `/api/yggdrasil/` 前缀 + 7010 端口”在过去某次部署上跑通过；**它不是对当前 v0.2.0 服务端的重新实测**，也不能替代 §6 的 API 手测与 §7.3 的人工复测。

### 7.1 证据（原始日志，只读引用）

- `D:\Backup\PCL2CE\PCL\Log5.txt`（2026-12-21 18:37:38–18:37:46；PCL2CE 日志，程序版本 **正式版 2.99.1.1 (419)**）：
  - `18:37:39.343 … 当前选择的 Minecraft 文件夹：D:\Backup\XYL\build\out\.minecraft\`
  - `18:37:39.591 … 当前选择的 Minecraft 版本：D:\Backup\XYL\build\out\.minecraft\versions\1.20.1\`
  - `18:37:39.628 … 登录方式：Authlib-Injector`
  - `18:37:39.648 … 发起网络请求（POST，http://127.0.0.1:7010/api/yggdrasil/authserver/validate），最大超时 10000`
  - `18:37:39.806 … 验证登录成功（Validate, Auth）`
  - `18:37:39.926 … 共有 1 个可用的 Java：Java 17 (17.0.21.1)：D:\Backup\XYL\build\out\testdata\jdk17\jdk-17.0.21.1-full\bin\`
- `D:\Backup\PCL2CE\PCL\Log4.txt`（18:37:47–18:37:48）重复同一条链路：`登录方式：Authlib-Injector` → `POST http://127.0.0.1:7010/api/yggdrasil/authserver/validate` → `验证登录成功（Validate, Auth）`。
- 配置位置：
  - `D:\Backup\PCL2CE\PCL\Setup.ini`：`LoginPageType:4`（登录页类型 = Authlib-Injector）、`LaunchFolderSelect:D:\Backup\XYL\build\out\.minecraft\`（游戏目录切到 XYL 客户端的 `.minecraft`）。
  - `D:\Backup\PCL2CE\.minecraft\PCL.ini`：PCL 的版本/实例缓存（`InstanceCache`、`Version` 等）；`launcher_profiles.json` 为 PCL 的 profiles 文件（不是 XYL 服务端数据）。

> 证据边界：日志只显示 **validate 成功**（令牌有效即 200/204 语义；PCL 记录为“验证登录成功”），未显示登录（authenticate）请求、皮肤 200 或实际启动游戏；日志对应的是 **2026-12-21** 的运行，**不是 2026-12-25 的 v0.2.0 构建**。不能据此声称“v0.2.0 已与 PCL2CE 实测通过”。

### 7.2 它能说明什么 / 不能说明什么

- **能说明**：PCL2CE 的 Authlib-Injector 登录会访问 `/api/yggdrasil/authserver/validate`（而不是根 `/authserver/`），7010 端口 + XYL 的 `.minecraft` 目录配置可被 PCL2CE 接受；历史上该对接链路曾成功。
- **不能说明**：当前 v0.2.0 产物的 `authenticate`/角色/皮肤/进服（join/hasJoined）在当前 PCL2CE 版本上的表现；也不能替代 §6 的 curl 清单。当前 v0.2.0 的真实登录仍按 **未实机复测** 处理（§6、页顶）。
- 由于历史日志使用的服务端版本未记录，**不要**把它当作“v0.2.0 已验证”的证据；它只作为“协议层 + 启动器入口”曾打通的旁证。

### 7.3 人工复测步骤（PCL2CE + XYL v0.2.0；需交互式桌面）

**前置**

1. XYL Server **v0.2.0** 已构建并运行在 `127.0.0.1:7010`（`XingYu-Launcher-Server\build\out\xyl_server.exe`；首次启动无管理员凭据会生成 `admin.password`，但**登录/验证不需要管理员口令**）。用 `GET http://127.0.0.1:7010/api/yggdrasil/` 确认 200 且 `implementationVersion=0.2.0`。
2. 一个可用的 XYL 账号（`access.json` 为 `open` 时未知用户名会自动注册；否则先在 XYL 面板建号/加白名单）。
3. PCL2CE（`D:\Backup\PCL2CE\PCL2_CE_Release_x64.exe` 或 `Plain Craft Launcher 2.exe`；交互式 GUI，自动化环境无法可靠点选）与 Java（验证登录/角色/profile 不需要 Java；**启动游戏**需要 Java 17，历史日志用的是 `D:\Backup\XYL\build\out\testdata\jdk17\jdk-17.0.21.1-full\bin\`）。
4. 不要在 XYL 客户端同时启动并写同一 `.minecraft` 的游戏文件（PCL2CE 的 `Setup.ini` 目前指向 XYL 的 `build\out\.minecraft\`）；**仅验证登录/角色/profile/skin 可以不启动游戏**，不触发版本/存档写盘。

**步骤**

1. 启动 v0.2.0 服务端（§前置 1），再启动 PCL2CE（GUI）。
2. 确认登录页类型为 **Authlib-Injector**（`PCL\Setup.ini` 的 `LoginPageType:4`；若界面有账户设置，选择“外置登录/Authlib-Injector”并填**服务端根地址** `http://127.0.0.1:7010/`，不要填 `/authserver/`）。
3. 输入 XYL 用户名/密码 → 登录；观察 `D:\Backup\PCL2CE\PCL\Log*.txt` 应出现：`登录方式：Authlib-Injector`、`POST http://127.0.0.1:7010/api/yggdrasil/authserver/authenticate`（首次登录）与 `validate`、`验证登录成功`。若 PCL 缓存了旧账户，先退出/清除账户再登录以触发 `authenticate`。
4. 角色/profile 核对：在 PCL 账户列表看到用户名与 UUID；服务端侧用 `POST /api/yggdrasil/authserver/authenticate` 得到的 `selectedProfile.id` 与之比对（或 `GET /api/yggdrasil/sessionserver/session/minecraft/profile/{uuid}` 200）。
5. 皮肤（可选）：用 XYL 面板给该账号上传皮肤后，PCL 账户/角色处显示、`GET /skins/{uuid}.png` 200；PCL 自带“上传皮肤”不走 XYL（材质 PUT 未实现，见 §1）。
6. 启动游戏（可选，需 Java 17 与 PCL 已安装该版本；会使用/写入 `LaunchFolderSelect` 指向的 `.minecraft`，建议先备份或把 `LaunchFolderSelect` 指到独立目录再试）。
7. 记录结果到本页或 QA 记录：服务端版本/构建时间、PCL2CE 版本、登录/validate 日志行、`profile` 与 `skin` 结果。**在当前版本完成人工复测前，页顶“未实机复测”标注保持不变。**

## 8. 相关文档

- [API](API) —— `/api/v1/*`、`/api/yggdrasil/*` 端点与错误体；[Server](Server) —— `server.json`/端点/插件；[Security & Deployment](Security-and-Deployment) —— HTTPS/反代/限流；[Troubleshooting](Troubleshooting) —— 登录/皮肤/端口问题。
- v2 契约基线：`D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md` §1.3/§1.4；`docs/API.md` 为 v0.1 历史字段对照（顶部有 v2 差异横幅）。
- authlib-injector 官方行为（ALI/外置登录/材质）与其 AGPLv3 许可：源文件 `third_party/authlib-injector.jar`、XYL 客户端内置位置 `XYLData\Tools\authlib-injector.jar` 及上游项目文档；本项目只把它作为可选运行时组件原样分发。