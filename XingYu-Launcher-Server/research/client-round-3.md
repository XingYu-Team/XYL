# 客户端调研 R3 ·「还能加什么」复研

- **日期**：2026-12-25
- **基线**：server-v2 c20dfad；客户端 R2 收口 e3d7e2e（另核对了当前工作树/构建产物）
- **方法**：只读复核 R2 报告与当前客户端源码、UI、字典、构建脚本、构建产物、README/wiki；未构建、未启动、未改源码、未写 git。运行态以 lead 提供的 XYL_UI_AUTOTEST 通过结论为基线，未自行复测。
- **范围**：本轮按“现在值得做（≤3 条，小/中工作量）”与“backlog / 需产品决策”分开列；不把 backlog 项混进 now。
- **饱和判断**：**MORE**（有 3 条小/中切片值得现在做；其余是 backlog 或产品决策）。

## 0. R2 落地复核（只列与 R3 结论相关的项）

| R2 项 | 状态 | 复核证据 |
|---|---|---|
| 构建：默认不构旧服务端 + UI 同步 + CMake include + README/wiki | 已落地 | build.cmd:66 显式 -DXYL_BUILD_SERVER=OFF；CMakeLists.txt:38 默认 OFF；src/client/CMakeLists.txt:41-48 改为 ALL 目标 copy_directory；src/cef/CMakeLists.txt:24-28 已包含 src/main；README 已明确 v2 唯一服务端 |
| A1 路径/token 同步；A2 WinINet；A3 分辨率 | 已落地 | ui/app.js:661 调 /api/yggdrasil/...；src/cef/xyl_rpc.cpp:383-398 同步/清理 token；src/api/xy_os_http.cpp:1-9 起为 WinINet；src/main/xyl_mc.h:50-57、xyl_mc.cpp:107-127 有 features 求值 |
| A5 进度/重试/UI | 已落地（部分） | src/client/xyl_net.h:25-170；src/main/xyl_launch.cpp:453-559；ui/app.js:306-463；取消/续传/并发仍未做（README:160 自述） |
| A7/A4 i18n | 已落地（UI 文案） | ui/i18n 两字典均 191 键，ui/check-i18n.js 存在；app.js 非注释中文仅剩 isTlsError 的词表“证书”与少量尾注释；C++ 日志、退出码、TLS 错误、CEF locale 仍中文（README:162 自述） |
| A9 无障碍/字体/主题 | 已落地 | ui/index.html:33-80 的 skip-link/ARIA；进度条 role=progressbar（139）；app.js:374-411、清理页的 aria-valuetext；主题/字体缩放选择（index.html:278-298） |
| A10 切服清 token / 后缀规范化 / 登出 | 已落地 | src/main/xyl_command.cpp:1516-1519 清 RPC token；src/api/xy_os_config.cpp:74-... 规范化 /api/yggdrasil；src/cef/xyl_rpc.cpp:279-... token epoch；ui/app.js:610-646 登出与 resetToLogin |
| B1 多副本误杀 | 已落地 | src/main/xy_main.cpp:355-... 只清本进程后代 + 同映像；README:164 的描述已过时（见 R3-B8） |
| B2 文档 / B3 include | 已落地 | README/wiki 已更新；CMake include 修正；仍存在 README:163 版本 0.1.0/0.2.0 不一致与 README:164 过时（backlog） |

**R2 未落地且仍成立**：A1 登录态持久化、A2 诊断闭环、A5 取消/续传/并发、A6 版本预检、A8 皮肤、B2 自签证书引导；以及 R2 报告里附带的发布元数据（icon/版本资源/DPI）、native/CEF 本地化、客户端自动化测试。

## A. 现在值得做（≤3 条）

### R3-N1 [S] 版本预检与禁用标记（R2-A6 残留）

- **类型**：功能 / 体验 / 兼容提示
- **现状与证据**
  - README:161 已明确记载：1.13 之前（minecraftArguments）与 26.x 未支持，“选中后才失败（尚无预检/禁用标记）”。
  - 客户端仍一次性渲染全部版本按钮，无支持状态：ui/app.js:715-741（loadVersions）、742-763（renderVersions 生成 button，只展示 id/type）、765-777（selectVersion）、780-809（doLaunch 直接请求启动）。
  - 旧版失败点在 src/main/xyl_mc.cpp:298（缺少 arguments.game 时直接报旧版暂不支持）；26.x 的 asset index 结构不兼容见 README:161。
  - 清单当前 930 条（build-server/out/cache/version_manifest.json，只读统计），其中有 1.7.10/1.8.9/1.12.2/26.3。
- **价值**：避免“选版本 → 启动 → 几条日志后失败”的无效尝试；让版本页可信，也把“不支持”从延迟失败变为启动前提示。
- **风险/工作量**：**S**（若只做旧版 + Java 主版本；26.x 精确 asset index 探测可能需要 M，见下）。建议：
  - 选中版本时调用一个新的本地检查（/xyl/version/check 或复用已有版本缓存）做 dry-run 解析：缺 arguments.game → unsupported；java_major 高于可用运行时 → 标注；
  - 26.x 先按已知版本范围/Java 21 需求标注，不承诺完整 asset index 探测；真正支持旧版/26.x 仍是 backlog；
  - 预检失败时禁用“开始游戏”或二次确认，并在版本项上显示标记；1.20.1 不受影响。
- **验收**：1.7.10/1.12.2 选中即显示不支持且不会发出无谓启动；1.20.1 正常启动；26.x 有标记；不新增对服务端契约的依赖。
- **关系**：R2-A6 未落地；README:161 已记为已知限制。

### R3-N2 [S–M] 下载取消（R2-A5 的取消切片）

- **类型**：功能 / 可靠性 / 体验
- **现状与证据**
  - README:160 明确“下载串行、无断点续传/并发/取消”。
  - 下载实现没有取消入口：src/api/xy_os_net.cpp:294-371 的循环按 64KB 读、直到 EOF/超时/失败；src/client/xyl_net.h:139-170 只做整文件重试，没有取消参数；src/main/xyl_launch.cpp:725-825 的 EnsureGameFiles 没有中断点。
  - 只有启动互斥，没有取消命令：src/main/xyl_command.cpp:1367 的 g_launching、1601 的 exchange、1647 的 detached thread；没有 /xyl/launch/cancel。
  - 进度卡只有百分比和阶段，没有取消按钮（ui/index.html:133-150；ui/app.js:306-463）。
- **价值**：用户可中止误触发/卡住的下载，不必等 10 分钟超时或关掉启动器；避免半截文件与重复启动。
- **风险/工作量**：**S–M**。建议：
  - 给 xyos_download_file 增加可取消参数（或新导出），在 64KB 循环内和重试前检查取消；取消时删除目标半截文件；
  - 新增本地命令 /xyl/launch/cancel，设置取消标志；RunLaunchWorker/EnsureGameFiles 在阶段边界和下载内检查；
  - UI 进度卡增加“取消下载”按钮，取消后主动发 active:false，保留启动器可再次启动；不要杀已启动的游戏进程（该阶段 worker 已结束）。
  - 只做取消，不在此项做并发/续传（两者 backlog）。
- **验收**：client.jar/libraries/assets 任一阶段点击取消，数百毫秒内结束、半截文件被清理、进度卡收起、可再次启动；不出现第二个 worker。
- **关系**：R2-A5 未做部分；R2 报告原建议拆为“取消（S）→并发→续传”，本轮仅取取消。

### R3-N3 [S–M] 可诊断性最小切片（R2-A2 的切片）

- **类型**：可观测性 / 体验
- **现状与证据**
  - “更多”页仍是占位（ui/index.html:316-321），规划“关于、日志导出、更新检查、反馈”；README:162 同样承认“更多页仍是占位”。
  - 日志路径固定为 XYLData/Config/logs/xyl.log（src/logger/xy_logger.cpp:52-61），UI 不能打开或复制；日志区无上限累积（ui/app.js:114）。
  - 服务端状态只在启动/切服后检查：ui/app.js:566-581 的 checkHealth、1324 的启动调用；没有周期刷新或手动重试。
  - 版本号无单一来源：src/main/xyl_launch.cpp:872 与 CMakeLists.txt:3 都为 0.1.0，服务端已 0.2.0（README:163 已记为已知限制）。
- **价值**：用户反馈问题时能拿到“哪里、什么版本、日志在哪”；开发者能快速区分服务端不可达、版本不匹配、UI 资源问题。相对完整 A2 闭环，这是不依赖崩溃转储/zip 依赖的低风险切片。
- **风险/工作量**：**S–M**。建议只做：
  - “更多”页显示服务端 health 版本、CEF 版本、日志路径，提供“打开日志目录”“复制诊断信息”；启动器版本显示待版本政策确定后再补（见 backlog B6）；
  - 新增本地命令（如 /xyl/log/open、/xyl/diagnostics）实现打开目录/返回版本与路径；不要返回 token/密码；
  - 日志区只保留最近约 2000 行；状态检查改为约 30s 或提供“刷新状态”按钮。
  - **不纳入 now**：CEF OnLoadError 可重试页、OnRenderProcessTerminated、顶层异常兜底、诊断 zip 导出、窗口尺寸持久化（全部留 backlog B2）。
- **验收**：更多页打开不报错；点击打开日志目录成功（目录不存在时先创建）；日志区不再无上限增长；状态点能周期更新；诊断信息不包含凭据。
- **关系**：R2-A2 未落地；本次只取最小切片，避免与 backlog 混在一起。

## B. Backlog / 需产品决策

1. **R3-B1 登录态持久化（R1 A4 / R2-A1 残留）— 需产品决策**：ui/app.js:610 注释明确“不做 token 持久化”；session 仍在内存（ui/app.js:72）；native token 在 RPC 层内存（src/cef/xyl_rpc.cpp:279-...）。需要先定“记住我”策略（opt-in 还是默认、只存 token 还是账号名、DPAPI/用户 ACL、token 服务端重启即失效的处理、/api/v1/auth/me 校验）。定案后工作量 S–M；默认建议 opt-in + DPAPI + 401 自动回登录。
2. **R3-B2 A2 其余部分**：CEF 主框架加载失败页（src/cef/xyl_client.cpp:139-151 仅日志）、渲染进程终止处理（src/cef/xyl_client.h:15-18,47-55 无 RequestHandler）、顶层异常兜底（src/main/xy_main.cpp 无 try/catch/异常过滤）、诊断 zip 导出、窗口尺寸/位置持久化（src/main/xy_main.cpp:61-62,284,295-304）。M；涉及 CEF 生命周期与文件导出，建议单独做。
3. **R3-B3 A5 续传/并发**：README:160 仍为串行；src/api/xy_os_net.cpp:325-326 的 CREATE_ALWAYS、无 Range/206；并发前需把 src/main/xyl_launch.cpp:465-471 的全局 g_download_ctx 改为每下载上下文。M–L；涉及 WinINet 续传、校验与并发安全。
4. **R3-B4 A8 皮肤展示/上传**：服务端 API 已在 docs/API.md:333-383；客户端无 user/skin、textures 调用，头像仍是首字母（ui/app.js:602）。M；需产品定 2D/3D、上传入口位置、是否做面板跳转；R1 A1 的 token 同步已具备前置。
5. **R3-B5 HTTPS 自签证书信任引导/测试连接**：README:104 已给出“需系统信任”的说明，src/api/xy_os_http.cpp:151-206 有证书/TLS 错误提示；缺“测试连接”按钮与具体证书安装步骤的 UI 指引。S，但当前价值低于 N1–N3，建议随 HTTPS 使用反馈再排。
6. **R3-B6 发布元数据/版本统一**：无 .rc/图标/版本资源（src/client/CMakeLists.txt 只列 main.cpp；窗口类未设 hIcon）；build/out/XYL.exe.manifest 仅 asInvoker、无 dpiAware；CMakeLists.txt:3 为 0.1.0，服务端 0.2.0（README:163）。S–M；需先定客户端发布版本号；可与图标/DPI 一起做。
7. **R3-B7 native/CEF 本地化残留**：CEF locale 仍固定 zh-CN（src/main/xy_main.cpp:565）；退出码解释仍中文（src/main/xyl_launch.cpp:355-373，经 ui/app.js:83-96 的 desc 原样带出）；WinINet 证书/TLS 错误中文（src/api/xy_os_http.cpp:151-206）；README:162 已承认“少量日志与原生提示仍为中文”。S–M；UI 主文案已 191 键完整，属收尾打磨。
8. **R3-B8 文档/验证小残留**：README:164 仍写“多副本可能误杀”，而 R2-B1 已修（src/main/xy_main.cpp:355-362 已改为进程树 + 同映像）；客户端没有入库的 e2e/autotest 脚本，只有 ui/check-i18n.js（未接入构建）；R2 的 XYL_UI_AUTOTEST 验证依赖临时执行。S；建议下次客户端提交顺手修 README:164，并把测试脚本/命令固化到仓库。

## C. 排除/暂不做（保持 R2 的判断，不占 now）

- **启动器自更新**：需要服务端发布清单/签名/托管，属 A 级契约新增；等 v2 定义更新契约后再立项。
- **下载/服务器整页产品功能**（模组市场、资源包、服务器列表、一键加入）：仍是占位，需产品范围与数据来源。
- **完整支持旧版 MC 与 26.x**：旧版 natives/classifier、26.x 新 asset index 与 Java 21，M–L；R3-N1 只做预检/标注。
- **每版本独立设置**：versionId 存而未用（src/main/xyl_command.cpp:886-894,1045），当前全局设置 + Java 主版本预检覆盖主要场景；先改 UI 名称或后置。
- **CEF 沙箱**：USE_SANDBOX OFF、no_sandbox=true（CMakeLists.txt:21-22、src/cef/xy_cef.cpp:249）是有意取舍；UI 只渲染本地可信资源，短期内收益低于 Win7/CEF109 的构建风险。
- **主题皮肤系统/自定义 CSS、代码签名、服务端错误多语言、自定义下载源/代理设置**：分别属额外产品能力/信任链前置/服务端契约/镜像策略，不在本轮。
- **版本列表搜索/虚拟滚动**：R1 已记，930 条仍可用；与 R3-N1 同页，可后续一起做。

## D. 饱和判断

**MORE**

理由：
- R2 已落地 12 项左右（构建/UI 同步/i18n/无障碍/切服/多副本/文档/CMake），本轮没有发现阻塞性回归；R3 不再重复这些已做项。
- 剩余项里，**版本预检、下载取消、诊断最小切片** 都是小/中工作量、无产品阻塞、能直接用文件/行号验收的切片；其余（登录态持久化、完整诊断、续传/并发、皮肤、自签证书引导、发布元数据、native/CEF 本地化、测试脚本）需要产品决策或工作量更大，已全部放入 backlog，不占 now。
- 建议顺序：R3-N1 → R3-N2 → R3-N3；若本轮只能做 1 条，优先 R3-N1（避免确定会失败的启动）。随后按 B1–B8 的决策/工作量分批。
