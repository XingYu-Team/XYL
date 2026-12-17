# XYL — 网络版 Minecraft 启动器

C++17 / MSVC2019 / CMake+Ninja / CEF 109。分为**服务端**与**客户端**两端，
客户端是 CEF 承载的 HTML 界面（自定义 scheme `xyl-app://`），服务端负责登录与元数据。

> 目标环境：**Windows 7 SP1 x64**（本机实测环境）
> 构建产物只支持 Release：CEF 分发包缺 `Debug/libcef.lib`。

## 公开须知（必读）

本项目是**个人自用的 Minecraft 风格启动器 + 面板**实现，分服务端与客户端两端。
完整文档（构建、协议、部署、踩坑记录）见 **`XingYu-Team/XYL` 的 Wiki**：<https://github.com/XingYu-Team/XYL/wiki>

- **安全第一条：首次启动必须立刻修改管理员口令。**
  代码中存在**出厂默认口令 `adminpw-test`**（`src/server-cs/FeatureSecurity.cs` 中的
  `FactoryPassword`，它是"未改密告警"的比对基准）。部署到任何可被他人访问的地址前
  **务必**改掉，否则任何人都能用它登录面板。
- **面板默认只监听 `127.0.0.1`。** 若要对外提供服务，必须在其前面加 HTTPS 反向代理
  （见 Wiki 的 *Security & Deployment* 页）。
- **第三方组件**：`third_party/authlib-injector.jar` 为独立的第三方项目，遵循其自带的
  **AGPLv3**（GNU Affero GPL v3）许可证（见 jar 内 `META-INF/licenses/`）。本项目仅将其作为**可选运行时组件**
  原样分发，不修改其源码；本项目自身代码按 **BSD-3-Clause** 授权（见 [LICENSE](LICENSE)）。
- 本项目**不提供任何游戏资源**，也不**包含任何 Minecraft 版权文件**；运行所需的
  jar / libraries / assets 由使用者自行从官方渠道获取。

---

## 1. 目录结构

```
CMakeLists.txt            顶层构建（定位 CEF、统一输出到 build/out）
build.cmd                 一键构建（自带 vcvars64 + Ninja/CMake 路径）
build-server-cs.cmd       C# 服务端构建
docs/
  API.md                  服务端 ↔ 客户端协议契约（唯一权威）
  PITFALLS.md             本项目踩过的坑与根因（务必先读）
  CLIENT-LAYOUT.md        客户端模块拆分设计
src/
  shared/xyl_export.h     跨模块导出/导入宏
  api/                    API.OS.dll   —— Win32 封装（路径/文件/哈希/WinINet/WinHTTP）
  logger/                 XY.Logger.dll —— 分级日志（控制台 Unicode 直写 + UTF-8 文件）
  core/                   XY.Core.dll  —— XY::String + 自实现 JSON DOM（xyjson_* C 接口）
  cef/                    XY.CEF.API.dll —— CEF 封装（app/client/scheme/rpc + 窗口控制）
                          ★ 唯一链接 libcef_dll_wrapper 的模块
  main/                   XY.Main.dll  —— 业务编排（无边框窗口、启动器、MC 依赖与启动）
  client/                 XYL.exe      —— 极薄入口壳（只有 wWinMain）
  server/                 C++ 服务端（零第三方依赖，含 Yggdrasil）
  server-cs/              C# 服务端（ASP.NET Core，契约与 C++ 版一致）
ui/                       前端：index.html / style.css / app.js
third_party/              authlib-injector.jar
CEF-109-Windows64/        CEF 二进制分发（x64，Release）
```

### 客户端产物布局

```
XYL.exe              86 KB    入口壳
XY.Main.dll         240 KB    业务编排
XY.CEF.API.dll      575 KB    CEF 封装（唯一持有 wrapper）
XY.Logger.dll       276 KB    日志
XY.Core.dll         202 KB    JSON + String
API.OS.dll          159 KB    系统封装
XYLData/
  Config/                     配置 + logs/xyl.log
  ChromiumData/               CEF user-data-dir
.minecraft/                   游戏数据（versions/libraries/assets/instances）
ui/                          前端资源
authlib-injector.jar         认证注入
<CEF 运行时…>                libcef.dll / *.pak / locales
```

## 2. 构建

```bat
build.cmd            :: 全量构建（客户端 + 服务端）
build.cmd clean      :: 清理后重建
```

产物：
- `build/out/xyl_client.exe`（含 CEF 运行时与 ui/ 资源）
- `build-server/out/xyl_server.exe`（由 `-DXYL_BUILD_CLIENT=OFF` 独立构建）

## 3. 运行

**先起服务端**（默认 `127.0.0.1:7010`，可用同目录 `server.json` 改端口）：

```bat
build-server\out\xyl_server.exe
```

**再起客户端**：

```bat
build\out\xyl_client.exe
```

界面流程：输入用户名/密码（首次自动注册）→ 登录 → 选版本 → 启动游戏。
首次启动某版本会下载 `client.jar` + libraries + assets，日志实时显示在界面日志区。

### Java 运行时

放在以下任一位置（客户端自动探测）：
- `build/out/runtime/jdk-17/bin/java.exe`（推荐，正式布局）
- `build/out/testdata/jdk17/jdk-17.0.21.1-full/bin/java.exe`（开发期）

本机验证使用的是 **Liberica JDK 17.0.21.1**（官方支持 Windows 7）。
注意：MC 1.20.1 要求 Java 17；更新的版本（如 26.x）要求 Java 21，需要另外准备运行时。

## 4. 已验证的链路（实测）

```
CEF 窗口 + xyl-app:// 加载 HTML/CSS/JS
  → 页面 xylRpc 通道就绪（视口 1064x642，body 正常布局）
  → 登录（服务端自动注册，离线 UUID 恒定）
  → 拉版本列表（929 条，url 已重写指向本地服务端）
  → 点启动 → 下载/校验 client.jar + 64 库 + 3600 个 asset objects
  → 拼装 jvm/game 参数 → CreateProcess 拉起 java
  → MC 1.20.1 进入主菜单（纹理图集全部创建、音效引擎启动）
  → 游戏 stdout 逐行回显到页面日志区
```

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

> 已知小瑕疵：最大化后标题栏的 `□` 图标不会切换成"还原"态。
> 需要的话可用 `/xyl/window/state` 轮询或让 maximize 响应里的 `maximized` 字段驱动图标切换。

## 6. 认证体系：自有 Yggdrasil（不依赖 Mojang）

1. **服务端**实现 Yggdrasil API：`GET /`（元数据）、`/authserver/{authenticate,refresh,validate,invalidate,signout}`、`/sessionserver/session/minecraft/{join,profile/{uuid},hasJoined}`、`/api/profiles/minecraft`
2. **客户端**启动时注入 `-javaagent:authlib-injector.jar=http://127.0.0.1:7010/`
3. **authlib-injector** 在 premain 阶段用 ASM 改写 authlib 字节码，把认证地址指向本地服务端

实测结果：
```
authHost='http://127.0.0.1:7010/authserver'     ← 原为 https://authserver.mojang.com
原先的 Failed to verify authentication / Status: 401 完全消失
```

> `accountsHost / sessionHost / servicesHost` 会显示为 `http://127.0.0.1:64691/...`，
> 那是 authlib-injector 自带的本地代理端口，属正常现象。

> 局限：本项目使用 **HTTP**（injector 会警告 INSECURE），仅限本机联调；
> 对外部署必须换 HTTPS，并在 `server.json` 之外另行配置证书。

## 7. 已知限制 / 未做

- 材质（皮肤/披风）上传 API、角色属性数字签名（`signaturePublickey`）未实现，`properties` 恒为 `[]`
- 下载为**串行**、无断点续传、无并发；大文件中途失败需重头再来。
- 未做 assets 的增量更新判断（只按文件是否存在跳过，不比对 sha1）。
- 服务端无 TLS，仅绑定 127.0.0.1；不适合直接对外暴露。
- 版本列表不再裁剪（929 条），下拉框较长，后续应加搜索/筛选。
- 新版 MC（26.x）的 asset index 结构与本实现不兼容（实测解析失败），
  且需要 Java 21，暂不支持。

## 8. 关键环境事实（务必知道）

| 项 | 值 |
|---|---|
| 系统 | Windows 7 SP1 (NT 6.1.7601) x64 |
| winhttp.dll | 6.1.7600 — **不支持 TLS 1.2** |
| HTTPS 方案 | 客户端用 **WinINet**；服务端用 WinHTTP **http 回退** |
| CEF | 109.1.18（Chromium 109.0.5414.120），Release only |

详见 `docs/PITFALLS.md`。
