# XYL Plugin SDK（PluginKit v1 移植 · 首版）

> 面向插件作者。这里是最小 SDK：公开 C ABI 头文件 + hello 样例。
> 架构、XYL 集成方式、安全边界与未实现项见 [docs/PLUGIN-SYSTEM.md](../../docs/PLUGIN-SYSTEM.md)。
> 首版口径（2026-12-30）：XYL 客户端只做**运行时托管**（启动/停止/日志/状态）；插件业务能力桥接（启动游戏/账号/服务端/UI 页面）**尚未实现**；**首版不提供 CEF 集成**。真实 XYL 启停/hello 加载/优雅关闭已实测（未启动服务端/游戏）；缺 bin 首次解包、CEF、沙箱、崩溃重启、业务/UI 桥与 /MD 插件未实测。详见 `docs/PLUGIN-SYSTEM.md` §10。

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
- **服务**：`PkHostServicesV1` 提供 log、config_get/config_set、kv_get/kv_set/kv_delete、rpc_call/free_mem、set_rpc_handler/set_event_handler、publish/subscribe/unsubscribe、post_task、request_shutdown、host_version/host_pid、sleep_ms。**只通过这些服务使用宿主能力**，不要跨 DLL 传 C++ STL 类型。
- **可选 RPC/Task/Event**：RPC 推荐在 `pkPluginLoad` 里用 `services->set_rpc_handler` 注册（签名 `PkRpcFnV1`）；Task/Event 的注册/回调方式见 `plugin_api.h` 与 `samples/hello/hello.cpp`。
- **边界**：首版不提供 CEF 集成（不移植 `pkcef`/`cef_subprocess`/`cef_browser`）；不要链接 `libcef.dll`，不要使用 CEF/主 UI 的类型或页面；插件自带 CEF 不在支持范围。首版不提供 UI 桥接，也不提供启动游戏/账号/服务端等业务 API。

## 3. 编译属性

与 XYL 客户端/插件运行时保持一致（见 `src/plugin/CMakeLists.txt`）：

| 项 | 要求 |
|---|---|
| 架构 | **x64**（与 `pkhost.exe`/`XYL.exe` 一致；x86 插件不会被加载） |
| 语言/工具链 | C++11 基线（MSVC v142/VS2019 兼容），C 链接导出 |
| CRT | 样例与首版验证用 **/MT**（静态 CRT，推荐，免 VC 运行时依赖）；插件 ABI 是 C ABI，在遵守缓冲区归属、不跨堆释放的前提下其它 CRT 可能可用，但 **/MD 首版未验证**，需自行部署 VC 运行时 |
| 头文件 | 包含 `sdk/plugin/include` |
| 宏 | 编译插件源文件时定义 `PK_PLUGIN_BUILD`（使 `PK_PLUGIN_EXPORT` 展开为 `dllexport`） |
| 第三方依赖 | 首版不承诺；必须自带且不得依赖 XYL 内部 DLL（见下） |

> 不要静态/动态链接 `XYLData/bin` 下的 XYL 内部 DLL（`XingYu.Main.dll`、`XingYu.CEF.API.dll` 等）作为插件接口；它们是 XYL 内部实现，不是首版 SDK 契约。第三方插件首版只应使用 `plugin_api.h` 的 C ABI 与 `PkHostServicesV1`。

## 4. 构建 hello 样例

- 仓库内目标：`src/plugin/CMakeLists.txt` 的 `plugin_hello`（链接静态库 `xyl_pkcommon`，include `sdk/plugin/include`），产物到 `build/plugin-samples/plugins/hello/`：`hello.dll` + `plugin.ini`。
- 由客户端 CMake 体系统一构建；只重建样例时可用 `cmake --build build --target plugin_hello`（以当前根 `CMakeLists.txt` 是否已包含 `src/plugin` 为准）。
- 首版**没有**独立的二进制 SDK 包；`hello.cpp` 用到的 `pk::*` 辅助（`pk_value.h`/`pk_wire.h`）实现位于仓库 `src/plugin/common`，随源码构建（`xyl_pkcommon`），不是已发布的第三方静态库。若只依赖 C ABI，可不用这些 C++ 辅助。
- 构建/运行验证边界：首版已验证真实 XYL 加载 hello、优雅退出与独立 smoke 15/15 PASS（无 CEF/无服务端/游戏）；第三方自建插件、CEF/UI、业务桥未验证。不要外推为完整 SDK 可用。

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
- XYL 其余自身代码为 **BSD-3-Clause**（见仓库根 `LICENSE`）；PluginKit 部分按 MIT，不套用 BSD-3-Clause。zlib/authlib-injector 各自许可不变。
