# 客户端调研 R6 · 终审

- **日期**：2026-12-25
- **基线**：server-v2 211540a；R5 开发者视角 now 落地后
- **方法**：只读核对客户端 CLI 实现/文档、Third-Party-Launchers、Integrator-Guide/OpenAPI 与 R5 报告；未构建、未启动服务、未改源码/写 git。CLI 输出与退出码采用 lead 的 Node 实测（status 0/0/0/2）作为运行态基线；未实机 HMCL/PCL2，未连接 OAuth2。
- **结论**：**A 为空**；SATURATED: 无可新增项。R5 两项 now 已落地，未发现新的、独立于 backlog 的小/中 now 候选。

## 0. R5 now 落地复核

| R5 项 | 复核结果 |
|---|---|
| 只读 CLI（--version/--help/--diagnose） | 已落地。src/main/xy_main.cpp:486-784 实现；TryRun 在日志初始化/CEF 分流/单实例/窗口之前调用（778-789）；--version 输出 XYL 0.1.0（743）；--diagnose 输出单行 JSON（680-699）；未知选项 exit 2（756-764）；CEF 子进程 --type= 放行（731-737）；文档见 docs/wiki/Client.md:77-90；lead 的 Node 实测 0/0/0/2 |
| Third-Party-Launchers 指南 | 已落地。docs/wiki/Third-Party-Launchers.md（18.6 KB）：HMCL/PCL2 典型入口、authlib-injector、根地址/ALI、无根 /authserver、皮肤/材质上传未实现、实例布局边界；第 3 行明确“未在真实 HMCL/PCL2 上实测”，未伪装成已验证 |
| Integrator-Guide + OpenAPI | 已落地（服务端侧）。docs/wiki/Integrator-Guide.md、docs/openapi/xyl-v2.yaml、README.md、validate.py；Integrator-Guide:47-69 明确 OAuth2/OIDC 当前不支持，Yggdrasil/authlib-injector 才是接入方式 |
| /user 服务端扩展 | 已落地（服务端侧）；客户端未新增皮肤/用户页入口，仍归 A8/皮肤 backlog，未引入客户端回归 |
| 客户端回归 | 静态复核未发现 CLI 对 GUI 路径的影响：无参数/非选项参数/CEF 子进程继续走原流程；CLI 不写运行数据、不加载 CEF、不联网（仅读 libcef.dll 文件版本） |

## A. 新发现 now 项

**A 为空。**

SATURATED: 无可新增项

理由：
- R5 的只读 CLI 与第三方启动器指南均已落地；当前没有剩余的小/中、明确价值、可立即实施且不依赖外部产品决策的客户端集成切片。
- 现有 CLI 的输出字段与 R5 报告初稿有两处轻微差异，但实现、wiki/Client.md 与自动回归口径已自洽：--version 只输出客户端版本（CEF 版本在 --diagnose 中）；--diagnose 用 dataDir/exeDir 替代初稿中的 serverBase。若自动化确需 serverBase，可补一个字段（S），但当前无明确使用方，属于可选观察项而非 now（见 B）。
- 第三方启动器指南的“未实机 HMCL/PCL2”是验证缺口而非新的客户端功能切片；需要真实启动器环境，归 backlog/验证项。
- OAuth2/OIDC、xyl:// deep link、登录态持久化、续传/并发、皮肤、诊断扩展、版本统一等均与 R5 结论一致，保持 backlog/产品决策；R6 未发现改变判断的新证据。

## B. Backlog / 产品决策（沿用 R5，不占 now）

1. **OAuth2/OIDC**：需服务端授权服务器、客户端注册、回调（RFC 8252 优先 loopback，其次自定义 scheme）、PKCE（RFC 7636）/state/nonce、token 存储；当前无 provider，服务端未提供 OAuth2 端点；Integrator-Guide 已明确不支持。归产品/服务端契约。
2. **xyl:// deep link**：无 OS 注册、无命令行（wWinMain 忽略 lpCmdLine）、无单实例 URL 转发；加服/启动/导入需产品与安全设计；OAuth 回调优先 loopback，不依赖自定义 scheme。归 backlog。
3. **CLI 后续**：--launch/静默启动/--server/--data-dir 需登录态/凭据安全/单实例/生命周期；等 DPAPI/登录持久化策略后做。归 backlog。
4. **可配置 auth 提供商 / 第三方 Yggdrasil / Microsoft 官方账号**：单 serverBase 同时驱动 Yggdrasil/元数据/注入；第三方 Yggdrasil-only 服务没有 /api/v1/meta；需拆分 authBase/metaBase 或 provider 契约。归产品。
5. **第三方实例互操作**：客户端 .minecraft/instances/<id>（xyl_command.cpp:1503）与 HMCL/PCL2 默认 versions/<id> 不同；共享 libraries/assets/版本 JSON 缓存，不共享存档/options；无导入。归 backlog。
6. **皮肤/资源 API 客户端开放**：服务端已有 /api/v1/user/skin 与 /skins；客户端无 UI/A8；不建议新增客户端本地 HTTP API。归 backlog。
7. **诊断扩展/客户端插件**：R3 已提供复制诊断/打开目录；zip、CEF 加载失败页、渲染进程终止、顶层异常仍是 A2 剩余；客户端无公开插件/扩展机制（/xyl/* 仅页面内部 RPC），属架构/安全决策。归 backlog。
8. **版本元数据/更新契约/签名**：无 Launcher 更新清单/签名；客户端 0.1.0 仍硬编码三处（xy_main.cpp、xyl_command.cpp、xyl_launch.cpp），服务端 0.2.0；归发布/产品决策。
9. **验证项**：
   - Third-Party-Launchers 需真实 HMCL/PCL2 实测（当前文档第 3 行已标注未实机）；
   - CLI 的交互式控制台逐项验证（wiki/Client.md:90 已标注未验证）；
   - 当前 CLI 字段与 R5 报告初稿的两处差异（--version 不输出 CEF；--diagnose 以 dataDir/exeDir 替代 serverBase）建议在 R5 报告/进展记录中注明“实现口径”，不要当成未落地；若第三方自动化需要 serverBase，再单独补字段（S）。

## C. 明确排除项（沿用 R5）

- 用 OAuth2 替代 Yggdrasil/离线登录；只做自定义 scheme 的 OAuth 回调；URL 携带 token/密码；无确认 add-server；命令行传密码；客户端插件 SDK/任意本地 HTTP API；为 HMCL/PCL2 增加根 /authserver 别名。
- 下载/服务器整页产品功能、完整旧版/26.x 支持、自更新、CEF 沙箱、服务端错误本地化、主题皮肤系统等维持既有排除判断。

## D. 饱和判断

**SATURATED: 无可新增项**

R5 开发者视角的两项 now 已落地且未发现阻塞性回归；剩余均为 backlog/产品决策或验证项。客户端功能面与开发者集成面均已收敛到可交付状态；如后续出现新的接入需求（如真实 OAuth2 provider、HMCL/PCL2 实测失败或新协议契约），再重新评估。
