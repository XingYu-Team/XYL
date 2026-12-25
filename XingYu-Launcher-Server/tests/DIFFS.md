# tests/DIFFS.md —— v1 旧断言 与 v2 服务端 的冻结差异

> 冻结日期：2026-12-24 · 基线服务端：`build/out`（0.2.0）· 测试来源：`src/server-cs/panel_selftest.mjs`（旧 A1，1186 行）
> 原则：只登记「旧断言假设 vs v2 实际」的差异并显式处置；本轮**不**为通过而删除断言，其余断言保持原样。
> 运行方式与基线结果见 [README.md](README.md)；逐条失败记录见 `gaps/T06.md` 的 R2 章。

## 1. 冻结的导航断言（3 条，已标记 SKIP）

v2 的功能页（`/admin/logs` 等）不再由服务端输出导航 HTML，而是在页面放 `<div id="xyl-nav"></div>`，由 `panel.js` 在浏览器执行后渲染；`/admin` 基础页（PanelCore）仍服务端渲染导航骨架。旧断言中有 3 条依赖「功能页服务端 HTML 里有分组导航/active/nav-count 位置」，在 v2 必然失败，已在 `tests/panel_selftest.mjs` 中改为 `skip(...)`（原断言文本保留在注释里），合计 `SKIP 3`：

| 编号 | 旧位置（`panel_selftest.orig.mjs`） | 旧断言 | v2 实际 | 处置 |
|---|---|---|---|---|
| D-01 | :176-177（section 2b） | `/admin/logs 的分组链接带 class="active"`：`logPg.text.includes('href="/admin/logs" class="active"')` | `/admin/logs` 响应 HTML 无 `navAllList`、无 `class="active"`；导航由 panel.js 渲染，服务端拿不到 active 链接 | **SKIP**（`[DIFF D-01]`）；后续改「DOM 执行后断言」 |
| D-02 | :178-180（section 2b） | `/admin/logs 的分组列表内 active 恰好 1 个`：`navListSlice(logPg.text)` 非空且 `class="active"` 计数 = 1 | 同上，`navListSlice` 为空（`id="navAllList"` 不存在） | **SKIP**（`[DIFF D-02]`）；与 D-01 同源 |
| D-03 | :196-210（section 2b） | `/user/skin 链接归属「内容与皮肤」组（相对位置判定）`：`idxSkin > idxGroup` 且在下个分组标题前 | v2 `/admin` 基础页导航把「我的皮肤」`/user/skin` 归入「账号与访问」组：实测 `idxSkin=369 < idxGroup=797`、`idxNextGroup=976`（分组顺序/归属为 v2 有意变更） | **SKIP**（`[DIFF D-03]`）；待产品确认分组后改为新归属断言或保留为差异 |

关联说明（未改动、保留原样）：
- :181 `/admin/logs 的总览链接不是 active`：v2 功能页无服务端 `<a href="/admin" class="active">`，该断言**空过（vacuous pass）**，不再构成有效保护；本轮保留，待 DOM 断言补齐后由 lead 决定去留。
- :125 `/admin 导航含功能入口`、section 2b 的 `/admin` 骨架/分组/active/nav-count 断言：`/admin` 基础页仍服务端渲染导航，故**继续有效并通过**；失效面仅在功能页（`/admin/logs` 等）。
- 旧 :128-131 注释「顶部导航…只是视觉上收进面板，无 JS 时直接访问不受影响」在 v2 对功能页不再成立：无 JS 时功能页没有导航（由 panel.js 渲染），这是 v2 的既定设计。

## 2. 非导航差异：环境/配置依赖的 3 条失败（未改测试）

使用「HTTP 明文 + `admin.password` 文件」的最小配置跑 `tests/panel_selftest.mjs` 时，section 10 / 41d 另有 3 条失败；改用「HTTPS 启用 + `adminPassword` 哈希」配置后这 3 条**全部通过**（实测 465 PASS / 0 FAIL / 3 SKIP）。因此它们不是 v2 功能回归，而是旧测试隐含的部署前提（哈希口令 + HTTPS + 已配置证书）：

| 编号 | 旧位置 | 断言 | HTTP + admin.password 时 | HTTPS + 哈希口令时 | 说明 |
|---|---|---|---|---|---|
| E-01 | :…（section 10） | `security 自检项数量 = 10` | FAIL：9 | PASS：10 | v2 仅在 HTTPS 启用时追加 `https-protocol` 检查项；旧实现同样按 HTTPS 条件追加（旧 `FeatureSecurity.cs` :907 分支），旧测试的 10 项前提即 HTTPS 启用 |
| E-02 | section 10 | `自检 10 项全部 ok（哈希密码 + HTTPS + 不信任 XFF + 安全响应头）` | FAIL：`secret-storage=warn,tls=warn` | PASS | 明文 `admin.password` 触发 secret-storage warn、未启用 HTTPS 触发 tls warn；用 `--hash-password` 写 `server.json.adminPassword` + 启用 HTTPS 即全 ok |
| E-03 | section 41d | `daysLeft 是数字且证书可用` | FAIL：`daysLeft=0` | PASS | 未配置 `https.certPath`/证书文件时 `/api/v1/admin/cert` 返回 `enabled=false,daysLeft=0`；`--gen-cert` 生成 `cert.pfx` 并在 `server.json` 启用 HTTPS 后通过 |

> 结论：A1 门禁基线配置建议固定为 **HTTPS 启用 + `adminPassword` 哈希 + cert.pfx**；若必须以 `admin.password` + HTTP 运行，需接受 E-01..E-03 三条环境失败并单独归类，不得改断言去迎合。

## 3. 本轮对测试脚本的改动清单（可审计）

- `panel_selftest.mjs`：新增 `skipped` 计数与 `skip(name, diffId)`；仅把 D-01/D-02/D-03 三条断言改为 `skip`（旧断言文本以注释保留）；结果行改为 `结果：PASS x / FAIL y / SKIP z`；文件头用法改指 `tests/` 并注明差异来源。其余断言与逻辑未改。
- `yggdrasil_selftest.ps1`：仅更新文件头用法注释路径与来源说明，断言未改。
- `panel_selftest.orig.mjs`：旧脚本逐字节副本（审计对照，**不参与运行**）。旧/新 SHA-256 见 README。
- 所有未通过断言均记录在 `gaps/T06.md` R2 章，未删除、未放宽。

## 4. 后续建议

1. section 2b 的导航保护改为「真实 DOM 执行后断言」（引入最小 DOM 环境或浏览器冒烟，执行 panel.js 后查 `#xyl-nav` 的 `a` 与 `.active`、`/user/skin` 分组），替代 D-01/D-02/D-03；届时删除对应 SKIP 与本节条目。
2. 若产品确认 `/user/skin` 归「账号与访问」，把 D-03 改为新归属断言并同步冻结记录。
3. 把「HTTPS + 哈希口令 + cert」的基线启动方式写进 CI/发布前检查（见 README）。

## 5. 复跑记录（2026-12-25，新 build/out）

- **无新增冻结差异**：D-01..D-03 仍为 SKIP 3；panel 465 PASS / 0 FAIL / 3 SKIP；E-01..E-03 在推荐配置（HTTPS + 哈希口令 + cert）下未出现（security 10 项全 ok、cert `daysLeft` 通过）。
- **A2 HTTPS + 自签证书**：不加开关直接跑会在首个 `GetResponse()` 抛 SSL 信任异常（旧脚本用 `[System.Net.WebRequest]`，不信任自签证书）——属测试证书信任前提，不是服务端故障；**未改任何断言**，仅在 `tests/yggdrasil_selftest.ps1` 增 `-AllowSelfSigned` 传输层开关（仅 HTTPS 且显式传入时改用 `Invoke-WebRequest -SkipCertificateCheck`，需 PowerShell 7+；HTTP 与原 WebRequest 路径不变）。加开关后 HTTPS 38 PASS / 0 FAIL；无开关对照留档 `baseline/rerun-20261225-ygg-https-asis.log`，加开关留档 `baseline/rerun-20261225-ygg-https.log`。
- 本次复跑配置与细节见 `tests/README.md` §6 与 `gaps/T06.md` 的 R2-46 章。

## 6. R3 复跑（2026-12-25 02:24 build/out，含 N1 本地化）

- **无新增冻结断言差异**：D-01..D-03 仍 SKIP 3。推荐配置（HTTPS + 哈希口令 + cert、17010/17011）下，A2 先跑后 A1 = **465 PASS / 0 FAIL / 3 SKIP**（exit 0）；A2 HTTP / HTTPS 均 **38 PASS / 0 FAIL**。
- **E-04（测试顺序/部署状态前提，未改断言）**：A1 section 33 假定 `users.json` 已有真实账号 `Steve`；干净 `build/out` 无 `users.json`（旧门禁隐含「之前跑过 yggdrasil」的状态）。冷启动首次 A1 先跑时实测：
  - `FAIL 快照用户列表含真实账号 << PanelOther1,PanelRate1,PanelTest1`（快照里只有 A1 自己的临时账号）
  - `FAIL 恢复已存在的账号被拒 400 << 404 {"ok":false,"error":{"code":"NOT_FOUND","message":"该快照里没有用户：Steve"}}`
  A2 的 `authserver/authenticate` 会用 `Steve/pw123` 自动注册该账号；跑过 A2 后两条即通过（warm run 465/0/3）。处置：干净部署上**先跑 A2 再跑 A1**（或先 seed 一个账号）；断言未改，不属服务端回归。见 README §3/§7。
- **E-05（冷启动 HTTPS 自检超时，环境/时序）**：首次冷启动日志 `HTTPS 自检失败：...（The operation was canceled.）`（5s 超时），A1 报 `FAIL 自检 10 项全部 ok << tls=err,https-protocol=err`；同一实例外部 `https://.../api/v1/health` 200、`/api/v1/admin/cert` 为 `enabled=true,daysLeft=730`；warm 重启后自检 `TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384` 通过、A1 security 全 ok。属冷启动时序/性能（5s 自检超时偏紧），非证书/协议缺陷；证据 `baseline/r3-20261225-server-cold.log`、`r3-20261225-server-warm.log`。
- **N1 本地化抽检（非门禁断言）**：默认/zh-CN 文案保持；`X-XYL-Lang: en` 与 `Accept-Language: en-US,en;q=0.9` 下 WebPipeline 404、`/api/v1/admin/login` 401、宿主内建 `/api/v1/admin/features` 401、Platform `/api/v1/auth/me` 401、Feat.Admin `/api/v1/admin/users` 401 为英文，状态码/信封结构不变；`X-XYL-Lang: zh-CN` 覆盖 `Accept-Language: en`。**但** Feat.Security / Observe / Data / Tools / Content / Ops 的管理员令牌 401 仍为中文（`管理员令牌缺失、格式错或已过期`、`需要管理员令牌`）——属 N1 覆盖范围缺口，不属 A1/A2 失败。详见 `gaps/T06.md` R3-55 与 README §7；原始输出 `baseline/r3-20261225-l10n.log`。（**该缺口已在 §7 R3b 终验中关闭**）

## 7. R3b 终验（2026-12-25 03:25 build/out：HTTPS 自检重试 + 6 插件 401 本地化）

- 产物：`xyl_server.dll` SHA-256 `1D7F2AB8EAF5B28C807C9BC0D7705CD0E4590742E57849D86E4A1C08DD169E0C`（mtime 03:25:41，clean）；发布包 `XYL-Server-v0.2.0.zip` SHA-256 `4aa0138245b11c52d009c2eee13aa58ba4d85bb862446ec593ad75035eae5147`，与 `.sha256` 文件一致。
- **冷启动、A2 先于 A1**（README 顺序）：A2 HTTP **38 PASS / 0 FAIL**、A2 HTTPS（`-AllowSelfSigned`）**38 PASS / 0 FAIL**；A1 **465 PASS / 0 FAIL / 3 SKIP**（exit 0）。无失败原文、无新增冻结差异（D-01..D-03 仍 SKIP）。
- **E-05 关闭**：冷启动首次 HTTPS 自检即通过，日志 `HTTPS 自检通过：第 1/2 次尝试（单次超时 10000ms，预热 300ms，重试 0 次）：本机可用 Tls12（TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384）`；`security` 的 `tls`/`https-protocol` 均 ok、`自检 10 项全部 ok` PASS；未做 warmup 重启。证据 `baseline/r3b-20261225-server-cold.log`。
- **E-04 仍为顺序约定**：干净部署仍需先 A2（创建 `Steve`）再 A1；本轮按此顺序，A1 section 33 的 `快照用户列表含真实账号` / `恢复已存在的账号被拒 400` 均 PASS。断言未改。
- **N1 缺口关闭**（6 插件管理员 401，`X-XYL-Lang: en`）：feat.security / observe / data / tools / content → `Admin token is missing, malformed, or expired`；feat.ops → `Admin token required`；默认/zh-CN 保持原中文（`管理员令牌缺失、格式错或已过期` / `需要管理员令牌`）；状态码 401、信封 `{ok:false,error:{code:"UNAUTHORIZED",...}}` 不变。原始输出 `baseline/r3b-20261225-l10n.log`。
- 结论：R3 终验门禁通过（A2 38/0×2、A1 465/0/3、E-05 消除、6 插件 401 本地化）。未覆盖项仍为导航 DOM 断言与 A1/A2 之外的专项（限流跨重启、审计 trailing legacy、N3 等）。

## 8. R5 复跑（2026-12-25 10:58 构建，/user 个人中心扩展）

- **无新增冻结差异**：D-01..D-03 仍 SKIP 3。冷启动、A2 先于 A1：A2 HTTP **38/0**、A2 HTTPS（`-AllowSelfSigned`）**38/0**、A1 **465/0/3**（exit 0）；无 FAIL 原文。
- **`/user` 扩展未破坏 A1 旧断言**：`/admin 导航含 href="/user"`、`/user/skin` 页面与 skin API、`/user/messages` 页面、导航 `/user/skin` 链接等原断言均沿用并通过；本轮未改测试脚本/断言。
- **`/user` 抽检**（非 A1 断言，原始输出 `baseline/r5-20261225-user-check.log`）：匿名与已登录 `GET /user` 均 200 HTML（17/17 新元素；引用 panel.css/panel.js/user.js；ALI 头）；`/panel/asset/wwwroot/user.js` 200（application/javascript）、`panel.css` 200（text/css）；登录用户 `auth/me` 及 `messages`/`user/skin`/`notice`/`status` 均 200。
- 配置说明：`build/out` 复制前已有其他任务的 10:59 `/user` 冒烟运行态（`admin.password`/`users.json`(uismoke)/`audit.jsonl`/server log）；本任务只写临时部署，在临时副本中清理这些运行态文件后按 clean 部署复跑，`build/out` 未被本任务写入。冷启动 HTTPS 自检首次通过（10s/300ms/0 重试）。
- 仍未覆盖：真实浏览器执行 `user.js`（登录跳转/DOM 交互）、旧 Chromium、D-01..D-03 的 DOM 断言升级、A1/A2 外专项。
