# 客户端调研 R5 · 对接开发者视角（含 OAuth2 评估）

- **日期**：2026-12-25
- **基线**：server-v2 96b0aad；客户端 R3 收口（R4 后当前工作树）
- **方法**：只读阅读当前客户端源码/UI/构建脚本/README/wiki/服务端契约与测试；未构建、未启动、未改源码、未写 git。未实际安装或运行 HMCL/PCL2，也未连接真实 OAuth2/OIDC 提供商；相关判断标注为静态评估或待验证假设。
- **范围修正**：R4 的 SATURATED 只覆盖既有功能/契约/UX，未评估“对接开发者/第三方集成”这一面。本轮换视角重新盘点，结论为 **MORE**（下面有 2 条最小 now 切片）；OAuth2、xyl:// deep link 等仍归 backlog/产品决策，不混入 now。

## 0. 集成面现状（事实）

| 集成面 | 现状 | 证据 |
|---|---|---|
| 登录协议 | 仅离线 /api/v1/auth/login 与 Yggdrasil /api/yggdrasil/authserver/authenticate；无 OAuth2/OIDC | ui/index.html:87-89 只有两种登录方式；ui/app.js:661,685；README:142-156 |
| 系统浏览器/回调 | 无系统浏览器启动、无 loopback HTTP listener、无 OS 级 URI 注册 | 客户端源码无 listen/accept/ShellExecute（grep 未命中）；ui/app.js:610 明确不做 token 持久化；src/api/xy_os_net.cpp 只有 WinINet 客户端 |
| URI Scheme | 只有 CEF 内部 xyl-app://（Chromium 注册）与 ExecuteJavaScript 的 xyl://internal 伪 origin；无 OS 级 xyl:// | src/cef/xyl_app.cpp:73-83；src/cef/xy_cef.cpp:92,354 |
| 命令行 | 无任何参数解析；wWinMain 忽略 lpCmdLine；xylmain_run 只接收 hinstance | src/client/main.cpp:9-16；src/main/xy_main.h:13 |
| 第三方启动器 | 服务端对 HMCL/PCL 的 UA 已有识别，但文档没有接入指南；客户端不导入其实例 | XingYu.Plugin.Feat.Observe/ReqPulseStore.cs:149-150,320-322；README/docs 无 HMCL/PCL 指引 |
| 客户端实例布局 | 版本 JSON 缓存在 .minecraft/versions/<id>/<id>.json；游戏目录是 .minecraft/instances/<id> | src/main/xyl_command.cpp:165,1503 |
| 服务端 Yggdrasil/ALI | v2 支持 /api/yggdrasil/* 与 HTML ALI；不支持根 /authserver/*；第三方启动器可用 authlib-injector | README:147-156；docs/wiki/API.md:96-111；README:154-156 |
| 诊断 | R3 更多页可复制诊断/打开日志目录；无 CLI/结构化诊断文件 | ui/index.html:319-336；ui/app.js:1056-1217 |
| 皮肤/资源 | 服务端已有 /api/v1/user/skin 与 /skins/{uuid}.png；客户端仍无皮肤 UI 或对外 API | docs/API.md:333-383；ui/app.js 无 user/skin/textures 调用 |
| 版本/更新/签名 | 无 Launcher 更新清单、无签名校验；客户端 0.1.0、服务端 0.2.0 | README:166；CMakeLists.txt:3；src/main/xyl_command.cpp:1395 |

## A. 现在值得做（≤3 条，最小可落地切片）

### R5-A1 [S–M] 只读 CLI：XYL.exe --version / --help / --diagnose

- **类型**：开发者对接 / 自动化 / 可观测性
- **现状与证据**
  - 入口没有命令行：src/client/main.cpp:9-16 的 wWinMain 把 lpCmdLine 直接忽略；src/main/xy_main.h:13 的 xylmain_run 只有 hinstance；客户端源码没有 GetCommandLine/__argc 解析。
  - 现有可复用数据都在 native：ClientVersionString、日志路径、CEF 版本（src/main/xyl_command.cpp:1395-1404）以及 R3 的 /xyl/diag/info；但只能通过启动 CEF 后点“更多”获取。
  - 现有环境钩子 XYL_SERVER（src/api/xy_os_config.cpp 读取）和 XYL_UI_AUTOTEST/XYL_LAUNCH_TEST（src/cef/xyl_client.cpp:101-137、src/main/xy_main.cpp:105-...）是测试/调试内部入口，不是公开 CLI 契约，也未写入 README/wiki。
- **最小切片**：在 CEF 初始化之前解析命令行，只实现三个只读模式：
  - --version：输出客户端版本与 CEF 版本（无窗口、无 CEF、无网络），退出 0；
  - --help：列出可用参数与退出码；
  - --diagnose：输出机器可读 JSON（clientVersion、cefVersion、logPath、cefLogPath、serverBase；不含 token/密码），不写配置、不连网。
  - 可选：若命令行重定向，写 UTF-8 到 stdout；交互控制台用 AttachConsole/WriteConsoleW；不得打开主窗口或触发单实例互斥。
- **价值**：第三方启动器/安装器/CI/脚本可探测 XYL 安装与版本、定位日志、收集现场；不需要启动 CEF；也为后续 --launch/--server 和 OAuth2/deep link 建立第一份对外命令行契约。
- **风险/工作量**：**S–M**。风险：GUI 子系统 stdout/控制台处理；CEF 子进程参数（--type=...）不能被误判；客户端版本 0.1.0 与服务端 0.2.0 的版本政策未定，先如实输出，不在本项修改版本策略。
- **验收**：cmd/脚本中 XYL.exe --version 立即返回且无窗口；--diagnose 输出稳定 JSON 字段；不产生配置/游戏文件；不访问网络；未识别的参数行为与现在一致（正常启动 UI）。
- **关系**：**新**（R4 未评估开发者面；R1-R3 均未列）；与 OAuth2/deep link 无强依赖，但可复用同一 CLI/协议入口。

### R5-A2 [S] 第三方启动器接入 XYL v2 的开发者指南（HMCL/PCL2 等）

- **类型**：开发者文档 / 生态互操作
- **现状与证据**
  - 服务端已提供标准 Yggdrasil /api/yggdrasil/* 与 HTML ALI（README:147-156；docs/wiki/API.md:96-111），authlib-injector 可连接；但根路径 /authserver/* 不提供（README:154-156）。
  - 服务端已经识别 HMCL / PCL 的 User-Agent 家族（XingYu.Plugin.Feat.Observe/ReqPulseStore.cs:149-150,320-322），说明现实中存在第三方启动器访问；然而 README/docs 没有 HMCL/PCL2 的接入步骤、测试矩阵或已知限制。
  - 客户端侧布局事实：版本 JSON 缓存在 .minecraft/versions/<id>/<id>.json（src/main/xyl_command.cpp:165），游戏目录却是 .minecraft/instances/<id>（1503）；因此与 HMCL/PCL2 默认的 .minecraft/versions/<id> 实例目录不共享存档/options，只有 libraries/assets/版本 JSON 缓存可能共享；客户端无本地版本导入或实例导入。
  - 服务端旧客户端不兼容（README:154-156），第三方启动器若沿用旧根路径会直接失败，需要明确指引。
- **最小切片**：新增一份短开发者指南（例如 docs/CLIENT-INTEGRATION.md 或 wiki 页面），只写“现在可以验证的”：
  - XYL v2 服务端的接入：填根地址，ALI 自动发现 /api/yggdrasil/；authlib-injector 用法；账号/皮肤/令牌共享；HTTPS 自签证书需系统信任；无根 /authserver；无属性签名；不提供 Launcher 更新/签名清单。
  - 第三方启动器（HMCL/PCL2 等支持 authlib-injector 者）的操作步骤与验证结果；明确“具体菜单名以实际版本为准，需实测后再写精确截图/步骤”。
  - XYL 客户端与它们的互操作边界：共享 .minecraft/libraries、assets、版本 JSON 缓存；不共享 instances 存档/options；无本地版本/实例导入；OAuth2/deep link/CLI 当前状态（A1 落地后补 CLI）。
  - 明确不支持项，避免读者按旧文档尝试根 /authserver 或 OAuth2。
- **价值**：服务端已经能服务 HMCL/PCL2，却没有对外接入说明；这份指南可直接减少“为什么第三方启动器登录失败/存档不共享”的支持成本，并固定生态边界。工作 S、无代码风险。
- **风险/工作量**：**S**。风险：未实际运行 HMCL/PCL2，不能声称已验证其具体 UI 步骤；指南应标注“待实测”或由实测者补充。不得把内部测试钩子（XYL_UI_AUTOTEST 的固定账号等）写成对外功能。
- **关系**：**新**（R4 未评估第三方集成；R1-R3 未列）；服务端文档已有 Yggdrasil/ALI，但缺第三方启动器视图。

## B. Backlog / 大工程 / 需产品决策

### R5-B1 OAuth2/OIDC 支持（显式协议评估）— 需产品决策

**结论：当前不新增；不是客户端单边可落地的 now 项。**

- **现状**：客户端只有离线 /api/v1/auth/login 与 Yggdrasil /api/yggdrasil/authserver/authenticate（ui/app.js:661,685；ui/index.html:87-89）；没有系统浏览器启动、loopback listener、OS URI 注册、OAuth token 存储（ui/app.js:610 明确不做 token 持久化）。服务端源码检索 OAuth/PKCE/device_code 0 命中；/api/yggdrasil/* 是 Yggdrasil 原生 JSON，不是 OAuth2。
- **标准逐项评估**：
  - **OAuth 2.0 Authorization Code（RFC 6749）**：需要授权端点、token 端点、client_id/redirect_uri/scope；当前无 OAuth 授权/token 端点、无 client 注册/scope/同意页。
  - **PKCE（RFC 7636）**：native/public client 必须有 code_verifier/code_challenge；当前无实现，也没有可对接的授权端点。
  - **OAuth 2.0 for Native Apps（RFC 8252）**：优先 loopback 重定向（http://127.0.0.1:<随机端口>/callback），自定义 URI scheme 次之；当前无本地 HTTP listener（客户端源码无 listen/accept），xyl:// 也未做 OS 注册。xyl-app:// 只是 CEF 内部 scheme，不是 OS 可注册的 OAuth redirect URI；xyl://internal 只是 ExecuteJavaScript 的伪 origin（src/cef/xy_cef.cpp:92,354）。
  - **Device Authorization Grant（RFC 8628）**：需要设备授权/token 端点与 polling；当前无 provider，也无用户码 UI/轮询状态机。
  - **OIDC Core 1.0 / JWT/JWKS**：若做身份/资料（而非仅取 token），还需 id_token 校验、issuer/audience/nonce；当前无身份层，且现有账号体系是自定义 Yggdrasil。
  - **OAuth 2.0 Security BCP**：公共客户端必须 PKCE、state/nonce、禁止 implicit；redirect/回调需严格校验；均尚未具备。
  - **与 Minecraft 的关系**：Yggdrasil/authlib-injector 不是 OAuth2；Minecraft Java 官方账号走 Microsoft OAuth2/Xbox Live 服务，是另一条产品线（本项目 README/wiki 明确“不需要 Mojang 账号”）。若未来支持 Microsoft 官方账号，OAuth2 只是其中一段，还需 Xbox Live/Minecraft services 与产品/合规决策。
- **若未来做，最小安全顺序**：先定义 provider 与 server 契约（授权/token/用户信息/scope、client_id、回调校验）→ 再做 loopback + PKCE 授权码流程；deep link 仅作备选；device code 仅在 provider 支持时做；最后才考虑 Microsoft/第三方 IdP。不先做空壳回调。
- **工作/风险**：M–L（取决于 provider 与是否接官方账号）；高安全敏感（token 存储、回调劫持、state/PKCE、日志脱敏）。归 backlog/产品决策。

### R5-B2 xyl:// deep link（含单实例转发）— 产品/安全决策

- **现状**：无 OS 级 xyl:// 注册（无 RegCreateKey/RegSetValue）；wWinMain 忽略命令行（src/client/main.cpp:9-16）；只有 mutex + FindWindow 的单实例激活，没有 URL 转发/路由解析（src/main/xy_main.cpp 的单实例段）；xyl://internal 不是 OS 协议。
- **评估**：请求的“一键登录/加服/启动版本/导入实例”都需要先定义协议与安全模型：URL 中不得携带 access token/password；OAuth 回调必须校验 state/PKCE；add-server 需显示目标主机并二次确认（防钓鱼）；launch/import 需已登录且避免任意本地路径/任意命令；需要 OS 注册、单实例 IPC、允许列表与版本化。
- **结论**：不做“只注册 scheme 的空壳”；先由产品定义允许路由与确认 UX。OAuth2 回调按 RFC 8252 应优先 loopback，不依赖自定义 scheme；因此 deep link 不是 OAuth2 的前置。归 backlog。

### R5-B3 CLI/自动化的后续：静默启动、--launch、--server、--data-dir

- **现状**：仅 A1 的只读 CLI 是安全切片；静默启动需要账号/令牌来源、避免把密码放在命令行/进程表、单实例/游戏进程生命周期、崩溃/退出码契约；--data-dir 会改所有路径 API 与配置隔离，影响面大。
- **结论**：等 A1 落地、登录态持久化（DPAPI）策略确定后再做；归 backlog。

### R5-B4 可配置 auth 提供商 / 第三方 Yggdrasil / Microsoft 官方账号

- **现状**：serverBase 同时驱动 /api/v1 元数据/health、/api/yggdrasil 登录与 authlib-injector 注入（ui/app.js:661；src/main/xyl_command.cpp:1504-1511）；单个地址无法同时指向“第三方 Yggdrasil-only 服务 + XYL 元数据”。第三方 Yggdrasil 服务器若没有 /api/v1/meta，客户端版本列表/健康检查不可用。
- **结论**：需要拆分 authBase 与 metaBase、或定义 provider 契约；与 OAuth2/OIDC 一起属产品/服务端契约变更，归 backlog。

### R5-B5 客户端与 HMCL/PCL2 实例布局互操作

- **现状**：客户端 .minecraft/versions/<id>/<id>.json 缓存 + .minecraft/instances/<id> 游戏目录（src/main/xyl_command.cpp:165,1503）；HMCL/PCL2 默认游戏目录在 versions/<id>，存档/options 不共享；客户端无本地版本导入/实例导入，版本列表来自服务端。
- **结论**：标准实例目录/导入导出会改数据布局与既有存档路径，需迁移与回滚设计；归 backlog。

### R5-B6 皮肤/资源 API 的客户端开放、诊断 zip/崩溃导出

- 皮肤：服务端 API 已有（docs/API.md:333-383），客户端无调用/无上传 UI（A8 已 backlog）；若“开放”指给第三方客户端/插件用，应走服务端公开 API，不建议新增客户端本地 HTTP API（安全面）。
- 诊断：R3 已提供复制诊断/打开日志目录；结构化 zip、崩溃/渲染进程终止、top-level 异常仍是 A2 剩余（src/cef/xyl_client.cpp:139-151 仅日志；无 RequestHandler；src/main/xy_main.cpp 无顶层异常捕获）。归 backlog。

### R5-B7 客户端扩展点/插件

- **现状**：客户端没有公开的扩展/插件机制；/xyl/* 是 CEF 页面内部 RPC，外部进程无法调用；只有服务端有插件体系（9 包、ALC 热重载）。给客户端加插件等于引入新的信任边界、加载/隔离/签名/卸载契约，是架构级产品决策。
- **结论**：不在本轮；可先以 A1 CLI/A2 文档建立最小对外契约，再评估是否需要扩展 API。归 backlog/产品决策。

### R5-B8 版本元数据/更新契约/签名

- **现状**：服务端 /api/v1/meta/versions 是 Minecraft 版本清单，不是 Launcher 版本；无 Launcher 更新端点/清单/签名；客户端 0.1.0、服务端 0.2.0（README:166；src/main/xyl_command.cpp:1395）。无代码签名/哈希校验发布链。
- **结论**：更新契约、签名公钥、回滚与分发渠道是产品/安全设计；归 backlog。

### R5-B9 开发者文档/环境变量/测试入口

- **现状**：README/wiki 有服务端 API 与内部 /xyl/* 表（docs/wiki/Client.md），但没有 CLI/OAuth/deep link/第三方启动器指南；XYL_SERVER、XYL_UI_AUTOTEST（固定账号 Steve/pw123）、XYL_LAUNCH_TEST 未文档化，且后两者应视为测试内部，不能当公开契约。
- **结论**：A2 先写第三方启动器接入；CLI/OAuth/deep link 文档随对应契约落地；环境变量分级（可公开/仅测试）单列。

## C. 明确排除项

- **用 OAuth2 替代当前 Yggdrasil/离线登录**：协议不匹配；Yggdrasil 不是 OAuth2。OAuth2 仅在明确接入 Microsoft 官方账号或自定义 OIDC IdP 时另立产品项。
- **只做自定义 scheme 的 OAuth 回调**：RFC 8252 优先 loopback；且当前无 provider/无 listener/无 OS 注册，空壳没有价值。
- **URL 中携带 access token/密码或把 add-server 做成无确认**：安全反模式，不做。
- **在命令行中传密码做静默登录/启动**：进程表/历史泄露凭据；等持久化/安全 token 方案。
- **客户端插件 SDK/任意本地 HTTP API**：当前没有信任/隔离/权限模型，不应先开放。
- **为 HMCL/PCL2 改服务端契约/根 /authserver 别名**：服务端已明确 v2 前缀与旧客户端不兼容；第三方启动器走 authlib-injector + ALI 即可。
- **把 XYL 做成第三方启动器的替代/迁移工具**：实例导入/导出属 backlog，产品未定。

## D. 饱和判断

**MORE**

理由：
- R4 的 SATURATED 只证明“既有功能/UX 没有新 now”；开发者集成面并未覆盖。本轮识别出 2 条小/中、可立即实施的最小切片：**只读 CLI** 与 **第三方启动器接入指南**，均有明确使用方和验收方式。
- OAuth2/OIDC、xyl:// deep link、静默启动 CLI、可配置 auth 提供商、客户端插件、更新签名等，均需要产品决策或服务端/协议契约，不能伪装成 now；已全部列出并说明标准/安全边界。
- 建议顺序：R5-A1（只读 CLI，先给自动化一个安全入口）→ R5-A2（第三方启动器接入指南，服务端能力已就绪，成本最低）；随后由产品决定 OAuth2/Deep link/更新契约是否立项。