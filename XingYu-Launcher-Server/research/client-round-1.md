# 客户端调研 R1 ·「还能加什么」

- **日期**：2026-12-24
- **调研员**：research-client（只读）
- **基线**：客户端 C++17/CEF 109 + 5 个 DLL；服务端 v1（server-v2，Yggdrasil 已迁到 `/api/yggdrasil/`）
- **方法**：静态阅读源码、文档、`build/out` 产物与版本缓存；未构建、未启动、未改源码、未做 git 写操作。现有 `gaps/T01–T16` 均为服务端重写遗留，无客户端条目，以下候选不与 gaps 重复。
- **局限**：未做运行时复现。A1/A3 由源码与 version json 静态确定；A2 的 Win7 HTTPS 失败依据 `docs/PITFALLS.md` 第 4 条的本机实测记录（本次未复测）；A4–A10 为代码/文档审查结论。
- **饱和判断**：**MORE**（A 节 2 个 P0、5 个 P1、3 个 P2；B 节另列 3 项被忽略的工程/文档问题）。

## 0. 结论速览

| 编号 | 优先级 | 标题 | 类型 | 量级 |
|---|---|---|---|---|
| A1 | P0 | 修复 XungYuSkins 登录：v2 服务端已无根路径 `/authserver/*` | 功能/兼容 | S |
| A2 | P0 | RPC/元数据仍走 WinHTTP：Win7 无法连 HTTPS 服务端，且绕过系统代理 | 安全/网络/Win7 | S–M |
| A3 | P1 | 分辨率设置不生效：`has_custom_resolution` 规则被整体滤掉 | 功能缺陷 | S |
| A4 | P1 | 登录态只在内存、无登出、无法切换账号 | 功能/体验 | S–M |
| A5 | P1 | 下载无进度、无重试/续传；失败即整段中止 | 功能/可靠性 | M（可拆 S） |
| A6 | P1 | 诊断闭环缺失：「更多」页占位、加载失败/渲染进程崩溃无提示、无日志导出 | 可观测性/体验 | S–M |
| A7 | P1 | i18n：界面、错误文案、CEF locale 全部中文硬编码 | i18n | M |
| A8 | P2 | 版本列表有 930 条，旧版与 26.x 实际不可启动却无提示 | 功能/体验 | S（预检） |
| A9 | P2 | 可访问性与外观：焦点不可见、符号图标无标签、无字体缩放、只有暗色 | 无障碍/体验 | S–M |
| A10 | P2 | 皮肤展示与自助上传入口缺位（服务端能力已就绪） | 功能 | M |

---

## A. 候选清单

### A1 [P0] 修复 XungYuSkins 登录：v2 服务端已无根路径 `/authserver/*`

- **类型**：功能 / 兼容修复
- **现状与证据**
  - 页面选 XungYuSkins 后调用 `rpc('/authserver/authenticate', ...)`（`ui/app.js:258-276`，路径在 261 行）。
  - RPC 对非 `/xyl/` 路径只做 `ServerBase() + path` 拼接，不改写前缀（`src/cef/xyl_rpc.cpp:398-403`）。
  - v2 服务端只注册 `/api/yggdrasil/authserver/authenticate` 等端点（`XingYu-Launcher-Server/XingYu.Plugin.Platform/YggdrasilRoutes.cs:16,50-62`）；全仓库检索未发现根路径 `/authserver` 的兼容别名。
  - 契约已明确迁移：`docs/API.md:249-257,289-290`；但 `README.md:147-148` 仍写根路径，`ui/app.js` 未跟进。
  - 附带问题：native 侧只在 `/api/v1/auth/login` 成功时缓存 token（`src/cef/xyl_rpc.cpp:289-298`）；Yggdrasil 登录成功不会更新本地 token，后续需要 Bearer 的调用（如皮肤接口）带不上认证头。页面启动游戏时显式传 `accessToken`，所以启动本身不受此点影响。
- **价值**：恢复两种登录方式之一；这是与 v2 A 级契约的直接冲突，属于兼容硬约束；不修则用户选 XungYuSkins 必失败（默认部署下 404，页面还可能只看到「响应不是合法 JSON」）。
- **风险/工作量**：**S**。改动面小，但必须覆盖两处：登录路径改为 `/api/yggdrasil/authserver/authenticate`；Yggdrasil 登录成功后同步 `accessToken` 到 native token 缓存。建议同时加一条回归验证（现有 `XYL_UI_AUTOTEST` 只走离线登录，`src/cef/xyl_client.cpp:101-137`）。
- **与已有文档的关系**：**新**（契约文档已写迁移，客户端未跟进；gaps 中无此项）。修复侧默认选**客户端改路径**（服务端 v1 已冻结，且 A 级契约就是 `/api/yggdrasil/`）；若需兼容旧客户端，再由服务端加别名。
- **验收建议**：默认配置下，选 XungYuSkins → 登录成功 → 能列出角色并启动游戏；后续需要 Bearer 的请求带 Authorization；错误场景显示可读错误而非 JSON 解析失败。

### A2 [P0] RPC/元数据仍走 WinHTTP：Win7 无法连 HTTPS 服务端，且绕过系统代理

- **类型**：安全 / 网络 / Win7 兼容
- **现状与证据**
  - 页面 RPC 的 HTTP 通道是 `xyl_rpc.cpp:327-328 → XY::OS::HttpRequest → xy_os_http.cpp`，实现为 **WinHTTP**（`src/api/xy_os_http.cpp:1-5,76-231`；HTTPS 标志见 121-122）。
  - 本机 Win7 的 WinHTTP 无法完成 TLS 1.2，实测报 `12175 SECURE_FAILURE`；同机 WinINet 可用（`docs/PITFALLS.md:92-110`；`README.md:178`）。
  - 游戏下载走的是 **WinINet**（`src/api/xy_os_net.cpp:204,275`，`INTERNET_OPEN_TYPE_PRECONFIG`），所以下载能连 HTTPS 而登录/版本列表不能——README 的「客户端用 WinINet」（`README.md:179`）只对下载成立。
  - RPC 建 WinHTTP 会话时显式 `WINHTTP_ACCESS_TYPE_NO_PROXY`（`src/api/xy_os_http.cpp:124-126`），绕过系统代理；WinINet 下载则读系统代理（PRECONFIG），两者行为不一致。
  - 服务端 v2 已支持 HTTPS 并要求对外部署使用（`README.md:161`、`docs/SECURITY.md`）；设置页允许填 `https://`（`ui/app.js:482`），保存时只校验协议前缀（`src/api/xy_os_config.cpp:125-144`）。
  - 另一面：若用户把 `http://` 的远程地址填进来，登录密码会明文发出，UI 目前没有任何警告。
- **价值**：让「Win7 客户端 + HTTPS 服务端」这条部署路径真正可用；让代理环境下的 RPC 与下载一致；顺带堵住远程明文 HTTP 的凭据风险。若不修，之前为服务端补上的 HTTPS 在 Win7 客户端侧等于不可用。
- **风险/工作量**：**S–M**。首选统一到 WinINet（可复用 `xyos_fetch_string` 的思路，补 method/header/body 支持），或至少在 WinHTTP 失败时回退 WinINet；WinHTTP 会话改 PRECONFIG 或走系统默认。注意：`--gen-cert` 生成的是自签证书，WinINet 默认不信任，需要给出「证书不受信任」的明确诊断（或文档说明需导入证书）。非回环地址的 `http://` 建议在保存时警告/拦截。
- **与已有文档的关系**：**已记未解 + 文档不符**。`PITFALLS.md` 第 4 条记录了 WinHTTP 限制并建议「只与本机明文通信」，但没有指出 RPC 仍在用 WinHTTP；README 的 HTTPS 方案描述与实现不一致。gaps 无此项。
- **验收建议**：Win7 + 服务端开 HTTPS（证书受信任）下，health/登录/版本列表全部成功；系统配代理时 RPC 与下载都走代理（或明确说明不走）；`http://` 远程地址给出显式安全提示。

### A3 [P1] 分辨率设置不生效：`has_custom_resolution` 规则被整体滤掉

- **类型**：功能缺陷
- **现状与证据**
  - `RulesAllow()` 对「带 `features` 的 rule」一律判不匹配（`src/main/xyl_mc.cpp:92-95`），参数解析处据此丢弃整项（129-131 行）。
  - 1.20.1 的 `--width/--height` 恰好放在 `rules:[{action:allow, features:{has_custom_resolution:true}}]` 里（`testdata/1.20.1.json:1`，单行文件；仓库内也有 `build/out/.minecraft/versions/1.20.1/1.20.1.json`）。
  - `BuildArguments()` 会计算并填入 `resolution_width/height`、在日志里打印「分辨率 854x480」（`src/main/xyl_launch.cpp:730-753,783-789`），但最终命令行永远不会出现 `--width/--height`——日志与实际参数不一致，排障时会被误导。
  - UI 确实提供了分辨率输入并落盘（`ui/index.html:170-183`；`src/main/xyl_command.cpp:886-894`）。
- **价值**：让「版本设置 → 分辨率」真正生效；消除日志与实际不符。玩家常用设置，且属于「看起来能用实际没用」的典型静默失效。
- **风险/工作量**：**S**。需要把 features 纳入规则求值（构造一个特性表：`has_custom_resolution` 按是否启用自定义分辨率取 true/false，`is_demo_user`、`has_quick_plays_support`、quickPlay 系列取 false）。建议加一条纯函数自测（不需要启动 CEF）：对 testdata/1.20.1.json 解析后断言命令行含 `--width 854 --height 480`。注意别误把 `--demo`、quickPlay 参数放进来。
- **与已有文档的关系**：**新**（README/wiki 均未记录；无 gaps 条目）。

### A4 [P1] 登录态只在内存、无登出、无法切换账号

- **类型**：功能 / 体验
- **现状与证据**
  - `session` 只是页面内存变量（`ui/app.js:56-57`）；`grep` 整个 `ui/` 没有 `localStorage`/`sessionStorage`/`logout`（0 命中）。
  - 登录成功后左侧表单被 `.hidden` 隐藏（`ui/app.js:238-241`），界面没有登出/切换账号入口；只能关窗重开。
  - native 侧 token 保存在 `RpcCore::token` 内存中（`src/cef/xyl_rpc.cpp:237-241`），登录时写入（290-295），`/api/v1/auth/logout` 时清除（296-298），但 UI 从不调用登出接口（服务端接口见 `docs/API.md:114-115`）。
  - 另一个 UI 事实：关闭/刷新窗口后，密码、token、当前选中的版本、登录方式全部丢失。
- **价值**：日常使用体验（不用每次重输密码）；多账号切换；登出时能真正吊销服务端 token；也是后续皮肤/个人资料页的前置。
- **风险/工作量**：**S–M**。建议只持久化 token（不存密码），先验证「记住我」的收益是否值得引入本地凭据落盘；落盘用 DPAPI 或至少用户目录 ACL，并在设置里给开关。要考虑：token 在服务端重启后失效（`docs/API.md:56-58`），启动时用 `/api/v1/auth/me` 校验，401 自动清除并回到登录表单。最小版本也可以先加「登出/切换账号」按钮，不做持久化。
- **与已有文档的关系**：**新**（无 gaps；wiki 仅说 token 由 native 缓存，未提持久化）。

### A5 [P1] 下载无进度、无重试/续传；失败即整段中止

- **类型**：功能 / 可靠性 / 体验
- **现状与证据**
  - 下载进度回调的签名还在，但被显式丢弃：`src/client/xyl_net.h:17-23`（`(void)progress; // 进度回调暂未接到 DLL 侧`）；所有调用点传 `nullptr`（`src/main/xyl_launch.cpp:563-564,635-636,660-661,678-679`）。
  - UI 只能看到日志：assets 每 200 个一行、库每 10 个一行（`xyl_launch.cpp:592-593,667-668`）；没有进度条、速率、剩余时间、取消。
  - 无重试：client.jar 或任意 library 单次失败立即 `return false`（637-640、662-664 行）；assets 允许失败 30 个后中止（571-575、584-588 行）。没有 Range/断点续传，目标文件是 `CREATE_ALWAYS` 直写。
  - 启动互斥闸门只防重复点击（`src/main/xyl_command.cpp:1306-1335`），没有取消路径。
  - 已知未解：`README.md:166-167` 明确写明串行、无续传/并发、assets 校验弱。
- **价值**：首次安装/网络波动时的成功率与可感知进度；用户能判断「卡住」还是「在下载」；失败后可重试而不重下整个大文件。
- **风险/工作量**：**M**，建议拆三片，先做前两片：
  1. 进度回调贯通 + UI 进度条（节流，别每块都注入 JS）+ 取消（取消后删除半截文件）；
  2. 单文件重试 2–3 次（指数退避），库/client.jar 也走；失败时给出可重试的错误块而不是只堆日志；
  3. 断点续传（Range/206；需校验 Content-Range 与长度，防止把错误片段续进去）与并发下载。
- **与已有文档的关系**：**已记未解**（`README.md:166-167`）。gaps 无此条。注意 README:167 的「只按文件是否存在跳过」已与现实现（按 size 判断，`xyl_launch.cpp:460-464`）不符，可顺手更正。

### A6 [P1] 诊断闭环缺失：「更多」页占位、加载失败/渲染进程崩溃无提示、无日志导出

- **类型**：可观测性 / 错误处理 / 体验
- **现状与证据**
  - 「更多」页只有占位文案，规划正是「关于、日志导出、更新检查、反馈」（`ui/index.html:233-237`）；「设置 → 其他设置」也占位（227-230 行）。
  - 日志路径固定为 `XYLData/Config/logs/xyl.log`（`src/logger/xy_logger.cpp:52-61`），但 UI 既不能打开目录也不能导出；`el.log.textContent +=` 无上限累积（`ui/app.js:94`；`docs/wiki/Client.md:78` 已记为已知边界）。
  - 主流程没有顶层异常保护：`xylmain_run()` 无 try/catch（`src/main/xy_main.cpp:406-525`），未处理异常只会看到进程消失。
  - CEF 主框架加载失败只写日志、没有页面（`src/cef/xyl_client.cpp:139-151`）；`XylClient` 仅实现 LifeSpan/Display/Load 处理器（`src/cef/xyl_client.h:15-18,47-55`），未处理渲染进程终止（无 `CefRequestHandler::OnRenderProcessTerminated`）。
  - CEF 自身日志在 `XYLData/Config/cef.log`（`src/cef/xy_cef.cpp:255-259`）。
  - 启动器版本号在代码里硬编码 `0.1.0`（`src/main/xyl_launch.cpp:750`），与 CMake 项目版本（`CMakeLists.txt:3`）没有单一来源。
- **价值**：用户反馈问题时有「一键可带走」的材料；开发者能区分 CEF 白屏、UI 加载失败、渲染崩溃、游戏异常退出；「更多」页本来就是规划好的入口。
- **风险/工作量**：**S–M**。最小闭环：
  1. 「更多」页显示启动器版本/CEF 版本/服务端 health 版本 + 日志路径，提供「打开日志目录」「复制诊断信息」「导出诊断包」（zip：`xyl.log`、`cef.log`、`client.json`、`server.txt`，明确排除 token/密码）；
  2. 主框架 `OnLoadError` 显示本地可重试错误页；`OnRenderProcessTerminated` 触发重新加载或提示；顶层异常写最后一行日志（可选 minidump）；
  3. 日志区限制行数/内存（例如只保留最近 2000 行），避免长会话拖慢 DOM。
- **与已有文档的关系**：**部分已记未解**（「更多」页占位、日志 DOM 无上限在 `docs/wiki/Client.md:48-51,78`）；崩溃/加载失败处理与诊断导出为**新**。

### A7 [P1] i18n：界面、错误文案、CEF locale 全部中文硬编码

- **类型**：i18n / 本地化
- **现状与证据**
  - `ui/index.html` 所有导航、按钮、占位文案写死中文（如 `ui/index.html:23-37,199-238`），`<html lang="zh-CN">`（第 2 行）。
  - `ui/app.js` 的提示、错误、日志文案全部是中文字面量（如 252-253、289-291、321-322 行等）。
  - CEF locale 固定为 `"zh-CN"`（`src/main/xy_main.cpp:482`），Chromium 自带的右键菜单/错误页也只会是中文。
  - C++ 面向用户的错误与退出码解释同样是中文（如 `src/main/xyl_launch.cpp:355-373`、多处 `error=` 文案）；服务端错误 `message` 为中文，客户端原样显示（`ui/app.js:288-290`）。
  - 「语言」只出现在设置页的占位规划中（`ui/index.html:229`）；无任何语言包/切换机制。
- **价值**：面向非中文用户、英文系统或社区分发的前提；也便于把「文案」从逻辑中剥离，后续新增语言成本低。如果本项目严格个人自用，价值下降，可降到 P2。
- **风险/工作量**：**M**。建议：
  - 先做框架 + `zh-CN`/`en-US` 两份字典（`ui/i18n/*.json`），DOM 用 `data-i18n` 键、JS 用 `t(key)`；启动时按设置加载，缺键回退中文。
  - 服务端错误按 `error.code` 映射为本地文案，`message` 作为 debug/回退；C++ 日志可保持中文（开发向），但面向 UI 的失败原因应能给机器码或走前端字典。
  - CEF locale 属于启动期设置，切换语言后提示「重启生效」或保持 `zh-CN` 不动；不要在本轮重构 C++ 全部日志。
- **与已有文档的关系**：**新**（明确被忽略项；gaps 无）。

### A8 [P2] 版本列表有 930 条，旧版与 26.x 实际不可启动却无提示

- **类型**：功能 / 体验
- **现状与证据**
  - 服务端清单当前 930 条，含 `1.7.10 / 1.8.9 / 1.12.2 / 26.3` 等（`build-server/out/cache/version_manifest.json`，本次只读统计；`README.md:169` 仍写 929）。
  - 客户端一次性渲染全部条目（`ui/app.js:330-347`），点击即可选中/启动（349-359 行），没有「是否支持」标记。
  - 1.13 之前的版本使用 `minecraftArguments`，而解析器要求 `arguments.game`，会直接失败（`src/main/xyl_mc.cpp:263-265`）；1.12.2、1.8.9、1.7.10 都在清单中。
  - 26.x 的 asset index 结构与实现不兼容（`README.md:170-171` 自述实测解析失败），同样没有在列表里标注。
  - 结果是「选一个版本 → 点启动 → 若干行日志后失败」，用户事先无从判断。
- **价值**：减少无效尝试和「启动器坏了」的误判；让版本页可信。为未来支持旧版/新版提供清晰边界。
- **风险/工作量**：**S** 做预检/标注（不下载资源，选中时预取并 dry-run 解析 version json；或先用「版本类型/已知不兼容范围」做提示），**M–L** 做真正支持（旧版 natives/classifier 解压、26.x 新 asset index、Java 21）。建议只做前者，后者独立设计。
- **与已有文档的关系**：26.x 为**已记未解**（README:170-171）；旧版 `minecraftArguments` 与「列表混入不可启动版本」为**新**。

### A9 [P2] 可访问性与外观：焦点不可见、符号图标无标签、无字体缩放、只有暗色

- **类型**：无障碍 / 体验
- **现状与证据**
  - 整个 UI 只有 2 处无障碍属性：装饰星空 `aria-hidden` 与内存滑条 `aria-label`（`ui/index.html:12,137`）；导航/窗口按钮是文字符号（`ui/index.html:22-48`），没有 `aria-label`/`role`。
  - 输入框显式关闭了 outline（`ui/style.css:162,330,372,394`），没有 `:focus-visible` 替代样式；键盘用户看不到焦点。
  - 字号全部硬编码 px（style.css 中 32 处 `font-size`，基准 `font-size:14px`，第 8 行），无界面缩放/字体大小设置；设置了 `user-select:none`（第 48、118 行）等。
  - 配色是硬编码的暗色主题（天空背景、卡片、输入框），没有浅色模式/跟随系统；「设置 → 其他设置」占位（`ui/index.html:227-230`）。
  - 注意：Win7 上 `prefers-color-scheme` 的可靠性不如手动开关；字体缩放应走 CSS 变量而不是浏览器缩放。
- **价值**：键盘/低视力用户可用；高分屏或小屏上更舒适；也是「设置」页真正有内容的低风险第一步。
- **风险/工作量**：**S–M**。加 `:focus-visible` 轮廓、按钮/导航的 `aria-label`、Tab 顺序与 Esc 处理；用 CSS 变量承载字号/颜色，提供 `90/100/115/130%` 字体缩放与浅色/跟随系统主题（持久化到 `client.json` 或独立 UI 配置）；窗口按钮已有 `title`，可再补 `aria-label`。避免改动 PCL 风格布局与现有拖拽/选择行为。
- **与已有文档的关系**：**新**（明确被忽略项；gaps 无）。

### A10 [P2] 皮肤展示与自助上传入口缺位（服务端能力已就绪）

- **类型**：功能
- **现状与证据**
  - 服务端已提供用户侧皮肤接口：`GET/POST /api/v1/user/skin`、`POST /api/v1/user/skin/delete`（`docs/API.md:377-383`），以及 `GET /skins/{uuid}.png` 和 profile textures（`docs/API.md:333-376`）。
  - 客户端没有任何皮肤接口调用：`ui/` 内检索 `user/skin`、`skins/`、`textures`、`.png` 均为 0 命中；头像只是用户名首字母（`ui/app.js:242`）。
  - 「XungYuSkins」在客户端目前只是登录方式的标识（`ui/app.js:61,149-159`），登录后不取角色 texture，也不展示皮肤。
  - `README.md:165` 仍写「材质上传 API 未实现、properties 恒为 []」，与 `docs/API.md:333-383` 及 v2 服务端实现冲突（文档漂移，见 B2）。
- **价值**：把服务端已有能力带到客户端主界面；玩家无需打开面板就能看到自己的皮肤/模型，并有一个上传入口；也补齐「XungYuSkins」这一产品命名的实际内容。
- **风险/工作量**：**M**。建议分两步：
  1. 读取 `/api/yggdrasil/sessionserver/session/minecraft/profile/{uuid}`（或自己已有 token 的 `/api/v1/user/skin`），解析 textures 并渲染 2D 头像（先不做 3D）；需要 A1 修复后 native token 缓存的配合（`skins` 模式登录后 `RpcCore::token` 才会带上 Bearer）。
  2. 在设置/账号区提供「上传皮肤」：`input[type=file]` 读 PNG → base64（≤256KB 校验）→ `POST /api/v1/user/skin`；处理 403 `FEATURE_DISABLED`、429、PNG 校验失败；slim/classic 选择。
  备选最小切口：只做「查看皮肤 + 在浏览器打开皮肤自助上传页」，避免在 CEF 内实现完整上传流程。
- **与已有文档的关系**：**新**（服务端 API 已有；README 描述过时）。

---

## B. 明确认为被忽略但值得做的项

> 以下项不占 A 的 10 条上限，但按「被忽略的工程/文档问题」单独列出，均建议排进客户端收口批次。

### B1 [P2] 工程/发布基线：资源、图标、DPI 清单、构建脚本、测试与打包

- **证据**
  - 无 `.rc`/图标/版本信息资源：CMake 目标里没有资源文件（`src/client/CMakeLists.txt:5-8` 仅 `main.cpp`）；窗口类未设置 `hIcon`（`src/main/xy_main.cpp:257-270`）；产物图标是默认 exe 图标。
  - 产物清单由 CEF CMake 生成，仅 `asInvoker`，无 `dpiAware`（`build/out/XYL.exe.manifest`，381 字节）；Win7 常见 125%/150% 缩放下界面会被系统位图拉伸，与 A9 的字体缩放不是一回事。
  - `build.cmd:10-13` 硬编码 VS2019 BuildTools 与 CMake/Ninja 子路径；换机/升级 VS 即失败。
  - 没有客户端单测 target；现有自测靠环境变量（`src/main/xy_main.cpp:72-211`）并需要跑起 CEF；`docs/CLIENT-LAYOUT.md:251` 引用的 `node .scratch/e2e-s4.mjs` 已不存在（`.scratch/` 当前只有 `t01-verify2`）；仓库无 CI 配置。
  - `build/out/XYL.zip`（110,278,856 字节、32 个条目）不是 `build.cmd` 产出的；文件名无版本号、无校验和、打包步骤未文档化。
- **价值**：可重复构建/发布；新机器可照文档恢复；UI 回归有最低限度的自动验证；高分屏不糊。
- **风险/工作量**：**S–M**（加资源/清单/CMake 选项、把打包写成脚本）；CI 受环境限制可先做本地脚本。

### B2 [P2] 文档与实现一致性（多处已漂移）

- **证据**
  - `README.md:165` 称皮肤上传 API 未实现，`docs/API.md:333-383` 已实现；`README.md:168` 称服务端无 TLS，v2 已支持 HTTPS；`README.md:169` 写 929 条，当前清单 930 条；`README.md` §2 产物写 `xyl_client.exe`，实际是 `XYL.exe`（`src/client/CMakeLists.txt:8`）。
  - `README.md:147-148,179` 的 Yggdrasil 根路径与「客户端用 WinINet」与 A1/A2 的现状不符；`docs/wiki/Client.md:75` 的 `GameRoot` 注释已过期（`src/main/xyl_launch.h:35`）；`docs/wiki/Client.md:37` 的「Bearer 令牌由 native 侧缓存」仅在 `/api/v1/auth/login` 路径成立。
  - `docs/CLIENT-LAYOUT.md:251` 声称 e2e 10/10 PASS，但脚本在当前工作树中不可得。
- **价值**：文档是唯一事实来源（团队准则）；现在的冲突会让下一个 agent/维护者按错契约实现。修复成本极低（**S**）。
- **建议**：在 A1/A2 修复的同一次提交里同步 README/API/wiki；补一份客户端构建/发布说明；把测试脚本纳入版本控制或从文档中移除声称。

### B3 [P2] 轻量可观测性/状态项（可随 A5/A6 顺带）

- 日志轮转只在 `XY::Log::Init()` 启动时做一次（`src/logger/xy_logger.cpp:63-71`）；长会话超过 8MB 后不再滚动。当前日志量不大，优先级低，但可在 A6 做日志导出时一起改为运行期阈值轮转。
- 服务端状态只在启动时 `checkHealth()` 检查一次（`ui/app.js:814-822`）；之后状态点不会更新。与此同时标题栏每 1.2s 轮询窗口状态（`ui/app.js:455`）。可把状态检查改为低频（如 30s）/手动重试，避免「绿点但服务端已挂」。
- 窗口尺寸/位置不持久化（每次都居中 900×560，`src/main/xy_main.cpp:60-62,281-295`）；对高频使用的小屏用户是体验项，成本低。

---

## C. 明确排除的候选与理由

1. **启动器自更新/自动升级**：需要服务端提供发布清单、版本号、二进制托管与签名校验，并涉及 A 级契约新增；在下载通道与信任链未定义前做「自替换」是供应链风险。建议先由服务端定义更新契约，再单独立项；本轮不做。
2. **「下载」「服务器」两整页产品功能**（模组市场、资源包、服务器列表/收藏/一键加入）：界面已占位且 `docs/wiki/Client.md:48-51` 已标未实现；属产品路线图，需要数据来源与范围定义，不是本轮「小步改进」。
3. **完整支持旧版 MC 与 26.x**：旧版需要 natives/classifier 解压与旧 classpath，26.x 需要新 asset index 与 Java 21；工作量大、影响启动核心。A8 只做预检/标注，真正支持另立设计。
4. **版本列表搜索、筛选、虚拟滚动**：`docs/wiki/Client.md:76` 已记；930 条 DOM 在当前机器上仍可用，可等 A8 的预检改完一起做 UI 优化，不单列。
5. **每个版本独立设置**：`versionId` 被写入磁盘（`src/main/xyl_command.cpp:886-894,1045`）但启动选择时从未使用，实际是全局设置；不过 Java 候选链已按 `javaVersion.majorVersion` 做预检（`xyl_command.cpp:1380-1384`），多版本主要诉求已被覆盖。建议先把 UI 名称改成「启动设置」，或明确列为后续 schema 变更。
6. **自定义 scheme 的路径过滤加固**（`src/cef/xyl_scheme.cpp:149-154` 的 `..` 检查）：页面是本机可信静态资源，Chromium 还会规范化 URL；实际风险低。若要发布前安全审查，可顺手改为基于规范化路径的边界检查。
7. **代码签名 / 二进制防篡改**：在没有更新通道前没有可落地的校验对象；与 C1 绑定，暂缓。
8. **主题皮肤系统/自定义 CSS**：超出基本可访问性需求；A9 只做浅色/跟随系统与字体缩放。
9. **多语言服务端**：服务端错误 `message` 为中文是当前契约；A7 在客户端按 `code` 映射即可，不应要求服务端改语言字段。

---

## D. 饱和判断

**MORE**

理由：
- A1、A2 是两条会直接挡住「外置登录」与「HTTPS 部署」的断链，且都是客户端与 v2 契约/目标环境（Win7）之间的真实冲突；必须处理。
- A3、A5、A6 是把「已宣称存在/已规划」的能力补成真实体验；A4、A7、A8、A9、A10 覆盖功能、i18n、版本可信度、无障碍与服务端能力对齐。
- 本轮没有把「已知且已记」的项当作新项凑数：A5 标注为已记未解，A8 的 26.x 部分标注为已记未解；其余为源码/契约对照出的新缺口。
- 后续轮次可采用：A1/A2 → A3 → A5（先进度+重试）→ A6 → A4 → A7 → A8 → A9 → A10；B1/B2 建议随任意一个客户端改动同批完成。

### 建议的下一批验收观察点（供实现轮对照）

1. 默认配置下 XungYuSkins 登录成功，且随后需要 Bearer 的调用带认证头（A1）。
2. Win7 + 服务端 HTTPS 下，health/登录/版本列表可用；远程 `http://` 有提示（A2）。
3. 1.20.1 启动命令行含 `--width 854 --height 480`，与 UI 设置一致（A3）。
4. 登录后可见登出/切换账号；重启后按设置恢复会话（A4）。
5. 下载有进度/取消/失败重试，日志不再只在每 200 个对象时更新（A5）。
6. 「更多」页可看版本、打开日志目录、导出诊断包；主框架加载失败有可重试页面（A6）。
7. 切到英文后主要界面无硬编码中文（A7）。
8. 1.7.10/1.12.2/26.x 在列表中不再可被误当作可用版本（A8）。
9. 键盘 Tab 可见焦点；字体缩放/浅色主题生效（A9）。
10. 登录后可看到自己的皮肤并进入上传流程（A10）。
