# XYL 客户端 · 模块拆分设计（v1）

> 目标：把当前单体 `xyl_client.exe`（~2500 行、13 个 .cpp）拆成
> **一个薄 exe + 5 个 DLL**，布局风格类似 .NET 程序集，但**仍是纯 C++17**。
> 本文是唯一权威设计，实现必须服从；改动需先改本文。

---

## 1. 目标产物布局

```
<安装目录>/
  XYL.exe                     入口薄壳：只有 wWinMain + CefExecuteProcess + 初始化编排
  XY.Main.dll                 业务主流程（窗口桥接、登录、启动游戏编排）
  XY.CEF.API.dll              CEF 封装（App/Client/Scheme/RPC/自定义协议）
  XY.Core.dll                 基础设施（XY::String、JSON 封装、路径、配置读写）
  XY.Logger.dll               日志（分级、文件轮转、控制台镜像）
  API.OS.dll                  Win32 封装（进程/窗口/文件/注册表/网络/WinINet/CryptoAPI）
  XYLData/
    Config/                   客户端配置（client.json、window.json 等）
    ChromiumData/             CEF user-data-dir（等价 --user-data-dir）
  .minecraft/                 游戏目录：versions/ libraries/ assets/ instances/
  <CEF 运行时…>               libcef.dll / *.pak / locales / icudtl.dat …
```

> 注意：游戏根目录由当前的 `mc/` 改为 **`.minecraft/`**；
> CEF 缓存由 `data/cef-cache` 改为 **`XYLData/ChromiumData/`**。

---

## 2. 模块职责与依赖方向

依赖只允许**单向**，箭头表示"依赖"（左依赖右）。出现反向依赖视为设计错误。

```
XYL.exe            →  XY.Main                            （CEF 入口已由 XY.CEF.API 导出，exe 零 CEF 依赖；见 §9 偏差 2）
XY.Main.dll        →  XY.CEF.API, XY.Core, XY.Logger, API.OS
XY.CEF.API.dll     →  XY.Core, XY.Logger, API.OS          (不依赖 XY.Main)
XY.Core.dll        →  XY.Logger, API.OS                   (不碰 Win32 之外的平台细节)
XY.Logger.dll      →  API.OS
API.OS.dll         →  （不依赖任何 XY 模块，仅系统库）
```

**禁止**：
- `XY.Core` 反向依赖 `XY.CEF.API`（核心库不得知道 CEF 存在）
- 任何模块依赖 `XYL.exe`
- 循环依赖

### 各模块内容

| 模块 | 承载 | 说明 |
|---|---|---|
| `API.OS.dll` | `xyl_common`(字符/路径)、`xyl_hash`(SHA-1/256)、`xyl_net`(WinINet)、`xyl_http`(WinHTTP)、Win32 进程/窗口封装 | 只做 OS 抽象，不含业务语义 |
| `XY.Logger.dll` | 新的日志系统 | 分级 + 可选文件 + 可选控制台镜像；线程安全 |
| `XY.Core.dll` | `XY::String`、JSON 辅助（基于 CefParseJSON 的部分留在 CEF 模块）、配置读写、小工具 | 与平台无关的"核心库" |
| `XY.CEF.API.dll` | `xyl_app`、`xyl_client`、`xyl_scheme`、`xyl_rpc`、`xyl_command` | CEF 生命周期、自定义 scheme、RPC 通道、`/xyl/*` 本地命令转发 |
| `XY.Main.dll` | `main.cpp` 的窗口逻辑、`xyl_mc`、`xyl_launch` | 业务编排：解析版本、下载、启动 MC |
| `XYL.exe` | `wWinMain`、`CefExecuteProcess`、`CefInitialize/CefShutdown`、模块装载 | 越薄越好，**业务代码一律不许留在 exe** |

---

## 3. 导出/导入宏约定

每个模块一个宏，集中在 `src/shared/xyl_export.h`：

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
2. **禁止跨 DLL 边界传递 STL 容器 / `std::string` / 裸 new-delete 配对对象**，
   除非同一模块内创建与销毁 —— 因为 `/MT` 静态 CRT 会使每个 DLL 各持一份堆。
   → 跨模块传递一律用 **`XY::String`** 或「调用方传入缓冲区 + 长度」的 C 风格。
3. **`/MT` 静态 CRT 是硬约束**（CEF 要求），因此上面的第 2 条不是洁癖，是必须。
4. 所有导出类必须**有虚析构或 explicit Destroy()**，保证在 DLL 内部释放。

---

## 4. `XY::String`

放在 `XY.Core`，跨模块字符串的**唯一**载体。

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

  // 与 std 互操作（仅限同一模块内使用；跨 DLL 请用 c_str()）
  std::string ToStd() const;
  static String FromStd(const std::string& s);

  // 常用工具（UTF-8 <-> UTF-16，内部走 API.OS 的转换）
  StringFormat 等按需增补

 private:
  std::string s_;   // 不导出，避免跨边界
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

## 5. 目录与路径约定

| 用途 | 路径（相对 exe 目录） | 提供者 |
|---|---|---|
| 配置目录 | `XYLData/Config/` | `API.OS::Path::ConfigDir()` |
| CEF 数据目录 | `XYLData/ChromiumData/` | `API.OS::Path::ChromiumDataDir()` |
| 游戏根 | `.minecraft/` | `XY.Main` 内部常量 |
| 日志文件 | `XYLData/Config/logs/xyl.log` | `XY.Logger` |

`API.OS` 提供统一入口，**各模块不得自己拼 exe 路径**：
```cpp
namespace XY::OS {
  XY::String ExeDir();
  XY::String ConfigDir();          // 自动创建
  XY::String ChromiumDataDir();    // 自动创建
  XY::String Combine(const XY::String& a, const XY::String& b);
  bool EnsureDir(const XY::String& path);
  bool ReadAllBytes(const XY::String& path, std::vector<uint8_t>& out);
  ...
}
```

---

## 6. 构建约定（CMake）

- 顶层仍是一套 CMake，新增 `/DXYL_BUILD_CLIENT=ON` 下的 6 个 target：
  `xyl_client`（产物名 `XYL.exe`）、`XY.Main`、`XY.CEF.API`、`XY.Core`、`XY.Logger`、`API.OS`
- 全部 `SHARED`（除 exe），统一 `/MT`、`/std:c++17`、`/utf-8`
- **CEF 的 `libcef_dll_wrapper` 静态库只链接进 `XY.CEF.API`**，其余模块不链接 CEF
- `XYL.exe` 只链接 `XY.Main`（`CefExecuteProcess`/`CefRunMessageLoop` 已收进 `XY.CEF.API` 导出，见 §9 偏差 2）
- `ui/` 由独立 ALL 目标 `xyl_ui_sync` 每次构建同步到 `build/out/ui/`（不再挂在 exe 的 POST_BUILD 上）
- 顶层 `option(XYL_BUILD_SERVER)` 默认 `OFF`：旧 C++ 服务端（`src/server/`）已 deprecated，不随默认构建产出（v2 服务端在 `XingYu-Launcher-Server/`）
- 产物统一输出到 `build/out/`，DLL 与 exe 同级
- 每个 DLL 的 .def 或 `__declspec(dllexport)` 二选一，**统一用 dllexport**

**构建顺序由 CMake 自动解析依赖，不需要手动排序。**

---

## 7. 验收标准（缺一不可）

1. `cmake --build` 零错误；产物含 `XYL.exe` + 5 个 dll
2. `dumpbin /exports` 能看到各 DLL 的导出符号（至少 `XY::String` 与模块入口）
3. 启动 `XYL.exe`：窗口正常、无边框、页面加载、`xylRpc` 可用（看 stdout 日志）
4. **端到端不回归**：登录 → 选 1.20.1 → 启动 → MC 进主菜单；`authHost` 仍指向本地服务端
5. 目录布局符合第 1 节：`XYLData/Config`、`XYLData/ChromiumData`、`.minecraft` 都生成在正确位置
6. `XY::String` 的断言用例通过（第 4 节）
7. **`.minecraft` 迁移**：把现有 `build/out/mc/` 改名为 `.minecraft` 后，旧版本文件仍能被识别复用（不重复下载）

---

## 8. 迁移策略（降低风险）

不要一次性重写。按此顺序，每步都可编译可运行：

1. **抽 `API.OS`**：先把 `xyl_common`/`xyl_hash`/`xyl_net`/`xyl_http` 搬过去，client 仍单体，改为链接该 DLL → 编译 + 跑通
2. **抽 `XY.Logger`**：把 printf 换成日志模块 → 编译 + 跑通
3. **抽 `XY.Core`**：落地 `XY::String`，先把字符串接口用起来 → 编译 + 跑通
4. **抽 `XY.CEF.API`**：CEF 相关全部搬入 → 编译 + 跑通
5. **抽 `XY.Main`**：业务搬入，`XYL.exe` 只留入口 → 编译 + 跑通
6. **改目录**：`mc/` → `.minecraft`、`data/` → `XYLData/` → 编译 + 跑通

**每一步结束后都必须能跑起来**，不允许"拆完再一起修"。
如果某一步跑不通，就地停下修好再继续，并在汇报里说明卡点。

---

## 9. 实现状态（2026-12-09 拆分完成记录；体积随构建变化，现状见 README 与 docs/wiki/Client.md）

| 阶段 | 内容 | 状态 |
|---|---|---|
| S1 | `API.OS.dll`（路径/文件/哈希/WinINet/WinHTTP） | ✅ 已验证 |
| S2 | `XY.Logger.dll`（控制台 Unicode 直写 + UTF-8 文件） | ✅ 已验证 |
| S3 | `XY.Core.dll`（XY::String + **自实现 JSON**） | ✅ 已验证 |
| S4 | `XY.CEF.API.dll`（含 libcef_dll_wrapper） | ✅ 已验证 |
| S5 | `XY.Main.dll` + 薄 `XYL.exe` | ✅ 已验证 |
| S6 | `mc/` → `.minecraft/`、`data/` → `XYLData/{Config,ChromiumData}` | ✅ 已验证 |

最终体积：`XYL.exe` 86 KB / XY.Main 240 KB / XY.CEF.API 575 KB /
XY.Logger 276 KB / XY.Core 202 KB / API.OS 159 KB。
（单体版本曾是 657 KB 单文件。）

### 与原设计的三处偏差（均已验证）

1. **XY.Core 承载 JSON**：原设计只写"配置读写"。实际发现业务层（version json /
   asset index 解析）依赖 `CefParseJSON`，而该符号在 `libcef_dll_wrapper` 里，
   会导致 exe 也必须链 wrapper。把 server 那份自写 JSON DOM 迁入 XY.Core，
   以 `xyjson_*` C 接口暴露，业务层从此不依赖 CEF。
2. **CefExecuteProcess / CefRunMessageLoop 收进 XY.CEF.API**：
   `xycef_execute_process()` / `xycef_run_message_loop()`。
   原设计说"这两个必须留在 exe"，但它们同样在 wrapper 里；改由 DLL 提供后，
   exe 才真正做到零 CEF 依赖。
3. **窗口控制命令留在 XY.CEF.API 内部**（drag/minimize/maximize/close/state），
   因为只有它持有 browser 与 hwnd；只有 `/xyl/launch` 走 `SetLocalCommandHandler`
   倒置给 XY.Main。

### 端到端验收

历史 `.scratch/e2e-s4.mjs` 脚本未纳入版本库（当前工作树已不存在），不再引用其 10/10 结果；
当前构建、运行与兼容性现状以仓库根 `README.md` 与 `docs/wiki/Client.md` 为准。
