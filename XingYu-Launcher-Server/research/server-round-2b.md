# 服务端第 2 轮 · 还能加什么（R2 补充调研 · research-server-r2）

> 对象：XYL Server v1（`XingYu-Launcher-Server`，19 工程 / 9 插件 / 37 功能）。基线：R1 commit `6e5231a` + R2 客户端/构建 `e3d7e2e`（**本机 `git` 不在 PATH，未独立核实 commit；以盘上文件与 gaps 为准**）。
> 范围：复核 R1 未落地项（A1–A10、B1–B6）+ R1/R2 之后的新问题。**只读**：未改源码/gaps，未构建、未启动服务、未写 git；仅写本报告。
> R1 报告：`research/server-round-1.md`；R2 客户端：`research/client-round-2.md`；设计基线：`D:\Backup\Docs\XingYu-Launcher\server\00–07`。

## 0. 结论

**MORE（未饱和）**。R1 的 A2（打包+A4 扫描）、A3（限流 4 路径）、A4（改密仅本次生效提示）、A7（文档回填）已落地；但 **A1 测试门禁、A6 旧数据演练仍未执行**，**A8 服务端 i18n 仍为 0**，A9/A10/B1–B6 全部维持。R1/R2 之后新增 6 条候选（N1–N6），其中 3 条 P1：服务端错误文案语言协商、根/wiki 文档仍指向旧服务端、A4 扫描的两个二进制旧口令例外。

## 1. R1 项核销（盘上现状）

| R1 项 | 状态 | 盘上证据 |
|---|---|---|
| A1 测试门禁 | **未落地** | 无 `*.Tests.csproj`/`tests/`；`gaps/T01.md:23` 仍写“测试工程未建”；`07-migration.md:76` 仍写“当前尚无入库测试工程”；`07-migration.md:9` 的断言差异冻结勾选未勾 |
| A2 打包/A4 扫描 | **已落地** | `package-server.cmd` + `package-server.ps1`；`README.md:94-112`；`gaps/T01.md:100-106`（dry-run/负例/zip 275 条目/sha 校验） |
| A3 限流 4 路径 | **已落地** | `RateLimitOptions.cs:1-7,28-34,37-45`（4 路径、POST、>=400 且 !=429）；`WebPipeline.cs:94-97,123-136`；`gaps/T04.md:51,78-80`；`security.html:56` 文案已对齐 |
| A4 改密提示 | **已落地** | `SecurityFeature.cs:33,237-243,276`（`persistent:false` + message + 自检）；`security.html:92`；`gaps/T11.md:61-65` |
| A5 改密持久化 | 未落地（可选，维持） | 仍只改内存；lead 已定 v1.1 不做，无新证据改变结论 |
| A6 旧数据演练 | **未落地** | `gaps/T10.md:29` 只有 ReplaceUsersJson 风险说明；全仓无演练记录。旧样本仍在：`D:\Backup\XYL\build-server-cs\out\`（含 users.json/skins/audit.jsonl/cert.pfx/backups/trash） |
| A7 契约/文档回填 | **基本落地** | 设计文档 20:30–20:45 已改：`05 §5/§6`（i18n 纳入范围）、`01:87,155`（A 级属主语义）、`03:20-30,96-98,132-134`（错误码/插件端点/停用确认）、`07:44-55`（D1–D8）；`README.md:6,35,94-112`。残留见 N2 |
| A8 i18n | **仅客户端部分；服务端未开始** | `05-panel.md:56-64` 定“R1 先在客户端、面板后续接入”；服务端树无 `Accept-Language`/`X-XYL-Lang`/`ILocalizer`/`en.json`（grep 仅命中 R1 报告） |
| A9 无障碍 | **未落地** | 49 个 HTML 页面：`aria-` 1 处、`role=` 0 处、`class="msg"` 58 处、`aria-live`/`aria-current` 0 处（本轮统计） |
| A10 日志落盘/留存 | **未落地** | `Program.cs:46` 仍以 `paths.BaseDir` 建 LogBus；`build/out/server-20261224.log` 21,385 B（23:09 仍在写），无 `logs/` 目录；`Logging.cs` 无 retention/大小轮转 |
| B1 请求关联 ID | 未落地 | 全仓无 `X-Request-Id`/`TraceId`；`WebPipeline.cs:76`（异常）与 `:113`（ACCESS）仍无法关联 |
| B2 Win7/TLS 实机验收 | 未落地 | `gaps/T04.md:64` 仍建议 Node/浏览器再测一轮 HTTPS；`:88` 客户端 WinINet 401/TLS 行为待真机验证 |
| B3 构建可复现性 | 未落地 | 无 `packages.lock.json`、无 `nuget.config`；`README.md:41` 仍默认华为云镜像 |
| B4 审计链重校验入口 | 未落地 | `AuditFeature.cs:85-86` 只回启动时 `ChainOk/ChainBroken`；`AuditStore.cs:131-132` 仅启动恢复链尾；无 verify 端点 |
| B5 插件 SDK/开发指南 | 未落地 | `D:\Backup\XYL\docs` 无 plugin/sdk/developer 文档；分散信息仍在仓库外设计文档 |
| B6 T3 资产随属主生命周期 | 未落地 | `XingYu.Plugin.PanelCore/PanelAssets.cs:2,89,107,120` 仍是注册时枚举文件、按精确路径登记路由，无前缀派发 |

> R2 客户端/构建已核销（不属本报告候选）：`build.cmd` 默认 `XYL_BUILD_SERVER=OFF`、`CMakeLists.txt` option、`src/cef/CMakeLists.txt` include 修正、README/wiki 部分回填（`gaps/T01.md:135-152`）；客户端切服清 token、UI i18n 基础（`client-round-2.md:17,64-78`）。

## 2. R1/R2 之后的新候选

### N1 [P1] 服务端错误文案的语言协商契约缺失（A8 的“服务端第 0 期”）
- **类型**：契约 / i18n / 体验
- **现状与证据**
  - 客户端已落 `en` 字典；英文模式下离线登录失败仍直接拼接服务端中文 `error.message`（`research/client-round-2.md:72`，R2-A4）。Yggdrasil 侧 `errorMessage` 中文/英文混用。
  - 服务端无语言选择实现：全仓 grep `Accept-Language`/`X-XYL-Lang`/`ILocalizer` 仅命中 R1 报告；`WebPipeline.cs:125-135` 的 429 文案硬编码中文，并写入 Yggdrasil 原生 `errorMessage`。
  - `05-panel.md:62-64` 只规定客户端先做、面板后续，**未定义** API `error.message` 由谁本地化、协商头是什么、默认语言与断言语义；R1 A8 的建议（显式 `Accept-Language`，默认 zh-CN）未进 05。
- **价值**：用户明确要求的 i18n 在“客户端英文 + 服务端中文”处断链；错误码稳定、message 可翻译是低成本解耦点；也避免将来面板 i18n 各自发明协商规则。
- **风险/工作量**：**S–M**。风险：默认语言必须保持 zh-CN（旧 A1 断言中文文案）；Yggdrasil 错误字段可能被第三方客户端依赖，只改 `errorMessage`/message、不动 `error` 与状态码；429 消息需按同一规则。
- **查重**：R1 A8 未落地部分；R2-A4 只覆盖客户端字典，本项是**服务端语言协商与错误文案**（新契约点）。
- **建议**：先在 `05 §6` 补“默认 zh-CN；仅显式 `Accept-Language`（或 `X-XYL-Lang`）切换；错误码/状态码不变；Yggdrasil `errorMessage` 可本地化、`error` 不变”；实现宿主公共错误表（`zh-CN`/`en`）覆盖 401/403/404/409/429/500 与登录相关错误；对 Yggdrasil 429 的 `errorMessage` 按请求语言输出。再做面板 49 页（A8 阶段 1/2）。

### N2 [P1] 根与 wiki 文档仍以旧 C#/旧路径为“当前服务端”
- **类型**：文档 / 运维
- **现状与证据**
  - R2 客户端构建任务遗留明确记录：7 个 wiki 页仍指向旧 C# 服务端/旧路径（`gaps/T01.md:155`）：`Getting-Started.md`（`build-server-cs.cmd`、`server-cs`）、`Server.md`（C#/ASP.NET Core/Kestrel）、`Home.md`、`Security-and-Deployment.md`、`Troubleshooting.md`、`Development.md`、`API.md`。
  - 本轮实测命中：`Development.md` 7 处、`Getting-Started.md` 5、`Home.md` 3、`Troubleshooting.md` 4、`Security-and-Deployment.md`/`Server.md` 各 2（`build-server/out`、旧根路径 `/authserver` 等语义仍在）。
  - 仓库外设计文档 `00–07` 是基线，但仓库/ wiki 的“怎么跑、API 是什么”页面仍与 v2 不一致，部署者会启动错误服务端或查错契约。
- **价值**：权威入口唯一化；避免 R2-A3 已拍板的“v2 为唯一服务端、旧客户端不兼容”被旧 wiki 抵消。
- **风险/工作量**：**S–M**。风险：wiki 多页联动，`API.md` 需与 `03` 对照避免引入第二份冲突契约（建议 03 为权威、API.md 只做入口/示例）；旧 `build-server-cs` 说明需标注 deprecated。
- **查重**：R1 A7 残留（T01 §11 已记录，未修复）；R2-A9 只改了 README 与部分 wiki，未覆盖这 7 页。
- **建议**：开单任务“wiki v2 同步”：Server/Getting-Started/Home/Security-and-Deployment/Troubleshooting/Development 改为 v2 路径与产物，`API.md` 标注以 `03` 为准；把旧 C#/C++ 服务端入口统一标 deprecated 并指回 `XingYu-Launcher-Server`。

### N3 [P1] A4 产物扫描对两个二进制放行旧口令字面量，需 lead 拍板
- **类型**：发布 / 安全
- **现状与证据**
  - `package-server.ps1:115`：`$binaryLiteralAllowed = @("xyl_server.dll", "plugins/feat.security/Main.dll")`；`:244-273` 文本资产出现即失败，二进制仅这 2 个放行（启动时检测旧配置并 WARN，`06 §6-2` 必需）。
  - `gaps/T01.md:110` 已列为“需 lead 知悉/确认”：若要求任何文件都不含该字面量，需改检测方式（拼接/哈希）并同步例外表。
- **价值**：A4「零出厂口令」是发布承诺；当前发布包虽无口令文件，但两个 dll 内可直接提取旧口令字符串，扫描器本身对它们“已知例外”，审计时会被追问；若接受，应把例外作为有依据的发布记录，而非隐式。
- **风险/工作量**：**S–M**。改动检测方式会触及 `XingYu.Server.App` 启动旧配置 WARN 与 feat.security 自检（T08/T11），需重打包验证；风险在于“为扫描器改业务检测”引入行为差异。
- **查重**：R1 A2 已落地后的**残留例外**，R1 报告未列。
- **建议**：lead 二选一：(a) 正式接受并写入发布说明/06（记录为何必须保留字面量）；(b) 让 T08/T11 改为不落明文的检测（如分片拼接/哈希比对）后收紧扫描器。二选一前不改代码。

### N4 [P2] 限流阈值运行期可调但不持久化，重启静默回默认 5/60
- **类型**：安全 / 运维体验
- **现状与证据**
  - `gaps/T04.md:56`：`ratelimit.json` 仅存桶状态；运行期 `Configure` 的阈值不持久化，重启回默认 5/60。`RateLimitOptions.cs:13-16` 默认值即 5/60。
  - 安全页 `:56` 只说“配置一经调整，失败计数与冷却状态全部清空”，未说明“重启后阈值恢复默认”；`:258` 提交 `failLimit/windowSec`。`server.example.json` 无相关配置项（grep 无 `ratelimit/failLimit/windowSec`）。
- **价值**：与 A4 同类“看起来成功、重启回滚”的误导，管理员调高阈值/拉长窗口后重启即失效，安全预期被悄悄改写。
- **风险/工作量**：**S**（先在页面+接口说明标注“仅本次运行有效”）；若持久化则 **M**（新增配置项/写盘与优先级，需与 server.json 对齐）。
- **查重**：R1 未列；与 A4 同模式但对象不同（限流参数），不是重复。
- **建议**：最小改动先在 `security.html` 与 `05/06` 写明“阈值仅本进程有效，重启回 5/60；桶状态落盘”；是否持久化交 lead 定（可与 A5 改密持久化一并评审）。

### N5 [P2] `CONFIRMATION_REQUIRED` 仍是字面量，未纳入 `ErrorCodes`
- **类型**：契约 / 代码一致
- **现状与证据**：`03-api-contract.md:30` 明写“`CONFIRMATION_REQUIRED` 目前由 App 以字面量写出，后续应纳入 `ErrorCodes`（名称不变）”；`XingYu.Server.App/BuiltInRoutes.cs:145` 仍写字面量；`XingYu.SDK/Envelope.cs` 无该常量（grep 仅 `RATE_LIMITED`/`NOT_SUPPORTED`）。
- **价值**：错误码单一来源，插件/测试不会拼错；文档已承诺。
- **风险/工作量**：**S**。风险：仅新增常量并替换字面量，名称/值/状态码不变；旧断言不受影响。
- **查重**：A7 只回填了文档，代码未做；新。
- **建议**：`ErrorCodes` 增 `ConfirmationRequired`，App 改用常量；`03 §1.1` 去掉“待纳入”备注，并检查还有无其他字面量错误码。

### N6 [P2] 构建重试只覆盖“非零退出”，CLR 崩溃挂起不会重试
- **类型**：工程 / 发布可靠性
- **现状与证据**：`build-server.cmd:146-158` 的 `:publish` 重试依赖 `errorlevel`；`gaps/T01.md:107` 实测 CLR `0x80131506` 后 dotnet 工作进程挂起（日志停在 Fatal error、无退出），需人工杀进程重跑。发布/干净构建正值 0.2.0 冻结期。
- **价值**：减少发布窗口内的人为阻塞；避免“卡住多久算失败”无标准。
- **风险/工作量**：**S**。风险：cmd 下超时控制需外部工具（PowerShell/Job），别破坏 ASCII+CRLF 约定；超时阈值需宽容（发布本身可能 >10 分钟）。
- **查重**：T01 §9 新记录，未列入 R1 候选；与 B3（构建可复现）相关但不同。
- **建议**：在 `build-server.cmd` 或外层脚本加“单次 publish 最长 T 分钟无日志/无退出即杀并重试”的看门狗，或至少在 README 写明“日志停在 Fatal error 超过 T 分钟即人工重跑”。

## 3. 不立项 / 维持排除

| 项 | 结论 |
|---|---|
| 移动端适配 / 多主题 / SPA / 前端框架 | `05 §5` 仍排除；i18n 纳入不连带解除 |
| 新编号功能、Prometheus/OTel、自动更新 | 维持 R1 §C 排除（37 功能固定、无外送依赖面） |
| 恢复旧 `/authserver` 根别名 | lead 已在 R2-A3 拍板不新增；旧客户端不兼容写 README |
| 限流“4 路径共用一个桶” | 与旧版一致，A3 已恢复，不改语义 |
| 旧 `build-server/out`、`build-server-cs/` 清理 | 属仓库清理任务（T01:156），不是服务端候选 |
| 发布前 clean 重建/重算 sha | 属发布清单（T01:113、README:106），不单列为候选；当前最终包记录为 `27ed…`，**任何后续源码/文档改动后必须 clean 重打并更新 sha** |

## 4. 饱和判断

**MORE**。理由：
1. 发布/切换门禁仍缺可执行证据（A1 测试工程、A6 旧数据演练），A8 服务端 i18n 为 0，A9/A10/B1–B6 全部未动；
2. 本轮新增 N1（跨端语言契约）、N2（wiki 旧服务端）、N3（A4 二进制例外，需 lead 拍板）、N4–N6（阈值不持久化、错误码字面量、构建挂起重试）；
3. N3 是发布前决策项，N1/N2 需在 0.2.0 文档/错误文案冻结前处理，否则下一轮仍会反复遇到。

**下一轮建议核对**：A1 是否建测试工程并跑旧 A1/A2；A6 是否用 `build-server-cs/out` 副本完成演练；N1 的 `05 §6` 协商条款与宿主错误表；N3 的 lead 结论；A9/A10 是否落地；wiki 是否已改 v2。

## 5. 本轮未做（只读边界）

- 未运行 `dotnet build`、未启动 `xyl_server.exe`、未跑任何 selftest/旧 A1/A2；运行时判断基于源码、gaps、产物与旧数据样本。
- 未改动源码/gaps/设计文档/README；未执行 git（本机无 `git` 命令，无法核实 commit 基线）；仅写本文件。
