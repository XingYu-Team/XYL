# 客户端调研 R4 · 终审

- **日期**：2026-12-25
- **基线**：server-v2 96b0aad；客户端 R3 收口（当前工作树/构建产物）
- **方法**：只读复核 R3 报告、当前客户端源码/UI/字典/构建脚本/产物/README，对照 R3 三项 now 的落地点；未构建、未启动、未写源码或 git。运行态以 lead 提供的 XYL_UI_AUTOTEST 通过（新客户端 + v0.2.0 服务端）为基线，未自行复测。
- **结论**：**A 为空**。未发现满足“小/中工作量、明确价值、可立即实施”的全新 now 候选；R3 的 3 项 now 已落地，剩余项全部属于 backlog/大工程/产品决策/文档收尾。

## 0. R3 三项 now 复核（已落地）

| R3 项 | 复核证据 |
|---|---|
| 版本预检/禁用 | ui/app.js:808-1040：选中版本经 GET /api/v1/meta/version/{id}；26.3 等 26.x（^26.）与缺 arguments.game 判 blocked；版本项加 blocked 徽标/禁用开始；doLaunch 前再次检查并拒绝；失败回退 ok 并提示；结果按 id 缓存 |
| 下载取消 | src/main/xyl_command.cpp:1668-1682 新增 /xyl/launch/cancel；src/main/xyl_launch.cpp:579,618,693,749-832 等处置取消并让 EnsureGameFiles 返回“已取消下载”；ui/app.js:1039-1054 取消按钮；半截文件删除由下载层错误路径负责；active:false/g_launching 复位沿用现有 RAII |
| 诊断最小切片 | ui/index.html:319-336 更多页；ui/app.js:1056-1217 /xyl/diag/info、/xyl/open-log-dir、复制诊断；src/main/xyl_command.cpp:1684-1730 后端命令；ui/app.js:84-140 日志 2000 行上限；ui/app.js:630-639,1747 约 30s 状态刷新；i18n 两字典均 223 键（check-i18n 应通过） |

**未发现阻塞性回归**。仍存在一处文档不同步，见 R4-B9；不属于功能 now。

## A. 新发现 now 项

**A 为空。**

SATURATED: 无可新增项

理由：
- R3 已把本轮可做的三条小/中切片（版本预检、下载取消、诊断最小切片）落地；本轮逐项对照当前源码后未发现新的、独立于 backlog 的小/中候选。
- 剩余问题要么需要产品/安全决策（登录态持久化、皮肤），要么是 M–L 工程（CEF 崩溃处理、诊断 zip、续传/并发），要么是发布/文档收尾（版本/图标/DPI、native 本地化、README）。按 R4 要求全部归入 B，不混入 A。
- 为避免“凑数”，不把 README 同步、图标/DPI、自签证书测试连接等小收尾包装成 now 功能项；它们放 B，lead 可在任意一次客户端提交中顺手处理。

## B. Backlog / 大工程 / 需产品决策

1. **登录态持久化（R1 A4 / R2-A1）— 需产品决策**：ui/app.js:610 仍明确“不做 token 持久化”，session 在内存（ui/app.js:72）；src/cef/xyl_rpc.cpp 的 token 也在 RPC 层内存。需先定“记住我”策略（opt-in、只存 token 或含用户名、DPAPI/ACL、服务端重启失效、/api/v1/auth/me 校验）；定案后 S–M。
2. **A2 其余诊断闭环**：CEF 主框架加载失败页（src/cef/xyl_client.cpp:139-151 仅日志）、渲染进程终止处理（src/cef/xyl_client.h:15-18,47-55 无 RequestHandler）、顶层异常兜底（src/main/xy_main.cpp 无 try/catch/异常过滤）、诊断 zip 导出、窗口尺寸/位置持久化（src/main/xy_main.cpp:61-62,284）。M；涉及 CEF 生命周期与文件导出。日志区 2000 行上限已由 R3 落地，不再是 backlog。
3. **A5 断点续传/并发**：README:162 仍写串行、无续传/并发；src/api/xy_os_net.cpp:325-326 仍是 CREATE_ALWAYS、无 Range/206；src/main/xyl_launch.cpp:471 的 g_download_ctx 是全局单例，并发前要改成每下载上下文。M–L；涉及 WinINet 续传、校验与并发安全。取消已落地，不在此项重做。
4. **A8 皮肤展示/上传**：docs/API.md 已有 /api/v1/user/skin 与 textures；客户端无相关调用，头像仍是首字母（ui/app.js:667）；R1 A1 已同步 Yggdrasil token，前置具备。M；需产品定 2D/3D、上传入口位置与是否打开面板。
5. **B2 HTTPS 自签证书信任引导/测试连接**：README:104 已说明需系统信任；src/api/xy_os_http.cpp:151-206 有证书/TLS 错误提示。只缺“测试连接”按钮与证书安装 UI 指引；S，但优先级低于 backlog 1–4，建议有 HTTPS 使用反馈再排。
6. **发布元数据/版本统一**：无 .rc/图标/版本资源（src/client/CMakeLists.txt 只列 main.cpp；窗口类未设 hIcon）；build/out/XYL.exe.manifest 仅 asInvoker、无 dpiAware；CMakeLists.txt:3 与 src/main/xyl_command.cpp:1395 的 clientVersion 仍是 0.1.0，服务端 0.2.0（README:165）。S–M；需先定客户端发布版本号。
7. **native/CEF 本地化残留**：CEF locale 仍固定 zh-CN（src/main/xy_main.cpp:565）；退出码解释中文（src/main/xyl_launch.cpp:355-373，经 ui/app.js:83-96 desc 原样带出）；WinINet 证书/TLS 错误中文（src/api/xy_os_http.cpp:151-206）。UI 主文案 223 键已齐，属收尾打磨；S–M。
8. **客户端测试/验证入库**：ui/check-i18n.js 存在但未接入构建；工作树无 e2e/autotest 脚本（.scratch 只有 dotnet-home），XYL_UI_AUTOTEST 依赖临时执行；R2/R3 的验收没有可复跑入口。S；建议下次客户端提交把脚本/命令固化。
9. **README §7 与 R3 实现不同步（R4 新发现，文档收尾）**：当前 README:162 仍写“无取消”，:163 写“尚无预检/禁用标记”，:164 写“更多页占位/日志区无上限”，:166 仍写多副本误杀；而 R3 已分别落地取消、预检、更多页诊断/2000 行上限、R2-B1 已修多副本（src/main/xy_main.cpp:355-...）。S；建议下次提交同步 README（R3/N2 已在 R3 报告 B8 提醒，本次确认仍未更新）。

## C. 排除/暂不做（保持前几轮判断）

- 启动器自更新：需服务端发布清单/签名/托管，属 A 级契约新增，等更新契约。
- 下载/服务器整页产品功能：仍需产品范围与数据来源。
- 完整支持旧版/26.x：旧版 natives/classifier、26.x 新 asset index 与 Java 21，M–L；R3 只做预检/标注。
- 每版本独立设置：versionId 存而未用（src/main/xyl_command.cpp:886-894,1045），当前全局设置 + Java 主版本预检覆盖主要场景。
- CEF 沙箱：USE_SANDBOX OFF、no_sandbox=true（CMakeLists.txt:21-22、src/cef/xy_cef.cpp:249）是有意取舍；当前 UI 只渲染本地可信资源。
- 主题皮肤系统、代码签名、服务端错误多语言、自定义下载源/代理设置：超出本轮/需产品决策。
- 版本列表搜索/虚拟滚动：R1 已记，930 条仍可用。

## D. 饱和判断

**SATURATED: 无可新增项**

本轮没有新的 now 候选；R3 三项均已落地且静态复核未发现阻塞性回归。剩余内容按性质归入 B（产品决策、大工程、发布/文档收尾）。若 lead 继续推进客户端，按 B 的 1→4 排序即可；B9 的 README 同步与 B6/B8 可随下一次提交顺手处理。