# Panel Features（37 个面板功能）

> 适用于 **v2 服务端**（`XingYu-Launcher-Server/`，v0.2.0）。面板功能以**运行时插件包**交付：9 个包（`platform` / `panelcore` + 7 个 `feat.*`），每个功能在所属插件的 `Register(ctx)` 里用 `ctx.Feature(id, title, href?)` 登记，路由/页面用 `ctx.Route` / `ctx.Page`；跨插件取数走 `ctx.Resolve<T>()`。页面是插件包内 `pages/*.html` 完整 HTML，宿主做 `{{var}}`（转义）/ `{{raw:var}}`（不转义）替换，导航由 `panel.js` 读 `/panel/nav` 渲染。
> 旧 C# 服务端的「一个功能 = 一个文件 + 反射自动装配」机制已废弃，历史说明见 `docs/PANEL.md`（归档）。

运行时以 `GET /api/v1/admin/features` 为准；新增功能的方法见 [Development](Development)，架构依据见设计基线 01/02。

---

## 账号与访问（8）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `users` | 用户管理 | `/admin/users` | 搜索/排序/分页、建号、删号（需手输用户名确认）、重置密码、踢下线、批量操作、CSV 导出 |
| `sessions` | 会话管理 | `/admin/sessions` | 活跃令牌明细（**只出前 8 位前缀**）、按用户聚合、单令牌吊销、全部下线 |
| `pwcheck` | 弱口令体检 | `/admin/pwcheck` | 用内置候选集在内存里复算摘要，找出 `123456`/等于用户名/用户名+123 这类弱口令；**只报类型，不出明文**。整改走 `pwcheck/reset` |
| `registration` | 访问控制 | `/admin/access` | 四种模式：`open`（谁都能注册）/`closed`（只允许已存在账号）/`whitelist`/`blacklist` |
| `bans` | 封禁管理 | `/admin/bans` | 保留账号、禁止登录、带原因与到期；封禁时同时踢下线 |
| `bansx` | 封禁检索 | `/admin/bansx` | 封禁表的搜索/状态筛选/CSV；额外识别**孤儿封禁**（账号已删）与**大小写不一致**（这类封禁永远拦不到登录） |
| `messages` | 站内信 | `/admin/messages`、`/user/messages` | 管理员定向/群发给玩家；用户侧只能看自己的（用户名只从令牌推导，跨用户读取一律 404） |
| `userskin` | 皮肤自助上传 | `/admin/skinupload`、`/user/skin` | 玩家自己传皮肤。**默认关闭**；用户名只从令牌推导；1MB 闸门；每日次数可配 |

---

## 数据与备份（6）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `backup` | 备份与恢复 | `/admin/backup` | `users.json` 快照（保留 30 份）；恢复需手输 `RESTORE`，且先自动备份当前状态 |
| `backupdiff` | 恢复差异 | `/admin/backupdiff` | **恢复前**看差异：这份备份比当前少了谁（`missing`）、多了谁（`extra`）。纯只读 |
| `trash` | 删号快照 | `/admin/trash` | 删号前**自动快照**（前置钩子，不读请求体），支持按用户名从快照恢复；能恢复账号名/密码哈希/创建时间，**不能**恢复令牌与存档 |
| `export` | 数据导出 | `/admin/export` | 一个 zip 迁机：账号库 + 皮肤 + 各功能状态。**绝不打包** `server.json`/证书/密码文件 |
| `doctor` | 数据体检 | `/admin/doctor` | 8 项检查（孤儿皮肤/孤儿令牌/封禁指向不存在账号/私信指向不存在账号/快照可用性/账号库结构/缓存孤儿/皮肤文件缺失）。默认只报告，唯一可执行修复是"删孤儿皮肤" |
| `storage` | 存储余量 | `/admin/storage` | 磁盘余量与各目录占用。**盘满会导致建号/改密/删号静默失败**，这个页面就是为提前预警 |

---

## 内容与皮肤（3）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `notices` | 公告栏 | `/admin/notices`、公开 `/notice` | 对玩家说话的渠道；服务端直出、纯文本、严格转义 |
| `skins` | 皮肤管理 | `/admin/skins` | 管理员上传/删除玩家皮肤；接入 Yggdrasil `textures` 属性 |
| `skinpool` | 皮肤批处理 | `/admin/skinpool` | zip 批量导入/导出、默认皮肤池、一键给无皮肤账号应用默认 |

---

## 观测（7）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `dashboard` | 仪表盘 | `/admin/dashboard` | 请求指标、状态码分布、60 秒趋势、系统信息，3 秒刷新 |
| `logs` | 实时日志 | `/admin/logs` | 2000 行环形缓冲、增量游标、级别/关键字过滤、自动跟随、下载 |
| `audit` | 审计留痕 | `/admin/audit` | 记录变更与认证类请求（谁、何时、哪个接口、结果），内存 1000 条 + `audit.jsonl` 落盘 |
| `report` | 访问报表 | `/admin/report` | 按小时聚合（168 桶 ≈ 7 天）：登录尝试/失败、4xx/5xx、平均耗时、TOP 路径、CSV |
| `reqpulse` | 请求画像 | `/admin/reqpulse` | 来源 IP（含失败次数）、User-Agent、启动器家族归类、可疑来源。**只存内存不落盘** |
| `online` | 最近进服 | `/admin/online` | 基于 `hasJoined` 握手的"最近一次进服时间"。**刻意不叫在线**——关客户端不吊销令牌 |
| `growth` | 用户增长 | `/admin/growth` | 按天新增/累计曲线（手写内联 SVG），7/14/30/90 天切换 |

---

## 运维（7）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `maintenance` | 维护模式 | `/admin/maintenance` | 开启后玩家收到明确告知（503 / Yggdrasil 403 原生体 / 浏览器维护页）。放行表**硬编码**，管理员永不被锁在门外 |
| `tasks` | 定时任务 | `/admin/tasks` | 3 个内置任务：账号库自动备份（`auto-users-` 前缀）、清理过期版本缓存、审计文件轮转 |
| `schedule` | 维护计划 | `/admin/schedule` | 另外 3 个：清理旧删号快照、清理孤儿皮肤、清理残留 `*.tmp`。自带调度器，**绝不开放 shell** |
| `cache` | 版本缓存 | `/admin/cache` | manifest 与单版本缓存可视化、按 id 预热、删除（物理上删不到 `version_manifest.json`） |
| `certlife` | 证书 | `/admin/cert` | 证书有效期/剩余天数/指纹/SAN/是否自签 + 启动时的 TLS 1.2 握手自检结果；可重新签发（**先备份旧证书**，替换后需重启） |
| `configview` | 生效配置 | `/admin/config` | 只读展示生效配置，并标注"哪些改了要重启"。**严格脱敏**：只给密码来源枚举，绝不输出值 |
| `deploy` | 部署助手 | `/admin/deploy` | 按当前配置生成 Caddy/nginx 片段，并警告最常见的坑：忘了配 `trustedProxies` → 限流直接失效 |

---

## 安全（1）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `security` | 安全加固 | `/admin/security` | 登录失败限流（429 + `Retry-After`）、**10 项安全自检**、管理员运行期改密 |

---

## 工具（5）

| 功能 id | 名称 | 页面 | 做什么 |
|---|---|---|---|
| `apiconsole` | API 调试台 | `/admin/apiconsole` | 只读 GET 快捷请求（11 个），服务端零转发 |
| `probe` | 请求调试台 | `/admin/probe` | 支持 GET 与 POST，62 个快捷项分 5 组；危险方法需手输 `SEND`；curl 里令牌用 `$XYL_ADMIN_TOKEN` 占位 |
| `ygtest` | Yggdrasil 自检 | `/admin/ygtest` | 让服务端**对自己**跑 13 条协议断言（ALI/204 语义/错误体/一次性 join…），用于区分"服务端问题"还是"客户端配置问题" |
| `status` | 公开状态页 | 公开 `/status` | 免鉴权，给玩家看：运行时长、账号数、缓存版本、端点清单、接入说明。不泄露 bind/密码/路径 |
| `about` | 关于 | `/admin/about` | 版本、构建时间、运行时、OS、已装配功能清单、文档索引。**不联网检查更新** |

---

## 共同约定

- **鉴权**：管理接口用 `Resolve<IAdminAuth>()` 校验 `Authorization: Bearer`（`IsAdminToken` / `IsEnabled`）；未授权一律 **401 + 统一信封**，禁止 302。玩家令牌用 `Resolve<IAccountStore>().TryValidateUserToken(...)`。`/admin/*` 页面本身不含数据，由前端带 Bearer 取回。
- **危险操作**：删号/删备份/清缓存/全部下线等，服务端**自己**校验 `confirm` 字面量（不只靠前端弹窗）。
- **页面与 XSS**：插件页面模板变量用 `{{var}}` 自动转义（显式不转义才用 `{{raw:var}}`）；前端用 `createElement` / `textContent`，禁止 `innerHTML` 拼数据；页面为完整 HTML，带 `#xyl-nav` 并引用 `panel.css` / `panel.js`。
- **跨插件数据**：只经 `Resolve<T>()` 取 SDK 服务接口（如 `IAccountStore` / `ISkinStore` / `IBanStore`）或经 `IStore` 的 allow-list；不直接读别人的文件，不把插件内部类型跨 ALC 传递。
- **敏感数据**：令牌只出前缀；密码/证书口令永不进响应、日志、页面。
