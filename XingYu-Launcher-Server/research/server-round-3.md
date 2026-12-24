# 服务端第 3 轮 · 还能加什么（R3 · research-server-r2）

> 对象：XYL Server v1（`XingYu-Launcher-Server`）。基线：`server-v2` `c20dfad`（R2 收口二）；前序 `6e5231a`（R1）、`e3d7e2e`（R2 client）。**本机 `git` 不在 PATH，commit 基线未独立核实**，结论以盘上文件、tests 与 gaps 为准。
> 只读：未改源码/gaps，未构建、未启动服务、未写 git；仅写本文件。证据行号均为当前盘上文件。

## 0. 结论

**MORE（未饱和）**。R2 服务端改动均已落盘并留下实测记录；剩余项中 **N1 服务端 API 错误文案语言协商 Phase 0** 是唯一 P1 且规则已拍板，A9（无障碍）、A10（日志留存）是 S/M 的低风险质量项。其余（xunit/协议套件/A3/CI、完整面板 i18n、可复现构建、插件指南、审计校验端点、T3 资产生命周期等）工作量大或价值频率低，放 backlog。

**现在值得做（3 条）**：N1 Phase 0、A9、A10。
**backlog/需产品决策**：A1 主体、A8 完整面板 i18n、B1/B3/B4/B5/B6、回滚脚本、N5、API.md/README 文档勘误。

## 1. R2 落地核销

| 项 | 状态 | 证据 |
|---|---|---|
| A1 旧 A1/A2 入树 | **部分落地** | `tests/panel_selftest.mjs`、`yggdrasil_selftest.ps1`、`DIFFS.md`、`baseline/*.log`；`panel 465 PASS/0 FAIL/3 SKIP`、ygg HTTP/HTTPS 各 `38/0`（`tests/README.md:79-114`，`tests/DIFFS.md:7-15,47-50`）；仍无 xunit（`*.Tests.csproj`=0）、无 `.github`、sln 仍 19 工程；3 条导航断言仍 SKIP（DOM 执行后断言未做） |
| A6 旧数据演练 | **已做** | 切换通过、回滚需移除 v2 x64 运行时文件（`gaps/T08.md:121-150`）；`07-migration.md:31-54` 已改写回滚步骤与 trailing legacy 说明；旧样本哈希未变 |
| N3 去明文旧口令 | **已落地** | `gaps/T01.md:162-177`：删除 `$binaryLiteralAllowed`；扫描 `0 exceptions`；独立复扫 build/out 与解包 zip 的 UTF-8/UTF-16LE 旧口令 **0 命中**；zip sha256 `37acc243…1a0f` |
| N4 限流阈值持久化 | **已落地（代码）** | `FileRateLimiter.cs:12-13,277-285,338-353,437-445`：阈值与桶同文件；启动先恢复阈值；`gaps/T04.md:93-99` 17 项自测；`07-migration.md:62`。**页面提示未补**：`security.html` 无“阈值重启仍生效”文案（T04:97 已备注） |
| Pre 链 tier 倒序 | **已落地** | `gaps/T08.md:159`（task-43）：`/skins` 维护中由 200 修为 503，`/api/yggdrasil/` 403，`/api/v1/health` 200；`gaps/T15.md` §6；A1 维护态断言 PASS（`T06:204`） |
| 审计 trailing legacy | **已落地** | `gaps/T14.md:73-88`：无链行只计 legacy、不重置链尾；篡改/删链行仍 broken；9 条自测 PASS；`04-data-model.md:34`、`07:53` 已回填；A1 无独立断言（`T06:202`） |
| 构建防挂起 | **已落地（缓解）** | `gaps/T01.md:180-193`：`MSBUILDDISABLENODEREUSE=1`、`DOTNET_CLI_USE_MSBUILD_SERVER=0`、`UseSharedCompilation=false`；未加超时看门狗，若再挂起仍靠人工（`T01:171`） |
| wiki/HANDOFF/README/00–07 | **已回填** | wiki 7 页已标 v2/旧 C# deprecated（`Getting-Started/Server/Home/Security-and-Deployment/Troubleshooting/Development`），HANDOFF 标注历史归档；README:114-133、docs 00–07 已更新。**残留**：`docs/API.md` 仍为 v0.1“唯一契约”/明文传输（见 §3）；README:123,128 仍写“A2 未在 HTTPS 重跑”（与 tests/README §6 冲突） |
| N5 `CONFIRMATION_REQUIRED` 常量 | **未落地** | `XingYu.SDK/Envelope.cs:4-35` 无该常量；`BuiltInRoutes.cs:145`、`BuiltInPages.cs:72` 仍字面量；`03-api-contract.md:30` 仍写“后续应纳入” |
| N6 构建挂起 | **部分（见上）** | 环境变量规避；无 watchdog；`build-server.cmd:146-158` 重试仍只认非零退出 |
| A9 / A10 | **未落地** | 见 §2 证据 |
| B1 / B3 / B4 / B5 / B6 | **未落地** | 见 §3 证据 |
| A8 / N1 服务端 i18n | **规则已拍板，未实现** | 服务端树无 `Accept-Language`/`X-XYL-Lang`/`ILocalizer`；`WebPipeline.cs:125-135`、`AccountRoutes.cs:66,117,160` 中文硬编码；docs 只有界面语言的显式切换（`03:32`、`05:61`），未写 API 错误文案协商规则 |
| B2 Win7/TLS | **服务端传输侧已覆盖** | A1 推荐配置 HTTPS 跑通（`tests/README.md:86`）；A2 HTTPS+自签 `38/0`（`tests/README.md:107-112`）；剩余真实浏览器/CEF 与证书信任体验属客户端/现场验收 |

> R2 主体验证由临时自测/演练完成；`panel 465/0/3` 与 `ygg 38/0` 只覆盖旧 A1/A2 语义，不覆盖限流阈值重启、trailing legacy、N3、Pre 顺序等新改动（`gaps/T06.md:197-207` 自述）。

## 2. 现在值得做（≤3）

### N1 [P1] 服务端 API 错误文案语言协商 Phase 0（默认 zh-CN；显式语言头才 en）
- **类型**：i18n / 契约 / 体验
- **现状与证据**
  - lead 已拍板规则：默认 `zh-CN`；仅显式 `Accept-Language` / `X-XYL-Lang` 才英文；Yggdrasil 协议错误保持英文；429 `errorMessage` 跟随协商。服务端树尚无任何实现（grep 0）；`03-api-contract.md:32` 只写“界面语言显式切换、`error.message` 允许本地化”，未写 API 协商头；`05-panel.md:61` 明确界面不按 `Accept-Language` 自动切换（与 API 错误文案协商是两回事）。
  - 硬编码中文：`WebPipeline.cs:125-135`（429 信封与 Yggdrasil `errorMessage`）、`XingYu.Plugin.Platform/AccountRoutes.cs:66,117,160`（登录/改密/管理员登录）；`PlatformPlugin.cs:57` 500。客户端英文模式把服务端 message 原样展示（`D:\Backup\XYL\ui\app.js:702`），即“英文界面 + 中文错误”。
- **价值**：补上用户要求的 i18n 最后一公里（客户端已双语）；默认中文保 A1，显式头才变；错误码/状态码不动即可控。为面板 i18n 先立“语言选择”基础设施。
- **范围建议（Phase 0，不碰 49 个面板 HTML）**：定并写入 `03`：语言解析优先级与头名、默认值、Yggdrasil 例外；在 SDK/Core 加最小语言能力（如 `ReqCtx` 只读 Language 或 SDK `ILocalizer.T(key,args)` 二选一，避免大改）；本地化 **宿主管线（404/405/429/500）+ 内建路由 + Platform 登录/注册/改密/管理员登录 + Yggdrasil 429**；其余插件与 49 页进 Phase 1/2（backlog）。新增 `Accept-Language: en` 断言（不改变无头请求的中文断言）。
- **风险/工作量**：**M**。`InvariantGlobalization=true` 无 ICU → 只能自建字符串表（不要 ResourceManager/区域性格式化）；默认中文必须保留旧 A1 文案；错误码、HTTP 状态、信封结构不可变；Yggdrasil 只动 `errorMessage`、不动 `error`；语言头解析要容忍多值/大小写/q 值，非法值回退 zh。
- **查重**：R1 A8 / R2 N1 的未落地部分；本轮是明确的 **Phase 0 切片**，完整面板多语言仍在 backlog（§3）。

### A9 [P2] 管理面板无障碍基线（共享 `panel.js` 单点，不改视觉）
- **类型**：可访问性 / 体验
- **现状与证据**：49 个 HTML 中 45 个引用 `panel.js`；**未引用的 5 个 partial 均无 `.msg`**，即所有带消息容器的页面都加载了 `panel.js`。页面统计 `aria-` 1 处、`role=` 0 处、`aria-live/aria-current` 0 处、`class="msg"` 58 处。`panel.js:177-193`：导航按钮只有 `aria-expanded`（无 `aria-controls`），搜索框只有 placeholder（无 label）；`.261-270`：打开聚焦搜索，关闭不返回按钮；`:285-294` Escape 关闭但不还焦点；`:205-210` 当前项只有 `class="active"`，无 `aria-current="page"`。
- **价值**：键盘与读屏用户可完成导航/看操作结果；动态结果（保存/删除/错误）从不可朗读变为可朗读；旧 A1 已把 `aria-expanded` 当契约，补全是一致的基线。
- **范围/验收（S）**：`panel.js` DOM ready 后给 `.msg` 统一加 `role="status"`/`aria-live="polite"`（错误容器可用 assertive，若无法区分则统一 polite）；`aria-controls` + panel id；搜索 `aria-label`；关闭/失焦/Escape 返回按钮焦点；当前导航项 `aria-current`；`panel.css` 补 `:focus-visible`。不改 HTML 字符串结构、不改布局；运行 `panel 465/0/3` 与 `ygg 38/0` 应不变（旧断言是 GET/HTML 字符串，不查这些动态属性）。
- **风险/工作量**：**S**。风险：注入时机晚于页面内联脚本时，早期消息不会被朗读（可接受，后续模板化再补）；ES5 与旧浏览器兼容；不要在重启/刷新后丢失属性（DOM ready 重建即可）。
- **查重**：R1 A9 未落地；本轮给出单文件、最小范围的落地方式，不是新需求。

### A10 [P2] 日志留存与轮转（先加留存，不迁目录）
- **类型**：运维 / 可观测性
- **现状与证据**：`XingYu.Server.App/Program.cs:46` 把 `paths.BaseDir` 传给 `LogBus`，日志落在部署根 `build/out/server-20261225.log`（当前 3,871 B）；`XingYu.Core.SDK/Logging.cs:151-153` 的默认目录其实是 `<exe>/logs`，与 App 实际传参不一致；`:317-320` 只按天 Append，无大小轮转、无保留天数与清理。`README.md:106` 打包按 `*.log` 跳过，日志不会进发布包。
- **价值**：单机长期运行（ACCESS 每请求一行）不无限吃盘；保留窗口可控；与备份/排障策略一致。
- **范围/验收（S/M）**：新增可选配置（如 `logRetentionDays`，默认 30，0=永久；建议落 `server.example.json` 并在 `04/06` 写明）；启动与跨天 rollover 时删除早于保留期的 `server-*.log`，**永不删当天**；可加单文件上限（如 50MB 切 `.1`）但非必须。**目录迁移 `logs/` 另议**（会牵动 04/06、打包白名单、既有部署与旧脚本）；本项保持当前路径以最小改动。
- **风险/工作量**：**S/M**。风险：清理策略误删排障日志 → 默认保守（30 天、只删匹配文件名、只删旧日期）；`Logging.cs` 是共享 SDK，改动需回归日志页/控制台；保留天数配置解析需与 AppConfig 既有默认/校验一致。
- **查重**：R1 A10 未落地；本轮缩小为“留存先做、目录迁移后议”，不是重复立项。

## 3. Backlog / 需产品决策

| 项 | 为什么现在不做 / 决策点 | 量级 |
|---|---|---|
| **A1 主体**：xunit 插件单测、Web 协议一致性套件（chunked/畸形/超长头/413/100-continue）、A3 ×N ALC 卸载断言、DOM 导航断言、CI | 均为大工程；CI 需先决定 Win7 自托管 runner/手工触发方式；DOM 需要浏览器或 DOM 环境；3 条 SKIP 中 D-03 `/user/skin` 分组还要产品确认（DIFFS:15） | L（CI 需决策） |
| **A8 完整面板 i18n（Phase 1/2）** | 49 页 + 58 `.msg` + 42 个内联脚本（R1 统计）；需 SDK 字符串表、9 插件字典、页面模板化，零框架约束下工作量大；N1 Phase 0 是前置 | L |
| **B1 请求关联 ID**（`X-Request-Id` 贯穿 500 与 ACCESS） | S；建议随 N1 修改 `WebPipeline` 时一并做（该文件仅两处日志），单独排期收益有限 | S（可合并） |
| **B3 可复现构建**（NuGet lock / 离线 runtime pack） | 当前 build/out 依赖本机 mirror 与已缓存 runtime pack（README:39-41）；需决定是否把 pack 入库/固定源；无 lock/nuget.config（本轮扫描 0） | M（需构建决策） |
| **B4 审计按需校验端点** | `AuditFeature.cs:31-32` 只有 GET 明细/CSV；链状态来自启动快照（`:85-87`）；运行中篡改无重校验入口。频次低，回滚窗口已有 trailing legacy 容忍 | S/M |
| **B5 插件 SDK/开发指南** | `docs` 无独立 plugin/SDK 指南（本轮仅命中 `Development.md` 名称）；插件 manifest/三形态/ALC 纪律分散在设计文档；v2 drop-in 前需要 | M |
| **B6 T3 插件资产生命周期** | `T09.md:43-44`：PanelCore 注册时枚举 `lib/`，之后新增/热重载需重载 PanelCore；当前 9 包 `lib/` 影响为未来；需宿主前缀派发或资产登记服务（SDK 变更） | M（未来） |
| **回滚脚本/运行时文件清单** | `07:37-43` 已文字说明移除约 187 个 v2 运行时文件并实测；但无机器可读清单/脚本，人工识别有误删风险。需运维决策是否值得自动化 | S/M（需决策） |
| **N5 `ErrorCodes.ConfirmationRequired`** | `Envelope.cs` 缺常量、`BuiltInRoutes.cs:145`/`BuiltInPages.cs:72` 字面量；S，可随任意触及错误码的改动顺手清零 | S（微） |
| **文档残留**：`docs/API.md` v0.1 / “唯一契约” / 明文传输；README:123,128 “A2 未在 HTTPS 重跑” | 前者与 `03`/v2 HTTPS 的权威边界需文档 owner 决定（升级为 v0.2 或标注兼容面；根 README:32 仍称其“唯一权威”）；后者与 `tests/README.md:107-112` 的 HTTPS 复跑事实冲突 | S（文档 owner） |
| **N4 页面提示**：`security.html` 未说明阈值重启仍生效 | `T04:97` 已备注；随文案/文档任务补一句即可 | S（微） |
| **插件市场/签名沙箱/drop-in 自动加载** | v1 明确不做（`00 N3`、`01 §5`）；v2 再议 | 决策后 |

## 4. 已关闭 / 不立项

- **N3 去明文**、**A6 切换/回滚**（文档已修；48h 观察期属上线操作，不是代码项）、**wiki 旧 C# 说明**、**N6 根因缓解**（环境变量；watchdog 仅在复发时再议）、**B2 服务端传输层**（A1/A2 HTTPS 已覆盖；剩余真实浏览器/CEF 与证书体验归客户端/现场）。
- 维持 R1/R2 排除：移动端/多主题/SPA/前端框架；新增第 38 功能；Prometheus/OTel 等外送；恢复根 `/authserver` 别名（lead 已拍板不做）；HTTP/2、keep-alive、Range。
- 发布前 clean 重建/重打包/核 sha 属发布清单（当前记录 `37acc243…`；任何源码/文档改动后须重算），不单列为候选。

## 5. 饱和判断

**MORE**。N1 是已拍板规则但未实现的 P1（英文客户端仍显示中文错误），A9/A10 是低成本、边界清楚的质量项；它们不是 backlog 里的大工程。若 N1 Phase 0、A9、A10 落地，下一轮可复核剩余 backlog 是否有必要启动（特别是 CI 与完整 i18n），届时更接近 **SATURATED**。

**下一轮建议核对**：N1 Phase 0 的协商头/默认中文断言与 docs 03 联动；A9 后 465/0/3 与 ygg 38/0 不回归；A10 留存清理不误删当天/不误删非 `server-*.log`；README:123,128 与 API.md 的文档决定。

## 6. 本轮未做（只读边界）

- 未运行 `dotnet build`、未启动 `xyl_server.exe`、未重跑 A1/A2；测试结果引用 `tests/README.md`、`tests/DIFFS.md`、`tests/baseline/*.log` 与 gaps 的实测记录。
- 未改源码/gaps/设计文档/README/API.md；未执行 git（本机无 `git` 命令）；仅写本文件。
