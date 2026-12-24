# XYL Server v1（XingYu-Launcher-Server）

XYL Server 推倒重写后的源码树：**最小宿主 + 自研 Web 层 + 运行时插件**（设计基线 v1，见 `D:\Backup\Docs\XingYu-Launcher\server\00-goals.md` … `07-migration.md`）。
宿主零业务、业务全部在 `plugins\`（9 个运行时插件包）；不引用 ASP.NET Core / Kestrel（D5）。

> 本目录当前为**波次 1 骨架**：工程、构建、产物布局已就位；业务源码由各任务并行落盘，未全部完成前整解决方案不可编译属正常。

## 工程（19 个，全部入 `XingYu.Server.sln`）

| 工程 | 程序集 | 命名空间 | 引用 |
|---|---|---|---|
| XingYu.SDK | XingYu.SDK | XingYu.Sdk | —（纯契约） |
| XingYu.Core.SDK | XingYu.Core.SDK | XingYu.Core.Sdk | SDK |
| XingYu.Web.Server.Core | XingYu.Web.Server.Core | XingYu.Web.Server.Core | SDK、Core.SDK |
| XingYu.Web.Server | XingYu.Web.Server | XingYu.Web.Server | Web.Server.Core、SDK |
| XingYu.Plugin.System | XingYu.Plugin.System | XingYu.PluginSystem | Web.Server、SDK、Core.SDK、Command.System、Task.System |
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
├── server.example.json       # 随包提供（A4：无出厂口令）
├── LICENSE / README
└── （运行后生成）server.json / plugins-state.json / users.json / backups/ / cache/ ...
```

发布包白名单/黑名单见 06 §4；`plugins\` 是代码目录，不进 backups/export/trash（04 §4）。

## 运行

```cmd
build\out\xyl_server.exe
```

数据文件与 exe 同目录（旧版布局不变，04 §2）；宿主启动后在 `plugins\` 下按 manifest 装载 9 个插件（T1/T2 缺失 = 启动失败，T3 缺失 = 跳过 + ERROR）。详细配置、首启口令、TLS 见 06 §5/§6，契约见 03。

## 约定

- 严格遵循 `AGENT-RULES.md`（含附录 A Lead 决策）：公共文件仅 T01/lead 可写；SDK 归 T02；不执行 git、不写记忆、不改设计文档与旧代码。
- 编码：net10.0、只用 BCL + System.Text.Json、UTF-8 无 BOM、中文注释、跨程序集类型只放 SDK。
- 未决与假设记录在 `gaps/T01.md`（本任务）与各任务自己的 `gaps/<taskId>.md`。
