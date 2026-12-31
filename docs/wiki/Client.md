# Client（启动器）

C++17 + CEF 109。UI 是普通 HTML/CSS/JS，通过自定义协议 `xyl-app://` 加载——所以改界面不需要重编 C++。
产物布局自 S7 起为 **v2 新布局**（`XYLData/` 集中 DLL/CEF/WebUI/Tools，根目录只留 `XYL.exe`）；设计权威见 `docs/CLIENT-LAYOUT.md`（§1 布局 / §2.2 加载链 / §5 路径 / §8 迁移）。

## 模块拆分（v2 命名）

| 模块 | 位置 | 职责 |
|---|---|---|
| `XYL.exe` | 根目录（唯一构建产物） | 薄壳：`wWinMain` 计算 exe 目录 →（`XYLData\bin` 缺失时先从内嵌 RCDATA 101 解包）→ `SetDllDirectoryW(<exe>\XYLData\bin)` → `LoadLibraryExW(<exe>\XYLData\bin\XingYu.Main.dll, NULL, LOAD_WITH_ALTERED_SEARCH_PATH)` → `GetProcAddress("xylmain_run")` → 调用。**不静态链接任何 XYL DLL、不含 CEF**（另以 `/MT` 静态链接 zlib 1.3.1 仅用于解包）；CEF 子进程以 `XYL.exe --type=...` 重入同一链 |
| `XingYu.Main.dll`（原 `XY.Main.dll`） | `XYLData/bin/` | 窗口、`/xyl/*` 命令、启动流水线、版本 JSON 解析、只读 CLI |
| `XingYu.CEF.API.dll`（原 `XY.CEF.API.dll`） | `XYLData/bin/` | **唯一**链接 `libcef_dll_wrapper` 的模块（app/client/scheme/rpc/窗口控制） |
| `XingYu.Core.dll`（原 `XY.Core.dll`） | `XYLData/bin/` | `XY::String`、JSON 解析 |
| `XingYu.Logger.dll`（原 `XY.Logger.dll`） | `XYLData/bin/` | 分级日志、8MB 轮转 |
| `API.OS.dll` | `XYLData/bin/`（名字不变） | 路径、配置、WinINet（RPC + 下载，系统代理）、SHA1、文件 |

两条必须遵守的跨模块约定：

1. **`/MT` 静态 CRT，绝不跨 DLL 边界传 `std::string` 或 STL 容器**。跨模块一律用头文件级的
   `XY::String`，或用"调用方提供缓冲区 / 模块自己分配自己释放"。
2. **只有 `XingYu.CEF.API` 碰 CEF**。`CefExecuteProcess` / `CefRunMessageLoop` 都封装成
   `xycef_*` 由它导出；`XYL.exe` 连 `XingYu.*` DLL 都不静态依赖（动态加载）。**保留两条分层约束**：`XingYu.Core` 不得依赖 `XingYu.CEF.API`（核心库不得知道 CEF）；任何模块不得依赖 exe。**模块间允许反向/双向依赖（依赖图允许环），但函数调用图必须无环**——禁止 `AAA → BBB → AAA` 循环调用；双向 include/类型引用本身不等于调用环。

## 目录布局（v2 新布局）

```text
<安装目录>/
  XYL.exe                      根目录唯一构建产物（薄壳 + 内嵌 bin 的 rc.zip/RCDATA 101；缺 bin 时首次解包）
  XYLData/
    Config/                    client.json、logs/xyl.log、cef.log（路径不变）
    bin/                       XingYu.Main.dll、XingYu.CEF.API.dll、API.OS.dll、XingYu.Logger.dll、XingYu.Core.dll、
                               *.dll.manifest、CEF 运行时（libcef.dll/*.pak/icudtl.dat/locales/swiftshader/…）
    WebUI/                     前端（由 ui/ 每次构建同步；scheme 根；URL host 仍 ui：xyl-app://ui/index.html）
    Plugins/                   插件目录：<id>\plugin.ini + DLL（首版插件运行时；XYL 不内置示例插件）
    Tools/                     authlib-injector.jar（内置认证注入 jar）
    Chromium/                  CEF user-data-dir（原 ChromiumData，首次启动 best-effort 重命名）
  .minecraft/                  游戏根（保持在 exe 同级不动）
```

- 构建：`build.cmd`（CMake/Ninja/VS2019）；`ui/` 由 `xyl_ui_sync` 同步到 `XYLData/WebUI`；旧根目录产物由构建期清理 target 按白名单删除（防旧 `libcef.dll` 抢先加载）。旧布局（≤v0.1.0：`XY.*.dll`/CEF 运行时/`ui/` 在 exe 同级）**建议 `build.cmd clean`** 迁移；详见 `docs/CLIENT-LAYOUT.md` §8。
- 配置/日志路径、`.minecraft` 位置、`--diagnose` 字段名与语义均不变；`cefVersion` 改从 `XYLData\bin\libcef.dll` 读取。

## 页面 ↔ native 的通道

页面用 `window.xylRpc({...})` 发请求，`xyl_rpc.cpp` 按前缀分流：

**本地命令（进程内，不走网络）**

| 命令 | 说明 |
|---|---|
| `/xyl/window/drag` `/minimize` `/maximize` `/close` `/state` | 窗口操作；`state` 返回 `{maximized}` |
| `/xyl/config/get` `/xyl/config/set` | 服务端地址（落 `XYLData/Config/server.txt`） |
| `/xyl/settings/get` `/xyl/settings/set` | 版本设置（`client.json`：内存/JVM 参数/分辨率/Java 路径） |
| `/xyl/java/candidates` | Java 候选链探测结果（只读缓存，不现场探测） |
| `/xyl/launch` | 启动游戏；可选 `joinServer`/`joinPort` 用于一键进服（追加 `--server`/`--port`） |
| `/xyl/launch/cancel` | 取消 launch 流程的下载/准备（不杀已启动的游戏进程） |
| `/xyl/install` `/xyl/install/cancel` | 安装版本核心文件（`client.jar` + 版本 json）/取消安装；完成回调 `window.__xylInstallDone` |
| `/xyl/versions/local` | 本地已安装版本（核心文件语义，见「第一版」） |
| `/xyl/servers/get` `/xyl/servers/set` `/xyl/servers/ping` | 服务器列表读写（`XYLData/Config/servers.json`）/异步 SLP 探活（2s）；结果回调 `window.__xylServerStatus` |
| `/xyl/diag/info` | 诊断快照（客户端/CEF 版本、日志路径、`configDir`、`gameDir`） |
| `/xyl/open-log-dir` `/xyl/open-config-dir` `/xyl/open-game-dir` | 打开固定目录（日志/配置/游戏根；不接受路径参数） |

**其余 `/api/*`（含 `/api/v1/*` 与 `/api/yggdrasil/*`）一律透传给服务端**，自动拼 `ServerBase()`；Bearer 令牌由 native 侧缓存（Yggdrasil 登录/刷新成功后同步，logout/invalidate 清除）。RPC 与下载统一走 **WinINet**（回环直连、非回环走系统代理）。

> **RPC 已异步化**：HTTP 请求在后台线程执行，结果通过 `CefPostTask(TID_UI)` 回到 UI 线程。
> 早期版本是同步阻塞，服务端没起时窗口会假死最多 15 秒。

> 上表为客户端**内部本地 RPC**（进程内命令，非公开 HTTP API）；参数与错误码以源码为准。客户端第一版新增/扩展：`/xyl/install`、`/xyl/servers/*`、`/xyl/versions/local`、`/xyl/open-config-dir`、`/xyl/open-game-dir`、`/xyl/diag/info` 的 `configDir`/`gameDir`、`/xyl/launch` 的 `joinServer`/`joinPort`。

## UI 五区现状

| 区 | 状态 |
|---|---|
| **游戏** | 可用。登录走 `/api/yggdrasil/authserver/authenticate`（v2 前缀；未知用户名自动注册）、版本列表（含预检 blocked 标记与禁用开始）、`开始游戏`、下载进度卡（进度 + 失败重试 3 次 + **取消下载**）、日志区（约 2000 行上限）；非回环明文 HTTP 有安全提示 |
| 游戏 → **版本设置** | 可用。内存滑条（512–16384）、Java 路径（自动探测下拉/恢复自动）、JVM 参数、分辨率 |
| 下载 | 可用：版本列表、按版本 id 搜索、仅正式版、已安装标记、预检、版本安装、安装进度与取消（`/xyl/install`、`/xyl/install/cancel`、`/xyl/versions/local`、`__xylInstallDone`）；**无需登录**；只做版本安装（核心文件 `client.jar`+版本 json），不做依赖中心/资源包/模组市场 |
| 服务器 | 可用：本地 `servers.json` 列表（≤50、name/host/port/favorite、`host:port` 去重）、1.7+ 直连 SLP 检测（2s、无 SRV/legacy/Query）、全部检测、一键进服（需登录+已选可用版本；追加 `--server`/`--port`，不写 `servers.dat`） |
| 设置 | 可用：服务端地址（只填根地址、不要带 `/api/yggdrasil/`）、主题、字体缩放、界面语言；新增「数据与目录」（配置/游戏/日志目录与打开按钮）、「游戏启动」摘要（Java/内存/分辨率）、「网络与下载（当前行为）」只读说明（本期无下载源/代理开关） |
| 更多 | 可用：诊断信息（客户端/CEF 版本、服务端 health 版本、日志路径）、打开日志/配置/游戏目录、复制诊断信息、刷新；新增「关于」与目录快捷打开；不含更新检查/反馈入口/诊断 zip 导出/CEF 崩溃处理/窗口尺寸持久化 |

## 第一版：下载 / 服务器（2026-12-29）

> 内部 RPC 的请求/响应均为本地 JSON 信封 `{ok:true,data}` / `{ok:false,error}`；页面事件以 `window.__xyl*` 回调。下列为源码口径（`src/main/xyl_command.cpp`、`src/main/xyl_servers.cpp`、`ui/app.js`）。

- **下载页**（无需登录）：
  - 版本列表走透传 `GET /api/v1/meta/versions`；按版本 id 搜索、仅正式版（默认勾选）；匹配超过 200 条只显示前 200 并提示。
  - **已安装**：`/xyl/versions/local` 扫描 `<exe>/.minecraft/versions/<id>/`，`<id>.json` 与 `client.jar` 同时存在才计入（**核心文件语义**，不保证 assets 完整）；目录名按安全版本 id 过滤、升序。
  - **安装**：`POST /xyl/install {version}` 先回 `{accepted:true,version}` 再后台下载核心文件；与 `/xyl/launch` 共用互斥闸门（进行中再请求 → `BUSY`）；安装前同样做版本预检，blocked 版本不安装；只准备版本核心文件（不探测/不启动 Java、不拉起游戏）；完成/失败/取消经 `window.__xylInstallDone({version, ok, cancelled, message})` 通知页面。
  - **取消**：`POST /xyl/install/cancel` → `{active}`；只影响安装任务，不会误取消 launch。
  - **不提供**依赖中心 / 资源包 / 模组市场。
- **服务器页**：
  - 数据在 `XYLData/Config/servers.json`（UTF-8 无 BOM、原子写）；条目 `{name, host, port, favorite}`；经 `/xyl/servers/set` 保存时最多 50 条；手工编辑 `servers.json` 读取时不强制此上限，再次通过接口保存会按该规则校验；name/host 去首尾空白、非空、不含控制字符，host ≤253；`port` 1–65535（缺省 25565）；`host:port` 去重（host 不区分大小写）；文件损坏/结构非法 → `LOAD_FAILED`，且保存前拒绝覆盖现有文件。
  - **检测**：`POST /xyl/servers/ping {host, port?}` 先回 `{accepted:true,host,port}`，后台直连 `host:port` 做 Minecraft Java 1.7+ SLP（handshake next state=1 + status，建连与收发合计 2s；DNS 解析受系统解析器约束，不计入该 deadline；**不做 SRV / legacy / Query / RCON**；响应 >1MB 视为协议错误），结果经 `window.__xylServerStatus({host,port,online,latencyMs,playersOnline,playersMax,version,motd,error})` 回传；页面按 host:port 匹配并设 8s 兜底超时；「全部检测」串行发起（间隔 150ms）。
  - **一键进服**：需已登录且已选可用版本（预检 blocked 则拒绝）；`POST /xyl/launch {version, username, uuid, accessToken, joinServer?, joinPort?}`，native 在 game 参数末尾追加 `--server <joinServer> --port <joinPort>`（joinServer 为空不追加；joinPort 缺省 25565；非法 host/端口 → `BAD_REQUEST`）；**不写游戏 `servers.dat`**。
- **设置 / 更多**：设置页新增「数据与目录」（`/xyl/diag/info` + `/xyl/open-config-dir`、`/xyl/open-game-dir`、`/xyl/open-log-dir`）、「游戏启动」摘要（`/xyl/settings/get` 的 Java/内存/分辨率）、「网络与下载（当前行为）」只读说明；更多页新增「关于」与配置/游戏目录快捷打开。**无更新检查、无反馈入口、无诊断 zip**。
- **验证边界（2026-12-29）**：`build.cmd` 构建通过（exit 0）；下载/服务器/设置/更多四页 UI 假 DOM 自测复跑 **53/53** 通过（此前回报 49/49 为旧脚本口径）；**真实 GUI/点击/一键进服连接真实服务器未实测**（留给用户）。

## 内嵌运行时包（2026-12-30）

> 设计权威：[docs/CLIENT-LAYOUT.md](../CLIENT-LAYOUT.md) §1 / §2.2 / §6；验证边界见 §7/§9。

- **构建**：`XYL.exe`=111,328,256 B，内嵌 `build/xyl_rc/rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目；RCDATA 101、deflate ZIP32，2026-12-31 12:58 最终重建，非 clean `build.cmd` EXIT=0）；`XYL.exe` 以 `/MT` 静态链接 zlib 1.3.1（见 `third_party/zlib/LICENSE`）仅用于解包，不新增运行 DLL。构建仍照常产出 `XYLData/bin`（含插件运行时 `pkhost.exe`/`XingYu.Plugin.System.dll`）。
- **运行**：`wWinMain` 在 `SetDllDirectoryW` / `LoadLibraryExW` 之前检查 `<exe>\XYLData\bin`；目录不存在时从 RCDATA 101 解包（临时目录 + 原子改名，失败不留半成品）；已存在则跳过（不校验/不覆盖/不删除）。**只读 CLI 的“不写运行数据”只在 bin 已存在时成立**：bin 缺失时即使 `--version`/`--diagnose` 也会先解包 bin。
- **边界**：内嵌包**只有 bin**；`WebUI`/`Tools`/`Config`/`.minecraft` 不在包内，**当前还不是完整单文件分发**；**缺 bin 自动解包未实测；真实 XYL 启停/插件加载已实测（无服务端/游戏）；完整 GUI 点击/CEF/UI 未测**。

## 插件运行时（首版，2026-12-31）

> 完整说明（架构/ABI/plugin.ini/安全边界/未实现项）：[docs/PLUGIN-SYSTEM.md](../PLUGIN-SYSTEM.md)；SDK 说明：[sdk/plugin/README.md](../../sdk/plugin/README.md)。

- **形态**：PluginKit v1 内核移植，out-of-process——每个插件一个 `XYLData/bin/pkhost.exe` 子进程；宿主嵌入 `XYLData/bin/XingYu.Plugin.System.dll`（`PkEmbed*` C ABI）；插件 DLL 必须导出 `pkPlugin*`。插件放 `XYLData/Plugins/<id>/plugin.ini + dll`；运行时本身无 CEF，**首版不提供 CEF 集成**（不移植 pkcef/cef_subprocess/cef_browser，插件自带 CEF 不在支持范围）。
- **直接 C ABI**：插件可直接链接 `API.OS`（`xyos_*`）与 `XingYu.Core`（`xyjson_*`），公共头 `sdk/plugin/include/xyl_os_c_api.h`、`xyl_json_c_api.h`、`xyl_c_api.h`，ABI 版本 1（`xyos_abi_version`/`xyjson_abi_version`）；SDK staging 在 `build/plugin-sdk`；`XYL_ROOT_DIR` 由 Main 设置并由 pkhost/插件继承。`XingYu.CEF.API`/`XingYu.Main`/`XingYu.Plugin.System` 不在插件 C ABI；`XingYu.Logger` 走 host log 服务。
- **XYL 托管与当前 UI**：启动/停止/日志/状态——CEF 初始化后、消息循环前启动；消息循环结束、`TerminateProcess` 前 `PkEmbedStop(5000)`+`PkEmbedDestroy`；`enable_ctl=0`、会话名每进程唯一；插件日志汇入 XYL 日志；KV 状态写 `XYLData/Config/plugins/<id>.ini`（`XYL_PLUGIN_STATE_DIR`，未设置回退 `<exeDir>/state`）。当前 UI 已有“插件”管理页：列表/状态/pid/version/restarts/uptime；加载/卸载/重启经 `/xyl/plugin/job` + `/xyl/plugin/job/result` 轮询（列表走 `/xyl/plugin/list`）；`call` 后端 job 可用但页面未使用。
- **未实现**：插件自带页面/通用插件页面 UI（不能注册页面/路由/注入主 UI）；启动游戏/账号/服务端等业务能力宿主桥；首版不提供 CEF 集成（不移植 pkcef/cef_subprocess/cef_browser，插件自带 CEF 不在支持范围）。
- **安全**：沙箱默认关闭；A 层受限令牌+Job，B 层 inline hook **不是安全边界**；命名管道 ACL 已收紧为当前用户 + SYSTEM（fail-closed，无 Everyone/Users）。只运行可信插件。
- **验证**：构建/依赖检查通过；真实 XYL 已加载直接 C ABI 的 hello（日志 `exe_dir=build/out`）、优雅关闭、pkhost 残留 0、KV 状态目录已实测（未启动服务端/游戏）；嵌入路径 smoke 22/22 PASS（独立 harness、无 CEF）；UI 假 DOM 73/73 PASS、i18n zh=366/en=366、`node --check ui/app.js` 通过。**真实 CEF 中插件页点击/滚动、缺 bin 首次解包、CEF 集成、沙箱、崩溃重启、插件自带页面、/MD 插件未实测**。

## 启动流水线（做了哪些"不那么显然"的事）

1. **单实例互斥**：`Local\XYL-SingleInstance-<hash>`，第二次启动会激活已有窗口后退出。
   互斥体**刻意建在 `xycef_execute_process` 之后**——否则会挡住 CEF 的 render/gpu 子进程导致白屏。
2. **Java 候选链**（按优先级）：`JAVA_HOME` → `<exe>/runtime/<版本>`（按版本号从新到旧）→
   `jre/` `jdk/` → `ProgramFiles` 下 Adoptium/BellSoft/Corretto/Zulu → `PATH`。
   `javaw.exe` 优先（无控制台窗口），每个位置都跟 `java.exe` 兜底。
3. **Java 版本预检**：按版本 JSON 的 `java_major` 对待选的前 3 个候选跑 `-version`（隐藏窗口、3s 超时）。
   低于要求就跳过并记 INFO；探测失败**仍然放行**——宁可让它试，也不要把游戏挡死。
4. **assets 完整性**：复用判定不只看"文件存在"，还比对 `size`；不符即删除重下。
   sha1 只在"体积未知"时算（`kVerifyAssetSha1OnSizeMatch` 可切严格模式）。
   下载失败**立即删半截文件**——`xyos_download_file` 是 `CREATE_ALWAYS` 直写目标，不能指望它内部清理。
5. **JVM 参数注入**：`java.exe -XmxNNN M -XmsNNN M [自定义] [jvm_template 原有] -cp ... 主类`。
   只在最前面加覆盖项，不改写版本 JSON 里的参数；authlib-injector 用 `<exe>\XYLData\Tools\authlib-injector.jar` 作为 `-javaagent`（v2 新布局的内置位置）。
6. **退出码监控**：进程句柄交给独立的 `ProcessWatcher` 线程（与读 stdout 的 `PipeReaderThread` 句柄严格二分），
   退出码带中文解释（`0xC0000005 访问冲突` 等），同时写日志并推 `window.__xylGameExit`。
7. **启动互斥**：`/xyl/launch` 是"先回响应再干活"，UI 侧按钮会立刻复位，所以 native 侧加了
   `g_launching` 原子闸门 + RAII 守卫（6 条退出路径全部收口）。
8. **版本预检**：选中版本时 dry-run 解析版本 JSON（`GET /api/v1/meta/version/{id}`）；缺 `arguments.game`（1.13 之前）或 26.x 判为不可用 → 版本项加 blocked 标记、禁用「开始游戏」、`doLaunch` 前再次检查并拒绝；结果按 id 缓存，失败回退并提示。1.20.1 等正常版本不受影响。
9. **下载取消**：`/xyl/launch/cancel`；native 在阶段边界与下载循环检查取消标志（`RunLaunchWorker`/`EnsureGameFiles`），半截文件由下载层错误路径清理；取消后 UI 立即收起进度并允许再次启动，不杀已启动的游戏进程。
10. **诊断与日志上限**：`GET /xyl/diag/info`（客户端/CEF 版本、日志路径、health，2026-12-29 起含 `configDir`/`gameDir`）、`/xyl/open-log-dir`、`/xyl/open-config-dir`、`/xyl/open-game-dir`、复制诊断信息；日志区最多保留约 2000 行（超出移除最旧、保留 1800 行）；状态点约 30s 静默刷新（单 timer、防叠跑、页面卸载清理）。

## 只读 CLI（自动化/排障）

`XYL.exe` 在（动态加载 `XingYu.Main.dll` 之后的）日志初始化、CEF 子进程分流、单实例互斥与窗口创建**之前**解析只读命令并退出：**不加载 CEF、不建窗口、不联网、不写运行数据**（只读取 exe 路径与 `XYLData/bin/libcef.dll` 文件版本；前提是 `XYLData\bin` 已存在——缺失时会先解包内嵌 bin，见「内嵌运行时包」）；无参数/非选项参数（如拖入的文件路径）保持原 GUI 行为；CEF 子进程的 `--type=...` 参数直接放行。

| 命令 | stdout | 退出码 |
|---|---|---|
| `XYL.exe --version` | `XYL 0.1.0`（`XYL <version>`） | 0 |
| `XYL.exe --help` | 用法/命令/诊断字段/退出码说明 | 0 |
| `XYL.exe --diagnose` | **单行 JSON**（字段见下） | 0 |
| `XYL.exe --version extra` 或任意未知选项 | stderr：`XYL: 未知参数: <arg>` + 简短用法 | **2** |

`--diagnose` JSON 字段：`clientVersion`（`0.1.0`）、`cefVersion`（从 `XYLData\bin\libcef.dll` 读取的文件版本；读不到为 `unknown`）、`logPath`（`<exeDir>\XYLData\Config\logs\xyl.log`）、`cefLogPath`（`<exeDir>\XYLData\Config\cef.log`）、`dataDir`（`<exeDir>\XYLData`）、`exeDir`；`clientVersion/cefVersion/logPath/cefLogPath` 与运行期 `/xyl/diag/info` 对齐。

- 例：`XYL.exe --diagnose` → `{"clientVersion":"0.1.0","cefVersion":"109.1.18.0","logPath":"D:\\Backup\\XYL\\build\\out\\XYLData\\Config\\logs\\xyl.log","cefLogPath":"D:\\Backup\\XYL\\build\\out\\XYLData\\Config\\cef.log","dataDir":"D:\\Backup\\XYL\\build\\out\\XYLData","exeDir":"D:\\Backup\\XYL\\build\\out"}`（实测值，字段顺序固定；路径随 exe 位置变化）。
- 自动化：`$d = & .\XYL.exe --diagnose | ConvertFrom-Json`（PowerShell）。
- 验证（2026-12-25，`build/out/XYL.exe` 手跑）：`--version`/`--help`/`--diagnose`/`--version extra` 输出符合上述；未知参数 stderr 报错。**未在真实交互式控制台窗口逐项验证**；GUI 子系统 exe 的退出码在 PowerShell 中未逐位取到（0/2 以实现与 R5 测试为准）。

## 已知边界

- **第一版范围**：五区均已实现；下载页只做版本安装（不做依赖中心/资源包/模组市场）；服务器页列表 ≤50、仅 1.7+ 直连 SLP（无 SRV/legacy/Query/RCON），一键进服不写 `servers.dat`；不含更新检查、反馈入口、诊断 zip 导出、CEF 主框架加载失败重试页/渲染进程崩溃处理、顶层异常兜底、窗口尺寸/位置持久化（backlog）。
- 启动流水线/安装的下载与校验已有进度卡、失败重试 3 次与**取消**（`/xyl/launch/cancel`、`/xyl/install/cancel`，见「启动流水线」§9 与「第一版」），但仍无**断点续传 / 并发**（下载层 `CREATE_ALWAYS` 直写、无 Range/206；全局 `g_download_ctx` 单例，并发前需改为每下载上下文）；安装与启动共用互斥闸门，同一时刻只跑一个。
- 游戏根目录实际为 `<exe目录>/.minecraft`；`.minecraft` 在 v2 新布局中保持 exe 同级不动。
- **布局迁移**：旧布局（≤v0.1.0）→ v2 新布局不做全量自动迁移——`ChromiumData→Chromium` 为 best-effort 自动重命名，其余靠 `build.cmd clean`；构建期白名单清理旧根目录产物；`.minecraft`/`XYLData/Config` 不动（`docs/CLIENT-LAYOUT.md` §8）。
- 游戏页版本列表一次渲染全部条目（数量以运行时 Mojang 清单为准，约 900+ 条 DOM），无搜索与虚拟滚动；下载页支持搜索/仅正式版并最多显示前 200 条匹配项。**预检已支持**（缺 `arguments.game` 的 1.13 之前与 26.x 判 blocked、禁用开始并缓存），旧版与 26.x 仍**未真正支持**（只做预检/标注，未做 natives/新 asset index/Java 21 适配）。
- 最大化按钮图标随状态在 `□`/`❐` 间切换，系统快捷键触发的情况靠 1.2s 轮询兜底（窗口不可见时仍在轮询）。
- 日志区已加**约 2000 行上限**（超出移除最旧、保留 1800 行），长会话不再无限撑大 DOM。
- **i18n**：zh-CN / en 两字典（325 键，2026-12-29 统计），设置页显式切换并记忆（`localStorage`）；英文模式下仍有少量日志/退出码/WinINet 证书错误等原生中文文案（CEF locale 固定 zh-CN；native/CEF 本地化为 backlog）。
- **外观与无障碍**：主题 暗色/浅色/跟随系统、字体缩放 90/100/115/130%（`localStorage` 记忆）；skip link、`:focus-visible`、按钮/导航/进度条 `aria-label`/`role`/`aria-live`、日志区 `role=log`。主题皮肤系统/自定义 CSS 不做。
- **多副本**：单实例互斥按 exe 目录 + 用户名区分；退出清理**已修（R2-B1）**——不再按映像名杀全部 `XYL.exe`，只终止从自身 PID 扩展出的后代中与当前 exe 同映像的进程（保留清理本副本 CEF 子进程，不误杀其它目录副本与 java 游戏进程）。
- **HTTPS / A2**：RPC 与下载统一走 WinINet（回环直连、非回环走系统代理）；证书由 WinINet 校验，自签证书需先导入系统信任，证书不受信任/握手失败显示可读错误，**不提供关闭校验的开关**；非回环明文 `http://` 在保存/连接时有安全警告。
- **版本号**：客户端 `0.1.0`（CMake 项目版本）与服务端 `0.2.0` 尚未统一；客户端版本硬编码在三处：`src/main/xy_main.cpp`（CLI `kClientVersion`）、`src/main/xyl_command.cpp`（`ClientVersionString`）、`src/main/xyl_launch.cpp`（`launcher_version`）；**统一版本来源（单一常量/构建注入）为 backlog**（`--version`/`--diagnose` 使用前者，`/xyl/diag/info` 使用 `ClientVersionString`）。
- 服务端必须是 v2（`XingYu-Launcher-Server`，Yggdrasil 前缀 `/api/yggdrasil/`）；旧 C++/C# 服务端与旧客户端不兼容（见根 README §6）。
- **第一版验证边界（2026-12-29）**：`build.cmd` 构建通过（exit 0）；下载/服务器/设置/更多四页 UI 假 DOM 自测复跑 **53/53** 通过（此前回报 49/49 为旧脚本口径）；**真实 GUI 点击与一键进服连接真实服务器未实测**（运行测试留给用户）；本页第一版能力按源码与该自测口径记录，不构成真机通过声明。