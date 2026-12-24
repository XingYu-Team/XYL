# XYL Server v1（XingYu-Launcher-Server）

XYL Server 推倒重写后的源码树：**最小宿主 + 自研 Web 层 + 运行时插件**（设计基线 v1，见 `D:\Backup\Docs\XingYu-Launcher\server\00-goals.md` … `07-migration.md`）。
宿主零业务、业务全部在 `plugins\`（9 个运行时插件包）；不引用 ASP.NET Core / Kestrel（D5）。

> **现状（2026-12-24）**：v1 代码已全部落盘（10 个系统/框架工程（含 App）+ 9 个运行时插件包 + 1 个 wwwroot 静态资产）；`build-server.cmd` 全量构建通过并产出可自包含运行的 `build/out/`（`xyl_server.exe` + 9 插件包）；正式产物已冒烟：9 包全部 `loaded`、`/api/v1/admin/features` 返回 37 条、`/api/v1/admin/plugins` 返回 9 条（记录见 `gaps/T08.md` §3b）。设计文档已按实现回填（`D:\Backup\Docs\XingYu-Launcher\server\00–07`）。未完成项/已知缺口见本文末「已知缺口」与 `gaps/Txx.md`。

## 工程（19 个，全部入 `XingYu.Server.sln`）

| 工程 | 程序集 | 命名空间 | 引用 |
|---|---|---|---|
| XingYu.SDK | XingYu.SDK | XingYu.Sdk | —（纯契约） |
| XingYu.Core.SDK | XingYu.Core.SDK | XingYu.Core.Sdk | SDK |
| XingYu.Web.Server.Core | XingYu.Web.Server.Core | XingYu.Web.Server.Core | SDK、Core.SDK |
| XingYu.Web.Server | XingYu.Web.Server | XingYu.Web.Server | Web.Server.Core、SDK |
| XingYu.Plugin.System | XingYu.Plugin.System | XingYu.PluginSystem | SDK、Core.SDK（命令/任务以 SDK 接口 `ICommandRegistry`/`ITaskScheduler` 由 App 注入） |
| XingYu.Command.System | XingYu.Command.System | XingYu.Commands | Web.Server、SDK、Core.SDK |
| XingYu.Console | XingYu.Console | XingYu.Console | Command.System、SDK |
| XingYu.Down.mgr | XingYu.Down.mgr | XingYu.Downloads | Web.Server、SDK、Core.SDK |
| XingYu.Task.System | XingYu.Task.System | XingYu.Tasks | Web.Server、SDK、Core.SDK |
| XingYu.Server.App | **xyl_server**（exe） | XingYu.Server.App | 以上全部系统工程 |
| XingYu.Plugin.Platform（id `platform`） | **Main** | XingYu.Plugins.Platform | 仅 SDK |
| XingYu.Plugin.PanelCore（id `panelcore`） | **Main** | XingYu.Plugins.PanelCore | 仅 SDK |
| XingYu.Plugin.Feat.Admin（id `feat.admin`） | **Main** | XingYu.Plugins.Feat.Admin | 仅 SDK |
| XingYu.Plugin.Feat.Security（id `feat.security`） | **Main** | XingYu.Plugins.Feat.Security | 仅 SDK |
| XingYu.Plugin.Feat.Data（id `feat.data`） | **Main** | XingYu.Plugins.Feat.Data | 仅 SDK |
| XingYu.Plugin.Feat.Content（id `feat.content`） | **Main** | XingYu.Plugins.Feat.Content | 仅 SDK |
| XingYu.Plugin.Feat.Observe（id `feat.observe`） | **Main** | XingYu.Plugins.Feat.Observe | 仅 SDK |
| XingYu.Plugin.Feat.Ops（id `feat.ops`） | **Main** | XingYu.Plugins.Feat.Ops | 仅 SDK |
| XingYu.Plugin.Feat.Tools（id `feat.tools`） | **Main** | XingYu.Plugins.Feat.Tools | 仅 SDK |

- `XingYu.Web.wwwroot/` 是静态资产（无 csproj），不属 19 个工程；发布时拷到产物根 `wwwroot\`。
- 全局属性在 `Directory.Build.props`：`net10.0`、`ImplicitUsings=enable`、`Nullable=disable`、`LangVersion=latest`、`InvariantGlobalization=true`（Win7 无 ICU）。
- 插件工程程序集名固定 `Main`，`manifest.json` / `pages/` / `lib/` 随构建输出；其 SDK 引用设 `Private=false`，`plugins\<id>\` 里**不**携带 `XingYu.SDK.dll`（由宿主默认 ALC 提供）。
- 依赖方向（与 csproj 一致，详见 01 §1/§8）：`XingYu.Web.Server` 只引用 `Web.Server.Core` + `SDK`（**不依赖** Down.mgr/Task.System）；`Down.mgr` 只以 SDK 的 `IMetaDownloader` 提供网络原语、`Task.System` 以 `ITaskScheduler` 提供调度，均由 App 构造并注入（`cache/` 由 platform 经 `IStore` 自管）。

## 构建

前置：`.NET 10.0.404` 位于 `D:\Backup\dotnet`；自包含发布需要 `Microsoft.NETCore.App.Runtime.win-x64` 运行时包（本机 `packs\` 未预置，首次发布时从 NuGet 源拉取）；sha256 回填用 Windows PowerShell（2.0 兼容）。

> 本构建机（Win7）访问 `api.nuget.org` 时 TLS 握手失败（NU1301 / unexpected EOF），脚本默认改用已验证可用的华为云 NuGet 镜像 `https://repo.huaweicloud.com/repository/nuget/v3/index.json`；可用环境变量 `XYL_NUGET_SOURCE=<url>` 覆盖，设为 `default` 则走机器配置的源。win-x64 自包含发布已用等价 scratch 工程实测通过（192 文件 / 约 80MB，产物可运行）。

```cmd
build-server.cmd          REM 全量：宿主 + 9 插件 -> build\out
build-server.cmd clean    REM 先删 build\ 再全量
```

> `DOTNET_CLI_HOME` 指向 `.scratch\dotnet-home`（构建机 CLI home + NuGet 缓存，实跑后约 322MB；含已下载的 win-x64 runtime pack，后续 clean 可复用；已 gitignore）。
>
> 脚本必须保持 **ASCII-only + CRLF** 行尾：cmd.exe 在 LF-only 的 .cmd 里找不到 `:label`（T01 已实测：`call :buildplugin` 报 “cannot find the batch label”），且 echo 里未转义的 `<`/`>` 会被当作重定向。

脚本行为（继承 D7）：

1. `dotnet publish XingYu.Server.App -c Release -r win-x64 --self-contained true -o build\out`（**目录模式**，不启用单文件；`xyl_server.exe` + `XingYu.*.dll` + 运行时同目录）。
2. 拷贝 `XingYu.Web.wwwroot\` -> `build\out\wwwroot\`。
3. 每个插件 `dotnet publish -c Release -o build\plugins-src\<id>`，再把 `Main.dll` + `manifest.json` + `pages/` + 其余 dll（`lib/`）拷到 `build\out\plugins\<id>\`；随后用 PowerShell 把 `manifest.json` 的 `sha256` 填成 `Main.dll` 的 SHA-256（64 位小写 hex，UTF-8 无 BOM）。
4. 每次 publish 失败重试至多 3 次、间隔 2s（Win7 构建机偶发 `0x80131506` 内部 CLR 错误，D7）。
5. `clean` 之外不清理 `build\out` 残留；发布前建议 `clean`，并按 06 §4 白名单打包。

> 形态 3（`.zip` / `.tar.gz`）整包旁路文件 `<包文件名>.sha256` 与形态 1 的 `<dll 文件名>.sha256` 由打包环节生成；本脚本只产出形态 2 目录，故只回填 `manifest.json` 的 sha256。

## 产物布局（`build\out\`）

```text
build/out/
├── xyl_server.exe            # 主进程（self-contained，含 .NET 运行时）
├── XingYu.*.dll              # 框架 + 系统层 dll 群
├── wwwroot/                  # panel.css、共享 partial、panel.js 等
├── plugins/
│   ├── platform/  Main.dll + manifest.json + pages/ + lib/
│   ├── panelcore/
│   ├── feat.admin/ feat.security/ feat.data/ feat.content/
│   ├── feat.observe/ feat.ops/ feat.tools/
│   └── ...
├── server.example.json       # 随包提供（A4：无出厂口令；由打包环节补入，见「已知缺口」5）
├── LICENSE / README
└── （运行后生成）server.json / plugins-state.json / users.json / backups/ / cache/ ...
```

发布包白名单/黑名单见 06 §4；`plugins\` 是代码目录，不进 backups/export/trash（04 §4）。

## 运行

```cmd
build\out\xyl_server.exe
```

- 自包含产物：无需 `DOTNET_ROOT`（Win7 SP1 x64 起可运行；见 06 §7）；默认 HTTP 7010 / HTTPS 7011，数据文件与 exe 同目录（04 §2）。
- 首次启动无 `server.json` / 无管理员凭据 → 生成 24 字符随机管理员口令，写入 `admin.password` 并在控制台一次性打印（日志文件不含口令，A4；06 §6）。用它在 `/admin` 登录（POST `/api/v1/admin/login` → `xyl_admin`）。`/auth/login` 是**玩家登录**。
- 启动时按 `plugins\` 下 manifest 装载 9 个插件：T1/T2 缺失或损坏 = 启动失败；T3 缺失/损坏 = 跳过 + ERROR；**A 级属主（feat.content/feat.tools/feat.admin）缺包/损坏/路由缺失 = 启动失败**；A 级属主显式停用需二次确认，重启后跳过其 A 级校验（01 §2、03 §2）。
- 插件操作：`/admin/plugins` 页 + `GET/POST /api/v1/admin/plugins{/reload,/enable,/disable}` + `XingYu>` 控制台（`plugins` / `reload <id>` / `enable <id>` / `disable <id>`）；v1 仅 T3 可启停重载。
- 详细配置、首启口令、TLS、插件操作见 06 §5/§5b/§6，契约见 03。

## 发布打包（06 §4 白名单 + A4 扫描）

`build-server.cmd` 会把 `LICENSE`、`README.md`（产物内命名 `README`）、`server.example.json` 一并拷到 `build\out`。随后：

```cmd
package-server.cmd                 REM 默认 0.2.0：staging -> 扫描 -> zip + sha256
package-server.cmd 0.2.0           REM 指定版本
package-server.cmd --dry-run       REM 只做 staging + 扫描，不动 zip
package-server.cmd 0.2.0 --dry-run REM 版本 + dry-run
```

- 产物：`build\package\XYL-Server-v<ver>.zip` 与 `XYL-Server-v<ver>.zip.sha256`（内容 `<sha256>  <zip 文件名>`，64 位小写 hex）；staging 在 `build\package\XYL-Server-v<ver>\`。旧同名包不会被直接覆盖：新包先写 `.zip.new`，条目数校验 + sha256 计算通过后才删旧包并按原名落位。
- 白名单（只从 `build\out` 复制）：`xyl_server.exe`、`createdump.exe`、`*.dll`（`XingYu.*` 框架 dll + 自包含运行时文件）、`xyl_server.deps.json`、`xyl_server.runtimeconfig.json`、`wwwroot/`、`plugins/`（9 包）、`server.example.json`、`LICENSE`、`README`。`build\out` 里白名单外的未知项直接失败（提示补分类）；服务运行后留在 `build\out` 的 `server.json` / `admin.password` / `users.json` / `skins.json` / `plugins-state.json` / `ratelimit.json` / `audit.jsonl*` / `cache/` / `backups/` / `trash/` / `skins/` / `*.log` / `*.pfx` / `*.corrupt-*` 与 `*.pdb` 一律跳过（并在报告里列出）。发布前建议先 `build-server.cmd clean`。
- A4 扫描（命中即失败，退出码 1）：staging 任意位置出现黑名单文件名/目录段；文本资产出现旧出厂测试口令字面量或凭据模式（GitHub / AWS / Slack 等 token、私钥块、非空 JSON 凭据字段、Bearer 长 token）；9 个插件包缺 `Main.dll` / `manifest.json`、`manifest.id` 与目录名不符、`manifest.sha256` 非 64 位小写 hex 或与 `Main.dll` 不符、插件目录携带 `XingYu.SDK.dll`；必需产物 / 框架 dll 缺失。
- 二进制旧口令字面量的已知例外：`xyl_server.dll` 与 `plugins\feat.security\Main.dll` 各含该字面量，仅用于启动时检测旧配置并 WARN（06 §6-2），按已知例外放行；其他二进制命中即失败（出现新位置需评审后更新脚本例外表）。
- 打包工具：`.NET Framework 4.5` 的 `ZipFile`（脚本内嵌 C# 助手，用系统 `csc.exe` 编到 `build\package\.tools\`）。本机 Windows PowerShell 2.0 没有 `Compress-Archive` / `Get-FileHash`，脚本不依赖 PowerShell 7；`package-server.ps1` 须保持 **UTF-8 with BOM + CRLF**（PS 2.0 解析中文需要 BOM）。`package-server.cmd` 保持 ASCII-only + CRLF。
- `server.example.json`：以旧版示例为底稿；`adminPassword` / `adminPasswordFile` 留空 —— 复制成 `server.json` 后首启会生成随机管理员口令并写 `admin.password`，不再有公开出厂口令。

## 测试现状

- 单工程编译：各任务均已 `dotnet build <csproj>` 通过（0 error）；`build-server.cmd` 全量发布通过（T01 `gaps/T01.md`）。
- 各任务临时自测（未入库）：SDK/Core/Web/PluginHost/Command/Task/Down.mgr 等有临时 harness/冒烟断言（见各 `gaps/Txx.md`）；正式产物冒烟见 `gaps/T08.md` §3b。
- **尚未完成**：A1（旧 `panel_selftest.mjs` 437 断言）与 A2（`yggdrasil_selftest.ps1`）尚未在新产物上整套复跑（差异见 07 §4，尤其 D6 功能页导航改为客户端渲染）；**尚无入库测试工程**（`gaps/T01.md` 记录的 19 工程范围不含测试工程），A3 的 ×N 轮 ALC 卸载/泄漏断言待补。
- 发布打包（白名单/黑名单、A4 产物扫描、zip+sha256）由 R1 `package-server.cmd` 落地（见 `gaps/T01.md`、06 §4）。

## 已知缺口（摘要，详见 gaps/）

1. **测试工程/CI 门禁未建**：01 §10 的插件单测、协议套件、A3 卸载断言尚无入库工程；当前为手工冒烟。
2. **A1/A2 迁移回归未跑**：旧 437 断言中「功能页服务端 HTML 导航」类断言需按 07 §4 D6 调整；头部导航新增「插件」入口（D7）；`/auth/login` 现为玩家登录（D8）。
3. **ALC 回收时机**：紧凑的「重载→立即停用」序列中 ALC 可能晚一两轮 GC 回收（`ALC 卸载后仍被引用` WARN）；形态 3 缓存删除有挂起重试 + 启动清理兜底；A3 专项测试待补（`gaps/T05.md` §3）。
4. **控制台/关停/HTTPS 未做真实终端冒烟**：`XingYu>` TTY 输入、Ctrl+C/SIGTERM 优雅关停、真实 `cert.pfx` 握手自检未在交互环境实测（`gaps/T08.md` §4）。
5. **发布包资产**：`server.example.json` / `LICENSE` / `README` 随包与产物扫描由 R1 打包任务处理（T01 `gaps/T01.md`）；形态 1/3 的旁路 `.sha256` 仅打包环节生成，v1 发布只产形态 2。
6. **i18n**：已纳入范围（默认 zh-CN、显式切换、错误码不变，05 §6）；R1 先在客户端 `ui/i18n/` 落地 zh-CN/en 字典，面板页接入为后续项。
7. **其他**：T3 插件 `lib/` 静态资产在 PanelCore 启动后新增需重载 PanelCore 才登记（`gaps/T09.md` §4）；插件资产/页面浏览器端交互未做全量 DOM 实测；`/admin/plugins` 页面由宿主内建，未计 37 功能。

## 约定

- 严格遵循 `AGENT-RULES.md`（含附录 A Lead 决策）：公共文件仅 T01/lead 可写；SDK 归 T02；不执行 git、不写记忆、不改旧代码（设计文档回填由 lead 指派的任务执行，见 `D:\Backup\Docs\XingYu-Launcher\server\00–07`）。
- 编码：net10.0、只用 BCL + System.Text.Json、UTF-8 无 BOM、中文注释、跨程序集类型只放 SDK。
- 未决与假设记录在 `gaps/T01.md`（本任务）与各任务自己的 `gaps/<taskId>.md`。
