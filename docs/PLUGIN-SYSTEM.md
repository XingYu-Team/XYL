# XYL 插件系统（首版）

> 状态口径：2026-12-30。首版基于 **PluginKit v1 内核移植**，**out-of-process**、**C ABI**（`pkPlugin*` / `PkEmbed*`）。
> 本文是插件系统首版的公共说明；插件作者的最小 SDK 说明见 [sdk/plugin/README.md](../sdk/plugin/README.md)，头文件以 [sdk/plugin/include](../sdk/plugin/include) 为准。
> **验证边界**：XYL 启动/关闭与 hello 插件加载、优雅退出、KV 状态目录、嵌入 smoke 15/15 已实测（无服务端/游戏）；缺 bin 首次解包、CEF/UI 全流程、沙箱、崩溃重启、业务/UI 桥、/MD 插件未实测。详见 §10。

## 1. 首版范围

**已确定的能力**

- 运行时内核从 PluginKit v1 移植，**每个插件运行在独立的 `pkhost.exe` 子进程**（插件崩溃不拖垮 XYL 主进程）。
- 宿主侧嵌入 DLL 为 `XYLData/bin/XingYu.Plugin.System.dll`，实现 `PkEmbed*` C ABI；插件宿主进程为 `XYLData/bin/pkhost.exe`（**无 CEF 依赖**）。
- 插件放在 `XYLData/Plugins/<id>/`：`plugin.ini` + 插件 DLL。
- XYL 首版只做**运行时托管**：启动、停止、日志、状态；生命周期由 XYL 主进程（`XingYu.Main`）在 CEF 初始化之后启动、消息循环结束且 `TerminateProcess` 之前停止。
- 首版保留 `pkPlugin*` / `PkEmbed*` 符号名（兼容 PluginKit v1）；插件必须导出 `pkPlugin*` 必需符号；**首版不提供 CEF 集成**（不移植 `pkcef`/`cef_subprocess`/`cef_browser`）；插件自带 CEF 不在支持范围。

**首版尚未实现（不要当作已提供）**

- **XYL 业务能力宿主桥**：插件不能通过宿主 API 启动游戏、读写账号、调用服务端或操作 XYL 的 UI 页面。
- **UI 桥接 / 插件页面**：不提供 CEF 集成/主 UI 嵌入/页面注册机制。
- **异步 UI→插件本地 RPC**（首版未完成；不要依赖该入口）。
- 第三方插件直接链接 `XYLData/bin` 内部 DLL 不是 v1 支持路径（见 §8）。
- 插件市场、签名/信任体系、跨用户/提权场景的隔离不属首版。

## 2. 进程模型

```text
XYL.exe（成宿主 / 主 UI / CEF）
  └── XYLData/bin/XingYu.Plugin.System.dll（宿主嵌入层：Manager，PkEmbed* C ABI）
        ├── 每插件一个 reader/管理线程
        └── 每插件一个子进程：XYLData/bin/pkhost.exe
              └── 加载 1 个插件 DLL（x64），提供 PkHostServicesV1 服务并转发 RPC/事件/任务
```

- `XingYu.Main`（XYL 客户端）在 `xy_main` 中调用 `plugin_host_start`，内部走 `PkEmbedCreate` → `PkEmbedStart`；停止时 `PkEmbedStop(5000)` → `PkEmbedDestroy`。**插件运行时启动失败不阻断 XYL**，只记日志（插件目录缺失同样跳过）。
- 会话名每进程唯一（`xyl-<pid>`）；XYL 下 `enable_ctl=0`（不监听控制管道）、`auto_start=1`、`log_dir` 为空（插件日志汇入 XYL 日志，不单独落盘）、`rpc_timeout_ms=5000`、`log_min_level=INFO`。
- 插件目录：`<exe>\XYLData\Plugins`；单个插件目录为 `<id>\`（含 `plugin.ini` 与 DLL）。目录不存在时只记 WARN 跳过。
- 控制通道（`ctl` 命名管道）默认关闭；调试用管理面不在 XYL 首版范围内。

## 3. 插件 ABI 与生命周期

公共头在 `sdk/plugin/include`（**冻结契约，勿改**）：

- `plugin_api.h`：插件侧 ABI，`PK_PLUGIN_API_VERSION = 1`；要求 DLL 导出 `pkPluginApiVersion`、`pkPluginQuery`、`pkPluginLoad`、`pkPluginStart`、`pkPluginStop`、`pkPluginUnload`（完整签名见头文件/宏 `PK_PLUGIN_EXPORTS_DECL`）。
- `pk_embed.h`：宿主侧 ABI，`PK_EMBED_API_VERSION = 1`；`PkEmbedCreate/Start/Stop/Destroy/Call/List/Status/Load/Unload/Restart/WaitStop` 等。
- 生命周期：**Load → Start →（RPC/Task/Event）→ Stop → Unload**；插件在 `pkPluginLoad` 里通过 `PkHostServicesV1` 注册 RPC/Event handler。
- 插件可用的宿主服务（`PkHostServicesV1`）：log、config_get/config_set、kv_get/kv_set/kv_delete、rpc_call/free_mem、set_rpc_handler/set_event_handler、publish/subscribe/unsubscribe、post_task、request_shutdown、host_version/host_pid、sleep_ms。**只使用这些 C ABI 服务**，不要跨 DLL 传 STL 类型。
- `host_version` 当前返回 `XingYu.Plugin.System/0.1.0`。
- 编译属性：**x64**、C++11 基线、定义 `PK_PLUGIN_BUILD`、include `sdk/plugin/include`；与 `pkhost.exe` 位数一致。**CRT**：样例与首版验证用 **/MT**（静态 CRT，推荐，免 VC 运行时依赖）；插件 ABI 是 C ABI，在遵守缓冲区归属、不跨堆释放的前提下其它 CRT 可能可用，但 **/MD 首版未验证**，需自行部署 VC 运行时。
- 可选 RPC/Task/Event 的具体注册/回调形式以 `plugin_api.h` 和服务表为准；样例见 `sdk/plugin/samples/hello/hello.cpp`。

## 4. plugin.ini 与插件目录

- 宿主扫描 `XYLData/Plugins` 的**一层子目录**，每个子目录的 `plugin.ini` 描述一个插件（`id` 缺省取目录名，`dll` 缺省 `<id>.dll`）。
- 常用字段：`id`、`name`、`version`、`dll`、`requires`、`auto_start`、`priority`、`restart`（`off` / `on-fail` / `always`）、`max_restarts`、`restart_window_ms`；可选 `[config]`（只读配置）、`[deps] requires_plugins`（启动排序）、`[sandbox]`（见 §7）。
- 首版 XYL **不提供 CEF 集成**；`requires=cef` 只是清单元信息，**不会阻止加载、也不会初始化 CEF**（manager 不拦截）；插件自带 CEF 不在支持范围。
- 插件目录不在 `XYL.exe` 的内嵌 rc.zip 内（内嵌包只含 `XYLData/bin`），需随部署/用户放置。
- 插件 **KV 持久化**：XYL 主进程在启动插件运行时前设置环境变量 `XYL_PLUGIN_STATE_DIR=<exe>\XYLData\Config\plugins`，`pkhost` 继承并写 `<id>.ini`（状态目录会自动创建）；未设置时回退 `<exeDir>\state`（测试 harness 用）。不要把 kv 写到插件目录或 XYL 的数据文件。

## 5. 构建源与 hello 样例

| 路径 | 内容 |
|---|---|
| `sdk/plugin/include/` | 公共头（PluginKit v1 移植；`plugin_api.h`、`pk_embed.h`、`pk_status.h` 等） |
| `sdk/plugin/samples/hello/` | hello 样例：`hello.cpp` + `plugin.ini` |
| `src/plugin/common/` | `xyl_pkcommon` 静态库源（wire/frame/log/ini/platform/value） |
| `src/plugin/host/` | `pkhost.exe` 源（无 CEF） |
| `src/plugin/manager/` + `src/plugin/pkembed/` | `XingYu.Plugin.System.dll`（Manager + PkEmbed C ABI） |
| `src/plugin/CMakeLists.txt` | 目标：`xyl_pkcommon`、`pkhost`、`XingYu.Plugin.System`、`plugin_hello`；插件运行时输出到 `XYLData/bin`，样例输出到 `build/plugin-samples/plugins/hello/` |

**hello 的写法/构建要点**

- 源在 `sdk/plugin/samples/hello/`，是“写一个插件”的最小完整例子（含服务调用、RPC、事件、任务）。复制 `hello.cpp` + `plugin.ini` 改名即可起步。
- 仓库内由 CMake 目标 `plugin_hello` 构建（依赖 `xyl_pkcommon`、`sdk/plugin/include`），产物 `hello.dll` + 同目录 `plugin.ini` 到 `build/plugin-samples/plugins/hello/`。根构建接入 `src/plugin` 后随客户端构建驱动；单独构建可 `cmake --build build --target plugin_hello`（以根 CMake 实际接线为准）。
- 首版**没有**独立二进制 SDK 分发包；`hello.cpp` 的 `pk::*` 辅助来自 `src/plugin/common`（`xyl_pkcommon`），第三方只依赖 C ABI 时可不使用这些 C++ 辅助。
- 部署：把 `hello.dll` + `plugin.ini` 放到 `XYLData/Plugins/hello/` 即可被 XYL 发现（XYL 下没有控制通道，故只能由 XYL 启动/停止）；真实 XYL 已能加载 hello 并优雅停止；不覆盖 CEF/UI/业务 E2E。

## 6. XYL 宿主如何启动、停止、记录状态

- **启动点**：CEF 初始化成功、本地命令处理器注册之后，主窗口/消息循环之前（`xy_main` 内 `plugin_host_start`）。启动失败只 WARN，不阻断客户端启动。
- **停止点**：消息循环结束后、`HostDestroyMainWindow` 与 `TerminateProcess` 之前；显式 `PkEmbedStop(5000)` + `PkEmbedDestroy`（幂等，可重复调用）。若后续引入依赖 CEF 的插件，停止点需前移到窗口销毁前（当前首版不提供 CEF 集成）。
- **日志**：`on_log`/`on_state`/`on_event` 只投递到 XYL 日志，不重入 `PkEmbed*`；形如 `[plugin] [LEVEL] <id>: <text>`、`[plugin] state <id>: <state> (status=N)`、`[plugin] event <id>: <topic> ...`。日志文件路径按客户端日志配置（`XYLData/Config/logs`）。
- **状态**：`PkEmbedList` 的扁平文本每行一个插件：`id=hello;state=ready;pid=1234;version=1.0.0;restarts=0;uptimeMs=5123`；`state` 可为 `discovered | handshaking | loaded | ready | stopping | stopped | failed`。宿主应看 `state` 判断存活，不要用 `pid`（停止后仍保留上一代死 pid）。
- **超时/回调**：`PkEmbedCall` 同步、XYL 默认超时 5000ms；不要在 UI 线程用长阻塞调用；回调（on_log/on_state/on_event）不得重入 `PkEmbedCall`。
- **本地 RPC**：首版 **没有**异步 UI→插件本地 RPC（原计划未完成）；XYL 对插件的列表/调用能力若尚未在源码出现，不要按已提供写入集成。插件调用桥属于后续。

## 7. 沙箱、IPC 与信任边界

- **沙箱默认关闭**（`[sandbox] enabled = 0` 或缺省）。A 层 = 受限令牌 + Job Object；B 层 = 进程内 inline hook。**B 层不是安全边界**：插件可恢复补丁、直接用系统调用或到别的进程做事；B 层只用于防误用、可审计、抬高门槛。任何文档/配置/日志都不能把 B 层宣传成“隔离/安全”。
- **IPC**：Manager 与各 `pkhost` 之间使用本地命名管道（`\\.\pipe\pluginkit.<session>.<pluginId>`）；控制通道 `...<session>.ctl` 仅在 `enable_ctl=1` 时创建（XYL 为 0）。帧格式/管道命名/内部协议属于实现细节，不是插件作者可直接依赖的公开契约。
- **管道 ACL**：当前已收紧为**当前进程用户 SID + SYSTEM**（`D:P(A;;FA;;;SY)(A;;FA;;;<current-user-SID>)`），**fail-closed**（token/SID/SDDL 任一步失败即拒绝创建，不回退宽松 DACL）；**不再有 Everyone/Users 访问**。跨用户/提权管理器与完整性标签是后续独立问题；A 层沙箱仍默认关闭。
- **信任模型**：首版没有插件签名/信任校验；插件以当前用户权限运行，且沙箱默认关闭——**只运行可信插件**。不要从不可信来源下载插件 DLL。

## 8. 尚未实现：XYL 业务能力桥 / UI 桥（重要）

- 首版 `PkHostServicesV1` 只提供通用宿主服务（日志/配置/KV/RPC/事件/任务等），**没有**“启动游戏 / 账号 / 服务端 / UI 页面”的 XYL 专用 API；这些业务能力桥接**尚未实现**，属后续设计。
- 插件不能渲染/操作 XYL 的 CEF 页面，也没有页面注册或 UI 注入接口；**首版不提供 CEF 集成**（不移植 `pkcef`/`cef_subprocess`/`cef_browser`）；插件自带 CEF 不在支持范围。
- **第三方插件首版不要直接链接 `XYLData/bin` 内部 DLL**（`XingYu.Main.dll`、`XingYu.CEF.API.dll` 等）作为接口；它们不是首版 SDK 承诺，内部实现/ABI 可能变化。第三方只使用 `plugin_api.h` 的 C ABI 与 `PkHostServicesV1`。
- 首版不提供插件市场、签名、权限声明/租户隔离；这些是后续方向。

## 9. 许可与来源

- **PluginKit v1 移植代码是本项目自有代码**（`src/plugin`、`sdk/plugin`），按 **MIT License** 授权；版权行 `Copyright (c) 2026, hilaerft`；许可证文本见 `src/plugin/LICENSE` 与 `sdk/plugin/LICENSE`（两份相同）。
- XYL 其余自身代码为 **BSD-3-Clause**（Copyright 2026 hilaerft，见仓库根 `LICENSE`）；PluginKit 部分按 MIT，不套用 BSD-3-Clause。
- 第三方组件各自许可不变：zlib 1.3.1（zlib License，`third_party/zlib/LICENSE`）、authlib-injector（AGPLv3，见 jar 内 `META-INF/licenses/` 与根 README）。
- **对外分发二进制包时需随包附带 MIT 许可文本**（本轮不要求改打包流程）。

## 10. 构建与验证状态（2026-12-30）

**已做**

- **构建**：非 clean `build.cmd` EXIT=0（2026-12-30 23:35 最终重建）；`build/out/XYL.exe`=111,312,384 B；内嵌 RCDATA 101 与 `build/xyl_rc/rc.zip` 字节一致；`rc.zip`=111,123,621 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目）；`build/out/XingYu.Main.dll`=463,360 B；`XYLData/bin` 新增 `XingYu.Plugin.System.dll`=570,880 B（+ .manifest）与 `pkhost.exe`=647,680 B（+ .manifest）。
- **依赖检查**：`pkhost.exe` 仅依赖 SHELL32/ADVAPI32/KERNEL32；`XingYu.Plugin.System.dll` 仅依赖 ADVAPI32/KERNEL32；两者均**无 libcef**。`Config`/`.minecraft`/`ui` 未改。
- **真实 XYL 启停/插件加载（无服务端/游戏）**：以 `build/out/XYL.exe` 启动 hello，日志显示 handshaking→loaded→ready、`host_version=XingYu.Plugin.System/0.1.0`、`pkPluginLoad`/`pkPluginStart`；关闭窗口后优雅退出，日志含 `pkPluginStop`/`pkPluginUnload` 与 manager 停止，`pkhost.exe` 残留 0。
- **KV 状态目录**：该次运行 `hello.ini` 落在 `build/out/XYLData/Config/plugins/`（`boot_count=1`），`XYLData/bin/state` 不存在，即 `XYL_PLUGIN_STATE_DIR` 端到端生效；独立覆盖测试亦确认设置到测试目录时写入该目录、未设置回退 `<exeDir>/state`。
- **嵌入路径 smoke**：`tests/plugin/embed_smoke.c`（独立 harness、无 CEF）修复 UNICODE/窄串比较后**复跑 15/15 PASS**（`RESULT: ALL PASSED (15 checks, 0 failed)`），覆盖 echo/add/KV/NEED_BUFFER/Status/Stop/无残留等；详见 `tests/plugin/README.md`。

**尚未实测/未做**

- 缺 `XYLData/bin` 时首次解包（内嵌 rc.zip）未执行；CEF 集成（首版不提供）、沙箱（默认关闭）、崩溃重启/崩溃隔离、业务能力桥、UI 桥、`/MD` 插件均未实测。
- `XYLData/Plugins/hello` 为测试临时放置，测试后已移除；`Plugins/` 当前为空（XYL 不内置示例插件）。
- 第三方独立构建工具链/独立 SDK 分发包、签名/权限模型、跨用户/提权场景为后续。
