# XYL — 网络版 Minecraft 启动器

C++17 / MSVC2019 / CMake+Ninja / CEF 109。分为**服务端**与**客户端**两端：
客户端是 CEF 承载的 HTML 界面（自定义 scheme `xyl-app://`）；服务端负责账号、Yggdrasil 外置登录、元数据与皮肤。

> **权威服务端（v2）**：`XingYu-Launcher-Server/`（.NET 10、自研 Web 层 + 运行时插件），产物
> `XingYu-Launcher-Server/build/out/xyl_server.exe`（**v0.2.0**），是当前唯一支持的服务端入口。
> 旧 C++ 服务端（`src/server/`，0.1.0）与旧 C# 服务端（`src/server-cs/`、`build-server-cs.cmd`）**已 deprecated**：
> 默认构建不再产出，也不再与新客户端配套（Yggdrasil 路径不同，见 §6）。
>
> 目标环境：**Windows 7 SP1 x64**（本机实测环境）；构建产物只支持 Release（CEF 分发包缺 `Debug/libcef.lib`）。

> 开发协作约定见 [AI-Team工作准则.md](AI-Team工作准则.md)。

## 公开须知（必读）

- **管理员口令**：v2 服务端**没有出厂默认口令**。首次启动时若 `server.json` 未配置 `adminPassword` / `adminPasswordFile`，会生成随机管理员口令，写入 `admin.password`（收紧权限）并**只在启动日志显示一次**；请立即保存并限制文件权限。旧版服务端曾使用公开的出厂测试口令，已废弃。
- **面板默认只监听 `127.0.0.1`。** 对外提供服务请启用 v2 的 HTTPS 或在其前方加 HTTPS 反向代理（见 Wiki 的 *Security & Deployment* 页）。
- **第三方组件**：`third_party/authlib-injector.jar` 为独立的第三方项目，遵循其自带的 **AGPLv3**（见 jar 内 `META-INF/licenses/`）；本项目仅将其作为可选运行时组件原样分发，不修改其源码。构建后该 jar 位于客户端产物 `XYLData/Tools/authlib-injector.jar`（第三方启动器可自备 jar，见 `docs/wiki/Third-Party-Launchers.md`）。`third_party/zlib/`（zlib 1.3.1，zlib License，见 `third_party/zlib/LICENSE`）以 `/MT` 静态链接进 `XYL.exe`，仅用于首次解包内嵌运行时，不产生运行时 DLL。**PluginKit v1 移植代码**（`src/plugin/**` 与 `sdk/plugin` 中的 PluginKit 头/样例）及位于 `sdk/plugin` 的**插件 SDK**（含新增 XYL C ABI 头 `xyl_os_c_api.h`/`xyl_json_c_api.h`/`xyl_c_api.h`、样例、README）为本项目自有代码，按 **MIT License** 授权（版权行 `Copyright (c) 2026, hilaerft`；许可证文本见 `src/plugin/LICENSE`、`sdk/plugin/LICENSE`），不自动套用 XYL 的 BSD-3-Clause；对外分发客户端二进制包时需随包附带 MIT 许可文本。**XYL 其余代码**（包括 `src/api` 的 API.OS 实现、`src/core` 的 XingYu.Core 实现等）仍按 **BSD-3-Clause** 授权（见 [LICENSE](LICENSE)）。若后续要把 C ABI 头改为 BSD，由用户另行决定。
- 本项目**不提供任何游戏资源**，也不包含任何 Minecraft 版权文件；运行所需的 jar / libraries / assets 由使用者自行从官方渠道获取。

完整文档（构建、协议、部署、踩坑记录）见 **`XingYu-Team/XYL` 的 Wiki**：<https://github.com/XingYu-Team/XYL/wiki>；服务端 v2 的架构与契约见 `D:\Backup\Docs\XingYu-Launcher\server\`（00–07）与 `XingYu-Launcher-Server/README.md`。

---

## 1. 目录结构

```
CMakeLists.txt            顶层构建（定位 CEF、统一输出到 build/out；默认 XYL_BUILD_SERVER=OFF）
build.cmd                 客户端一键构建（自带 vcvars64 + Ninja/CMake 路径）
XingYu-Launcher-Server/   v2 服务端（.NET 10；build-server.cmd / package-server.cmd / plugins/ …）
build-server-cs.cmd       旧 C# 服务端构建（deprecated）
docs/
  API.md                  v0.1 历史契约（归档对照；v2 权威见 D:\Backup\Docs\XingYu-Launcher\server\03-api-contract.md）
  PITFALLS.md             本项目踩过的坑与根因（务必先读）
  CLIENT-LAYOUT.md        客户端模块拆分与产物布局设计（v2 权威：新布局/加载链/路径/迁移）
  PLUGIN-SYSTEM.md        插件系统首版：out-of-process/C ABI/目录与构建/托管/安全边界（未实现项亦列明）
src/
  shared/xyl_export.h     跨模块导出/导入宏
  api/                    API.OS.dll        —— Win32 封装（路径/文件/哈希/WinINet/系统代理）
  logger/                 XingYu.Logger.dll —— 分级日志（控制台 Unicode 直写 + UTF-8 文件）
  core/                   XingYu.Core.dll   —— XY::String + 自实现 JSON DOM（xyjson_* C 接口）
  cef/                    XingYu.CEF.API.dll —— CEF 封装（app/client/scheme/rpc + 窗口控制）
                          ★ 唯一链接 libcef_dll_wrapper 的模块
  main/                   XingYu.Main.dll   —— 业务编排（无边框窗口、启动器、MC 依赖与启动、只读 CLI）
  client/                 XYL.exe           —— 极薄入口壳（运行时加载 XingYu.Main.dll）+ 内嵌 bin 首次解包（zlib 静态）
  server/                 [deprecated] 旧 C++ 服务端（0.1.0，根路径 /authserver；默认不再构建）
  server-cs/              [deprecated] 旧 C# 服务端（ASP.NET Core；不再维护）
ui/                       前端：index.html / style.css / app.js / i18n.js / i18n/{zh-CN,en}.json
sdk/plugin/               公共插件 SDK：include/（PluginKit v1 C ABI 头）+ samples/hello/
third_party/              authlib-injector.jar、zlib/（zlib 1.3.1，静态链接；见 third_party/zlib/LICENSE）
CEF-109-Windows64/        CEF 二进制分发（x64，Release）
```

### 客户端产物布局（`build/out/`，v2 新布局）

```
XYL.exe                      根目录唯一构建产物（薄壳 + 内嵌 XYLData\bin 的 rc.zip/RCDATA 101；缺 bin 时首次启动解包；运行时动态加载 XYLData\bin\XingYu.Main.dll）
XYLData/
  Config/                    配置 + logs/xyl.log、cef.log（路径不变；运行时生成）
  bin/                       XingYu.Main.dll、XingYu.CEF.API.dll、API.OS.dll、XingYu.Logger.dll、XingYu.Core.dll、
                             *.dll.manifest、CEF 运行时（libcef.dll、chrome_elf.dll、*.pak、icudtl.dat、locales\、…）、
                             pkhost.exe、XingYu.Plugin.System.dll（插件运行时；首版，见 docs/PLUGIN-SYSTEM.md）
  WebUI/                     前端资源（由 ui/ 每次构建同步；scheme 根 xyl-app://ui/*）
  Plugins/                   插件目录：<id>\plugin.ini + DLL（首版插件运行时；XYL 首版不内置示例插件）
  Tools/                     authlib-injector.jar（内置认证注入 jar）
  Chromium/                  CEF user-data-dir（原 ChromiumData；首次启动 best-effort 重命名）
.minecraft/                  游戏数据 versions/libraries/assets/instances（保持在 exe 同级不动）
```

> **内嵌运行时（2026-12-30 构建口径）**：`XYL.exe`=111,328,256 B，内嵌 `rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目；deflate ZIP32，资源 RCDATA 101），用于 `XYLData\bin` 缺失时的首次解包；`XYLData/WebUI`、`Tools`、`Config`、`.minecraft` **不在内嵌包内**。正常构建仍产出 `XYLData/bin`；启动时 bin 已存在则直接跳过（不校验/不覆盖/不删除）。**首次缺 bin 自动解包的真机路径尚未执行（留给用户/独立验证）**。
>
> 旧布局（≤v0.1.0：`XY.*.dll` + CEF 运行时 + `ui/` + `authlib-injector.jar` 在 exe 同级）已废弃；**建议 `build.cmd clean` 重建**。构建期清理 target 按白名单删除旧根目录产物，`ChromiumData→Chromium` 做 best-effort 自动重命名，`.minecraft` 不动；详见 `docs/CLIENT-LAYOUT.md` §8。
>
> **插件系统（首版）**：运行时为 out-of-process（每个插件一个 `pkhost.exe` 子进程），宿主嵌入 `XingYu.Plugin.System.dll`（`PkEmbed*` C ABI），插件 DLL 必须导出 `pkPlugin*`；插件放 `XYLData/Plugins/<id>/plugin.ini + dll`。**插件可直接使用 C ABI**：`API.OS`（`xyos_*`，链接 `API.OS.lib`）与 `XingYu.Core`（`xyjson_*`，链接 `XingYu.Core.lib`），公共头 `sdk/plugin/include/xyl_os_c_api.h`、`xyl_json_c_api.h`、`xyl_c_api.h`，ABI 版本 1（`xyos_abi_version`/`xyjson_abi_version`）；SDK staging 见 `build/plugin-sdk`（include + `lib/API.OS.lib`、`lib/XingYu.Core.lib`、README、LICENSE）；`XYL_ROOT_DIR` 由 Main 在启动时设置并由 pkhost/插件继承。`XingYu.CEF.API`/`XingYu.Main`/`XingYu.Plugin.System` 不在插件 C ABI 内；Logger 仍通过 host log 服务。当前 UI 已有“插件”管理页（列表/状态/加载/卸载/重启，经 `/xyl/plugin/list`、`/xyl/plugin/job`、`/xyl/plugin/job/result`；`call` 后端 job 可用但页面未用）；**插件自带页面/通用插件页面 UI、XYL 业务能力宿主桥（启动游戏/账号/服务端）尚未实现**；**首版不提供 CEF 集成**（插件自带 CEF 不在支持范围）。真实 XYL 已加载直接 C ABI 的 hello（日志 `exe_dir=build/out`）、优雅退出、无残留已实测（未启动服务端/游戏）；smoke 22/22。真实 CEF 中插件页点击/滚动、缺 bin 解包、CEF、沙箱、崩溃重启、/MD 与插件自带页面未实测。详见 [docs/PLUGIN-SYSTEM.md](docs/PLUGIN-SYSTEM.md) 与 [sdk/plugin/README.md](sdk/plugin/README.md)。

v2 服务端产物布局（`XingYu-Launcher-Server/build/out/`）：`xyl_server.exe` + `XingYu.*.dll` + 运行时 + `wwwroot/` + `plugins/`（9 包）+ `server.example.json` / `LICENSE` / `README`。

## 2. 构建

```bat
REM 客户端（新布局：根目录只有 XYL.exe；DLL/CEF 在 XYLData\bin、前端在 XYLData\WebUI）
build.cmd
REM 清理 build/ 后重建（旧布局升级务必 clean）
build.cmd clean
```

- **默认不构建旧 C++ 服务端**：`build.cmd` 显式传 `-DXYL_BUILD_SERVER=OFF`，顶层 `CMakeLists.txt` 的默认值也是 `OFF`；仅显式 `-DXYL_BUILD_SERVER=ON` 才构建 `src/server/`（会打印 deprecation 警告，不再推荐）。
- **产物（v2 新布局）**：`build/out/XYL.exe`（根目录唯一产物，不是 `xyl_client.exe`）；`build/out/XYLData/bin/` 下为 `XingYu.Main.dll` / `XingYu.CEF.API.dll` / `XingYu.Logger.dll` / `XingYu.Core.dll` / `API.OS.dll` + 各自 `.manifest` + CEF 运行时（`libcef.dll`、`*.pak`、`locales/` 等）+ 插件运行时 `pkhost.exe` / `XingYu.Plugin.System.dll`；前端在 `XYLData/WebUI/`；内置 jar 在 `XYLData/Tools/authlib-injector.jar`；`XYLData/Plugins/` 为插件目录（`<id>/plugin.ini + dll`，首版插件运行时；XYL 不内置示例插件）。
- **加载链**：`XYL.exe` 不静态链接任何 XYL DLL——`wWinMain` 计算 exe 目录 →（`XYLData\bin` 缺失时先从内嵌 RCDATA 101 解包）→ `SetDllDirectoryW(<exe>\XYLData\bin)` → `LoadLibraryExW(<exe>\XYLData\bin\XingYu.Main.dll, NULL, LOAD_WITH_ALTERED_SEARCH_PATH)` → `GetProcAddress("xylmain_run")` → 调用；CEF 子进程以 `XYL.exe --type=...` 重入同一链。`XYL.exe` 另以 `/MT` 静态链接 zlib 1.3.1（仅解包用，不新增运行时 DLL）。详见 `docs/CLIENT-LAYOUT.md` §2.2。
- **构建与内嵌运行时（2026-12-31 12:58 最终重建，21 目标）**：非 clean `build.cmd` EXIT=0；`build/out/XYL.exe`=111,328,256 B；内嵌 RCDATA 101 与 `build/xyl_rc/rc.zip` 字节一致，`rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目）；`build/out/XingYu.Main.dll`=503,808 B、`API.OS.dll`=185,344 B、`XingYu.Core.dll`=206,336 B、`XingYu.Plugin.System.dll`=570,880 B、`pkhost.exe`=647,680 B、`hello.dll`=264,192 B；`pkhost.exe` 依赖 SHELL32/ADVAPI32/KERNEL32、`XingYu.Plugin.System.dll` 依赖 ADVAPI32/KERNEL32，二者均无 libcef；`Config`/`.minecraft`/`ui` 未改。`wWinMain` 在 `SetDllDirectoryW` 之前对缺失的 `XYLData\bin` 做首次解包（已存在则跳过）；**缺 bin 自动解包真机路径未执行**。
- **插件运行时（首版）**：`src/plugin` 提供 `pkhost.exe`、`XingYu.Plugin.System.dll`、`xyl_pkcommon` 与 hello 样例目标，已接入根构建（`XYLData/bin` 与 rc.zip）；`plugin_hello` 输出到 `build/plugin-samples/plugins/hello/`；公开 SDK staging 到 `build/plugin-sdk`（include/lib/README/LICENSE）。插件可直接链接 `API.OS`/`XingYu.Core` 的 C ABI（`xyos_*`/`xyjson_*`，ABI v1），不再要求“只用 PkEmbed/plugin_api、不得链接 XYL DLL”；`XingYu.CEF.API`/`XingYu.Main`/`XingYu.Plugin.System` 不属于插件 C ABI，Logger 走 host log 服务。当前 UI 插件管理页已实现（列表/加载/卸载/重启）；**不提供 CEF 集成、插件自带页面未做、业务能力宿主桥（启动游戏/账号/服务端）未实现**。详见 [docs/PLUGIN-SYSTEM.md](docs/PLUGIN-SYSTEM.md) 与 `sdk/plugin/README.md`。真实 XYL 已加载直接 C ABI 的 hello、优雅退出、无残留（无服务端/游戏）；smoke 22/22；UI 假 DOM 73/73；真实 CEF 插件页点击/滚动、缺 bin 解包、CEF、沙箱、崩溃重启、/MD、插件自带页面未实测。
- **ui 同步**：独立 ALL 目标 `xyl_ui_sync` 每次 `cmake --build build` 把 `ui/` 同步到 `build/out/XYLData/WebUI/`（不再输出 `build/out/ui/`）；scheme 根为 `XYLData/WebUI`，URL host 仍 `ui`。只改 ui 后无需重新链接 `XYL.exe`。
- **旧布局清理**：构建期 custom target 按白名单删除 `build/out/` 根目录旧产物（旧 `XY*.dll`、`libcef.dll`、`*.pak`、`locales/`、`ui/`、`authlib-injector.jar` 等），避免根目录旧 `libcef.dll` 抢先加载；**绝不删** `.minecraft`、`XYLData/Config`、`XYLData/ChromiumData`、`cache`、`server.log`、`users.json`。旧布局升级请用 `build.cmd clean`。
- **include 路径**：`src/cef/CMakeLists.txt` 已把 `../main` 加入 include（`xyl_app.cpp` 需要 `xyl_host.h`），不再依赖 `build.cmd` 手工设置 `INCLUDE`。
- 构建环境：VS2019 BuildTools（`vcvars64.bat`）+ Windows SDK 10.0.19041.0 + CMake/Ninja（随 VS 安装）。本机 SDK 未在注册表登记时 `build.cmd` 会自动兜底设置 SDK 路径（仅探测到 `where rc` 失败时生效）。
- **v2 服务端构建**：`XingYu-Launcher-Server\build-server.cmd`（Release / win-x64 / self-contained）→ `XingYu-Launcher-Server\build\out\xyl_server.exe`；发布打包用 `XingYu-Launcher-Server\package-server.cmd` 生成 `XYL-Server-v0.2.0.zip` + `.sha256`（白名单/黑名单见服务端 06 §4）。细节见 `XingYu-Launcher-Server/README.md`。
- 旧 `build-server-cs.cmd` / `src/server-cs/` 已 deprecated，不再维护、不推荐使用。

## 2b. 命令行 / 自动化（只读 CLI）

`XYL.exe` 提供只读 CLI：在日志初始化、CEF 子进程分流、单实例互斥与窗口创建**之前**解析并退出；不加载 CEF、不建窗口、不联网、不写运行数据（只读取 exe 路径与 `libcef.dll` 文件版本）。适合安装器探测、排障与自动化采集。**注意**：`XYLData\bin` 缺失时，`XYL.exe` 会在加载 Main 之前先解包内嵌 bin；因此“不写运行数据”只在 bin 已存在时成立（见《内嵌运行时》说明）。

```text
XYL.exe --version       -> stdout: "XYL 0.1.0"（格式 XYL <version>），exit 0
XYL.exe --help          -> stdout: 用法/命令/诊断字段/退出码说明，exit 0
XYL.exe --diagnose      -> stdout: 单行 JSON（字段见下），exit 0
XYL.exe --version extra -> stderr: "XYL: 未知参数: --version" + 简短用法，exit 2
```

`--diagnose` 单行 JSON 字段：

```json
{"clientVersion":"0.1.0","cefVersion":"109.1.18.0","logPath":"<exeDir>\\XYLData\\Config\\logs\\xyl.log","cefLogPath":"<exeDir>\\XYLData\\Config\\cef.log","dataDir":"<exeDir>\\XYLData","exeDir":"<exeDir>"}
```

- `clientVersion` 当前 `0.1.0`；`cefVersion` 从 `<exeDir>\XYLData\bin\libcef.dll` 读取文件版本（读不到为 `unknown`）；`logPath`/`cefLogPath` 与运行期 `/xyl/diag/info` 对齐；`dataDir` = `<exeDir>\XYLData`、`exeDir` = 自身 exe 所在目录（不含末尾分隔符）——字段名与语义不变（新布局下仅 `cefVersion` 的读取路径变化）。
- 未知选项（`-` 或 `/` 开头，含 `--version extra` 这类多参数）→ stderr `XYL: 未知参数: <arg>` + 简短用法，**exit 2**；CEF 子进程的 `--type=...` 参数直接放行；**无参数或非选项参数（如拖入的文件路径）保持原 GUI 行为**。
- 自动化示例（PowerShell）：`$d = & .\XYL.exe --diagnose | ConvertFrom-Json; $d.clientVersion; $d.logPath`。
- 验证：2026-12-25 用本机 `build/out/XYL.exe`（**当时为旧布局**）手跑 `--version` / `--help` / `--diagnose` / `--version extra`，输出符合上述（诊断 JSON 实测值：`clientVersion=0.1.0`、`cefVersion=109.1.18.0`）；**未在真实交互式控制台窗口逐项验证**；GUI 子系统 exe 的退出码在 PowerShell 中未逐位取到（0/2 以实现与 R5 测试记录为准）。**v2 新布局下 `--diagnose` 的 `cefVersion` 改从 `XYLData/bin/libcef.dll` 读取，该路径的 CLI/运行时验证由用户手动执行或待用户验证。**
- 版本号现状：客户端 `0.1.0` 目前**硬编码在三处**——`src/main/xy_main.cpp`（CLI `--version`/`--diagnose` 的 `kClientVersion`）、`src/main/xyl_command.cpp`（`ClientVersionString()`）、`src/main/xyl_launch.cpp`（`launcher_version` 变量）；服务端为 `0.2.0`。**统一版本来源列为 backlog**（见 §7）。

## 3. 运行

**先起 v2 服务端**（默认 `127.0.0.1:7010`，同目录 `server.json` 可改端口 / HTTPS）：

```bat
XingYu-Launcher-Server\build\out\xyl_server.exe
```

首启：无 `server.json` 时用默认配置；无管理员凭据时生成随机口令 → `admin.password`（日志显示一次）。管理台：`http://127.0.0.1:7010/admin`。启用 HTTPS：`xyl_server.exe --gen-cert cert.pfx "<口令>" localhost 127.0.0.1`，再在 `server.json` 配 `https.enabled / certPath / certPassword`（只钉 TLS 1.2）。

**再起客户端**：

```bat
build\out\XYL.exe
```

- 服务端地址填**根地址**（如 `http://127.0.0.1:7010/`）；**不要**带 `/api/yggdrasil/` 后缀（客户端 RPC 会按根地址拼 `/api/v1/...`）。Yggdrasil 前缀由服务端 HTML 上的 ALI 响应头自动发现（`X-Authlib-Injector-API-Location: /api/yggdrasil/`）。
- 流程：输入用户名/密码（未知用户名自动注册）→ 登录 → 选版本 → 启动游戏；首次启动某版本会下载 `client.jar` + libraries + assets，进度与失败重试显示在界面日志/进度卡。
- Java 运行时（自动探测）：`<exe>/runtime/<版本>`、`jre/`、`jdk/`、`JAVA_HOME`、Program Files 下常见 JDK、`PATH`。本机验证 **Liberica JDK 17.0.21.1**（支持 Win7）；MC 1.20.1 需 Java 17，26.x 需 Java 21。
- HTTPS 自签证书需先让系统信任（或改用受信任证书）；客户端走 WinINet 校验，不提供关闭证书校验的开关。
- **客户端运行目录（v2 新布局）**：根目录只有 `XYL.exe`；DLL/CEF 运行时在 `XYLData\bin`、前端在 `XYLData\WebUI`、内置 authlib-injector 在 `XYLData\Tools`、CEF 数据在 `XYLData\Chromium`；配置/日志仍在 `XYLData\Config`，游戏根仍为 exe 同级 `.minecraft`。旧布局升级请 `build.cmd clean`（详见 `docs/CLIENT-LAYOUT.md` §8）。

## 4. 已验证的链路（实测，v1 时期记录）

> 以下链路在 v1 拆分/旧布局时期实测；**v2 新布局（S7）构建已通过；插件运行时首版已做真实 XYL 启动/关闭与 hello 加载实测（无服务端/游戏）**；**完整 GUI/CEF/UI 全流程、缺 bin 首次解包等仍待用户验证**，本节不构成新布局已实测的声明。

```
CEF 窗口 + xyl-app:// 加载 HTML/CSS/JS
  → 登录（Yggdrasil：POST /api/yggdrasil/authserver/authenticate；离线 UUID 恒定，未知用户名自动注册）
  → 拉版本列表（GET /api/v1/meta/versions；数量以运行时清单为准，不写死，随 Mojang 更新变化）
  → 点启动 → WinINet 下载/校验 client.jar + libraries + assets（进度卡；失败重试 3 次；回环直连、非回环走系统代理）
  → 拼装 jvm/game 参数 → CreateProcess 拉起 java
  → MC 1.20.1 进入主菜单（纹理图集全部创建、音效引擎启动）
  → 游戏 stdout 逐行回显到页面日志区
```

> **服务端门禁（R3/R3b 终验，2026-12-25）**：`XingYu-Launcher-Server/tests/` 已入树（旧 A1/A2 脚本副本 + `DIFFS.md` + `README.md` + `baseline/`）。推荐配置（HTTPS + 管理员口令哈希 + 自签证书、临时部署 17010/17011）下，**R3b 终验冷启动一次完成（未 warmup）**：先跑 **A2**（**HTTP 与 HTTPS 均 38 PASS / 0 FAIL**）再跑 **A1**（**465 PASS / 0 FAIL / 3 SKIP**，exit 0；3 条为冻结的导航差异 D-01..D-03）。**E-05（冷启动 HTTPS 自检 5s 超时）已关闭**：自检改为预热 300ms + 单次 10s + 最多重试 1 次，仅 TLS 1.2 成功才通过（冷启动第 1/2 次尝试即通过）。**E-04（干净部署 A1 先跑缺 `Steve`）仍为顺序约定**：先 A2 后 A1（或先 seed 账号），已记 `tests/DIFFS.md` §6/§7。**6 插件管理员 401 已本地化**（`X-XYL-Lang: en`；zh 不变）。发布包 `XYL-Server-v0.2.0.zip` SHA-256 `4aa0138245b11c52d009c2eee13aa58ba4d85bb862446ec593ad75035eae5147` 与 `.sha256` 一致（A4 零例外）；`--gen-cert` 复测 2s 生成并 exit 0。运行方式见 `XingYu-Launcher-Server/tests/README.md` §8。

## 5. 界面：无边框窗口（自绘标题栏）

主窗口样式为 `WS_POPUP | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_CLIPCHILDREN`
（实测 `0x96070000`，**不含 `WS_CAPTION`**），标题栏与窗口按钮全部由页面绘制。

| 操作 | 实现路径 |
|---|---|
| 拖动窗口 | 页面 `mousedown` → RPC `/xyl/window/drag` → `ReleaseCapture()` + `SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)` |
| 双击最大化 | 页面 `dblclick` → RPC `/xyl/window/maximize` |
| 最小化 / 最大化 / 关闭 | RPC `/xyl/window/{minimize,maximize,close}` → `ShowWindow` / `CloseBrowser` |
| 边缘缩放 | 保留系统 `WS_THICKFRAME`（视觉无边框，仅在边缘提供 resize 热区） |

两个实测踩到的点：

1. **`WS_POPUP` 会忽略 `CW_USEDEFAULT`**，窗口会固定落在屏幕左上角 `(0,0)`。
   须用 `SystemParametersInfoW(SPI_GETWORKAREA)` 取工作区后手动居中（修复后实测 `(143,24)`）。
2. **拖动会阻塞 UI 线程**：`SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)` 内部跑系统拖动循环，
   直到用户松开鼠标才返回。因此前端调用 `/xyl/window/drag` **一律不 await**，
   native 侧也先 `callback->Success(...)` 再进入拖动循环。

> 最大化按钮图标随窗口状态切换；系统快捷键 / 双击导致的状态变化由 1.2s 轮询兜底。

## 6. 认证体系：自有 Yggdrasil（`/api/yggdrasil/*`）

v2 服务端在 **`/api/yggdrasil/`** 前缀下实现 Yggdrasil 与 authlib-injector 外置登录（原生 JSON，不套 v1 信封）：

| 端点 | 说明 |
|---|---|
| `GET /api/yggdrasil/`（与 `/api/yggdrasil`） | 元数据；HTML 页面统一带 ALI 头 `X-Authlib-Injector-API-Location: /api/yggdrasil/` |
| `POST /api/yggdrasil/authserver/{authenticate,refresh,validate,invalidate,signout}` | 登录 / 刷新 / 校验 / 失效 / 登出（204 语义按 03 §1.3） |
| `POST /api/yggdrasil/sessionserver/session/minecraft/join`、`GET .../hasJoined`、`GET .../profile/{uuid}` | 进服校验 / 查询（无结果 204） |
| `POST /api/yggdrasil/api/profiles/minecraft` | 按用户名批量查角色 |
| `GET /skins/{uuid}.png` | 皮肤纹理（A 级）；玩家自助上传见 `/api/v1/user/skin`（默认关闭，管理端 `/admin/skinupload` 控制开关与配额） |

- 客户端启动时注入 `-javaagent:<exe>\XYLData\Tools\authlib-injector.jar=<服务端根地址>`（v2 新布局的内置 jar 位置）；界面登录直接调 `/api/yggdrasil/authserver/authenticate`，native 侧缓存 Bearer/accessToken。authlib-injector 若显示 `accountsHost/sessionHost` 为本地代理端口（如 `http://127.0.0.1:64691/...`）属正常现象。
- 账号库与 `/api/v1/auth/*` 共享同一份 `users.json`（离线模式：未知用户名自动注册，离线 UUID 恒定）。
- **兼容性（重要）**：v2 服务端**不提供**旧客户端使用的根路径 `/authserver/*`、`/sessionserver/*`、`/api/profiles/minecraft`（只在 `/api/yggdrasil/` 下提供）。因此 **旧客户端（R1 A1 之前的 0.1.x）与 v2 服务端不兼容**；反过来，旧 C++/C# 服务端没有 `/api/yggdrasil/` 前缀，**新客户端也不兼容旧服务端**。请配套使用 **v2 服务端 + 本源码树构建的新客户端**；按项目约定不新增 `/authserver` 根别名（升级说明：先升级服务端与客户端到同一版本，再切换）。
- **HTTPS**：v2 服务端已支持（`SslStream` 钉死 TLS 1.2，`allowLegacyTls=false` fail-closed；启动后做真实握手自检；`--gen-cert` 生成自签证书）。客户端 RPC 与下载统一走 **WinINet + 系统代理**（回环地址直连）；Win7 的 `winhttp.dll` 6.1.7600 不支持 TLS 1.2，因此不再使用 WinHTTP 路径。A 级 `/api/v1/*` 仍走统一信封，`/api/yggdrasil/*` 为原生 JSON。

## 7. 已知限制 / 未做

- **属性签名**：`properties` 在玩家有皮肤时带 `textures`（皮肤上传 API 已实现，走 v2 `userskin` / `skins`）；但未实现属性数字签名（不带 `signature`，Yggdrasil 规范允许省略）。
- **下载**：① 独立「下载」页已实现（**无需登录**）：版本列表、按版本 id 搜索、仅正式版、已安装标记、预检、版本安装、安装进度与取消（`/xyl/install`、`/xyl/install/cancel`、`/xyl/versions/local`，完成事件 `__xylInstallDone`）。**只做版本安装**（核心文件 `client.jar` + 版本 json；「已安装」= `<id>/<id>.json` 与 `<id>/client.jar` 都存在，不保证 assets 完整），**不做依赖中心 / 资源包 / 模组市场**。② 启动流水线的下载/校验仍有进度卡、失败重试 3 次与取消（`/xyl/launch/cancel`，不杀已启动的游戏进程）；仍为**串行、无断点续传 / 并发**；assets 复用按 `size` 判定，仅在体积未知时校验 sha1（严格模式可切）。
- **版本列表与预检**：游戏页版本选择仍一次性渲染全部条目（数量以运行时 Mojang 清单为准，约 900+），无搜索/虚拟滚动；下载页支持搜索与「仅正式版」，最多显示前 200 条匹配项。**预检已支持**：选中版本时 dry-run 解析版本 JSON（`GET /api/v1/meta/version/{id}`）——缺 `arguments.game` 的旧版（1.13 之前）与 26.x 判为不可用，版本项标 blocked、禁用「开始游戏」，结果按 id 缓存；1.20.1 等正常版本不受影响。旧版与 26.x 仍**未真正支持**（预检只避免点后才发现失败）。
- **UI**：五区均已实现——**游戏 / 下载 / 服务器 / 设置 / 更多**。**下载页**见上。**服务器页**：本地 `XYLData/Config/servers.json` 列表（≤50 条；name/host/port/favorite；`host:port` 去重、host 不区分大小写），Minecraft Java 1.7+ 直连 SLP 检测（2s，无 SRV/legacy/Query/RCON）、「全部检测」、行内两步确认删除；**一键进服**需登录且已选可用版本，经 `/xyl/launch` 的 `joinServer`/`joinPort` 追加 `--server`/`--port`，**不写游戏 `servers.dat`**。**设置页**保留服务端地址、主题、字体缩放、界面语言，新增「数据与目录」（配置/游戏/日志目录及打开按钮）、「游戏启动」摘要（Java/内存/分辨率）、「网络与下载（当前行为）」只读说明（无下载源/代理开关）。**更多页**保留诊断（客户端/CEF 版本、服务端 health 版本、日志路径、打开日志目录、复制诊断信息、刷新），新增「关于」与配置/游戏目录快捷打开；**无更新检查、无反馈入口、无诊断 zip**。日志区**最多保留约 2000 行**（超出移除最旧、保留 1800 行）；状态点约 30s 静默刷新（单 timer 防叠跑）。**无障碍**已支持：skip link、`:focus-visible`、`aria-label`/`role`、`aria-live`、进度条 `role=progressbar`。少量日志/退出码/WinINet 证书错误仍为中文（CEF locale 固定 zh-CN）。
- **HTTPS / A2 客户端网络**：服务端 TLS 1.2；自签证书需先让 Windows 信任（或改用受信任证书）。客户端 RPC 与下载统一走 **WinINet + 系统代理**（回环直连）；证书不受信任/握手失败会给出可读错误，**不提供关闭证书校验的开关**；非回环明文 `http://` 在保存/连接时有安全警告。
- **版本号**：客户端 CMake 项目版本仍为 0.1.0，服务端为 0.2.0，尚无统一版本来源。**已知硬编码三处**：`src/main/xy_main.cpp`（CLI `kClientVersion`）、`src/main/xyl_command.cpp`（`ClientVersionString`）、`src/main/xyl_launch.cpp`（`launcher_version`）均为 `0.1.0`；统一版本来源（单一常量/构建注入）列为 backlog。
- **多副本**：单实例互斥按 exe 目录 + 用户名区分；**多副本误杀已修（R2-B1）**——退出清理不再按映像名杀全部 `XYL.exe`，只终止从自身 PID 扩展出的后代中与当前 exe 同映像的进程（保留清理本副本 CEF 子进程，不误杀其它目录副本与 java 游戏进程）。
- 旧客户端 / 旧服务端不兼容（见 §6）。
- **客户端第一版验证边界（2026-12-29）**：`build.cmd` 构建通过（exit 0）；下载/服务器/设置/更多四页 UI 假 DOM 自测复跑 **53/53** 通过（此前回报 49/49 为旧脚本口径）；**真实 GUI 点击、一键进服连接真实服务器与缺 bin 首次解包未实测**（运行测试留给用户）。本节页面/能力按源码与该自测口径记录，不构成真机通过声明。

## 8. 关键环境事实（务必知道）

| 项 | 值 |
|---|---|
| 系统 | Windows 7 SP1 (NT 6.1.7601) x64 |
| winhttp.dll | 6.1.7600 — **不支持 TLS 1.2**；客户端 RPC/下载统一走 **WinINet**（系统代理；回环直连） |
| HTTPS | v2 服务端支持（SslStream 钉 TLS 1.2；`--gen-cert` 自签，需系统信任；`allowLegacyTls=false` fail-closed；启动后真实握手自检：预热 300ms/单次 10s/最多 2 次尝试，仅 TLS 1.2 成功才通过） |
| CEF | 109.1.18（Chromium 109.0.5414.120），Release only |
| 服务端 | .NET 10.0.404，self-contained win-x64；`XingYu-Launcher-Server/build/out/xyl_server.exe`（v0.2.0） |

详见 `docs/PITFALLS.md`。