# Getting Started

> **服务端权威入口（v2）**：`XingYu-Launcher-Server/`（.NET 10、自研 Web 层 + 运行时插件，v0.2.0）。
> 旧 C# 服务端（`src/server-cs/`、`build-server-cs.cmd`）与旧 C++ 服务端（`src/server/`）**已 deprecated**，本文不再作为部署入口。
> v2 架构与契约基线：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md`；构建/发布细节：`XingYu-Launcher-Server/README.md`。

## 环境要求

| 项 | 要求 | 说明 |
|---|---|---|
| 操作系统 | Windows 7 SP1 x64 起 | 开发与验证环境就是 Win7 SP1，更老的系统未测 |
| .NET SDK | 10.0.x（**仅构建 v2 服务端需要**） | 自包含与 FDD **构建都用** `D:\Backup\dotnet`（**不在 PATH**；FDD 不要求 x64 SDK，关键参数 `-r win-x64`）；FDD **运行**需 x64 .NET 10 runtime（本机 `D:\Backup\dotnet-x64` 的 host/shared；其 SDK/packs 本机损坏、不可构建）；运行自包含产物**不需要** `DOTNET_ROOT` |
| MSVC | Visual Studio 2019 BuildTools（14.29.x） | 提供 `cl.exe` / `cmake.exe` / `ninja.exe`，都不在 PATH |
| CEF | 109.1.18 x64（Release-only） | 需自行放置到 `CEF-109-Windows64/`，不入库（太大） |
| JDK | 17（Liberica 可用） | Win7 上只有 **Liberica JDK 17** 实测可用；标准 Temurin 17 不行 |

> CEF SDK 与 `testdata/`（含 JDK）都在 `.gitignore` 里，克隆后需要自己放。

## 构建服务端（v2）

```bat
cd XingYu-Launcher-Server
REM 默认：自包含 win-x64（宿主 + 9 插件）-> build\out（发布用）
build-server.cmd
REM 先删整个 build\ 再自包含全量
build-server.cmd clean
REM FDD win-x64（同一 SDK + -r win-x64）-> build\out-fdd（开发/多开）
build-server.cmd fdd
REM 先删整个 build\ 再 FDD
build-server.cmd fdd clean
```

- **默认产物**：`XingYu-Launcher-Server\build\out\xyl_server.exe`（自包含 .NET 运行时）+ `XingYu.*.dll` + `wwwroot\` + `plugins\`（9 包：`platform` / `panelcore` / `feat.*`）；`build\out` 是**唯一发布形态**。
- **FDD 产物**（`build\out-fdd\`）：x64 apphost `xyl_server.exe`（**由 `-r win-x64` 决定**，不是由 SDK 宿主架构决定）+ `xyl_server.dll` + framework 型 `runtimeconfig.json`（`framework`，无 `includedFrameworks`）+ `deps.json` + `XingYu.*.dll` + `wwwroot\`/`plugins\`（9 包）/资产；**无** app-local `hostfxr.dll`/`hostpolicy.dll`/`coreclr.dll`/`clrjit.dll`/`System.Private.CoreLib.dll`。**FDD 构建同样用 `D:\Backup\dotnet`（不要求 x64 SDK）**；不是发布形态。**本机环境事实**：`D:\Backup\dotnet-x64` 的 SDK/packs 多文件为全 NUL（损坏、不能构建），host/shared 完好可作 x64 运行 host；不带 `-r win-x64` 的 FDD 构建会产生 x86 apphost（现 `bin\Release\net10.0\xyl_server.exe` 即 x86，守卫会拒绝）——这是 RID 选择，不是所有机器必然。
- **参数/隔离**：`clean fdd` 不接受；其它未知参数打印 usage 后非零退出；两种形态输出互不写入；非 clean 的 FDD 构建会先清 `build\out-fdd`，但不删 `build\out`/`build\package`；`clean` 会删整个 `build\`（含 `build\package`，注意备份）。
- **⚠️ 数据丢失提醒**：FDD 非 clean 构建会先清空 `build\out-fdd`（包括运行后生成的 `server.json` / `admin.password` / `users.json` / `skins/` / `backups/` / `cache/` 等所有数据）；请先备份，或把实例数据与构建输出分离。详见 `XingYu-Launcher-Server/README.md`。
- 脚本每次 publish 失败自动重试至多 3 次：构建机（Win7）偶发 `Fatal error. Internal CLR error. (0x80131506)`，重试即可。
- 构建机访问 `api.nuget.org` TLS 握手失败，脚本默认用华为云 NuGet 镜像 `https://repo.huaweicloud.com/repository/nuget/v3/index.json`；可用环境变量 `XYL_NUGET_SOURCE=<url>` 覆盖（`default` = 走机器配置的源）。
- `plugins\` 里各插件 `manifest.json` 的 `sha256` 由脚本按 `Main.dll` 回填（64 位小写 hex）；形态 1/3 的旁路 `.sha256` 由打包环节生成。
- 发布打包：`package-server.cmd` 按 06 §4 白名单/黑名单产出 `XYL-Server-v0.2.0.zip` + `.sha256`（排除 `server.json`/`admin.password`/`plugins-state.json`/`*.log` 等运行态与密钥文件）。

## 运行服务端（v2）

```bat
XingYu-Launcher-Server\build\out\xyl_server.exe
```

- **自包含产物，无需 `DOTNET_ROOT`**；直接运行 `xyl_server.exe`，**不要用 dotnet 运行自包含的 `xyl_server.dll`**（.NET Host 会拒绝自包含/混搭启动，不是应用层问题）；默认监听 `127.0.0.1:7010`（HTTP），可选 `7011`（HTTPS，只钉 TLS 1.2）。数据文件与 exe 同目录。
- **FDD 运行**（仅开发/多开；运行测试留给用户）：`D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll` 或 `build\out-fdd\xyl_server.exe`（需能被解析到的 x64 .NET 10 runtime；必要时 `set DOTNET_ROOT=D:\Backup\dotnet-x64`）。**不要混放 FDD 与自包含文件**：FDD 目录出现 app-local 运行时文件、自包含经 dotnet host 启动、非 x64 进程，启动守卫会向 stderr 报中文原因并以**退出码 2** 退出（不启动服务）；合法 x64 自包含 apphost 与干净 x64 FDD 放行。详见 [Server](Server)「构建形态与启动守卫（FDD / 自包含）」/ `XingYu-Launcher-Server/README.md`。
- **没有出厂口令**：首次启动若 `server.json` 未配置 `adminPassword`/`adminPasswordFile`，会生成随机管理员口令，写入 `admin.password` 并**只在控制台显示一次**（不进日志文件）。管理台：`http://127.0.0.1:7010/admin`（管理员在 `/admin` 登录卡片登录；`/auth/login` 是玩家登录）。
- 启用 HTTPS：`xyl_server.exe --gen-cert cert.pfx "<口令>" localhost 127.0.0.1`，再在 `server.json` 配 `https.enabled / certPath / certPassword`（`allowLegacyTls` 默认 `false`，fail-closed）。
- 启动时装载 `plugins\` 下 9 个插件：T1/T2（platform/panelcore）缺失或损坏 = 启动失败；T3 缺失/损坏 = 跳过 + ERROR；**A 级属主（feat.content / feat.tools / feat.admin）缺包/损坏/对应 A 级路由缺失 = 启动失败**。插件操作面：`/admin/plugins`、`XingYu>` 控制台、`/api/v1/admin/plugins/{reload,enable,disable}`（v1 仅 T3 可启停重载）。
- 启动日志应能看到（示例）：

```text
首次启动：已生成随机管理员口令（口令仅本次显示，请立即妥善保存）
管理台已启用: /admin（管理员令牌有效期 120 分钟，凭据来源=generated）
插件装载完成: 9 个已装载
xyl_server 就绪，监听 127.0.0.1:7010
```

> 旧 C# 服务端的 `build-server-cs` / `DOTNET_ROOT` / 出厂口令 `adminpw-test` 说明已归档到 [HANDOFF](../HANDOFF.md)（历史材料，不再适用）。旧 C++ 服务端 `src/server/` 默认不构建、不再与新客户端配套。

## 构建客户端

```bat
build.cmd
```

产物在 `build\out\`（**v2 新布局**，设计权威见 `docs/CLIENT-LAYOUT.md`）：

| 产物（相对 `build\out\`） | 作用 |
|---|---|
| `XYL.exe`（根目录唯一产物） | 薄壳，不含 CEF；运行时加载 `XYLData\bin\XingYu.Main.dll`（CEF 子进程 `--type=` 同链）；另内嵌 `XYLData\bin` 全部文件（RCDATA 101；当前 30 条目），`bin` 缺失时启动前解包（见下） |
| `XYLData\bin\XingYu.Main.dll` | 窗口、`/xyl/*` 命令、启动流程、版本解析、只读 CLI |
| `XYLData\bin\XingYu.CEF.API.dll` | 唯一链接 `libcef_dll_wrapper` 的模块 |
| `XYLData\bin\XingYu.Core.dll` | JSON、`XY::String` |
| `XYLData\bin\XingYu.Logger.dll` | 分级日志 + 轮转 |
| `XYLData\bin\API.OS.dll` | 路径/配置/网络/哈希等系统能力（名字不变，位置移到 bin） |
| `XYLData\bin\pkhost.exe`、`XingYu.Plugin.System.dll` | 首版插件运行时（out-of-process，每插件一个 `pkhost.exe`；无 CEF；C ABI `pkPlugin*`/`PkEmbed*`；详见 `docs/PLUGIN-SYSTEM.md`） |
| `XYLData\bin\` 其余 | CEF 运行时（`libcef.dll`、`*.pak`、`icudtl.dat`、`locales\` 等）+ `*.dll.manifest` |
| `XYLData\WebUI\` | 前端（`xyl_ui_sync` 同步 `ui/` → `XYLData/WebUI`；scheme 根，host 仍 `ui`） |
| `XYLData\Tools\authlib-injector.jar` | 内置认证注入 jar |
| `XYLData\Plugins\` | 插件目录：`<id>\plugin.ini + dll`（首版插件运行时；XYL 不内置示例插件） |
| `XYLData\Config\`、`XYLData\Chromium\`、`.minecraft\` | 配置/日志、CEF 数据（原 ChromiumData）、游戏根（保持在 exe 同级） |

> **内嵌运行时（2026-12-31 12:58 最终重建）**：`XYL.exe`=111,328,256 B，内嵌 `build/xyl_rc/rc.zip`=111,139,590 B（`XYLData/bin` 根 28 文件 + `locales` 2 个 pak = 30 条目；deflate ZIP32，RCDATA 101），`XYLData\bin` 缺失时在加载 Main 之前解包；**`WebUI`/`Tools`/`Config`/`.minecraft` 不在包内，当前不是完整单文件分发**；真实缺 bin 解包未实测（留给用户/独立验证）。详见 `docs/CLIENT-LAYOUT.md` §1/§6。
> **改了 `ui/` 记得重新构建**：`ui/` 由独立 ALL 目标 `xyl_ui_sync` 复制到 `build\out\XYLData\WebUI`（每次 `cmake --build` 都会同步；只改 ui 无需重新链接 `XYL.exe`，但不要指望不构建就生效）。
> **旧布局升级**（≤v0.1.0：`XY.*.dll`/CEF 运行时/`ui/` 在 exe 同级）：用 `build.cmd clean` 重建；构建期会白名单清理旧根目录产物，`ChromiumData` 自动 best-effort 改名为 `Chromium`，`.minecraft` 不动（详见 `docs/CLIENT-LAYOUT.md` §8）。

## 目录布局

```text
XYL/                        源码
├─ XingYu-Launcher-Server/  **v2 服务端（权威入口）**：.NET 10 宿主 + 9 个运行时插件 + build-server.cmd / package-server.cmd
├─ ui/                      面板 UI（index.html / app.js / style.css / i18n/）
├─ src/
│  ├─ client/               入口壳、公共头
│  ├─ main/                 窗口 / 命令 / 启动 / 版本
│  ├─ cef/                  CEF 装配、协议、RPC、页面自测脚本
│  ├─ core/                 XY::String、JSON
│  ├─ api/                  系统能力（路径/配置/WinINet/哈希）
│  ├─ logger/               日志
│  ├─ server/               [deprecated] 旧 C++ 服务端（0.1.0，默认不构建）
│  └─ server-cs/            [deprecated] 旧 C# 服务端（ASP.NET Core，不再维护；归档见 HANDOFF）
├─ docs/                    契约与踩坑（本 Wiki 的源）
├─ third_party/             authlib-injector.jar、zlib/（zlib 1.3.1，静态链接，见 LICENSE）
└─ build/、XingYu-Launcher-Server/build/   构建产物（不入库）

<v2 服务端 exe 目录>/
├─ xyl_server.exe / XingYu.*.dll / 运行时文件
├─ wwwroot/                 面板静态资产（panel.css / panel.js / 共享 partial）
├─ plugins/                 9 个插件包（manifest.json + Main.dll + pages/ + lib/）
├─ server.json              （可选）配置；缺失 = 默认 + 首启随机口令
├─ admin.password / cert.pfx / server-*.log（运行后生成）
└─ users.json / skins.json / backups/ / cache/ / audit.jsonl / plugins-state.json …（04 §2）

<客户端 exe 目录>/
├─ XYL.exe                  根目录唯一构建产物（薄壳 + 内嵌 bin 的 rc.zip/RCDATA 101）
├─ XYLData/
│  ├─ Config/               client.json / server.txt / logs/（xyl.log、cef.log）
│  ├─ bin/                  XingYu.*.dll、API.OS.dll、*.manifest、CEF 运行时（libcef.dll/locales/…）、pkhost.exe、XingYu.Plugin.System.dll
│  ├─ WebUI/                前端（ui/ 同步产物）
│  ├─ Tools/                authlib-injector.jar
│  ├─ Plugins/              插件目录（<id>/plugin.ini + dll；首版插件运行时）
│  └─ Chromium/             CEF user-data-dir（原 ChromiumData，best-effort 重命名）
└─ .minecraft/              游戏根（versions / assets / libraries / instances；保持在 exe 同级）
```

## 首次跑通的最短路径

1. 构建并起 v2 服务端（`XingYu-Launcher-Server\build-server.cmd` → `build\out\xyl_server.exe`，默认 7010）
2. 起客户端（`build.cmd` → `build\out\XYL.exe`）→ 登录（服务端"用户名不存在即自动注册"）
3. 选版本 → 开始游戏 → 日志里应出现 `Setting user` / `Sound engine` / `atlas/blocks.png-atlas`
4. MC 的 `authHost` 应指向 `http://127.0.0.1:7010/api/yggdrasil/authserver`

登录页的地址栏只需要填**服务端根地址**，authlib-injector 会通过 ALI 响应头自动发现 `/api/yggdrasil/` 前缀。
**旧服务端（根路径 `/authserver/*`）与 v2 服务端不兼容；v2 服务端也没有根路径别名**——请配套使用 v2 服务端 + 当前源码树的新客户端。

## 下一步

- 装好了想配置：见 [Server](Server)（`server.json` 全部字段、插件与运行数据）
- 要给别人用：**先读** [Security & Deployment](Security-and-Deployment)
- 起不来：见 [Troubleshooting](Troubleshooting)
- 想加功能：见 [Development](Development)（v2 插件开发）
