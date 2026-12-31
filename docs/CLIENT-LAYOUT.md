# XYL 客户端 · 模块拆分与产物布局设计（v2 / S7 整备）

> **本文是 XYL 客户端模块边界与产物布局的唯一设计权威（v2）**，取代 v1（旧布局，2026-12-09 拆分完成态）。改动需先改本文再改实现。
> **v2 变更（S7 整备）**：构建产物从“根目录 = XYL.exe + 5 个 DLL + CEF 运行时 + ui/ + authlib-injector.jar”迁到 **根目录只留 `XYL.exe`**，DLL/CEF 运行时进 `XYLData/bin/`，前端进 `XYLData/WebUI/`，内置 authlib-injector 进 `XYLData/Tools/`，CEF 用户数据目录由 `ChromiumData` 改名 `Chromium`；`XY.Main`→`XingYu.Main` 等四个 DLL 改名；`XYL.exe` 改为**运行时动态加载** `XingYu.Main.dll`。`.minecraft/` 保持 exe 同级不动。
> 实现对照：`CMakeLists.txt`、`src/*/CMakeLists.txt`、`src/client/main.cpp`、`src/main/xy_main.cpp`、`src/api/xy_os_path.cpp`、`src/cef/*`；历史 v1 设计要点保留在 §10（仅作历史，不再作为布局依据）。
> **v2 内嵌运行时增量（2026-12-30）**：`XYL.exe`=111,328,256 B，内嵌 `build/xyl_rc/rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目；RCDATA 101 与 rc.zip 字节一致；deflate ZIP32）；`bin` 缺失时在加载 `XingYu.Main.dll` 之前解包到 `XYLData\bin`（已存在则跳过）。`XYL.exe` 以 `/MT` 静态链接 zlib 1.3.1（仅解包用，不产生运行时 DLL）。**仅 bin 内嵌**：`WebUI`、`Tools`、`Config`、`.minecraft` 不在包内，**当前还不是完整单文件分发**。
> **首版插件系统（2026-12-31）**：PluginKit v1 内核移植（out-of-process：每插件一个 `pkhost.exe`；C ABI `pkPlugin*`/`PkEmbed*`；宿主嵌入 `XingYu.Plugin.System.dll`）；插件可直接使用公开 **C ABI**（`API.OS` `xyos_*` + `XingYu.Core` `xyjson_*`，公共头 `xyl_os_c_api.h`/`xyl_json_c_api.h`/`xyl_c_api.h`，ABI v1；SDK staging `build/plugin-sdk`；`XYL_ROOT_DIR` 由 Main 设置并由 pkhost/插件继承）；当前 UI 已有“插件”管理页（列表/加载/卸载/重启，经 `/xyl/plugin/list`、`/xyl/plugin/job`、`/xyl/plugin/job/result`；`call` 后端 job 可用但页面未用）；**插件自带页面/通用插件页面 UI、启动游戏/账号/服务端等业务能力宿主 API 未实现**；`CEF.API`/`Main`/`Plugin.System` 不在插件 C ABI（Logger 走 host log）；首版不提供 CEF 集成。详见 [PLUGIN-SYSTEM.md](PLUGIN-SYSTEM.md)。
> **验证状态**：**构建已通过**（2026-12-28 S7 新布局；2026-12-31 12:58 最终重建，非 clean `build.cmd` EXIT=0，含插件运行时接入）。**已实测（无服务端/游戏）**：真实 XYL 加载直接 C ABI 的 hello（handshaking→loaded→ready、`host_version=XingYu.Plugin.System/0.1.0`、日志 `exe_dir=build/out` / `config_dir=...XYLDataConfig`、优雅关闭、pkhost 残留 0）、`XYL_PLUGIN_STATE_DIR` 状态目录、UI 假 DOM 73/73 PASS；**嵌入路径 smoke 22/22 PASS**（独立 harness、无 CEF，见 [PLUGIN-SYSTEM.md](PLUGIN-SYSTEM.md) §10）。**未实测**：缺 bin 首次解包、真实 CEF 中插件页点击/滚动、CEF 集成（首版不提供）、沙箱（默认关闭）、崩溃重启、插件自带页面/通用页面 UI、业务能力宿主 API、`/MD` 插件。

---

## 1. 目标产物布局（v2 / S7）

```text
<安装目录>/
  XYL.exe                      根目录唯一构建产物（薄壳 + 内嵌 XYLData\bin 的 rc.zip/RCDATA 101；bin 缺失时首次解包；运行时动态加载 XYLData\bin\XingYu.Main.dll）
  XYLData/
    Config/                    配置与日志（路径不变）：client.json、logs\xyl.log、cef.log 等
    bin/                       XingYu.Main.dll、XingYu.CEF.API.dll、API.OS.dll、XingYu.Logger.dll、XingYu.Core.dll、
                               *.dll.manifest、CEF 运行时（libcef.dll、chrome_elf.dll、*.pak、icudtl.dat、
                               locales/、swiftshader、d3dcompiler_47.dll、snapshots、libEGL/libGLESv2、vulkan-1.dll 等）、
                               pkhost.exe、XingYu.Plugin.System.dll（插件运行时；首版，无 CEF）
    WebUI/                     由 ui/ 同步而来的前端资源（xyl-app://ui/* 的 scheme 文件根）
    Plugins/                   插件目录：<id>\plugin.ini + DLL（首版插件运行时；XYL 不内置示例插件）
    Tools/                     authlib-injector.jar（本项目构建产出的内置位置）
    Chromium/                  CEF user-data-dir（原 XYLData/ChromiumData，S7 起改名）
  .minecraft/                  游戏数据：versions/ libraries/ assets/ instances/（保持在 XYL.exe 同级，不动）
```

说明：

- **根目录只允许 `XYL.exe`（及其 `.manifest`）**；不再有 `XY*.dll`、`libcef.dll`/`*.pak`/`locales`、`ui/`、`authlib-injector.jar` 在根目录。CEF/scheme/诊断等均按新位置定位；旧根目录残留由构建期清理 target 删除（§6/§8）。
- **内嵌 bin（2026-12-30）**：`XYL.exe`=111,328,256 B，内嵌 `rc.zip`=111,139,590 B（bin 根 28 文件 + locales 2 pak = 30 条目，RCDATA 101，deflate ZIP32）；正常构建仍产出 `XYLData/bin`，启动时该目录已存在则直接使用（不校验/不覆盖/不删除）。`WebUI/`、`Tools/`、`Config/`、`.minecraft/` **不在内嵌包内**，所以当前不是完整单文件分发。
- **`.minecraft` 不移动**：v1 已从 `mc/` 迁到 exe 同级 `.minecraft/`，v2 保持。
- **插件运行时（首版）**：`XYLData/bin/pkhost.exe` + `XingYu.Plugin.System.dll` 承载 out-of-process 插件（每插件一个 `pkhost.exe`，C ABI `pkPlugin*`/`PkEmbed*`；运行时本身无 CEF，首版不提供 CEF 集成）；`XYLData/Plugins/<id>/` 放 `plugin.ini` + DLL；`XYLData/bin` 内嵌进 rc.zip，`Plugins/` 不在内嵌包内。插件可直接链接公开 C ABI（`API.OS` + `XingYu.Core`，ABI v1；staging `build/plugin-sdk`；`XYL_ROOT_DIR` 继承）；当前 UI 有宿主“插件”管理页（列表/加载/卸载/重启）；**插件自带页面/通用页面 UI、业务能力宿主 API 未实现**。详见 [PLUGIN-SYSTEM.md](PLUGIN-SYSTEM.md)。
- `XYLData/Config/` 与日志路径不变（`client.json`、`logs/xyl.log`、`cef.log`）；`--diagnose` 字段名与语义不变，`cefVersion` 改从 `XYLData\bin\libcef.dll` 读取。
- 客户端版本号仍 `0.1.0`（统一版本来源是 backlog，见根 README §2b/§7）。

---

## 2. 模块职责与依赖方向（v2 命名）

下图是当前模块的**主要依赖方向**（箭头 = 依赖；不是强制单向）。**允许模块反向依赖**（双向 include、类型引用或单向调用都算依赖），**依赖图允许有环**；但**函数调用图必须无环**——禁止 `AAA → BBB → AAA` 这种循环调用。

```text
XYL.exe                    （薄壳：不静态链接任何 XYL/XingYu DLL；运行时 LoadLibraryExW 加载 XingYu.Main.dll）
XingYu.Main.dll        →   XingYu.CEF.API, XingYu.Core, XingYu.Logger, API.OS, XingYu.Plugin.System
XingYu.CEF.API.dll     →   XingYu.Core, XingYu.Logger, API.OS        (当前不依赖 XingYu.Main；反向依赖允许，但不得形成调用环)
XingYu.Plugin.System.dll → （嵌入层：xyl_pkcommon 静态 + Win32 库；不依赖 CEF；运行时拉起 pkhost.exe）
XingYu.Core.dll        →   XingYu.Logger, API.OS                     (不碰 Win32 之外的平台细节)
XingYu.Logger.dll      →   API.OS
API.OS.dll             →   （不依赖任何 XYL/XingYu 模块，仅系统库）
```

> `XYLData/bin/pkhost.exe` 是**独立子进程**（每插件一个），不在 DLL 依赖图内；它不依赖 CEF/XYL UI，只加载插件 DLL 并连回 `XingYu.Plugin.System.dll` 的命名管道。

**保留的两条分层约束**：① 任何模块不得依赖 `XYL.exe`；② `XingYu.Core` 不得依赖 `XingYu.CEF.API`（核心库不得知道 CEF）。

**环的判定（区分依赖环与调用环）**：
- **允许**：`A` 调用 `B`，`B` 只引用 `A` 的头文件/类型（双向 include 或类型引用使依赖图成环），但 `B` 不直接/间接回调 `A` —— 依赖图有环、函数调用图无环，允许。
- **禁止**：`A` 调用 `B`，且 `B`（直接或间接）再调用 `A` —— 形成 `AAA → BBB → AAA` 的循环调用。
- 评审时看**函数调用图**是否有环；不要仅因 include/类型依赖图有环判错。

### 2.1 模块与产物名对照

| CMake target | v1 产物名（历史） | **v2 产物名** | 承载 |
|---|---|---|---|
| `xyl_client` | `XYL.exe` | **`XYL.exe`**（根目录唯一） | 薄壳：`wWinMain` 计算 exe 目录 → 设置 DLL 目录 → `LoadLibraryExW` `XingYu.Main.dll` → `GetProcAddress("xylmain_run")` → 调用；**业务代码一律不许留在 exe** |
| `XingYu.Main` | `XY.Main.dll` | **`XingYu.Main.dll`**（`XYLData/bin/`） | 业务编排：窗口逻辑、`/xyl/*` 命令、版本解析/预检、下载与启动 MC；CLI（`--version/--help/--diagnose`）与诊断 |
| `XingYu.CEF.API` | `XY.CEF.API.dll` | **`XingYu.CEF.API.dll`**（`XYLData/bin/`） | CEF 封装（`xycef_*`、app/client/scheme/RPC、窗口控制）；**唯一链接 `libcef_dll_wrapper` 的模块** |
| `XingYu.Plugin.System` | —（PluginKit v1 移植） | **`XingYu.Plugin.System.dll`**（`XYLData/bin/`） | 插件运行时嵌入层（Manager + `PkEmbed*` C ABI；无 CEF；`xyl_pkcommon` 静态） |
| `pkhost` | —（PluginKit v1 移植） | **`pkhost.exe`**（`XYLData/bin/`） | 每插件一个子进程；加载 1 个插件 DLL；无 CEF |
| `XingYu.Logger` | `XY.Logger.dll` | **`XingYu.Logger.dll`**（`XYLData/bin/`） | 分级日志、8MB 轮转、控制台 Unicode 镜像；写 `XYLData/Config/logs/xyl.log` |
| `XingYu.Core` | `XY.Core.dll` | **`XingYu.Core.dll`**（`XYLData/bin/`） | `XY::String`、自实现 JSON（`xyjson_*`）等核心库 |
| `API.OS` | `API.OS.dll` | **`API.OS.dll`**（`XYLData/bin/`，名字不变） | Win32 封装（路径/文件/哈希/进程/WinINet/系统代理）；统一路径入口 |

> 源码层导出宏名沿用 `XYOS_API`/`XYLOGGER_API`/`XYCORE_API`/`XYCEF_API`/`XYMAIN_API`（见 §3）；**产物程序集名改为 `XingYu.*`**，target 名同步改名；文件名与 target 不再用 `XY.*`（除 `API.OS`）。

### 2.2 加载与启动链（v2）

1. `XYL.exe` 的 `wWinMain` 计算自身 exe 目录（`GetModuleFileNameW`），拼出 `<exe>\XYLData\bin` 与 `<exe>\XYLData\bin\XingYu.Main.dll`；**若 `XYLData\bin` 目录不存在，先 `EnsureEmbeddedBin` 从内嵌 RCDATA 101（rc.zip）解包到该目录**（临时目录 + 原子改名；校验 ZIP/路径安全；已存在则跳过，不覆盖/不删除；失败不留半成品 bin）。
2. `SetDllDirectoryW(<exe>\XYLData\bin)`——让 `XingYu.Main.dll` 的静态依赖（`XingYu.CEF.API`/`XingYu.Logger`/`XingYu.Core`/`API.OS`）在 `XYLData/bin` 解析。
3. `LoadLibraryExW(<exe>\XYLData\bin\XingYu.Main.dll, NULL, LOAD_WITH_ALTERED_SEARCH_PATH)`——DLL 自身所在目录作为搜索起点。
4. `GetProcAddress(h, "xylmain_run")` → 调用 `xylmain_run(hInstance)` 并返回其退出码；**成功后不 `FreeLibrary`**（进程退出/CEF 线程仍在用）。
5. 加载失败：`MessageBoxW` 报出 **DLL 路径 + `GetLastError()`**，返回非零退出码（不静默闪退；排查见 [Troubleshooting](wiki/Troubleshooting.md)）。
6. **CEF 子进程**：Chromium 会以 `XYL.exe --type=...` 重新执行本 exe，走**同一条加载链**（先装 `XingYu.Main.dll`，再由 `xylmain_run` 调 `CefExecuteProcess`）；因此 `XYL.exe` 本身**不静态依赖**任何 `XingYu.*`/`API.OS`/`libcef`（验收用 `dumpbin /dependents` 核对，见 §7）。
7. **CEF 资源**：`CefSettings.resources_dir_path = <exe>\XYLData\bin`、`locales_dir_path = <exe>\XYLData\bin\locales`（`libcef.dll`、`*.pak`、`icudtl.dat`、`locales/` 都在 `XYLData/bin`）；`browser_subprocess_path` 指向 `XYL.exe`（CEF 子进程同链）；`cache_path` 由 `xy_main` 传入 `XYLData/Chromium`，`cef.log` 仍为 `XYLData/Config/cef.log`。
8. **前端 scheme**：URL host 仍为 `ui`（`xyl-app://ui/index.html` 不变），scheme 文件根从 `<exe>/ui` 改为 **`XYLData/WebUI`**；路径规范化/安全检查不放宽。
9. **只读 CLI**：`--version`/`--help`/`--diagnose` 仍由 `XingYu.Main` 的 `xylmain_run` 在日志/CEF/单实例/窗口之前解析并退出（不加载 CEF、不建窗口、不联网、不写运行数据；`--type=` 放行）；`--diagnose` 的 `cefVersion` 从 `XYLData/bin/libcef.dll` 读取，`logPath`/`cefLogPath`/`dataDir`/`exeDir` 字段语义不变。**注意**：`XYLData\bin` 缺失时，`wWinMain` 在加载 Main 之前会先解包内嵌 bin（写 `XYLData\bin`）；因此“CLI 不写运行数据”只在 bin 已存在时成立。
10. **authlib-injector**：`xyl_launch` 注入的 jar 路径改为 `<exe>\XYLData\Tools\authlib-injector.jar`（游戏根 `.minecraft` 不变）。

---

## 3. 导出/导入宏约定（沿用 v1）

每个模块一个宏，集中在 `src/shared/xyl_export.h`（示例）：

```cpp
#pragma once
#if defined(XYL_SHARED_BUILD)
#  define XY_EXPORT __declspec(dllexport)
#  define XY_IMPORT __declspec(dllimport)
#else
#  define XY_EXPORT
#  define XY_IMPORT
#endif
// 每个模块在自身编译时定义 XY_MODULE_<NAME>，其余情况按导入处理
#if defined(XY_MODULE_OS)
#  define XYOS_API     XY_EXPORT
#  define XYOS_LOCAL
#else
#  define XYOS_API     XY_IMPORT
#  define XYOS_LOCAL
#endif
// 同理：XYLOGGER_API / XYCORE_API / XYCEF_API / XYMAIN_API
```

规则：
1. **导出整个类**（`class XYOS_API Foo`），不要导出单个函数混杂，除非是纯 C 接口。
2. **禁止跨 DLL 边界传递 STL 容器 / `std::string` / 裸 new-delete 配对对象**，除非同一模块内创建与销毁 —— 因为 `/MT` 静态 CRT 会使每个 DLL 各持一份堆。→ 跨模块传递一律用 **`XY::String`** 或「调用方传入缓冲区 + 长度」的 C 风格。
3. **`/MT` 静态 CRT 是硬约束**（CEF 要求）。
4. 所有导出类必须**有虚析构或 explicit Destroy()**，保证在 DLL 内部释放。
5. 宏名沿用 `XY*`（源码契约）；**只改产物名与 target 名**（§2.1），不要因改名而改宏名/ABI 约定（避免同时改源码符号面）。

---

## 4. `XY::String`（放在 `XingYu.Core`）

跨模块字符串的**唯一**载体（v1 约定继续有效，程序集从 `XY.Core` 改为 `XingYu.Core`）：

```cpp
namespace XY {
class XYCORE_API String {
 public:
  String();                          // 空
  String(const char* utf8);          // 从字面量：XY::String s = "hello";
  String(const char* utf8, size_t n);
  String(const String&);
  String(String&&) noexcept;
  ~String();
  String& operator=(const String&);
  String& operator=(String&&) noexcept;
  String& operator=(const char* utf8);
  const char* c_str() const;         // UTF-8，保证以 '\0' 结尾
  const char* data() const;
  size_t size() const;
  bool empty() const;
  void clear();
  String& append(const String&);
  String& append(const char* utf8);
  String& operator+=(const String& other);
  String& operator+=(const char* utf8);
  bool operator==(const String& other) const;
  bool operator!=(const String& other) const;
  std::string ToStd() const;          // 同一模块内使用；跨 DLL 请用 c_str()
  static String FromStd(const std::string& s);
  // 常用工具（UTF-8 <-> UTF-16，内部走 API.OS 的转换）按需增补
 private:
  std::string s_;
};
XYCORE_API String operator+(const String& a, const String& b);
}
```

**必须通过的第一条验收**：

```cpp
XY::String hello = "hello";
XY::String world = " world";
XY::String both = hello + world;
assert(both == "hello world");
assert(hello.size() == 5 && !hello.empty());
```

---

## 5. 目录与路径约定（v2）

| 用途 | 路径（相对 exe 目录） | 提供者 |
|---|---|---|
| 配置目录 | `XYLData/Config/` | `API.OS`（`xyos_config_dir` / `XY::OS::ConfigDir()`） |
| 日志文件 | `XYLData/Config/logs/xyl.log` | `XingYu.Logger`（`xy_logger`） |
| CEF 日志 | `XYLData/Config/cef.log` | `XingYu.CEF.API`（由 `xy_main` 传 `Chromium` 目录） |
| DLL 与 CEF 运行时 | `XYLData/bin/` | 构建输出（§6）；`XY::OS::BinDir()` / `xyos_bin_dir` |
| 前端资源 | `XYLData/WebUI/` | `XY::OS::WebUIDir()` / `xyos_webui_dir`；scheme host `ui` |
| 内置 authlib-injector | `XYLData/Tools/authlib-injector.jar` | `XY::OS::ToolsDir()` / `xyos_tools_dir` |
| 插件目录 | `XYLData/Plugins/<id>/`（`plugin.ini` + DLL） | 插件运行时扫描；不在 rc.zip 内；XYL 不内置示例插件 |
| 插件 KV 状态 | `XYLData/Config/plugins/<id>.ini` | `pkhost` 写；XYL 通过环境变量 `XYL_PLUGIN_STATE_DIR` 指定（缺省回退 `<exeDir>/state`） |
| CEF user-data-dir | `XYLData/Chromium/`（原 `ChromiumData/`） | `xyos_chromium_data_dir` / `XY::OS::ChromiumDataDir()`（函数名保留；返回 Chromium） |
| 游戏根 | `.minecraft/` | `XingYu.Main` 内部常量（`GameRoot()`） |

`API.OS` 提供统一入口，**各模块不得自己拼 exe 路径**（`src/api/xy_os_client.h` 的内联包装，底层是 C 导出）：

```cpp
namespace XY::OS {
  inline std::string ExeDir();             // xyos_exe_dir
  inline std::string ConfigDir();          // <exe>\XYLData\Config（自动创建）
  inline std::string BinDir();             // <exe>\XYLData\bin（自动创建）
  inline std::string WebUIDir();           // <exe>\XYLData\WebUI（自动创建）
  inline std::string ToolsDir();           // <exe>\XYLData\Tools（自动创建）
  inline std::string ChromiumDataDir();    // <exe>\XYLData\Chromium（自动创建；旧 ChromiumData best-effort 迁移）
  inline std::string JoinPath(const std::string& a, const std::string& b);
  // 其它路径/文件工具以 src/api/xy_os_client.h 实际导出为准
}
```

- C 导出对应：`xyos_bin_dir`、`xyos_webui_dir`、`xyos_tools_dir`（新增）；`xyos_chromium_data_dir` 改为返回 `XYLData/Chromium`，并在 `Chromium` 不存在而 `ChromiumData` 存在时**best-effort** `MoveFileExW` 重命名（失败不影响创建新目录；见 `src/api/xy_os_path.cpp`）。
- 原有 `xyos_config_dir` / `xyos_exe_dir` / 日志路径保持不变；任何新路径都走 `XY::OS`，不要散落字符串拼接。

---

## 6. 构建约定（CMake，v2）

- **target 与产物**：`xyl_client`（产物名 `XYL.exe`，**输出到 `build/out/` 根目录**）、`XingYu.Main`、`XingYu.CEF.API`、`XingYu.Logger`、`XingYu.Core`（**OUTPUT_NAME `XingYu.*`，RUNTIME_OUTPUT_DIRECTORY = `build/out/XYLData/bin`**，`.dll.manifest` 同目录）、`API.OS`（名字与输出均不变，输出到 `XYLData/bin`）；插件运行时目标 `xyl_pkcommon`（STATIC）、`pkhost`（EXE → `XYLData/bin/pkhost.exe`）、`XingYu.Plugin.System`（SHARED → `XYLData/bin/XingYu.Plugin.System.dll`）、`plugin_hello`（样例 → `build/plugin-samples/plugins/hello/`）。
- 全部 `SHARED`（除 exe），统一 `/MT`、`/utf-8`；客户端 DLL 用 `/std:c++17`，插件运行时（`src/plugin`）用 **C++11**（PluginKit v1 基线）。
- **CEF 的 `libcef_dll_wrapper` 静态库只链接进 `XingYu.CEF.API`**，其余模块不链接 CEF；`XYL.exe` **不静态链接任何 `XingYu.*`/`API.OS`/`libcef`**（运行时按 §2.2 加载）。
- **CEF 运行时复制**：`CEF_BINARY_FILES` + `CEF_RESOURCE_FILES`（含 `locales` 目录）复制到 `build/out/XYLData/bin/`（`locales` 落 `bin/locales`）；复制前确保 `bin` 存在。
- **前端**：`ui/` 由独立 ALL 目标 `xyl_ui_sync` 每次构建同步到 `build/out/XYLData/WebUI/`（不再挂 exe 的 POST_BUILD；不再输出 `build/out/ui/`）。
- **内置 jar**：`third_party/authlib-injector.jar` → `build/out/XYLData/Tools/authlib-injector.jar`。
- **目录创建**：构建时创建 `out/XYLData/{bin,WebUI,Tools,Plugins,Config}`；`Plugins` 为插件目录（运行时扫描 `<id>/plugin.ini + dll`，构建不预置示例插件；示例 `plugin_hello` 输出到 `build/plugin-samples/plugins/hello/`，不直接进发布目录）。
- **插件运行时接入（首版）**：`src/plugin/CMakeLists.txt` 定义 `xyl_pkcommon`、`pkhost`、`XingYu.Plugin.System`、`plugin_hello`；前两者已接入根构建并纳入 `XYLData/bin` 与 rc.zip，`XYL.exe` 内嵌包含 `pkhost.exe`/`XingYu.Plugin.System.dll`。插件运行时用 C++11、`/MT`，不引用 CEF；`pkhost.exe` 无 CEF 依赖。本次构建 `build/out/XingYu.Main.dll`=503,808 B（已重链）、`XingYu.Plugin.System.dll`=570,880 B、`pkhost.exe`=647,680 B（各带 .manifest）。
- **旧布局清理 target（每次构建执行）**：精确白名单删除 `build/out/` 根目录旧产物：`XY.Main.dll`、`XY.CEF.API.dll`、`XY.Logger.dll`、`XY.Core.dll`、`API.OS.dll` 及各自 `.manifest`；`libcef.dll`、`chrome_elf.dll`、`chrome_100_percent.pak`、`chrome_200_percent.pak`、`resources.pak`、`icudtl.dat`、`d3dcompiler_47.dll`、`libEGL.dll`、`libGLESv2.dll`、`snapshot_blob.bin`、`v8_context_snapshot.bin`、`vk_swiftshader.dll`、`vk_swiftshader_icd.json`、`vulkan-1.dll`、`locales/` 目录、`ui/` 目录、`authlib-injector.jar`。**绝不能删除** `.minecraft`、`XYLData/Config`、`XYLData/ChromiumData`（迁移源）、`cache`、`server.log`、`users.json`——尤其防止根目录旧 `libcef.dll` 抢先被加载。
- **旧布局不做全量自动迁移**：除 `ChromiumData → Chromium` 的 best-effort 重命名外，其余依赖 `build.cmd clean` 重建（§8）。
- 构建入口：`build.cmd` / `build.cmd clean`（ASCII + CRLF；不要改成 LF/UTF-8 中文）；顶层 `XYL_BUILD_SERVER` 默认 `OFF`（旧 C++ 服务端 deprecated，v2 服务端在 `XingYu-Launcher-Server/`）。
- 版本号：客户端仍 `0.1.0`（三处硬编码 backlog 见根 README §2b/§7）；`--diagnose` 字段名/语义不变（§2.2 第 9 条）。
- **构建顺序由 CMake 自动解析依赖**，不需要手动排序。
- **内嵌 bin 构建图（2026-12-30）**：`xyl_bin_cef`（stamp：复制 CEF 运行时/资源到 `XYLData/bin`）→ `xyl_client` 依赖 `xyl_layout_dirs` / `xyl_old_layout_cleanup` / `xyl_bin_cef` + 5 个 DLL → `xyl_rc_embed`（ALL；依赖 `xyl_client` / `xyl_bin_cef` / `xyl_resource_inject`）执行 `cmake/xyl_pack_inject.cmake`：bin 指纹（文件名+大小+mtime）变化时用 `cmake/xyl_pack_bin.cmake` 重打 `build/xyl_rc/rc.zip`（deflate ZIP32），再由 `xyl_resource_inject.exe`（UpdateResourceW）注入 `XYL.exe` 为 RCDATA 101（type 10），并执行 `--check` 校验。`rc.zip` 只含 `XYLData/bin` 的文件（相对 bin 根，无 `bin/` 前缀；含插件运行时 `pkhost.exe`/`XingYu.Plugin.System.dll`）；**不含 WebUI/Tools/Config/.minecraft**。
- **zlib**：`third_party/zlib`（zlib 1.3.1，zlib License，见 `third_party/zlib/LICENSE`）编成静态库 `xyl_zlib`；`XYL.exe` 以 `/MT` 链接，仅用于解包/CRC，不新增运行时 DLL。
- **2026-12-30 构建事实（2026-12-31 12:58 最终重建）**：非 clean `build.cmd` EXIT=0；`build/out/XYL.exe`=111,328,256 B；内嵌 RCDATA 101 与 `build/xyl_rc/rc.zip` 字节一致，`rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目、全部 deflate）；`build/out/XingYu.Main.dll`=503,808 B；`XYLData/bin` 新增 `XingYu.Plugin.System.dll`=570,880 B（+ .manifest）、`pkhost.exe`=647,680 B（+ .manifest）；`pkhost.exe` 依赖 SHELL32/ADVAPI32/KERNEL32，`XingYu.Plugin.System.dll` 依赖 ADVAPI32/KERNEL32，均无 libcef；`Config`/`.minecraft`/`ui` 未改。**首次缺 bin 自动解包真机路径未执行（留给用户/独立验证）**。

---

## 7. 验收标准（v2，缺一不可）

> 以下是**验收要求**，不代表已全部执行；**插件运行时首版已做真实 XYL 启动/关闭/hello 加载实测（无服务端/游戏）；完整运行时/CEF/UI 全流程、缺 bin 解包等仍待用户验证**（构建状态见 §9）。

1. **clean build**：`build.cmd clean` exit 0；保留构建日志。
2. **产物布局**：
   - `build/out/` 根目录仅有 `XYL.exe`（+`.manifest`）；**没有**旧 `XY*.dll`、`libcef.dll`、`chrome_elf.dll`、`*.pak`、`icudtl.dat`、`locales/`、`ui/`、`authlib-injector.jar`；
   - `XYLData/bin/` 含 5 个 DLL（`XingYu.Main.dll`、`XingYu.CEF.API.dll`、`API.OS.dll`、`XingYu.Logger.dll`、`XingYu.Core.dll`）+ 各自 `.manifest` + CEF 运行时（`libcef.dll`、`chrome_elf.dll`、`*.pak`、`icudtl.dat`、`locales/*.pak`、swiftshader、`d3dcompiler_47.dll`、snapshots、`libEGL`/`libGLESv2`、`vulkan-1.dll`）+ 插件运行时 `pkhost.exe`、`XingYu.Plugin.System.dll`（+ .manifest）；
   - `XYLData/WebUI/` 含前端（`index.html`/`app.js`/`style.css`/`i18n.js`/`i18n/`）；`XYLData/Tools/authlib-injector.jar` 存在（源 `third_party/` 副本）；`XYLData/Plugins/` 存在（构建不预置示例插件；测试时按需放置 `hello/`，测后移除）；`XYLData/Config/`、`.minecraft/` 位置正确；旧根目录产物已被清理。
3. **依赖检查**（`dumpbin /dependents` 或 `link /dump /dependents`）：`XYL.exe` **不导入**任何 `XingYu.*`/`API.OS`/`libcef`；`XingYu.Main.dll` 导入 `XingYu.CEF.API`/`API.OS`/`XingYu.Logger`/`XingYu.Core`/`XingYu.Plugin.System`；`XingYu.CEF.API.dll` 导入 `libcef.dll`；`pkhost.exe` 与 `XingYu.Plugin.System.dll` **不导入 libcef**。
4. **CLI**：`XYL.exe --version` → `XYL 0.1.0`（exit 0）；`--help` exit 0；`--diagnose` 单行 JSON 可解析、`cefVersion` 非 `unknown` 且等于 `XYLData/bin/libcef.dll` 文件版本、`logPath`/`cefLogPath`/`dataDir`/`exeDir` 正确；未知选项（`--bogus`）exit 2；在 bin 已存在且无 `XYLData/Chromium` 的副本上跑只读 CLI 不应生成运行数据；bin 缺失时启动会先解包内嵌 bin（预期行为，见 §1/§2.2）。
5. **真实 GUI/CEF/UI 冒烟**：启动服务端后启动 `build\out\XYL.exe`；日志出现加载 `xyl-app://ui/index.html`、无 `main frame load failed`；登录/选版本/启动流程无回归；`XYLData/Chromium` 被创建、`ChromiumData` 不存在（若测迁移另开副本）；运行期间存在 `XYL.exe --type=gpu-process` 等 CEF 子进程（证明子进程同链加载成功）。
6. **端到端不回归**：登录 → 选 1.20.1 → 启动 → MC 进主菜单；`authHost` 仍指向服务端；`-javaagent` 使用 `XYLData/Tools/authlib-injector.jar`。
7. **`XY::String` 断言用例通过（§4）**。
8. **旧布局迁移**：`ChromiumData → Chromium` best-effort 重命名生效（失败也不阻塞）；旧 `.minecraft` 版本文件仍被识别复用；旧根目录产物清理不误删 `.minecraft`/`XYLData/Config`/`ChromiumData`/`cache`/`server.log`/`users.json`。
9. **内嵌运行时包**：`XYL.exe` 含 RCDATA 101 zip（`xyl_resource_inject --check`）；zip 含 `XYLData/bin` 全部文件（当前 30 条目：bin 根 28 文件 + `locales` 2 个 pak；含 `pkhost.exe`/`XingYu.Plugin.System.dll`）且无 WebUI/Tools/Config/.minecraft；bin 缺失时启动自动解包到 `XYLData/bin`（临时目录原子改名；失败不留半成品）；bin 已存在不覆盖；**缺 bin 解包为运行期手工验收项（本次未执行）**。
10. **插件运行时（首版）**：`XYLData/bin/` 有 `pkhost.exe`、`XingYu.Plugin.System.dll`（无 libcef）；`XYLData/Plugins/hello/{hello.dll,plugin.ini}` 放置后 XYL 能加载 hello 并在关闭时优雅停止（**已实测一次，无服务端/游戏，见 [PLUGIN-SYSTEM.md](PLUGIN-SYSTEM.md) §10**）；缺插件目录只 WARN 不阻断；`XYL_PLUGIN_STATE_DIR` 状态落在 `XYLData/Config/plugins`；直接 C ABI（`API.OS`/`XingYu.Core`）根解析已实测（`exe_dir=build/out`）；UI 假 DOM 73/73 PASS；崩溃重启/沙箱/CEF 集成/插件自带页面/通用页面 UI/业务能力宿主 API 为未测或未实现项；真实 CEF 插件页点击/滚动未测。

---

## 8. 旧布局（≤v0.1.0 文档态）→ 新布局对照与迁移（S7）

| 项 | 旧布局（v1 / ≤v0.1.0 文档态） | 新布局（v2 / S7） |
|---|---|---|
| exe | `XYL.exe` 在根目录 | `XYL.exe` 在根目录（**根目录唯一构建产物**） |
| 主 DLL | `XY.Main.dll` 与 exe 同级 | `XYLData/bin/XingYu.Main.dll` |
| CEF 封装 | `XY.CEF.API.dll` 同级 | `XYLData/bin/XingYu.CEF.API.dll` |
| 日志/核心 | `XY.Logger.dll` / `XY.Core.dll` 同级 | `XYLData/bin/XingYu.Logger.dll` / `XingYu.Core.dll` |
| 系统封装 | `API.OS.dll` 同级 | `XYLData/bin/API.OS.dll`（名字不变，位置变） |
| CEF 运行时 | `libcef.dll`/`*.pak`/`locales/` 等与 exe 同级 | `XYLData/bin/`（`locales/` 在 `bin/locales`） |
| 前端 | `<exe>/ui/` | `XYLData/WebUI/`（scheme host 仍 `ui`） |
| 内置 jar | `<exe>/authlib-injector.jar` | `XYLData/Tools/authlib-injector.jar` |
| CEF 数据目录 | `XYLData/ChromiumData/` | `XYLData/Chromium/`（best-effort 自动重命名旧目录） |
| 配置/日志 | `XYLData/Config/` | **不变** |
| 游戏根 | `.minecraft/`（exe 同级） | **不变** |
| 插件 | 无 | `XYLData/Plugins/<id>/plugin.ini + dll` + `XingYu.Plugin.System.dll`/`pkhost.exe`（首版；运行时本身无 CEF；首版不提供 CEF 集成） |
| 加载方式 | `XYL.exe` 静态链接 `XY.Main`（导入表依赖） | `XYL.exe` 不静态链接任何 XYL DLL；`SetDllDirectoryW` + `LoadLibraryExW(XingYu.Main.dll, LOAD_WITH_ALTERED_SEARCH_PATH)` + `GetProcAddress("xylmain_run")` |

**迁移策略（已拍板，不做全量自动迁移）**：

1. **clean build**：`build.cmd clean` 重新产出新布局（推荐；旧根目录产物由构建期清理 target 白名单删除）。
2. **ChromiumData → Chromium**：启动时若 `XYLData/Chromium` 不存在而 `XYLData/ChromiumData` 存在，API.OS best-effort `MoveFileExW` 重命名；失败不影响新建 `Chromium`（旧目录保留，见 `--diagnose` 的 `dataDir` 仍为 `XYLData`）。
3. **`.minecraft` 不动**：旧版本/存档/实例保持；不参与迁移。
4. **旧根目录产物清理（白名单，精确匹配，绝不递归删除目录之外的东西）**：`XY.Main.dll`、`XY.CEF.API.dll`、`XY.Logger.dll`、`XY.Core.dll`、`API.OS.dll` 及 `*.manifest`；`libcef.dll`、`chrome_elf.dll`、`chrome_100_percent.pak`、`chrome_200_percent.pak`、`resources.pak`、`icudtl.dat`、`d3dcompiler_47.dll`、`libEGL.dll`、`libGLESv2.dll`、`snapshot_blob.bin`、`v8_context_snapshot.bin`、`vk_swiftshader.dll`、`vk_swiftshader_icd.json`、`vulkan-1.dll`、`locales/`、`ui/`、`authlib-injector.jar`。
   **绝不删除**：`.minecraft/`、`XYLData/Config/`、`XYLData/ChromiumData/`（迁移源）、`cache/`、`server.log`、`users.json`。
   > 特别重要：**根目录旧 `libcef.dll` 必须在构建时清掉**，否则 CEF 的 `LoadLibrary` 可能抢先加载它（即使新运行时已在 `XYLData/bin`）。
5. 旧布局残留排查：若 `XYL.exe` 报找不到 `XYLData\bin\XingYu.Main.dll` 或 CEF 白屏，先确认是 clean build 且根目录无旧产物（[Troubleshooting](wiki/Troubleshooting.md)）。

---

## 9. 实现状态

| 阶段 | 内容 | 状态 |
|---|---|---|
| S1 | `API.OS.dll`（路径/文件/哈希/WinINet/WinHTTP） | ✅ 已验证（v1 历史） |
| S2 | `XY.Logger.dll`（控制台 Unicode 直写 + UTF-8 文件） | ✅ 已验证（v1 历史） |
| S3 | `XY.Core.dll`（XY::String + 自实现 JSON） | ✅ 已验证（v1 历史） |
| S4 | `XY.CEF.API.dll`（含 libcef_dll_wrapper） | ✅ 已验证（v1 历史） |
| S5 | `XY.Main.dll` + 薄 `XYL.exe` | ✅ 已验证（v1 历史） |
| S6 | `mc/` → `.minecraft/`、`data/` → `XYLData/{Config,ChromiumData}` | ✅ 已验证（v1 历史） |
| **S7** | **新布局（`XYLData/bin`、WebUI、Tools、Chromium、`XYLData/Plugins`）+ 四个 DLL 改名 `XingYu.*` + 薄壳动态加载链 + 旧布局清理/Chromium 迁移 + 文档 v2** | **构建：已通过**（2026-12-28，`build.cmd` Release；构建日志为本地构建产物、未入库，可在本地以 `build.cmd` 重新核验；产物 `out/XYL.exe` + `XYLData/{bin,WebUI,Tools,Plugins}`，旧根目录产物已清理）；**运行时/CEF/UI 测试：由用户手动执行或待用户验证**（本文档不声称已通过运行时/CEF/UI 实测；插件运行时首版另行验证，见文首验证状态与 [PLUGIN-SYSTEM.md](PLUGIN-SYSTEM.md) §10） |
| **内嵌增量** | **XYL.exe 内嵌 XYLData/bin（RCDATA 101 rc.zip）+ 缺 bin 首次解包；zlib 1.3.1 静态链接** | **构建：已通过**（2026-12-31 12:58 最终重建，非 clean `build.cmd` EXIT=0；`XYL.exe`=111,328,256 B、`rc.zip`=111,139,590 B、30 条目）；**缺 bin 自动解包未实测** |
| **插件运行时（首版）** | **PluginKit v1 移植：out-of-process `pkhost.exe` + `XingYu.Plugin.System.dll`（PkEmbed* C ABI）+ 插件 C ABI `pkPlugin*`；直接 C ABI `API.OS`/`XingYu.Core`（ABI v1）；当前 UI 插件管理页；无 CEF 集成** | **构建：已通过**（同上构建；`XingYu.Plugin.System.dll`=570,880 B、`pkhost.exe`=647,680 B，均无 libcef）；**已实测（无服务端/游戏）**：真实 XYL 加载直接 C ABI 的 hello、优雅关闭、pkhost 残留 0、KV 状态目录、`exe_dir=build/out`；**嵌入路径 smoke 22/22 PASS**；**UI 假 DOM 73/73 PASS**；**缺 bin 解包/真实 CEF 插件页点击滚动/CEF 集成/沙箱/崩溃重启/插件自带页面/业务能力宿主 API 未实测或未实现** |

> 最终体积以构建为准（v1 记录：XYL.exe 86 KB / XY.Main 240 KB / XY.CEF.API 575 KB / XY.Logger 276 KB / XY.Core 202 KB / API.OS 159 KB；v2 改名后在 `XYLData/bin`，体积略变属正常）。

### 历史：v1 拆分过程的三处偏差（已并入 v2 设计，保留记录）

1. **XingYu.Core 承载 JSON**：业务层（version json / asset index 解析）依赖 `CefParseJSON`，而该符号在 `libcef_dll_wrapper`，会让 exe 也必须链 wrapper；因此把自写 JSON DOM 迁入 Core，以 `xyjson_*` C 接口暴露，业务层不依赖 CEF。
2. **CefExecuteProcess / CefRunMessageLoop 收进 XingYu.CEF.API**：`xycef_execute_process()` / `xycef_run_message_loop()`；原设计说这两个必须留在 exe，但同样在 wrapper 里；改由 DLL 提供后 exe 才真正零 CEF 依赖（v2 进一步做到 exe 不静态依赖任何 XYL DLL）。
3. **窗口控制命令留在 XingYu.CEF.API 内部**（drag/minimize/maximize/close/state），因为只有它持有 browser/hwnd；只有 `/xyl/launch` 走 `SetLocalCommandHandler` 倒置给 XingYu.Main。

### 历史：v1 拆分迁移顺序（S1–S6，已完成；仅供追溯）

1. 抽 `API.OS` → 编译+跑通；2. 抽日志模块；3. 抽 Core（`XY::String`）；4. 抽 CEF 封装；5. 抽 Main + 薄 exe；6. 改目录（`mc/`→`.minecraft`、`data/`→`XYLData/`）。每一步结束都必须能跑起来，不允许"拆完再一起修"。

---

## 10. 文档同步规则

- 产物/路径/加载链/构建约定的**唯一权威是本文（v2）**；实现细节以 `CMakeLists.txt`/`src/*/CMakeLists.txt`/`src/**` 的最终代码为准，冲突先修文档再修实现（或按变更流程先改本文）。
- 布局/改名/路径变更时同步：`README.md`（目录树/产物/构建/运行/CLI）、`docs/wiki/{Client,Getting-Started,Development,Troubleshooting,Home,Third-Party-Launchers}.md`、`docs/PITFALLS.md`、`docs/HANDOFF.md`、`docs/API.md`（若有当前态路径）；插件运行时/目录/边界变更还要同步 `docs/PLUGIN-SYSTEM.md` 与 `sdk/plugin/README.md`。
- 历史记录（v1 旧布局、旧 `XY.*` 名、`ChromiumData`）可保留，但**必须标明历史**，不得写成现行布局。