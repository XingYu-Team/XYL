# 客户端调研 R2 ·「还能加什么」复研

- **日期**：2026-12-24
- **基线**：R1 落地后的客户端（commit 6e5231a）；服务端 v2（0.2.0）
- **方法**：只读阅读 R1 报告、当前客户端源码/UI/字典、构建脚本、产物、文档与缓存；未构建、未启动、未改源码、未运行 git 写操作。采纳项复核结合 lead 提供的 UI autotest 结论；运行态未自行复测。
- **局限**：本次未运行客户端，A1/A2/A3/A5/A7 的“已落地”判断基于源码对照与 lead 的测试结论；构建/产物混淆、错误路径等静态结论需在实现轮用实际命令复验。
- **饱和判断**：**MORE**（R1 未采纳项均仍成立；另发现 2 个 P1 新风险和若干可低成本收尾项）。

## 0. R1 采纳项复核

| R1 项 | 状态 | 复核证据与结论 | R2 待办 |
|---|---|---|---|
| A1 XungYuSkins 路径 | **已落地** | ui/app.js:526 调 /api/yggdrasil/authserver/authenticate；src/cef/xyl_rpc.cpp:301-311 同步 accessToken；旧根路径不再使用 | 旧 C++ 服务端 0.1.0 仍无该前缀（见 R2-A3） |
| A2 Win7 HTTPS/代理 | **已落地** | src/api/xy_os_http.cpp:1-9,282-313 已改 WinINet；回环直连、非回环 PRECONFIG；src/api/xy_os_http.cpp:151-206 证书/TLS 错误可读提示 | 自签证书信任/连接测试与文档仍缺（B2） |
| A3 分辨率规则 | **已落地** | src/main/xyl_mc.h:50-57 的 RuleFeatures 默认 has_custom_resolution=true；src/main/xyl_mc.cpp:58-66,107-127 逐项求值；src/main/xy_main.cpp:208-217 有回归日志 | 无自动测试 target；默认始终强制自定义分辨率、无“关闭/全屏”选项 |
| A5 下载进度/重试 | **部分落地** | src/client/xyl_net.h:25-26,53-170 进度泵 + 3 次尝试；src/main/xyl_launch.cpp:453-559 进度事件；ui/app.js:228-373 进度卡 | 断点续传、并发、取消未做（R2-A5） |
| A7 i18n 基础 | **部分落地** | ui/i18n.js、ui/i18n/zh-CN.json、ui/i18n/en.json；index.html 的 data-i18n 与 app.js 的 t() 覆盖主要界面 | en 字典缺 21 个键、JS 与 native 仍有中文、CEF locale 固定（R2-A4） |
| A4/A6/A8/A9/A10/B1/B2/B3 | **未落地** | 本次逐项复核仍成立，见下文候选 | 全部保留；B1 因新证据升为 P1 |

## A. 候选清单（按 P0/P1/P2 排序）

### R2-A1 [P1] 登录态持久化、登出与账号切换（R1 A4 未落地）

- **类型**：功能 / 体验 / 账号安全
- **现状与证据**
  - session 只是页面内存变量（ui/app.js:67）；登录后左侧表单隐藏（ui/app.js:502-508），界面没有登出或切换账号入口；ui 中仅 i18n 使用 localStorage（ui/i18n.js:10,23-34），没有会话持久化。
  - native token 在 RpcCore::token（src/cef/xyl_rpc.cpp:237-241）；R1 后离线登录与 Yggdrasil 登录/刷新都会写入（src/cef/xyl_rpc.cpp:295-311），只在 logout/invalidate 成功时清除（312-316）；UI 从不调用登出接口。
  - 服务端已有 /api/v1/auth/logout、/api/v1/auth/me（docs/API.md:114-115）；token 在服务端重启后失效的语义见 docs/API.md:56-58。
- **价值**：关窗/重开不必重新输密码；支持多账号；能真正吊销服务端 token；也是后续皮肤/个人资料页的前置。
- **风险/工作量**：**S–M**。建议只持久化 token（不存密码），用 DPAPI 或至少按用户 ACL 保护；启动时用 /api/v1/auth/me 校验，401 自动清除并回到登录表单；再提供“登出/切换账号”。若不愿引入本地凭据落盘，最小版本至少补登出按钮。
- **与已有文档/上一轮的关系**：R1 A4，未采纳；R1 A1 的 token 同步已为持久化铺好 native 侧路径。

### R2-A2 [P1] 诊断闭环与轻量观测（R1 A6 + B3 未落地，合并）

- **类型**：可观测性 / 错误处理 / 体验
- **现状与证据**
  - “更多”页仍是占位（ui/index.html:268-273），规划“关于、日志导出、更新检查、反馈”；“其他设置”同样占位（ui/index.html:262-265）。
  - 日志路径为 XYLData/Config/logs/xyl.log（src/logger/xy_logger.cpp:52-61），UI 不能打开目录或导出；日志区仍无上限累积（ui/app.js:109）；日志轮转只在 Init 启动时做一次（src/logger/xy_logger.cpp:63-71）。
  - 主流程没有顶层异常兜底（src/main/xy_main.cpp:414-536）；只有 launch 的 std::thread 创建处有 catch（src/main/xyl_command.cpp:1586-1596）。
  - 主框架 OnLoadError 只写日志（src/cef/xyl_client.cpp:139-151）；XylClient 只实现 LifeSpan/Display/Load 处理器（src/cef/xyl_client.h:15-18,47-55），没有渲染进程终止处理；CEF 自身日志在 XYLData/Config/cef.log（src/cef/xy_cef.cpp:255-259）。
  - 启动器版本硬编码 0.1.0（src/main/xyl_launch.cpp:872；CMakeLists.txt:3 项目版本同为 0.1.0），服务端已 v0.2.0，版本无单一来源。
  - 服务端状态只在启动时 checkHealth 一次（ui/app.js:1117-1122）；窗口尺寸/位置不持久化（src/main/xy_main.cpp:61-62,284,295-304）。
- **价值**：用户能一键带走诊断材料；开发者能区分白屏/加载失败/渲染崩溃/游戏退出；状态点不会长期“绿着但服务不可用”。
- **风险/工作量**：**S–M**。最小闭环：
  1. “更多”页显示客户端/CEF/服务端 health 版本与日志路径，提供打开日志目录、复制诊断信息、导出 zip（xyl.log、cef.log、client.json、server.txt，明确排除 token/密码）；
  2. OnLoadError 显示本地可重试错误页；渲染进程终止时提示并重载；顶层异常写最后一行日志（可选 minidump）；
  3. 日志区限制行数；状态检查改低频/手动重试；窗口尺寸位置可持久化。可拆成三小步分批落地。
- **与已有文档/上一轮的关系**：R1 A6 未采纳；R1 B3 三小项并入本项（日志运行期轮转、状态周期检查、窗口持久化）。

### R2-A3 [P1] 构建/发布与旧 C++ 服务端收口（R1 B1 未落地 + 新证据）

- **类型**：工程 / 发布 / 版本兼容
- **现状与证据**
  - build.cmd:70 的 cmake 配置没有关闭 XYL_BUILD_SERVER；顶层 CMakeLists.txt:35-40 默认 ON，因此 build.cmd 仍编译 src/server，产出 build/out/xyl_server.exe。
  - 该产物是旧 C++ 服务端 0.1.0（src/server/app.cpp:22），Yggdrasil 路由仍是根路径 /authserver/...（src/server/yggdrasil.cpp:122-138）；新服务端 v0.2.0 在 XingYu-Launcher-Server/build/out/xyl_server.exe（XingYu-Launcher-Server/XingYu.Server.App/BuildInfo.cs:8）。两个文件同名、不同目录、不同版本。
  - 新客户端 A1 已只认 /api/yggdrasil/...（ui/app.js:526）。按根 README.md:75-95 运行旧服务端或 build-server/out 旧 exe，XungYuSkins 登录会失败；README 还把客户端产物写成 build/out/xyl_client.exe（实际是 XYL.exe，src/client/CMakeLists.txt:8）。
  - UI 资产不同步：src/client/CMakeLists.txt:41-45 的 copy_directory 挂在 xyl_client 的 POST_BUILD；build/build.ninja:2404-2409 显示 copy 只在链接 XYL.exe 后执行且没有 ui 文件依赖。只改 ui 再 cmake --build 不会重新复制，当前 build/out/ui 与 ui 一致只能说明有人手工同步过。
  - R1 B1 其余问题仍在：无 .rc/图标/版本资源（src/client/CMakeLists.txt:5-8；窗口类未设 hIcon，src/main/xy_main.cpp:257-270）；build/out/XYL.exe.manifest 仅 asInvoker，无 DPI 感知；无客户端测试 target，docs/CLIENT-LAYOUT.md:251 引用的 .scratch/e2e-s4.mjs 不在工作树（.scratch 现仅有 dotnet-home）；build.cmd 硬编码 VS/SDK 路径（build.cmd:14-17,33-59）；当前 build/out 无固定发布包。
  - 兼容边界：新服务端 v2 已不提供旧客户端使用的根 /authserver 别名；若线上仍有旧客户端，需服务端加别名，否则应明确“仅支持新客户端”。**lead 2026-12-24 拍板**：同意默认方案——build.cmd / CMake 默认 XYL_BUILD_SERVER=OFF，src/server 标记 deprecated、不再随默认构建产出，README 明确 v2 为唯一服务端入口；不新增 /authserver 根别名，旧客户端不兼容点写入 README/升级说明。R2-A3 转为“已拍板、待实现”。
- **价值**：避免测试/部署时启动错误版本的服务端；保证 UI 改动真的进入产物；让发布可重复；明确 v2 为唯一服务端。
- **风险/工作量**：**S–M**。建议：build.cmd 默认传 -DXYL_BUILD_SERVER=OFF（或移除旧 C++ server target/改名 legacy 并标 deprecated）；README 指向 XingYu-Launcher-Server/build/out 与 XYL.exe；UI 同步改成总是运行的 custom target（不能只靠 POST_BUILD）；所有 ui 文件声明依赖；补 CMake include 路径（见 B3）；加 .rc/图标/版本资源与 DPI manifest；把 e2e/autotest 纳入版本控制。
- **与已有文档/上一轮的关系**：R1 B1 未采纳；本轮因 lead 提供并复核的“新旧服务端同名产物”证据升为 P1；**已拍板（2026-12-24），待实现**。

### R2-A4 [P1] i18n 收尾：英文模式仍会看到中文（R1 A7 后续）

- **类型**：i18n / 体验
- **现状与证据**
  - 字典不一致：zh-CN.json 163 个键，en.json 142 个键；en 缺 21 个 log.* 键（log.authMode、log.loginOk、log.skinsFail、log.loginFail、log.loginException、log.versionsLoaded、log.versionsFail、log.launchReq、log.launchAccepted、log.launchException、log.serverLoaded、log.serverSaved、log.vsLoaded、log.vsNotReady、log.vsSaved、log.javaProbe、log.javaManual、log.javaAuto、log.initFail、log.langChanged、log.plainHttp）。i18n.js:70-88 会回退到中文，因此切换到 English 后这些日志仍显示中文，且没有缺键告警。
  - ui/app.js 仍有硬编码中文：455（响应不是合法 JSON）、1047（版本设置保存失败）、1104-1107（启动自检日志）、1115、1119；注释不计。
  - native 侧仍输出中文并按原样进入日志/提示：退出码解释 src/main/xyl_launch.cpp:355-373；启动链路日志与错误同文件多处；WinINet 证书/TLS 错误 src/api/xy_os_http.cpp:151-206；RPC 错误 src/cef/xyl_rpc.cpp:378,387,412。英文模式下这些中文会与英文界面混排，且退出码描述会被 gameexit.fail 原样嵌入（ui/app.js:78-88）。
  - CEF 自身 locale 仍固定 zh-CN（src/main/xy_main.cpp:492），右键菜单/内部错误页不会跟随界面语言；CEF 初始化失败 MessageBox 也是中文（493）。
  - 离线登录失败时服务端 error.message 为中文，客户端原样拼接（ui/app.js:565-568）；Yggdrasil errorMessage 通常为英文，中文界面反过来会混英文。
- **价值**：让 English 成为完整可用的语言，而不是只有主界面翻译；避免用户把 mixed-language 错误当故障；为将来更多语言铺路。
- **风险/工作量**：**S–M**（全量 native 日志翻译是 L）。建议分三档：
  1. 立即补 en 的 21 个 log.* 键、替换 app.js 的剩余字面量；加一个“en 必须覆盖 zh 所有键”的小检查；
  2. 用户可见的 native 错误/退出码改为稳定 code 或英文主文案，由前端按 code 映射；日志可保留中文（开发向）并在文档说明；
  3. CEF locale 跟随语言设置并提示“重启生效”，或明确只承诺 UI 文案本地化；服务端 message 作为 fallback，按 error.code 本地化常见错误。
- **与已有文档/上一轮的关系**：R1 A7 已采纳但未完整；本项是 R2 新发现的覆盖缺口，不重复原候选。

### R2-A5 [P2] 下载断点续传、并发与取消（R1 A5 剩余）

- **类型**：功能 / 可靠性 / 性能
- **现状与证据**
  - src/client/xyl_net.h:1-3 明确“不做断点续传/并发”；DownloadToFile 每次从 0 开始，失败重试也是整文件重下；src/api/xy_os_net.cpp:294-326 仍以 CREATE_ALWAYS 直写目标，无 Range/206 逻辑。
  - 下载仍是串行：client.jar → libraries → asset index → assets；assets 对象逐个下载且传 nullptr 进度（src/main/xyl_launch.cpp:677），只按对象数聚合上报（541-547 等）。
  - 没有取消：/xyl/launch 只有 g_launching 互斥闸门（src/main/xyl_command.cpp:1314,1541），无 cancel 命令；UI 进度卡也没有取消按钮。关窗会直接结束进程，正在写的半截文件靠下次删除/重下兜底。
  - 当前进度实现假设“同一时刻一个下载”：g_download_ctx 是全局单例（src/main/xyl_launch.cpp:465-471）。并发前必须先改成每次下载独立上下文，否则阶段/文件名会串。
- **价值**：大文件失败不必重下全量；依赖库/资源首次安装更快；用户能中止误触发的下载。
- **风险/工作量**：**M–L**。建议拆分：取消（S，UI 按钮 + 标志位 + 删除半截文件）→ 并发 2–4（M，需要 per-download 上下文与线程安全事件合并）→ 断点续传（M，Range/206，校验 Content-Range、长度与最终 sha1；服务端/Mojang 需支持）。assets 校验仍沿用现有 size 策略（kVerifyAssetSha1OnSizeMatch=false，xyl_launch.cpp:23），不要顺手改成全量 sha1 以免拖慢启动。
- **与已有文档/上一轮的关系**：R1 A5 已采纳但未做部分；README.md:166 仍写“无断点续传/无并发”，本次进度/重试落地后该段描述需同步（见 R2-A9）。

### R2-A6 [P2] 版本预检：旧版与 26.x 仍可被选中，点了才失败（R1 A8 未落地）

- **类型**：功能 / 体验 / 兼容提示
- **现状与证据**
  - 服务端清单当前 930 条（build-server/out/cache/version_manifest.json，只读统计），含 1.7.10、1.8.9、1.12.2、26.3；客户端一次性渲染全部（ui/app.js:608-625）并可选中（627-637）。
  - 1.13 之前使用 minecraftArguments，解析器要求 arguments.game，直接失败（src/main/xyl_mc.cpp:297-299）；26.x 的 asset index 结构不兼容（README.md:170-171 自述实测失败）。客户端没有“不支持”标记或启动前检查。
  - R1 A3 放开了 features 规则，但旧版 natives/classifier 与新 asset index 仍未处理，无法靠该改动解决。
- **价值**：避免“选一个版本 → 启动 → 几条日志后失败”的无效尝试；让版本页可信，并为后续支持画清边界。
- **风险/工作量**：**S** 预检/标注（选中时预取并 dry-run 解析 version json；或维护已知不兼容范围），**M–L** 真正支持（旧版 natives 解压、26.x 新 asset index、Java 21）。本轮建议只做前者；是否过滤/灰显/仅提示可在实现时定。
- **与已有文档/上一轮的关系**：R1 A8 未采纳；26.x 已记于 README §7，旧版 minecraftArguments 为新增缺口。

### R2-A7 [P2] 无障碍、字体缩放与浅色主题（R1 A9 未落地）

- **类型**：无障碍 / 体验
- **现状与证据**
  - 仅 2 处无障碍属性：装饰星空 aria-hidden（ui/index.html:13）与内存滑条 aria-label（161）；新增的安全警告有 role=alert（54）。导航/窗口按钮是符号加文字，没有 aria-label/role；新增下载进度条是普通 div/i（ui/index.html:107-124），没有 role=progressbar、aria-valuenow。
  - 输入/下拉/文本域仍显式 outline:none（ui/style.css:162,366,408,430），没有 :focus-visible 替代样式；键盘无法稳定判断焦点。
  - 字号仍是硬编码 px（style.css 约 30 多处 font-size，基准 14px，第 8 行）；没有字体缩放/界面缩放设置；配色硬编码暗色，无浅色/跟随系统；Win7 上 prefers-color-scheme 也不如手动开关可靠。
- **价值**：键盘/低视力用户可用；高分屏与小屏更舒适；也是“设置”页真正有内容的低风险一步。
- **风险/工作量**：**S–M**。补 :focus-visible、按钮/图标 aria-label、进度条 ARIA、Tab/Esc 行为；用 CSS 变量承载字号与颜色，加 90/100/115/130% 字体缩放与浅色/跟随系统主题并持久化；进度条状态变化用 aria-live 提示。避免改变现有 PCL 风格布局与拖拽行为。
- **与已有文档/上一轮的关系**：R1 A9 未采纳；R1 新增的进度卡和安全条使 ARIA 缺口多了一处。

### R2-A8 [P2] 皮肤展示与自助上传入口（R1 A10 未落地）

- **类型**：功能
- **现状与证据**
  - 服务端已有 GET/POST /api/v1/user/skin、POST /api/v1/user/skin/delete（docs/API.md:377-383），以及 profile textures 与 /skins/{uuid}.png（docs/API.md:333-376）。
  - 客户端仍无任何皮肤接口调用（ui 中 user/skin、textures、skins/、.png 均无命中）；头像只是用户名首字母（ui/app.js:506）；“XungYuSkins”只作为登录方式标识（ui/app.js:71,409-419）。
  - R1 A1 后 Yggdrasil token 已同步到 native，后续 /api/v1/user/skin 可以自动带 Bearer；做皮肤功能的前置已具备。README.md:165 仍称皮肤上传 API 未实现（见 R2-A9）。
- **价值**：把服务端已实现能力带到主界面；玩家不必打开面板即可看到自己的皮肤并上传；让“XungYuSkins”名副其实。
- **风险/工作量**：**M**。建议先做 2D 头像渲染（读 /api/v1/user/skin 或 profile textures），再在“更多/账号”区放上传入口：文件选择 → PNG/base64（≤256KB）→ POST；处理 403 FEATURE_DISABLED、429、尺寸/格式校验、slim/classic；失败可回退到“在浏览器打开面板”。最小切口可只做“显示皮肤 + 打开面板上传链接”。
- **与已有文档/上一轮的关系**：R1 A10 未采纳；现状无变化，仅 A1 的 token 同步为新前置。

### R2-A9 [P2] 文档与实现一致性（R1 B2 未落地）

- **类型**：文档 / 工程
- **现状与证据**（根 README/docs/wiki 时间戳仍为 12-17，R1 后未同步）
  - README.md:147-148 仍写根 /authserver/...；:160-161 仍写客户端仅 HTTP；:165 仍写皮肤上传未实现；:168 仍写服务端无 TLS；:169 仍写 929 条（当前 930）；:179 仍写服务端 WinHTTP http 回退；:142 仍写最大化图标不切换（现有轮询，ui/app.js:683-734）；:75-95 的旧服务端/旧客户端文件名与运行方式见 R2-A3。
  - docs/wiki/Client.md:75 的 GameRoot 注释过期（实际 .minecraft，src/main/xyl_launch.cpp:723）；:37 的“Bearer 由 native 缓存”在 R1 A1 后对 Yggdrasil 也成立，但仍只在成功登录后，并非所有请求；:72-78 的“下载/服务器/更多未实现”仍对，但缺少 i18n、进度卡、安全警告等 R1 新状态。
  - docs/CLIENT-LAYOUT.md:251 声称 node .scratch/e2e-s4.mjs 10/10 PASS，脚本在工作树中不存在。
  - 根文档完全没有指向 XingYu-Launcher-Server 的 v2 服务端；旧 C# server-cs、旧 build-server-cs.cmd 与新 v2 并存，读者无法判断权威服务端。
- **价值**：文档是团队唯一事实来源；当前错误指引会让人启动旧服务端、按旧路径/旧协议排查，浪费排障时间；修复成本低。
- **风险/工作量**：**S**。建议在 R2-A3 的构建修复同批更新：README 顶部明确 v2 为唯一服务端及运行路径；按当前实现改 §2/§3/§6/§7/§8；wiki/Client 同步 i18n/进度/安全警告/已知边界；CLIENT-LAYOUT 的 e2e 声称删除或把脚本纳入仓库。
- **与已有文档/上一轮的关系**：R1 B2 未采纳；本次复核确认漂移仍在，且新增“新旧服务端并存”的权威性缺口。

### R2-A10 [P1] 服务端地址变更的收口：旧 token 外泄与 /api/yggdrasil 后缀脚枪

- **类型**：安全 / 配置
- **现状与证据**
  - RpcCore::token 只在 /api/v1/auth/logout 或 /api/yggdrasil/authserver/invalidate 成功时清除（src/cef/xyl_rpc.cpp:312-316）；/xyl/config/set 只写 server.txt 并返回（src/main/xyl_command.cpp:1442-1464），不通知 RPC 层。后续所有非 /xyl 请求仍附带 Authorization: Bearer 旧 token（src/cef/xyl_rpc.cpp:423-428），包括 health、版本列表、新服务器的 API。
  - 页面保存新地址时只校验前缀并弹明文警告（ui/app.js:758-791；src/api/xy_os_config.cpp:125-144），不会清空 session 或 native token；用户在 A 服务器登录后切到 B 服务器，会把 A 的 Bearer token 发给 B（R1 A1 后 Yggdrasil token 也进入同一缓存，影响面更大）。
  - 地址格式：src/main/xyl_command.cpp:1388-1394 的注释明确支持用户填 http://host:port/ 或 http://host:port/api/yggdrasil/（injector 借助 ALI 都能工作）；但 RPC 直接用 ServerBase()+path 拼 URL（src/cef/xyl_rpc.cpp:416-421），配置写入只去掉尾部斜杠（src/api/xy_os_config.cpp:125-144）。若用户填 /api/yggdrasil/ 形式，health/登录/版本列表会变成 /api/yggdrasil/api/v1/... 而全部 404。
- **价值**：防止切换服务端后旧凭据被新主机看到；消除“按文档填写却登录不了”的配置死路；这是 R1 A1/A2 之后仍存在的真实安全/可用性缺口。
- **风险/工作量**：**S**。建议：
  1. /xyl/config/set 成功或检测到 serverBase 变化时，清空 RpcCore::token 与页面 session（可加本地命令 /xyl/session/clear 或让配置命令返回是否需要重新登录），UI 提示“已切换服务端，请重新登录”；
  2. 对 RPC 使用的 base 做规范化：若用户输入以 /api/yggdrasil 结尾，RPC 侧剥离该后缀；或拆成“服务端根地址”和“注入地址”两个字段，至少 UI 校验并提示只填根地址；
  3. 明文 HTTP 警告保留，但不要以警告替代 token 清理。
- **与已有文档/上一轮的关系**：**新**（R1 未记）；R1 A2 的非回环明文警告不解决 token 处置；R1 A1 的 token 同步扩大了受影响凭据种类。

## B. 明确认为被忽略但值得做的项

> R1 已识别的 i18n、无障碍、可观测性、文档、构建发布项均已作为 A 项保留；以下是本轮新增、值得做但未进 A 的较小项。

### B1 [P2] 多副本并存时关闭一个会误杀另一个（新发现）

- **证据**：单实例互斥体名字由 exe 目录 + 用户名做种子（src/main/xy_main.cpp:438-458），明确允许 src - 副本/ 这类不同目录的实例并存；退出时 HostTerminateSiblings 却按映像名枚举并终止所有非自身的 XYL.exe（src/main/xy_main.cpp:338-358，调用点 532）。两个副本同时运行时，关闭其中一个会杀掉另一个的启动器主进程及其 CEF 子进程（可能正在下载/准备游戏）。
- **价值**：保护被设计允许的多副本场景，避免无故崩溃和半截下载。
- **工作量/风险**：**S–M**。改用 Job Object 或只终止自己创建的 CEF 子进程 PID；至少通过父 PID 过滤，不要按 exe 名无差别清理。注释里“单实例保证只有一个主实例”的前提对多副本不成立。

### B2 [P2] HTTPS 自签证书的信任引导与连接自检（A2 后续）

- **证据**：A2 已在 src/api/xy_os_http.cpp:151-206 给出证书/TLS 中文错误提示；服务端 --gen-cert 生成的是自签证书（docs/SECURITY.md 第 3.2 节），WinINet 默认不信任；客户端没有“测试连接”按钮或导入证书指引，README 仍写 HTTP-only（R2-A9）。
- **价值**：让用户按提示正确安装/信任自签证书（或改用受信任证书），避免 A2 的 HTTPS 能力卡在证书信任这一步；也便于确认“地址/证书/代理”哪个环节出错。
- **工作量**：**S**（增加“测试连接”按钮 + 可读诊断；文档写清证书安装步骤）；不要通过关闭证书校验来“解决”。是否提供客户端一键导入需评估权限与安全，默认只做指引与自检。

### B3 [P2] 构建配置中的 include/SDK workaround 应回归 CMake

- **证据**：src/cef/xyl_app.cpp:6 include xyl_host.h（位于 src/main），但 src/cef/CMakeLists.txt:24-26 只加 ../client，所以 build.cmd:54-59 手工把 src/main 加进 INCLUDE；build.cmd:33-59 还有 SDK 路径 fallback。直接用 CMake/IDE 构建会依赖这个批处理环境；属于构建配置缺陷，不是代码缺陷。
- **价值**：让 CMake 构建自洽，减少“build.cmd 能编、别的入口编不过”的脆弱性；配合 R2-A3 的构建基线整理。
- **工作量**：**S**（把 include 目录写进 src/cef/CMakeLists.txt 或移动共享头；build.cmd 只保留必要的环境探测）。

## C. 明确排除的候选与理由

1. **启动器自更新/自动升级**：需要服务端发布清单、签名与二进制托管，属 A 级契约新增；信任链未定义前不做自替换。等 v2 定义更新契约后单独立项。
2. **“下载”“服务器”整页产品功能**（模组市场、资源包、服务器列表/收藏/一键加入）：界面仍占位，属产品路线图与数据来源问题，不是本轮小步收口。
3. **完整支持旧版 MC 与 26.x**：需要 natives/classifier 解压、旧 classpath、新 asset index 与 Java 21；工作量大，影响启动核心。R2-A6 只做预检/标注。
4. **版本列表搜索/虚拟滚动**：R1 已记为已知边界；与 R2-A6 同页，留待预检一起改。
5. **每版本独立设置**：versionId 存而未用（src/main/xyl_command.cpp:886-894,1045），当前全局设置 + Java 主版本预检覆盖主要场景；先把 UI 改名为“启动设置”，真要按版本隔离再设计 schema。
6. **启用 CEF 沙箱**：当前 USE_SANDBOX OFF（CMakeLists.txt:21-22）、settings.no_sandbox=true（src/cef/xy_cef.cpp:249），属于有意取舍；UI 只加载本地可信资源、远端数据走 textContent，短期风险低；Win7/CEF109 下启用沙箱需额外 sandbox 库与 manifest，若未来引入远程 HTML/链接再评估。
7. **自定义 scheme 路径过滤加固**（src/cef/xyl_scheme.cpp:149-154 的 .. 检查）：本地可信静态资源、Chromium 会规范化 URL，风险低；安全审查时可顺手做规范化边界。
8. **代码签名 / 二进制防篡改校验**：没有更新通道前没有可落地对象，与 C1 绑定。
9. **主题皮肤系统/自定义 CSS**：超出基本可访问性需求；R2-A7 只做浅色/跟随系统与字体缩放。
10. **服务端错误多语言**：服务端 message 中文是当前契约；R2-A4 在客户端按 error.code 映射即可，不建议要求服务端改字段。
11. **自定义下载源/代理设置**：当前 RPC 与下载都遵循系统代理（R1 A2）；镜像源需要服务端/分发策略，属于后续功能。
12. **把全部 native 日志翻译成英文**：日志主要面向开发者；R2-A4 只要求用户可见错误/退出码按 code 映射，完整日志翻译收益低、成本高。

## D. 饱和判断

**MORE**

理由：
- R1 已把 A1/A2/A3/A5/A7 落地，但仍有 5 个 R1 项未落地（A4/A6/A8/A9/A10）及 B1/B2/B3；本轮复核确认它们仍成立，并给出新的精确证据。
- 本轮新增两项高价值发现：R2-A3（旧 C++ 服务端同名产物 + UI 不同步，会直接导致按 README 起错服务端/改 UI 不生效）与 R2-A10（切换服务端时旧 Bearer token 外泄，且 /api/yggdrasil 地址会破坏 RPC）；另有 i18n 覆盖缺口（21 个 en 键缺失 + JS/native/CEF locale）。
- 因此不是“无可新增项”；建议下一轮优先：R2-A3（构建/旧服务端收口）→ R2-A10（token/地址）→ R2-A4（i18n 收尾）→ R2-A1（登录态）→ R2-A2（诊断闭环）→ 其余 P2。R2-A5 的取消/并发可与 A2/A3 之后安排。

### 建议的下一批验收观察点

1. build.cmd 默认不产出旧 C++ 服务端同名 exe；按 README 启动的是 v0.2.0 服务端；只改 ui 后 cmake --build 能把新 ui 复制到 build/out/ui（R2-A3）。
2. 切换服务端后本地 token 被清空并提示重新登录；输入 /api/yggdrasil/ 结尾地址时 RPC 仍可用或有明确校验（R2-A10）。
3. 英文模式下启动日志/错误不再大面积出现中文；en 字典覆盖 zh 全部键（R2-A4）。
4. 登录后可见登出/切换账号；重启后可按设置恢复会话（R2-A1）。
5. “更多”页可查看版本/打开日志目录/导出诊断包；UI 加载失败有可重试页；渲染进程崩溃有提示（R2-A2）。
6. 下载可取消；并发/续传按拆分批次验收（R2-A5）。
7. 1.7.10/1.12.2/26.x 在列表中有明确不可用标注或启动前预检（R2-A6）。
8. 键盘焦点可见、字体缩放/浅色主题生效；进度条有 ARIA 状态（R2-A7）。
9. 登录后能显示皮肤并进入上传流程（R2-A8）。
10. README/wiki 与实际路径/协议一致，旧服务端/旧客户端去留已明确（R2-A9/R2-A3）。
