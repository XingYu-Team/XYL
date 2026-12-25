# tests/ —— v2 服务端旧测试门禁（A1 panel_selftest.mjs / A2 yggdrasil_selftest.ps1）

> 第一期目标：把旧 `src/server-cs/` 的两套自测脚本放进源码树，冻结导航差异，并用**临时部署目录**跑出可复现基线；不改服务端源码、不改旧代码。
> 差异冻结见 [DIFFS.md](DIFFS.md)；逐条失败归类见 `gaps/T06.md` 的 R2 章。

## 1. 文件清单与来源

| 文件 | 说明 |
|---|---|
| `panel_selftest.mjs` | 旧 `src/server-cs/panel_selftest.mjs` 的**可运行副本**；仅按 DIFFS 把 D-01/D-02/D-03 三条导航断言标记 `SKIP`（原断言文本保留注释），其余断言未改 |
| `panel_selftest.orig.mjs` | 旧 `panel_selftest.mjs` 逐字节副本（审计对照，不参与运行） |
| `yggdrasil_selftest.ps1` | 旧 `src/server-cs/yggdrasil_selftest.ps1` 副本；更新文件头注释 + 新增 `-AllowSelfSigned` 传输开关（HTTPS 自签证书用，断言未改；见 §3/§6） |
| `baseline/*.log` | 基线（2026-12-24）、R2 复跑（01:0x）、R3 复跑（02:24，含 N1 抽检）、R3b 终验（03:25）与 R5 复跑（10:58，/user 扩展）的原始输出留档（见 §4/§6/§7/§8/§9） |
| `DIFFS.md` / `README.md` | 差异冻结清单 / 本说明 |

SHA-256（审计对照）：
- 旧 `panel_selftest.mjs` = `panel_selftest.orig.mjs`：`5DF167CA8691B742992FFFE6525D390372B1BC9EFE788DACC1C941276409FA89`
- 旧 `yggdrasil_selftest.ps1`：`AAF5A08E88BDB4168C2EB7544023316B434C005EC8188B1B5E741335D2ADC163`
- 现 `tests/panel_selftest.mjs`（仅 DIFF 补丁）：`80E957836E37075CD6048B7EC31446FA778F4FE9B3460AB7674E357E476113A7`
- 现 `tests/yggdrasil_selftest.ps1`（注释 + `-AllowSelfSigned` 传输开关）：`9C90AA7CCA2C1BBB7739BC1B90967ADB1989F9C2BC83FB9E8BC8684F708A3692`

## 2. 准备临时部署目录（不要直接在 `build/out` 制造运行态）

```powershell
$src = 'D:\Backup\XYL\XingYu-Launcher-Server\build\out'
$deploy = 'C:\Users\Administrator\AppData\Local\Temp\xyl-r2-baseline'   # 任意临时目录
if (Test-Path $deploy) { Remove-Item $deploy -Recurse -Force }
New-Item -ItemType Directory -Force $deploy | Out-Null
Copy-Item "$src\*" $deploy -Recurse -Force
```

基线端口用 **17010/17011**（避免与 `build/out` 上可能运行的 7010/7011 实例冲突）。在 `$deploy\server.json` 写配置（两种口令来源任选其一）：

**A. 最小配置（沿用 `admin.password`，等价 A4 首启形态；会得到 3 条环境失败 E-01..E-03）**
```json
{ "bind": "127.0.0.1", "port": 17010,
  "https": { "enabled": false },
  "trustedProxies": [], "adminTokenMinutes": 120, "securityHeaders": true, "plugins": {} }
```
启动后管理员口令 = 临时目录里 `admin.password` 的内容（本副本沿用 `build/out` 的值）。`server.json` 留空 `adminPassword`/`adminPasswordFile` 时，服务端沿用已有 `admin.password`。

**B. 推荐门禁配置（HTTPS + 哈希口令 + 自签证书；无环境失败）**
```powershell
Set-Location $deploy
.\xyl_server.exe --gen-cert cert.pfx pfxpass localhost 127.0.0.1      # 生成 cert.pfx
$hash = (.\xyl_server.exe --hash-password 'YourAdminPw-1' | Select-Object -First 1).Trim()
# server.json: adminPassword=$hash, https={enabled:true,port:17011,certPath:"cert.pfx",certPassword:"pfxpass"}
```
（`--gen-cert`/`--hash-password` 为离线命令，不启动服务，语义见 06 §5。）

## 3. 启动与运行

```powershell
# 启动（后台；日志重定向到临时目录）
$p = Start-Process -FilePath "$deploy\xyl_server.exe" -WorkingDirectory $deploy `
      -RedirectStandardOutput "$deploy\run.out.log" -RedirectStandardError "$deploy\run.err.log" `
      -PassThru -WindowStyle Hidden
# 等就绪
Invoke-WebRequest 'http://127.0.0.1:17010/api/v1/health' -UseBasicParsing

# A1 面板自测（cwd 用临时部署目录，结果文件在 .scratch/panel-logs/result.txt）
Set-Location $deploy
node '<测试树>\tests\panel_selftest.mjs' 'http://127.0.0.1:17010' 'YourAdminPw-1'
# 退出码：0 = 无 FAIL（允许 SKIP）；1 = 有 FAIL

# A2 Yggdrasil 自测（默认 http://127.0.0.1:7010，需显式传 -BaseUrl）
powershell -NoProfile -ExecutionPolicy Bypass -File '<测试树>\tests\yggdrasil_selftest.ps1' -BaseUrl 'http://127.0.0.1:17010'
# A2 走 HTTPS + 自签证书（需 PowerShell 7+ 与 -AllowSelfSigned；仅传输层跳过证书信任，断言不变）
pwsh -NoProfile -ExecutionPolicy Bypass -File '<测试树>\tests\yggdrasil_selftest.ps1' -BaseUrl 'https://127.0.0.1:17011' -AllowSelfSigned
# 收尾
Stop-Process -Id $p.Id -Force
```

注意：
- 本机 `node` 可能不在 PATH；可用 DSH 自带运行时，如 `C:\Users\Administrator\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\node\bin\node.exe`（Node 18+ 均可，脚本用内置 `fetch`）。
- `panel_selftest.mjs` 会在测试中**临时改管理员口令再改回**（`TestAdminPw-1` → 原口令）并增删测试账号；请只在临时部署实例上跑，勿对生产实例运行。
- 不要为了让脚本通过去改断言；除 `DIFFS.md` 冻结的 3 条外，本轮未改任何断言。
- **干净部署上的运行顺序**：先跑 A2 再跑 A1（或先 seed 一个账号）。A1 的 section 33 假定 `users.json` 已有 `Steve`；干净 `build/out` 无 `users.json`，而 A2 的 `authserver/authenticate` 会用 `Steve/pw123` 自动注册它。A1 先跑会在冷启动留下 2 条快照相关 FAIL（DIFFS E-04，非服务端回归）。

## 4. 本轮基线结果（2026-12-24，临时部署 `xyl-r2-baseline`，服务端 0.2.0）

| 运行 | 配置 | 脚本 | PASS | FAIL | SKIP | 退出码 | 留档 |
|---|---|---|---|---|---|---|---|
| 原始脚本（未打 DIFFS 补丁） | HTTP + `admin.password` | panel | 462 | 6 | 0 | 1 | `baseline/panel-raw-http.log` |
| 原始脚本 | HTTP + `admin.password` | yggdrasil | 38 | 0 | 0 | 0 | `baseline/yggdrasil-raw.log` |
| 按 DIFFS 跳过后 | HTTP + `admin.password` | panel | 462 | 3 | 3 | 1 | `baseline/panel-adjusted-http.log` |
| 按 DIFFS 跳过后（**推荐门禁**） | HTTPS + 哈希口令 + cert.pfx | panel | 465 | 0 | 3 | 0 | `baseline/panel-adjusted-https.log` |

- 原始 6 个 FAIL = 3 条冻结导航差异（D-01..D-03）+ 3 条环境依赖（E-01..E-03），后者在 HTTPS+哈希口令配置下全部通过；详见 DIFFS.md §1/§2 与 gaps。
- `SKIP 3` 即 DIFFS 冻结的 D-01/D-02/D-03；结果行格式为 `结果：PASS x / FAIL y / SKIP z`。
- yggdrasil 38/0 在 HTTP 配置下取得。2026-12-25 复跑时已在 HTTPS 配置下再跑一次：
  - 不加开关直接指向 `https://127.0.0.1:17011` → 首次 `GetResponse()` 抛 SSL 信任失败（自签证书，脚本自身无容错）；证据 `baseline/rerun-20261225-ygg-https-asis.log`。
  - 加 `-AllowSelfSigned` → 38 PASS / 0 FAIL；证据 `baseline/rerun-20261225-ygg-https.log`。
  - 该失败属测试证书信任前提，不是服务端问题；开关只替换传输层（`Invoke-WebRequest -SkipCertificateCheck`），未改任何断言。

## 5. 已知差异/未覆盖

- 导航差异 D-01..D-03 尚未改为 DOM 执行后断言（本轮只冻结并 SKIP）；`/user/skin` 分组归属待产品确认（DIFFS D-03）。
- 真实浏览器/旧 Chromium 兼容性、面板页面交互未在本门禁覆盖（仍以旧 437 断言的只读 GET/字符串断言为主）。
- 旧脚本里 `panel_selftest.mjs` 的断言计数以运行输出为准；树内副本的 `tests/panel_selftest.mjs` 已增 `SKIP` 计数，故输出与旧版不完全同形。

## 6. 复跑（2026-12-25，新 build/out）

- 触发：2026-12-25 01:0x 重建的干净 `build/out`（v0.2.0；`xyl_server.dll` SHA-256 `5DC6735B7AB3F50219DD82F4CD5250F4694151517E24226ACB7EA76DD47A138A`、`xyl_server.exe` `2C130512815A1DF25F6F176CA352A45FB1308CCA624598A720C4FCC00D4C78C2`，dll mtime 2026-12-25 00:48:57）。
- 临时部署：`%TEMP%\xyl-r2-rerun`（`build/out` 的复制；`build/out` 未被写入，无 `server.json`，`admin.password` mtime 仍为 01:03:58）；端口 **17010/17011**；配置 = 推荐门禁（HTTPS + 哈希管理员口令 + `cert.pfx`；口令由本次 `--hash-password` 生成，未写入仓库）。
- 结果：

| 运行 | 脚本 | PASS | FAIL | SKIP | 退出码 | 留档 |
|---|---|---|---|---|---|---|
| 复跑（推荐配置） | panel（内置 SKIP） | 465 | 0 | 3 | 0 | `baseline/rerun-20261225-panel.log` |
| 复跑 HTTP | yggdrasil | 38 | 0 | 0 | 0 | `baseline/rerun-20261225-ygg-http.log` |
| 复跑 HTTPS + `-AllowSelfSigned` | yggdrasil | 38 | 0 | 0 | 0 | `baseline/rerun-20261225-ygg-https.log` |
| 对照：HTTPS 无开关 | yggdrasil | 脚本首请求即抛 SSL 信任异常，未产出断言计数 | — | — | 1 | `baseline/rerun-20261225-ygg-https-asis.log` |

- 与 2026-12-24 基线一致：panel 465/0/3、yggdrasil 38/0；无新增 FAIL、无新增冻结差异（D-01..D-03 仍 SKIP）；E-01..E-03 在推荐配置下未出现（security 10 项全 ok、`daysLeft` 通过）。
- 未直接覆盖：限流阈值跨重启持久化、审计 trailing legacy 流式/尾部落盘细节、N3、维护 Pre 顺序的独立断言等，需专项验证或并入后续门禁（详见 `gaps/T06.md` R2-46 章）。

## 7. R3 复跑（2026-12-25 02:24 构建，含 N1 本地化）

- 被测：`build/out`（v0.2.0；`xyl_server.dll` SHA-256 `DFF704D63EFEF29DC978EE6BD494E083B54FF6D49AE8A8AFCBC7372DEDAC16BA`、`xyl_server.exe` `3689FC03EB41360DFC0581B58D5C7CA24E57C703C01673B4FA19F1F587C70AF8`，dll mtime 02:24:18）；**干净**（复制时无 `admin.password`/`users.json`/`server.json`）。
- 临时部署 `%TEMP%\xyl-r3-rerun`；17010/17011；配置同 §2B（HTTPS + `--hash-password` 哈希口令 + 自签 `cert.pfx`；`build/out` 未写入——02:38 后 `build/out` 出现 `admin.password/users.json` 是其他实例/任务所致，非本任务）。
- 结果：

| 运行顺序 | 脚本 | PASS | FAIL | SKIP | 退出码 | 留档 |
|---|---|---|---|---|---|---|
| 冷启动，A1 先于 A2 | panel | 462 | 3 | 3 | 1 | `baseline/r3-20261225-panel-cold.log` |
| A2 先（HTTP） | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r3-20261225-ygg-http.log` |
| A2（HTTPS + `-AllowSelfSigned`） | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r3-20261225-ygg-https.log` |
| warm 重启、A2 已创建 Steve 后 A1 | panel | 465 | 0 | 3 | 0 | `baseline/r3-20261225-panel-warm.log` |

- 冷启动 A1 的 3 条 FAIL 已归类：`tls=err,https-protocol=err`（冷启动 5s HTTPS 自检超时，E-05）+ `快照用户列表含真实账号` / `恢复已存在的账号被拒 400`（无 Steve，E-04）。warm 重启并先跑 A2 后全部消失；无断言修改。
- N1 抽检（`baseline/r3-20261225-l10n.log`，状态码/信封结构均不变）：
  - ✅ 本地化：404（`路径不存在: …` ↔ `Path not found: …`）、admin/login 错误口令（`管理员密码错误` ↔ `Incorrect admin password`）、宿主内建 `/api/v1/admin/features` 401、Platform `/api/v1/auth/me` 401、Feat.Admin `/api/v1/admin/users` 401；`Accept-Language: en-US,en;q=0.9` 同效，`X-XYL-Lang: zh-CN` 覆盖之。
  - ❌ 仍为中文（N1 覆盖缺口，**已在 §8 R3b 终验中关闭**）：Feat.Security `/api/v1/admin/security`、Feat.Observe `/api/v1/admin/metrics`、Feat.Data `/api/v1/admin/backup`、Feat.Tools `/api/v1/admin/about`、Feat.Content `/api/v1/admin/notices`、Feat.Ops `/api/v1/admin/maintenance` / `cert` 的管理员令牌 401。
- 说明：一次 warm 尝试因服务进程在两次工具调用之间消失而 `fetch failed`（无 stderr/日志错误，疑似同机其他任务/清理所致；该次留档未纳入门禁计数），重启后复跑即上表结果。
- 证据：`baseline/r3-20261225-server-cold.log`、`r3-20261225-server-warm.log`、`r3-20261225-panel-*.log`、`r3-20261225-ygg-*.log`、`r3-20261225-l10n.log`。

## 8. R3b 终验（2026-12-25 03:25 构建：HTTPS 自检重试 + 6 插件 401 本地化）

- 被测：`build/out`（v0.2.0；`xyl_server.dll` SHA-256 `1D7F2AB8EAF5B28C807C9BC0D7705CD0E4590742E57849D86E4A1C08DD169E0C`，mtime 03:25:41）；复制时 clean（无 `admin.password`/`users.json`/`server.json`）。发布包 `build/package/XYL-Server-v0.2.0.zip` SHA-256 `4aa0138245b11c52d009c2eee13aa58ba4d85bb862446ec593ad75035eae5147`，与 `.sha256` 文件一致。
- 临时部署：`%TEMP%\xyl-r3b-rerun`（285 文件）；17010/17011；HTTPS + 哈希口令 + 自签 `cert.pfx`；**冷启动一次完成**（未做 warmup 重启）。`build/out` 未被本任务写入（结束后仍无 `admin.password`/`users.json`/`server.json`）。
- 结果（**先 A2 后 A1**，冷启动）：

| 顺序 | 脚本 | PASS | FAIL | SKIP | 退出码 | 留档 |
|---|---|---|---|---|---|---|
| A2 HTTP 17010 | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r3b-20261225-ygg-http.log` |
| A2 HTTPS 17011 + `-AllowSelfSigned` | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r3b-20261225-ygg-https.log` |
| A1（A2 后，cold 同一实例） | panel | 465 | 0 | 3 | 0 | `baseline/r3b-20261225-panel.log` |

- **E-05 关闭**：冷启动首次 HTTPS 自检即通过，日志 `HTTPS 自检通过：第 1/2 次尝试（单次超时 10000ms，预热 300ms，重试 0 次）：本机可用 Tls12（TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384）`；`security` 的 `tls`/`https-protocol` 均 ok、`自检 10 项全部 ok` PASS；未 warmup。证据 `baseline/r3b-20261225-server-cold.log`。
- **N1 复核（6 插件管理员 401，状态码 401 / code UNAUTHORIZED / 信封结构不变）**：

| 插件 | 端点（无令牌） | 默认/zh-CN | `X-XYL-Lang: en` |
|---|---|---|---|
| feat.security | `/api/v1/admin/security` | 管理员令牌缺失、格式错或已过期 | Admin token is missing, malformed, or expired |
| feat.observe | `/api/v1/admin/metrics` | 管理员令牌缺失、格式错或已过期 | Admin token is missing, malformed, or expired |
| feat.data | `/api/v1/admin/backup` | 管理员令牌缺失、格式错或已过期 | Admin token is missing, malformed, or expired |
| feat.tools | `/api/v1/admin/about` | 管理员令牌缺失、格式错或已过期 | Admin token is missing, malformed, or expired |
| feat.content | `/api/v1/admin/notices` | 管理员令牌缺失、格式错或已过期 | Admin token is missing, malformed, or expired |
| feat.ops | `/api/v1/admin/maintenance` | 需要管理员令牌 | Admin token required |

- 证据：`baseline/r3b-20261225-l10n.log`、`r3b-20261225-server-cold.log`、`r3b-20261225-panel.log`、`r3b-20261225-ygg-*.log`。
- **E-04 仍为顺序约定**：干净部署仍须先 A2（创建 `Steve`）再 A1；本轮按此顺序，A1 section 33 两条断言 PASS。断言未改。
- 仍未覆盖：导航 D-01..D-03 的 DOM 断言升级；A1/A2 之外的专项（限流阈值跨重启、审计 trailing legacy、N3 等）。门禁只读断言通过不等于写路径/交互全通过。

## 9. R5 复跑（2026-12-25 10:58 构建，/user 个人中心扩展）

- 被测：`build/out`（v0.2.0；`xyl_server.dll` SHA-256 `3B2AEED8594CE8D2A791717C31E5D95F90270A1AF7654446A90F5D202EFDB1A9`，mtime 10:58:13）；发布包 `build/package/XYL-Server-v0.2.0.zip` SHA-256 `71a7c2e82f3720adcdbeba659c20e4d91d54a116845851bba480643f64394b16`，与 `.sha256` 文件一致。
- 状态说明：`build/out` 在复制前已被其他任务做过 `/user` 冒烟（存在 10:59 的 `admin.password`、`users.json`（uismoke）、`audit.jsonl`、`server-20261225.log`）。本任务**只写临时部署**：复制到 `%TEMP%\xyl-r5-rerun` 后删除这些运行态文件恢复 clean 部署；`build/out` 未被本任务写入（其 10:59 运行态保留原样）。
- 临时部署：`%TEMP%\xyl-r5-rerun`（285 文件）；17010/17011；HTTPS + 哈希口令 + 自签 `cert.pfx`；**冷启动一次完成**（未 warmup）；顺序 **A2 → A1**。
- 结果：

| 顺序 | 脚本 | PASS | FAIL | SKIP | 退出码 | 留档 |
|---|---|---|---|---|---|---|
| A2 HTTP 17010 | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r5-20261225-ygg-http.log` |
| A2 HTTPS 17011 + `-AllowSelfSigned` | yggdrasil | 38 | 0 | 0 | 0 | `baseline/r5-20261225-ygg-https.log` |
| A1（A2 后、cold 同实例） | panel | 465 | 0 | 3 | 0 | `baseline/r5-20261225-panel.log` |

- 冷启动 HTTPS 自检首次通过（`第 1/2 次尝试（单次超时 10000ms，预热 300ms，重试 0 次）...Tls12`）；`security` 的 `tls`/`https-protocol` 均 ok；无 warmup。证据 `baseline/r5-20261225-server-cold.log`。
- `/user` 扩展抽检（`baseline/r5-20261225-user-check.log`）：
  - 匿名 `GET /user`：**200** `text/html; charset=utf-8`（4002 字节），17/17 关键元素齐全（`user-center`、`userAvatar`、`userTitle`、`info`、`copyUuid`、`messagesCard`、`skinCard`、`noticeCard`、`statusCard`、`securityCard`、`logout`、`reload`、`pf`、`op`、`np`、`np2`、`pmsg`），引用 `/panel/asset/wwwroot/panel.css`、`panel.js`、`user.js`，ALI=`/api/yggdrasil/`。
  - `GET /panel/asset/wwwroot/user.js`：**200** `application/javascript`（17984 字节，含 `/api/v1/auth/me`、`XYL.userGet`）；`GET /panel/asset/wwwroot/panel.css`：**200** `text/css`（10083 字节，含 `.user-center`/`.user-avatar`）。
  - 已登录（`Steve/pw123`，A2 自动注册）：`GET /user` 仍 **200**、17/17 元素；`GET /api/v1/auth/me` 200（username=Steve）；`/api/v1/messages`、`/api/v1/user/skin`、`/api/v1/notice`、`/api/v1/status` 均 200。
- 无失败原文；SKIP 3 仍为 D-01..D-03；A1 中 `/user` 相关旧断言（`/admin 导航含 href="/user"`、`/user/skin` 页面与 API、`/user/messages` 页面等）未因扩展破坏；未改任何测试脚本/断言。E-04 顺序约定仍适用（本轮按 A2→A1）。
- 未覆盖：真实浏览器执行 `user.js`（登录跳转、DOM 交互）、旧 Chromium 兼容、导航 D-01..D-03 的 DOM 断言升级、A1/A2 外专项（限流跨重启、审计 trailing legacy、N3）。本轮仅验证服务端 HTML/静态资源/关键 API 可获取。