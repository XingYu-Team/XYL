# 服务端第 4 轮 · 终审（R4 · research-server-r2）

> 对象：XYL Server v1（`XingYu-Launcher-Server`）。基线：`server-v2` `96b0aad`（R3 终验）；本机 `git` 不可用，commit 未独立核实，结论以盘上源码、tests、gaps 与设计文档为准。
> 只读：未改源码/gaps，未构建、未启动服务、未写 git；仅写本文件。

## 0. 结论

`SATURATED: 无可新增项`

R3 的三项 now（N1 Phase 0、A9、A10）均已落地并通过终验；本轮复核未发现新的、小/中工作量且可立即实施的 now 级代码/契约候选。剩余项全部属于 backlog（xunit/CI、DOM 断言升级、完整面板 i18n Phase 1/2、插件非管理员文案、B1–B6）、产品/运维决策（E-04 门禁顺序、回滚脚本、日志目录迁移）或不足以单开 now 的微收尾（见 §2 末）。

## 1. R3 项核销（终验状态）

| 项 | 状态 | 证据 |
|---|---|---|
| N1 Phase 0 服务端错误文案 | **已落地** | `XingYu.SDK/ReqCtx.cs:57,73`（`Language`，默认 zh-CN）；`XingYu.SDK/Localization.cs`、`XingYu.Core.SDK/Localization.cs`（zh/en 字典）；`03-api-contract.md:33-39`（`X-XYL-Lang` → `Accept-Language` 按 q → zh-CN；CORS 头保持冻结）；`gaps/T06.md:329-343`：6 插件管理员 401 en/zh 抽检 6/6（Security/Observe/Data/Tools/Content/Ops），状态码/信封不变；默认 zh 中文断言不变（`03:39` 范围说明） |
| A9 面板无障碍 | **已落地** | `XingYu.Web.wwwroot/panel.js:173,184,198,216,264-267`（aria-current/controls/label）、`:336-346`（.msg role=status + aria-live，错误 assertive）、`:389-396`（服务端导航补 aria-current）、`:401-416`（运行时 skip link，目标首个 `<main>`）；`panel.css:98-103`（skip-link、focus-visible）；未改插件 HTML；所有带 `.msg` 的页面均加载 panel.js，43 个页面均有 `<main>` |
| A10 日志留存 | **已落地** | `XingYu.Core.SDK/Config.cs:46,49,99`（默认 30、0=永久、静态 ReadLogRetentionDays）；`Logging.cs:193,347`（LogRetentionDays/永久保留提示）；`XingYu.Server.App/Program.cs:46-49`（创建 LogBus 前读配置）；`gaps/T08.md:165-181`（启动/跨天清理、不删当天、不删非匹配、文件名+mtime 双条件、0/负数/非整数测试）；`04-data-model.md:35,50`、`06-deployment.md:59` 已回填 |
| E-05 冷启动 HTTPS 自检 | **已关闭** | `XingYu.Web.Server/WebServer.cs:346-410`（预热 300ms、单次 10s、最多 2 次尝试、仅 TLS1.2 成功才通过）；`gaps/T06.md:319-327` 冷启动首次通过；README:122,130 已记录关闭 |
| 门禁 | **通过** | R3b 冷启动、先 A2 后 A1：A2 HTTP/HTTPS 各 38/0、A1 465/0/3（`tests/README.md:138-163`、`tests/DIFFS.md:66-70`）；E-04 仍为“先 A2 后 A1”顺序约定（创建 Steve），断言未改 |
| A4 发布包 | **通过** | zip sha256 `4aa0138245b11c52d009c2eee13aa58ba4d85bb862446ec593ad75035eae5147`，与 sidecar 一致（`gaps/T06.md:304`）；A4 零例外 |
| N5 常量 | **已关闭** | `XingYu.SDK/Envelope.cs:36` 已有 `ConfirmationRequired = "CONFIRMATION_REQUIRED"` |
| 文档同步 | **当前一致** | 本轮审计期间 `03/05/06/07/README/API.md` 的 N1 覆盖、E-05 关闭、6 插件 401 已同步为最新（05 §6 已改为“6 个插件管理员 401”）；未再发现旧“仍中文/待修”表述 |

## 2. A) 新发现的 now 候选

**无。** 本轮检查了 R3 改动本身及周边，未发现需要现在开任务的代码/契约问题：

- N1 默认中文不变、显式 en 生效；6 插件 401 已覆盖；非管理员 401/403/503 属已知 backlog（`03:39`、`T04:200`），不是新发现。
- A9 skip link 有目标（43 个页面均有 `<main>`）；面板 JS 动态属性不影响旧 A1 的 HTML 字符串断言；R3b 已复跑 465/0/3。
- A10 清理规则保守（当天不删、非匹配不删、文件名+mtime 双重判断），自测覆盖 0/负数/非整数；无发现回归。
- `--gen-cert` 早前“不退出”观察已复测为 2s exit 0（README:122、07 D10），不成立为缺陷。
- CORS `Access-Control-Allow-Headers` 不含 `X-XYL-Lang` 是 03:38 明确冻结的决定，不是遗漏（面板同源可用该头，跨域浏览器默认带 `Accept-Language`）。

**非 now 微收尾（不单列、不阻塞）**：
1. `05-panel.md` 的 N1 覆盖已更新，但 `security.html:56` 仍只写“调整清空计数”，未写限流阈值“重启仍生效”（`T04.md:97` 早先备注；A10/N4 均为实现已落、文案未补）。
2. `server.example.json` 未列 `logRetentionDays`（可选，默认 30；`gaps/T08.md:181` 写明“是否加示例由 T01/w05 定”）。
3. `tests/baseline/*.log` 保留临时测试实例的 Yggdrasil `accessToken`（如 `r3b-20261225-ygg-http.log:21`）；令牌内存态、进程结束即失效，非生产凭据，若仓库公开可在后续决定是否脱敏（当前不构成安全缺陷）。

以上均不改变 `SATURATED` 判断；若 lead 希望把 1/2 作为发布文案收尾，可随下一次文档/配置改动顺手处理。

## 3. B) Backlog / 需产品决策（维持，不进入 A）

| 项 | 说明 / 决策点 | 量级 |
|---|---|---|
| A1 主体：xunit 插件单测、Web 协议一致性套件、A3 ×N ALC 卸载断言、DOM 导航断言、CI | 既有测试仅旧 A1/A2 脚本（手工按 tests/README 跑、CI 未接）；3 条 SKIP 中 D-03 的 `/user/skin` 分组需产品确认；E-04 是让 A1 自建/忽略 Steve（改断言）还是保持“先 A2 后 A1”，需 lead 决定 | L（CI/断言决策） |
| A8 完整面板 i18n Phase 1/2 | 49 页 + 58 `.msg` + 内联脚本；需 SDK 字典、9 插件文案、页面模板化；零框架约束下工作量大。N1 已解决 API 错误文案与语言协商，界面语言仍只客户端 R1 | L |
| N1 插件非管理员文案 | `03:39` 明确未逐条审计：非管理员 401、403、503（如“管理员鉴权服务不可用”“限流服务不可用”）仍中文；Feat.Admin 仍有部分管理员 401 中文（T04:200 备注） | M |
| B1 请求关联 ID（`X-Request-Id`） | 仍无；S，可随下次改 `WebPipeline` 顺手做 | S |
| B2 真实浏览器/CEF 的 TLS 与证书信任体验 | 服务端传输层已被 A1/A2 HTTPS 覆盖；剩余为客户端/现场验收 | S（现场） |
| B3 可复现构建（NuGet lock / 离线 runtime pack） | 无 lock/nuget.config；依赖本机镜像与缓存 pack（README:39-41）；需构建机/发布决策 | M（决策） |
| B4 审计按需校验端点 | `AuditFeature.cs:31-32` 仅明细/CSV；链状态为启动快照；回滚窗口已有 trailing legacy 容忍 | S/M |
| B5 插件 SDK/开发指南 | 无独立 plugin/SDK 指南；v2 drop-in 前需要 | M |
| B6 T3 插件 `lib/` 资产生命周期 | PanelCore 注册时枚举，之后新增/热重载需重载 PanelCore（T09 §4）；需宿主前缀派发/资产服务 | M（未来） |
| 回滚脚本/187 个运行时文件清单 | 07 §3 已文档化并实测，人工识别仍有误删风险 | S/M（决策） |
| 日志目录迁 `logs/` | A10 已先做留存；迁移会牵动 04/06、打包白名单、旧部署脚本 | M（决策） |
| 插件市场/签名沙箱/drop-in 自动加载 | v1 明确不做（00 N3、01 §5）；v2 再议 | 决策后 |

## 4. 饱和判断

`SATURATED: 无可新增项`。R3 的三项 now 已全部落地且经 R3b 冷启动门禁验证；本轮未发现新的 now 级候选。剩余事项不是大工程/CI 建设，就是需产品/运维决策，或为不影响发布的微文案；继续加轮次只会重复盘点 backlog，建议后续按发布后实际需求逐项启动，而非再开“还能加什么”轮次。

## 5. 本轮未做（只读边界）

- 未运行 `dotnet build`、未启动 `xyl_server.exe`、未重跑 A1/A2；测试结论引用 `tests/README.md`、`tests/DIFFS.md`、`tests/baseline/*` 与 `gaps/T06.md` 的实测记录。
- 未改源码/gaps/设计文档/README/tests；未执行 git；仅写本文件。
