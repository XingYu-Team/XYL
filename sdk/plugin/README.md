# XYL Plugin SDK（PluginKit v1 移植 · 首版）

> 面向插件作者。这里是最小 SDK：公开 C ABI 头文件 + hello 样例。
> 架构、XYL 集成方式、安全边界与未实现项见 [docs/PLUGIN-SYSTEM.md](../../docs/PLUGIN-SYSTEM.md)。
> 首版口径（2026-12-31）：插件为 out-of-process（`pkhost.exe`），XYL 侧提供**宿主“插件”管理页**（列表/状态/加载/卸载/重启）；**插件自带页面/通用插件页面 UI、启动游戏/账号/服务端等业务能力宿主桥尚未实现**；**首版不提供 CEF 集成**。插件**可直接使用 C ABI**（API.OS `xyos_*` + XingYu.Core `xyjson_*`，见 §3.1）；`XYLData/bin` 的 CEF.API/Main/Plugin.System 不属插件 C ABI。真实 XYL 已加载直接 C ABI 的 hello、优雅退出、无残留；smoke 22/22、UI 假 DOM 73/73；真实 CEF 插件页点击/滚动、缺 bin 首次解包、CEF、沙箱、崩溃重启、业务桥、插件自带页面、/MD 插件未实测。详见 `docs/PLUGIN-SYSTEM.md` §10。

## 1. 目录内容

| 路径 | 内容 |
|---|---|
| `include/plugin_api.h` | 插件侧 C ABI：必需导出、`PkHostServicesV1` 服务表、RPC/Event 类型、`PK_PLUGIN_API_VERSION`（当前 `1`） |
| `include/pk_embed.h` | 宿主侧 C ABI：`PkEmbed*` 生命周期/调用/查询（`PK_EMBED_API_VERSION` 当前 `1`） |
| `include/pk_status.h` | 状态码（`PK_OK=0`，负数为错误） |
| `include/pk_*.h` | 协议/值/日志/INI/平台辅助头；**冻结契约，勿改** |
| `samples/hello/` | 最小样例：`hello.cpp` + `plugin.ini`（同时演示日志/配置/KV/RPC/事件/任务） |

> 头文件从 PluginKit v1 移植，**首版保留 `pkPlugin*` / `PkEmbed*` 符号名**；不要改名或自行新增 ABI 符号。PluginKit 移植代码为本项目自有代码，**MIT 许可**（见 `sdk/plugin/LICENSE` 与 `src/plugin/LICENSE`；版权行 `Copyright (c) 2026, hilaerft`）。

## 2. 最小插件

插件是一个 **x64 DLL**，导出 6 个必需符号（由 `PK_PLUGIN_EXPORTS_DECL` 声明）：

```cpp
// 编译时定义 PK_PLUGIN_BUILD（见下）
#include "plugin_api.h"
PK_PLUGIN_EXPORTS_DECL;

PK_PLUGIN_EXPORTS_IMPL;   // 提供 pkPluginApiVersion() -> PK_PLUGIN_API_VERSION

PK_PLUGIN_EXPORT const char* pkPluginQuery(PkHostServicesV1* services) {
  // 可保存 services 指针；返回 "id=...;version=...;name=...;requires=;capabilities=..."
  return "id=hello;version=1.0.0;name=Hello;requires=;capabilities=rpc";
}
PK_PLUGIN_EXPORT int32_t pkPluginLoad(void)  { return PK_OK; }  // 注册 RPC/Event handler、初始化
PK_PLUGIN_EXPORT int32_t pkPluginStart(void) { return PK_OK; }  // 起工作线程等
PK_PLUGIN_EXPORT int32_t pkPluginStop(void)  { return PK_OK; }  // 停止并 join
PK_PLUGIN_EXPORT void    pkPluginUnload(void) { }               // 释放资源
```

- **生命周期固定**：Load → Start →（RPC / Task / Event）→ Stop → Unload；任一步失败应返回非 `PK_OK` 并在日志说明原因。
- **服务**：`PkHostServicesV1` 提供 log、config_get/config_set、kv_get/kv_set/kv_delete、rpc_call/free_mem、set_rpc_handler/set_event_handler、publish/subscribe/unsubscribe、post_task、request_shutdown、host_version/host_pid、sleep_ms。宿主能力优先通过这些服务；跨 DLL 不要传 C++ STL 类型。日志使用 host log 服务（`XingYu.Logger` 的 C++ ABI 未公开）。
- **可选 RPC/Task/Event**：RPC 推荐在 `pkPluginLoad` 里用 `services->set_rpc_handler` 注册（签名 `PkRpcFnV1`）；Task/Event 的注册/回调方式见 `plugin_api.h` 与 `samples/hello/hello.cpp`。
- **边界**：首版不提供 CEF 集成（不移植 `pkcef`/`cef_subprocess`/`cef_browser`）；不要链接 `libcef.dll`，不要使用 CEF/主 UI 的类型或页面；插件自带 CEF 不在支持范围。**插件自带页面/通用插件页面 UI 尚未实现**（当前只有宿主自带的“插件”管理页）；**启动游戏/账号/服务端等业务能力宿主桥尚未实现**。`call` 后端 job 已可用，但当前 UI 未使用它。

## 3. 编译属性

与 XYL 客户端/插件运行时保持一致（见 `src/plugin/CMakeLists.txt`）：

| 项 | 要求 |
|---|---|
| 架构 | **x64**（与 `pkhost.exe`/`XYL.exe` 一致；x86 插件不会被加载） |
| 语言/工具链 | C++11 基线（MSVC v142/VS2019 兼容），C 链接导出 |
| CRT | 样例与首版验证用 **/MT**（静态 CRT，推荐，免 VC 运行时依赖）；插件 ABI 是 C ABI，在遵守缓冲区归属、不跨堆释放的前提下其它 CRT 可能可用，但 **/MD 首版未验证**，需自行部署 VC 运行时 |
| 头文件 | 包含 `sdk/plugin/include` |
| 宏 | 编译插件源文件时定义 `PK_PLUGIN_BUILD`（使 `PK_PLUGIN_EXPORT` 展开为 `dllexport`） |
| 第三方依赖 | 首版允许直接链接公开 C ABI 的 `API.OS`/`XingYu.Core`；其它未公开内部 DLL/符号不在首版 C ABI 契约内（见 §3.1） |

> `XYLData/bin` 中属于插件 C ABI 的只有 `API.OS.dll`（`xyos_*`）与 `XingYu.Core.dll`（`xyjson_*`）；`XingYu.CEF.API`/`XingYu.Main`/`XingYu.Plugin.System` 不在插件 C ABI，`XingYu.Logger` 的 C++ ABI 未公开（用 host log 服务）。这不是“一律不许链接”，而是“首版 SDK/ABI 承诺范围”。

### 3.1 直接 C ABI（API.OS + XingYu.Core）

- 公共头：`include/xyl_os_c_api.h`（全部 `xyos_*` 导出）、`include/xyl_json_c_api.h`（全部 `xyjson_*` 导出）、`include/xyl_c_api.h`（总入口）；自包含 C 头（C11 / C++11+），插件可直接包含。
- ABI 版本 1：`xyos_abi_version()` / `xyjson_abi_version()`（或宏 `XYL_OS_C_ABI_VERSION` / `XYL_JSON_C_ABI_VERSION`）；加载/初始化后先校验 ABI。
- 链接：`API.OS.lib` 与 `XingYu.Core.lib`；公开 SDK staging 在 `build/plugin-sdk/`：`include/`（12 个头）、`lib/API.OS.lib`、`lib/XingYu.Core.lib`、`README.md`、`LICENSE`（不进入 `build/out` 与 `rc.zip`）。
- 根目录：`XYL_ROOT_DIR` 由 `XingYu.Main` 在启动插件运行时前设置，由 `pkhost.exe`/插件继承；`API.OS` 解析顺序为：`XYL_ROOT_DIR` → 自身模块路径若以 `\XYLData\bin\API.OS.dll` 结尾则上溯两级 → 当前进程 exe 目录。`xyos_exe_dir()` 返回解析出的 XYL 根（不是物理宿主 exe 目录）；`xyos_config_dir()` 等路径 API 都以该根为准。插件不要自行假定 exe 目录。
- 示例：`samples/hello/hello.cpp` 的 `capi.info` 直接调用 `xyos_*`/`xyjson_*` 并返回 `os_abi`/`json_abi`/`json_ok`/`json_key`（以及 `exe_dir`/`config_dir`）；`tests/plugin/embed_smoke.c` 在设置 `XYL_ROOT_DIR` 时断言路径解析。
- 不在插件 C ABI：`XingYu.CEF.API`、`XingYu.Main`、`XingYu.Plugin.System`；`XingYu.Logger` 仍通过 host log 服务（其 C++ ABI 不公开）。首版不提供 CEF 集成；不要链接 `libcef.dll`。

## 4. 构建 hello 样例

- 仓库内目标：`src/plugin/CMakeLists.txt` 的 `plugin_hello`（链接静态库 `xyl_pkcommon`，include `sdk/plugin/include`），产物到 `build/plugin-samples/plugins/hello/`：`hello.dll` + `plugin.ini`。
- 已接入客户端 CMake 体系；只重建样例时可用 `cmake --build build --target plugin_hello`。
- 首版通过 `build/plugin-sdk` staging 提供公开头、`API.OS.lib`/`XingYu.Core.lib`、README、LICENSE（构建产物、不入库）；没有单独发布的压缩 SDK 包。`hello.cpp` 用到的 `pk::*` 辅助（`pk_value.h`/`pk_wire.h`）实现位于仓库 `src/plugin/common`（`xyl_pkcommon` 随源码构建，不是已发布第三方静态库）；只依赖 C ABI 时可不用这些 C++ 辅助。
- 构建/运行验证边界：真实 XYL 已加载直接 C ABI 的 hello（日志 `exe_dir=build/out`）、优雅退出、无残留；独立 smoke 22/22 PASS（无 CEF/无服务端/游戏）；UI 假 DOM 73/73 PASS。真实 CEF 插件页点击/滚动、CEF 集成、第三方自建插件、业务桥未验证；不要外推为完整 SDK 可用。

## 5. plugin.ini 与安装位置

插件目录：`<exe>\XYLData\Plugins\<id>\`，包含 `plugin.ini` 与 DLL（DLL 名由 `dll` 指定，缺省 `<id>.dll`）。宿主扫描 `XYLData\Plugins` 的**一层子目录**（每个子目录一个 `plugin.ini`）；`XYLData\Plugins` 不在 `XYL.exe` 的内嵌 rc.zip 内，需要随部署/用户自行放置。

最小 `plugin.ini`：

```ini
id         = hello
name       = Hello Sample
version    = 1.0.0
dll        = hello.dll
requires   =
auto_start = true
priority   = 100
restart    = on-fail      ; off | on-fail | always
max_restarts = 3
restart_window_ms = 60000

[config]
greeting = hello-from-config
```

- 字段/默认值以 `src/plugin/manager/plugin_manifest.cpp` 为准（id 缺省取目录名、dll 缺省 `<id>.dll`、`auto_start` 缺省 true、`priority` 缺省 100、`restart` 缺省 `on-fail`、`max_restarts` 缺省 3、`restart_window_ms` 缺省 60000）。
- 首版 XYL **不提供 CEF 宿主支持**：`requires=cef` 只是清单元信息，**不会阻止加载、也不会初始化 CEF**（manager 不拦截）；插件自带 CEF 不在支持范围。
- 可选 `[deps]`、`[sandbox]` 段见 `docs/PLUGIN-SYSTEM.md`（沙箱默认关闭；B 层不是安全边界）。
- 示例：`XYLData\Plugins\hello\hello.dll` + `plugin.ini`。

## 6. 许可与来源

- **来源**：PluginKit v1 的 public headers、样例与运行时内核为**本项目自有代码**，移植到本仓库 `src/plugin`、`sdk/plugin`（样例在 `samples/hello`）。
- **许可证**：**MIT License**，版权行 `Copyright (c) 2026, hilaerft`；文本见 `sdk/plugin/LICENSE`（与 `src/plugin/LICENSE` 相同）。对外分发二进制包时需随包附带 MIT 许可文本。
- **许可范围**：`sdk/plugin` 整个目录（PluginKit 头/样例 + 新增 XYL C ABI 头 `xyl_os_c_api.h`/`xyl_json_c_api.h`/`xyl_c_api.h`、README）与 `src/plugin/**` 的 PluginKit 派生代码按 **MIT**；**XYL 其余**（`src/api` 的 API.OS 实现、`src/core` 的 XingYu.Core 实现等）按 **BSD-3-Clause**（见仓库根 `LICENSE`）。如后续要把 C ABI 头改为 BSD，由用户另行决定。zlib/authlib-injector 各自许可不变。
