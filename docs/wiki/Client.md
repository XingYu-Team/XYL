# Client（启动器）

C++17 + CEF 109。UI 是普通 HTML/CSS/JS，通过自定义协议 `xyl-app://` 加载——所以改界面不需要重编 C++。

## 模块拆分

| 模块 | 大小量级 | 职责 |
|---|---|---|
| `XYL.exe` | 88 KB | 入口壳：`wWinMain` → `xylmain_run()`。**不含 CEF** |
| `XY.Main.dll` | ~330 KB | 窗口、`/xyl/*` 命令、启动流水线、版本 JSON 解析 |
| `XY.CEF.API.dll` | ~600 KB | **唯一**链接 `libcef_dll_wrapper` 的模块 |
| `XY.Core.dll` | ~200 KB | `XY::String`、JSON 解析 |
| `XY.Logger.dll` | ~285 KB | 分级日志、8MB 轮转 |
| `API.OS.dll` | ~167 KB | 路径、配置、WinINet/WinHTTP、SHA1、文件 |

两条必须遵守的跨模块约定：

1. **`/MT` 静态 CRT，绝不跨 DLL 边界传 `std::string` 或 STL 容器**。跨模块一律用头文件级的
   `XY::String`，或用"调用方提供缓冲区 / 模块自己分配自己释放"。
2. **只有 `XY.CEF.API` 碰 CEF**。`CefExecuteProcess` / `CefRunMessageLoop` 都封装成
   `xycef_*` 由它导出，exe 完全 CEF-free。

## 页面 ↔ native 的通道

页面用 `window.xylRpc({...})` 发请求，`xyl_rpc.cpp` 按前缀分流：

**本地命令（进程内，不走网络）**

| 命令 | 说明 |
|---|---|
| `/xyl/window/drag` `/minimize` `/maximize` `/close` `/state` | 窗口操作；`state` 返回 `{maximized}` |
| `/xyl/config/get` `/xyl/config/set` | 服务端地址（落 `XYLData/Config/server.txt`） |
| `/xyl/settings/get` `/xyl/settings/set` | 版本设置（`client.json`：内存/JVM 参数/分辨率/Java 路径） |
| `/xyl/java/candidates` | Java 候选链探测结果（只读缓存，不现场探测） |
| `/xyl/launch` | 启动游戏 |

**其余 `/api/*` 一律透传给服务端**，自动拼 `ServerBase()`，Bearer 令牌由 native 侧缓存。

> **RPC 已异步化**：HTTP 请求在后台线程执行，结果通过 `CefPostTask(TID_UI)` 回到 UI 线程。
> 早期版本是同步阻塞，服务端没起时窗口会假死最多 15 秒。

## UI 五区现状

| 区 | 状态 |
|---|---|
| **游戏** | 可用。双模式登录（离线 `/api/v1/auth/login` ／ XungYuSkins `/authserver/authenticate`）、版本列表、`开始游戏`、日志区 |
| 游戏 → **版本设置** | 可用。内存滑条（512–16384）、Java 路径（自动探测下拉/恢复自动）、JVM 参数、分辨率 |
| 下载 | **占位**（未实现） |
| 服务器 | **占位**（未实现） |
| 设置 | 半可用（服务端地址可用；"其他设置"占位） |
| 更多 | **占位**（未实现） |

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
   只在最前面加覆盖项，不改写版本 JSON 里的参数。
6. **退出码监控**：进程句柄交给独立的 `ProcessWatcher` 线程（与读 stdout 的 `PipeReaderThread` 句柄严格二分），
   退出码带中文解释（`0xC0000005 访问冲突` 等），同时写日志并推 `window.__xylGameExit`。
7. **启动互斥**：`/xyl/launch` 是"先回响应再干活"，UI 侧按钮会立刻复位，所以 native 侧加了
   `g_launching` 原子闸门 + RAII 守卫（6 条退出路径全部收口）。

## 已知边界

- 下载/服务器/更多 三区未实现；下载页需要打通 6 个 native 文件的进度回调链，属独立改动。
- `xyl_launch.h` 里 `GameRoot` 的注释仍写 `<exe目录>/mc`，实际是 `.minecraft`（`.cpp` 内已注明，`.h` 待修）。
- 版本列表一次渲染全部条目（900+ 条 DOM），无搜索与虚拟滚动。
- 最大化按钮图标随状态在 `□`/`❐` 间切换，系统快捷键触发的情况靠 1.2s 轮询兜底（窗口不可见时仍在轮询）。
- 日志区用 `textContent +=` 累积且无上限，长时间运行会撑大 DOM。
