# 服务端第 1 轮 · 还能加什么（research-server）

> 调研对象：XYL Server v1（`XingYu-Launcher-Server`，19 工程 / 9 插件 / 37 功能，分支 `server-v2`，commit `0ca68cd`）。本轮只读：未改源码、未构建、未启动服务；未执行 git（本机 `git.exe` 不在 PATH），以当前盘上工作树与 gaps/设计文档为准。
> 设计基线：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md` … `07-migration.md`；旧实现：`D:\Backup\XYL\src\server-cs\`；旧数据样本：`D:\Backup\XYL\build-server-cs\out\`。
> 证据行号均指当前盘上文件；本轮新发现与 lead 2026-12-24 的 4 项拍板已写入对应条目。

## 0. 本轮拍板结论（2026-12-24，lead 回复）

1. **登录限流恢复**：4 条旧路径 + `>=400`（含 403）计失败，作为本轮 P0/必做候选（实现待派 T04/T11）。
2. **T3-A 级属主语义**：保留现实现（A 级必须有人注册；缺失即启动 fatal）；`01 §2 / 00 A3 / 07 §4` 的“摘除/停用任一 T3 不受影响”对 feat.admin/feat.content/feat.tools 解释为“显式停用需二次确认，重启后跳过校验”；**删包 = 启动失败**。只改文档，由 lead 统一同步。
3. **运行期改密**：v1.1 暂不持久化；但必须把“仅本次运行有效、重启恢复配置文件口令”写进改密成功响应、`/admin/security` 页面与自检文案（必做）；“持久化到 admin.password（来源为 server.json 时拒绝）”作为可选候选另列。
4. **i18n 不排除**：用户最新指示覆盖 `05 §5` 的旧排除条款；纳入候选并给出分期落地（见 A8）。

## A. 候选清单（按 P0 → P2；P0 为发布/切换前门禁）

### A1 [P0·必做] 建立可执行的验收门禁：测试工程 + 旧 A1/A2 回放 + 协议/生命周期套件
- **类型**：工程 / 测试 / CI
- **现状与证据**
  - `XingYu.Server.sln` 只有 19 个工程，无 `*.Tests` 工程；仓库无 `tests/`、`.github/`、`scripts/`（本轮目录扫描）。`gaps/T01.md` §2.6 明说“测试工程未建”；`01 §10` 要求框架一致性、插件生命周期、每插件 xunit、A1/A2/A3 全部进 CI；`07 §1` 的 CI 门禁勾选仍为空。
  - 旧断言基线存在但未进新树：`src\server-cs\panel_selftest.mjs`（82,622 B，437 断言）与 `yggdrasil_selftest.ps1`；新树无副本、无运行记录（gaps 只写“建议整合后跑”）。T04 §3.10 的 43 项协议自测、T05 §3.1 的生命周期冒烟都是临时工程，未入库。
  - **新增证据（A1 差异清单不完整）**：旧 `panel_selftest.mjs:173-181` 断言功能页服务端 HTML 里导航分组 `href="/admin/logs" class="active"`、`nav-count` 等；新版功能页只有 `<div id="xyl-nav"></div>`，由 `panel.js` 客户端渲染（`gaps/T09.md` §5；`XingYu.Web.wwwroot/panel.js:313-323`）。因此这些断言必然失败，但 `07 §4` 的 D1–D5 差异清单未收录它们。
  - `T05 §3.1/§4` 明说未做 ×1000 轮 ALC 泄漏/卸载断言；`T08 §4.2/4.3` 未验证控制台 TTY 与真实信号关停。
- **价值**：A1–A5 与“切换前提”从纸面变成可执行门禁；对 37 功能重写而言，这是唯一能证明“迁移不丢功能/协议不回归”的手段。
- **风险/工作量**：**L**（可分三期）。风险：Win7 构建机无法直接跑部分 CI 环境；旧测试依赖固定口令/旧 HTML 结构；需要先冻结差异清单，防止“边跑边改需求”。
- **与已有 gaps/文档的关系**：**已记未解**（T01 §2.6、T04 §3.10、T05 §3.1、01 §10、07 §1）；本轮的**新点**是 A1 导航断言缺失与 A1/A2 脚本未进树。
- **建议**：一期把 `panel_selftest.mjs`/`yggdrasil_selftest.ps1` 放入 `tests/` 并把导航差异补进 `07 §4`（先冻结）；二期为 Web 协议、插件生命周期（含 ALC 卸载）、Store/API 建 xunit；三期接 CI。可与 A6 的 A5 演练共享夹具。

### A2 [P0·必做] 发布打包与 A4 产物扫描（白名单 staging → 扫描 → zip + sha256）
- **类型**：构建发布 / 安全
- **现状与证据**
  - `build-server.cmd`（214 行）只做 `dotnet publish` → `build\out`，不生成 zip，不按 `06 §4` 白名单拷贝；`README.md:44-47` 也承认“脚本只产出形态 2 目录”。
  - `gaps/T01.md` §8 待办：`server.example.json / LICENSE / README` 未复制进 `build\out`，源码根也缺前两者（`build\out` 无 README/LICENSE/server.example.json；旧版示例在 `src\server-cs\server.example.json`，无出厂口令，可作底稿）。
  - **现场证据**：`build\out` 顶层现有 `admin.password`(25B)、`audit.jsonl`(240B)、`plugins-state.json`(4349B)、`server-20261224.log`(7008B)、`cache/`——任何“把 out 整个 zip”的动作都会违反 A4 与 `06 §4` 黑名单。
  - `06 §4` 白名单/黑名单、`06 §8` 资产名 `XYL-Server-v0.2.0.zip`、`00 A4` 零出厂口令。
- **价值**：阻断口令/令牌/运行数据入包，保证发布包可复现、可校验；A4 发布门禁落地。
- **风险/工作量**：**S/M**。风险：清理/筛选逻辑误删 `plugins` 或 `manifest`；需要保留 `plugins` 的 sha 回填结果；扫描规则不能依赖易变的文件名。
- **与已有 gaps/文档的关系**：**已记未解**（T01 §8、06 §4）；本轮补上 `build\out` 已被运行态污染的实际证据。
- **建议**：新增 `package-server.cmd`（或 PowerShell）只从 `build\out` 的**白名单**复制到 staging；黑名单（`server.json/admin.password/users.json/skins/…/plugins-state.json/ratelimit.json/logs/server-*.log/cache/backups/trash`）命中即失败；扫描 `adminpw-test` 与凭据文件；生成 `LICENSE/README/server.example.json`；zip + `.sha256`。先 dry-run，再在干净目录演练。

### A3 [P0·必做·lead 已拍板] 恢复完整登录失败限流（4 条路径，>=400 计失败）
- **类型**：安全
- **现状与证据**
  - 新管线只守 `/api/v1/auth/login`、`/api/v1/admin/login`，且只把 `401` 记失败：`XingYu.Web.Server.Core/RateLimitOptions.cs:26-31`、`WebPipeline.cs:38,50-61,94-97`；`RateLimitOptions.cs:5` 注释明确“仅两条登录路径的 401”。
  - 旧版守 4 条 POST（`/api/v1/auth/login`、`/api/v1/admin/login`、`/api/yggdrasil/authserver/authenticate`、`/api/v1/user/password`）且 `>=400` 记失败、成功清空（旧 `FeatureSecurity.cs:522-529,585-611`）。
  - **用户可见矛盾**：`XingYu.Plugin.Feat.Security/pages/security.html:43` 仍写“受保护路径 … 4 条 …（仅 POST）”，与实际两条不符。
  - `gaps/T04.md` §3.1 与 `gaps/T11.md` §2.2 已记录此回归；Yggdrasil 认证失败是 403，不进入 `RecordOutcome` 计数。
- **价值**：堵住 Yggdrasil 认证与玩家改密的暴力枚举/撞库面；恢复旧版安全语义；消除安全页文案与实现不一致。
- **风险/工作量**：**S/M**。风险：Yggdrasil 非信封错误体与 429 的交互、403 计失败后的正常业务拒绝（如 REGISTRATION_CLOSED）可能被误计；需要按路径定义失败谓词，并保留 429 本身不计失败（旧逻辑）。
- **与已有 gaps/文档的关系**：**已记未解**（T04 §3.1、T11 §2.2），本轮 lead 已拍板为必做；安全页文案是新增证据。
- **建议**：扩展 `GuardedPaths` 为 4 条；把记账从“仅 401”改为“该路径 >=400 且 !=429”；成功后清桶；对 Yggdrasil 返回 429 时保持原生错误体（不套信封）或确认客户端可解析；补 4 路径的 401/403/429 回归。

### A4 [P1·必做·lead 已拍板] 运行期改密的“仅本次生效”显式化
- **类型**：安全 / 体验
- **现状与证据**
  - `XingYu.Plugin.Platform/AdminAuthCore.cs:135-163`：`ChangePassword` 只改内存、吊销令牌，重启以配置文件为准；注释已写明“不回写 server.json”。
  - `XingYu.Plugin.Feat.Security/SecurityFeature.cs:209-217`：成功响应只有 `{changed:true, revokedAdminTokens:true}`，**没有**“仅本次运行有效”的提示；只有安全自检条目 `:249` 一带提到。
  - 旧文档 `docs\wiki\Security-and-Deployment.md` 残余风险 #2 原文：“运行期改密不回写 server.json：重启后回到配置文件里的值，改密后请同步改配置。” `00-goals.md` P9 列入 5 项旧残余风险。
- **价值**：避免管理员改密后误以为已持久化，重启后旧口令复活；这是“看起来成功、实际回退”的高风险误导。
- **风险/工作量**：**S**。风险：改响应会增加字段（B 级可增），不能改旧字段；旧 A1 若断言精确 JSON 需确认；页面/自检文案要同步。
- **与已有 gaps/文档的关系**：**已记（00 P9 旧残余风险）/未解**；lead 已拍板“先不持久化，但文案必做”。
- **建议**：响应增加 `persistent:false` 与明确 `message`（“已在本进程生效；重启后恢复 server.json/admin.password 中的口令，请同步修改配置”）；`/admin/security` 增加醒目横幅，自检条目同步；如保留旧 JSON 形状，至少确保 message 字段可被前端显示。

### A5 [P1·可选·lead 要求另列] 运行期改密持久化到 admin.password（来源为 server.json 时拒绝）
- **类型**：安全 / 体验（可选增强）
- **现状与证据**：同 A4；启动凭据来源优先级见 `XingYu.Server.App/AdminPasswordProvisioner.cs:37-94`（server.json `adminPassword`/`adminPasswordFile` > 已有 `admin.password` > 生成），以及 `XingYu.Core.SDK/Config.cs` 的解析。若持久化到 `admin.password` 但 server.json 仍带旧口令，下次启动仍会以 server.json 为准，因此只能在来源为 `admin.password`/generated 时持久化。
- **价值**：消除“改密重启回滚”的根因，管理员无需手工改配置；对单机部署最符合直觉。
- **风险/工作量**：**M**。风险：明文口令文件权限（`icacls`）、原子写、与 server.json 的优先级冲突、回滚与测试；安全敏感，需单独评审。来源为 server.json 时若拒绝，会改变“运行期改密总能成功”的旧行为。
- **与已有 gaps/文档的关系**：**新**（旧文档只列为残余风险，未列为 v1.1 候选）。
- **建议**：仅在凭据来自自动 `admin.password`（含首启生成）时写 `admin.password`（临时文件+rename+收紧 ACL）；只要 server.json 显式配置了 `adminPassword` 或 `adminPasswordFile`（无论指向何处）就返回明确错误并提示改配置文件；不修改旧 password/hash 格式。

### A6 [P1·必做] A5 旧数据切换演练与回滚验证（用现成旧数据样本）
- **类型**：工程 / 数据兼容 / 发布
- **现状与证据**
  - `00-goals.md` A5、`07 §1/§2/§5` 要求“旧数据目录原样给新 Server，账号/令牌/皮肤/配置全部可读”，但 gaps 与 README 均无执行记录；`T10 §2` 明说“未在真实宿主端到端”，`T14` 只说旧无链审计“应容忍”。
  - 旧样本现成：`D:\Backup\XYL\build-server-cs\out\`（ASP.NET Core 形态）含 `users.json`（3 用户，含 `createdAt`）、`skins.json`（按用户名为键，`admin`=slim）、`skins/{offline-uuid}.png`、`audit.jsonl`（499,795 B，旧无链行）、`report.json`、`cert.pfx`、`backups/`、`trash/`、`server.json`（含旧 PBKDF2 管理员口令）。
  - 已知需实测的点：`T10 §3.7` 的 `ReplaceUsersJson` 严格校验（残缺 salt/hash 会拒）、`T14 §2.2` 的旧审计行 `chainLegacy`、皮肤按用户名映射到离线 UUID；这些目前只有代码级自测，没有真实旧数据演练。
- **价值**：验证“数据布局不变、切换=换产物、回滚=换回旧二进制”的核心承诺；能在发布前发现真实兼容 bug。
- **风险/工作量**：**S**（主要是复制目录与手工/脚本核对；若发现问题则 M）。风险：必须复制到临时目录，绝不改原旧目录；演练产生的运行态文件不能带回仓库；管理员口令/证书样本只做本地验证。
- **与已有 gaps/文档的关系**：**已记未解**（00 A5、07 §1/§2、T10 §2）；本轮补上“旧数据样本已存在、可直接演练”。
- **建议**：复制旧 out 到临时目录 → 覆盖新 exe/plugins（保留数据）→ 启动 → 逐项核对：health、管理员登录、玩家登录/me、/skins、/api/v1/notice/status、backup/doctor/storage、audit 链状态、report、certlife；然后换回旧二进制验证回滚。将结果回填 `07 §2` 与 gaps。

### A7 [P1·必做] 契约与文档回填（含 T3-A 级属主语义、i18n 排除条款、README）
- **类型**：文档 / 契约
- **现状与证据**（均为实现已变、文档未变）
  - `03 §1.1` 只列 6 个冻结错误码；实现已新增 `NOT_SUPPORTED / CONFIRMATION_REQUIRED / RATE_LIMITED / MAINTENANCE / CONFLICT / BUSY / …`（`XingYu.SDK/Envelope.cs:1-40` 的 `ErrorCodes` 全集）；`03 §4.1` 只列 `GET /api/v1/admin/plugins`，未列 `POST …/reload|enable|disable`（`XingYu.Server.App/BuiltInRoutes.cs:27-31`；`gaps/T08.md` §5.1-5.2 自认待回填）。
  - `03 §4.1` 写 `/admin` “未启用 admin 时 404”，但现实现始终注册（附录 A#11、`gaps/T09.md` §2）；`05 §1` 写 `/auth/login` 为“管理员登录”，附录 C.1 已改为玩家登录（`gaps/T09.md` §2 标记待同步）。
  - `01 §1` 组件图写 Web.Server 依赖 Down.mgr/Task.System，与 `01 §8`/`gaps/T01.md` §2.2 的方向相冲突；`01 §6` 的 cache 归属与附录 E“platform 自管 cache”不一致（`gaps/T07.md` §3.8）。
  - **T3-A 级属主语义**：`01 §2` 写 T3 缺失/损坏=跳过+ERROR，`02 §4` 与附录 A#6 写 A 级路径缺失=启动失败；T05 实现 A 级缺失即 Fatal、显式停用才跳过（`gaps/T05.md` §2.11/§3.3）。`00 A3` / `07 §4` 仍写“摘除/停用任一 T3 不受影响”。lead 已拍板：**保留实现，文档改为“A 级属主删包=启动失败；停用需二次确认、重启后跳过”**。
  - **i18n 排除条款**：`05 §5` 写“不做多主题、i18n、移动端适配”；lead 已确认用户最新指示覆盖该条，需从 05 §5 移除 i18n（移动端仍排除）。
  - `README.md:6` 仍写“本目录当前为波次 1 骨架……未全部完成前整解决方案不可编译属正常”，与 v1 已完成、build/out 可运行的状态不符。
  - 其他：`gaps/T05.md` §3.3、`T08 §5` 标记“设计文档待同步”；`gaps/T15.md` §4.8 记录 deploy 片段非旧字符串逐字节一致（A1 若断言片段需对齐）。
- **价值**：文档是团队唯一事实来源；当前实现/文档分叉会让下一轮实现、测试和发布说明基于错误假设（尤其 A3 验收和 i18n 范围）。
- **风险/工作量**：**S/M**。风险：文档多篇联动（00/01/02/03/05/06/07 + README），容易再漏；需以“实现盘上为准”逐条回填并标注版本。
- **与已有 gaps/文档的关系**：**已记未解**（T01 §2.2、T05 §3.3、T07 §3.8、T08 §5、T15 §4.8）；T3-A 语义、i18n 条款与 README 是本轮新增。
- **建议**：先出一份 v1.1“契约勘误/回填清单”（错误码表、插件操作端点、owner 语义、依赖图、cache 归属、i18n 范围、README 状态），逐条勾销；同步更新 `07 §4` 的 A1 差异清单（与 A1 对应）。

### A8 [P1·用户明确要求] i18n/本地化分期：管理面板 + API 错误文案
- **类型**：i18n / 体验 / 工程
- **现状与证据**
  - 覆盖条款：`05 §5` 原“不做 i18n”；lead 已确认用户最新指示“有关无关都可以做（如以前被忽略的 i18n）”覆盖之。
  - 现状是**全量中文硬编码**：49 个 HTML 页面均 `lang="zh-CN"`；本轮统计 42 个内联 `<script>` 块、65 个内联 `style` 属性、58 个 `class="msg"` 容器；C# 侧各插件的 400/500 文案、`BuiltInRoutes.cs:112-207`、`panel.js`、各页面 JS 直接写中文。A 级 Yggdrasil 错误体本就是英文协议串，不能随意翻译。
  - `Directory.Build.props` 全局 `InvariantGlobalization=true`（`README.md:33`；Win7 无 ICU，D7/U1）：不适合依赖 .NET 的区域性资源/格式化（没有 ICU），**建议走自建字符串表 + 轻量 Accept-Language/配置选择**；日期现有实现已固定 `CultureInfo.InvariantCulture`（如 `AdminCommon.cs:145-151`），保持即可。
  - A1 断言大量中文文案/HTML 字符串（如 `panel_selftest.mjs`）；默认语言必须保持 `zh-CN`，否则旧回归网会碎。
- **价值**：让管理面板和错误文案可切换英文/其他语言（用户明确要求）；为多语言用户/海外部署铺路；同时迫使文案集中、便于评审与测试。
- **风险/工作量**：**L**（49 页面 + 9 插件 + C#/JS 文案；必须分期）。风险：默认语言/协商逻辑破坏 A1；HTML 内联文案与服务端模板/客户端导航混用；插件热重载要能刷新语言包；不引入前端构建链（05 §5 仍保留“零依赖”约束）。
- **与已有 gaps/文档的关系**：**新**（旧 `05 §5` 排除；用户指示覆盖）；与 A7 的 05 §5 修订联动。
- **可落地分期方案（建议）**
  0. **基线与规则（S）**：定语言协商与默认值——默认 `zh-CN`；管理面板语言来自 `server.json` 可选 `uiLanguage` + 登录后 `localStorage[xyl_lang]`（显式切换），**不**默认跟随浏览器；API 错误默认 `zh-CN`，仅显式 `Accept-Language`（或 `X-XYL-Lang`）才切换，确保旧 A1 不改请求头即通过。SDK/Core 增加只读 `ILocalizer`（`T(key, args)`）+ JSON 字符串表；插件只依赖 SDK。A 级 Yggdrasil 原生错误体保持英文；`/api/v1/*` 只翻 `error.message`、错误码/状态码不动。
  1. **宿主与公共层（M）**：`BuiltInRoutes`/`BuiltInPages`（/、/admin/plugins、features/plugins API 错误）、PanelCore 的 login/admin/user、`panel.js` 公共导航与 401 文案，先建 `zh-CN` 表（值=现文案，零行为变化）与 `en` 表；模板引擎增加受控的翻译占位（例如 `{{t:key}}`）或页面加载后 `data-i18n` 替换，**默认输出不变**。
  2. **37 功能页与错误文案（L）**：各插件页面/内联 JS 抽 key；插件包增加 `i18n/zh-CN.json`、`en.json`（随插件 ALC 生命周期）；9 个插件的 `WriteErrorAsync` 文案统一走 `ILocalizer`。页面仍是静态 HTML + ES5，不引框架。
  3. **验证与防回退（S）**：旧 A1 默认中文全过；新增 `Accept-Language: en` / 切换按钮断言；加静态检查/评审清单，禁止新增裸中文 API 文案；更新 `05 §5`（移除 i18n 排除、保留零框架/移动端排除）与 `03`（message 可本地化、错误码/状态码不可变）。
  - **范围建议**：第一版只做 `zh-CN` + `en`；控制台/CLI 帮助可后置；公开页 `/status`/`/notice` 可作为第 3 期；文档/README 翻译不在服务端 i18n 内。

### A9 [P2] 管理面板无障碍基础改造（不换皮）
- **类型**：可访问性 / 体验
- **现状与证据**
  - 本轮扫描 49 个页面：`aria-` 仅 1 处（`report.html:154` 的 SVG label），`role=` 0 处；58 个 `class="msg"` 容器没有 `role="status"`/`aria-live`，动态结果对读屏不可见。
  - `panel.js:175-222`：导航下拉按钮有 `aria-expanded`（旧 A1 也在断言，`panel_selftest.mjs:153-155`），但无 `aria-controls`；搜索框只有 `placeholder`（:189-193）无 label；`openPanel` 把焦点移入搜索，`closePanel`/Esc 后不返回按钮（:260-294）；无焦点陷阱/roving tabindex。
  - 仅 `input`/`.nav-more-search` 有显式 focus 样式（`panel.css:15,84`），按钮/链接依赖浏览器默认；表格无 `<caption>`；无 skip link；激活导航以颜色/下边框为主，未用 `aria-current="page"`。
- **价值**：键盘/读屏用户能完成登录、导航、发送操作；对高密度管理台是低成本的质量提升；旧测试已把 `aria-expanded` 当契约，说明无障碍不是新方向。
- **风险/工作量**：**S**（不改视觉，主要是属性、焦点管理与少量 CSS；逐页加 `aria-live` 可用脚本/模板统一）。风险：42 个内联脚本页面的重复改造；不要改动旧 A1 断言的选择器/结构。
- **与已有 gaps/文档的关系**：**新**（旧 `05 §5` 只排除 i18n/移动端，未排除无障碍；gaps 未记录）。旧 A1 已断言 `aria-expanded`。
- **建议**：公共脚本统一处理：`.msg` 默认 `role="status" aria-live="polite"`（错误用 assertive）；按钮 `aria-controls`、关闭返回焦点；搜索 `aria-label`；`aria-current="page"`；`:focus-visible` 样式；skip link；表格 caption。先做 panel.js + PanelCore 3 页 + 模板可复用片段，再批量注入到插件页。

### A10 [P2] 日志落盘位置、轮转与留存（含磁盘日志可见性）
- **类型**：运维 / 可观测性
- **现状与证据**
  - `XingYu.Server.App/Program.cs:46` 把 `paths.BaseDir` 传给 `LogBus`，日志写到部署根 `server-yyyyMMdd.log`；而 `XingYu.Core.SDK/Logging.cs:151-168` 默认目录是 `<exe>/logs`，附录 C#3 写 `logs/server-yyyyMMdd.log`；`build\out` 实见根下 `server-20261224.log`。`06 §3` 布局未列日志目录。
  - `Logging.cs:311-325` 仅按天追加，**无大小轮转、无保留天数、无清理**；本轮在 feat.ops 的 tasks/schedule 也未见清理 `server-*.log` 的任务（`search` 仅看到备份/trash/cache/sweep-tmp）。`/admin/logs` 的查询/下载走内存环（`gaps/T14.md` §2.11），不读磁盘日志。
  - 每个请求写一条 ACCESS（`WebPipeline.cs:113`），长期运行会持续累积；磁盘日志含用户名/IP/路径，属敏感运行数据。
- **价值**：避免磁盘被日志撑满；统一目录便于打包排除/备份；保留策略让管理员可控；与“日志实时页只有 2000 行内存”形成可用的历史日志。
- **风险/工作量**：**S/M**。风险：清理策略误删排障所需日志；改到 `logs/` 会改变现有部署的路径（B 级、内部）；需保留 `server-yyyyMMdd.log` 格式与现有日志页。
- **与已有 gaps/文档的关系**：**新**（gaps 只记 memory ring/审计轮转；附录 C#3 与实现路径不一致已在 T08 备注提及，但无候选）。
- **建议**：统一写 `<base>/logs/`；新增 `logRetentionDays`（默认如 14/30，0=永久）并在启动/每日 rollover 清理；单文件超限可按日切分或另加 `.1`；把 `logs/` 纳入 `06 §4` 黑名单与打包排除；`/admin/logs` 可选提供磁盘文件列表/下载（只读，管理员）。

## B. 明确认为被忽略但值得做（未进 A 的项）

| # | 项 | 证据/说明 | 价值与工作量 |
|---|---|---|---|
| B1 | 请求关联 ID（`X-Request-Id` 贯穿访问日志/异常日志） | `WebPipeline.cs:76` 未处理异常日志与 `:113` 访问日志无共同 ID；两行只能按时间/路径猜关联 | 排查 500/慢请求；**S** |
| B2 | Win7/TLS 实机验收清单 | `gaps/T04.md` §3.11 实测 Win7 SChannel 偶发 `SEC_E_UNSUPPORTED_FUNCTION`，建议浏览器/Node 再测 HTTPS；`gaps/T08.md` §4.4 未用真实 `cert.pfx` 跑 HTTPS 冒烟 | 目标系统 Win7 SP1；HTTPS 可选但证书/自检是发布面；**S**（手工） |
| B3 | 构建可复现性（NuGet lock/离线 runtime pack） | `build-server.cmd:29-34` 默认华为云镜像；runtime pack 只在被 ignore 的 `.scratch/dotnet-home`；无 `packages.lock.json`/`nuget.config` | 构建机网络/镜像变化时发布可复现；**S/M** |
| B4 | 审计链按需校验端点 | `AuditFeature.cs:78-88` 暴露的是启动时链状态；运行中文件被改后无重新校验入口（T14 §2.2 也提未提供跨重启校验端点） | 合规/运维可验证；**S** |
| B5 | 插件 SDK/开发指南 | `01`、`03` 分散在仓库外；manifest/三种形态/ALC 纪律/生命周期/命令/任务/服务契约无单一开发文档；v2 计划 drop-in 插件 | 降低内部/后续插件接入成本；**S/M** |
| B6 | T3 插件资产随属主生命周期（`/panel/asset` 动态派发） | `PanelCorePlugin.cs:33-43` 在注册时枚举资产并逐条登记精确路由；`gaps/T09.md` §4.2 明说 T3 后续新增 `lib/` 资产不会登记；当前 9 包 `lib/` 均为 0 文件，影响为未来 | 未来热重载带 JS/CSS 的插件；**M**（宿主资产登记/前缀派发） |

> 另：`01 §9/§10` 的 ALC 泄漏 ×1000 与协议套件属 A1；`07 §6` 的 HTTP 解析面/回滚窗口属发布后观察，本轮不另列。B2/B3 是“验收/构建”类，不是新功能。

## C. 明确排除的候选与理由

| 候选 | 排除理由 |
|---|---|
| 移动端适配/多主题/SPA/前端框架（i18n 已单列 A8） | `05 §5` 明确不做；会破坏零依赖/旧 A1 前端约束；移动端/框架不因 i18n 解禁而纳入 |
| Windows 服务/计划任务托管框架 | `06 §7` 明确沿用旧版“部署助手生成片段”的方式，不引入新服务框架；可作为部署文档扩展，不立项 |
| 第三方插件市场/签名沙箱/drop-in 目录监听 | `00 N3` 明确 v1 不放第三方；目录监听与独立 `--reload` 是 v2 预留（`01 §5`）；本轮仅 B6 处理现有 T3 资产边界 |
| HTTP/2、keep-alive、Range/ETag、大文件代理 | `03 §1.1` 冻结 `Connection: close`、无 keep-alive/资源大文件代理；v1 不做；引 HTTP/2 会扩大自研协议面 |
| 去 CSP 的 `unsafe-inline` | 当前 CSP 与旧版逐字节一致（`WebHeaders.cs:22-26`）；42 个内联脚本/65 个内联 style 的改造大，且 U2 将把管理令牌迁到 HttpOnly Cookie，届时收益/时机更好；本轮不单列 |
| “错误文案一致性”单独立项 | API 错误码已集中 `ErrorCodes`；主要不一致是文案硬编码/中文（A8 解决）与文档未回填（A7 解决）；无独立价值 |
| 新增第 38 个编号功能 | `00 G3`/`02 §4` 固定 37 功能；v1 不加新编号功能；插件状态页已作为宿主内建页存在。用户要求的是 i18n 等质量项，不是扩功能面 |
| Prometheus/OTel 指标外送、自动更新检查 | 当前无指标/更新器设计；自部署小规模，先做 B1/B4 与 A10；引入外送会新增依赖/端点/鉴权面，收益不足 |

## D. 饱和判断

**MORE**

理由：v1 主功能已落盘并做过产物冒烟，但“可发布/可切换”的证据链仍未闭合（A1 测试门禁、A2 打包、A6 旧数据演练未执行）；安全面有 A3 限流回归与 A4 改密误导两个明确缺口；文档/契约 T3-A 语义与 i18n 范围需要同步；体验与运维面（A9/A10/B1–B6）仍有低成本高收益项。**不是饱和状态**。下一轮复研应优先核对 A1–A3 是否落地、A6 是否用旧样本跑通，以及 A7 文档是否回填。

---

### 本轮未做的事（只读边界）
- 未运行 `dotnet build`、未启动 `xyl_server.exe`、未跑 `panel_selftest.mjs`/`yggdrasil_selftest.ps1`；所有运行时判断基于源码/gaps/产物清单与旧数据样本。
- 未验证 `commit 0ca68cd`（`git` 不在 PATH）；未修改 gaps、设计文档、源码、build 产物；仅写本报告。
