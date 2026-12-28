# XYL Server v1（XingYu-Launcher-Server）

XYL Server 推倒重写后的源码树：**最小宿主 + 自研 Web 层 + 运行时插件**（设计基线 v1，见 `D:\Backup\Docs\XingYu-Launcher\server\00-goals.md` … `07-migration.md`）。
宿主零业务、业务全部在 `plugins\`（9 个运行时插件包）；不引用 ASP.NET Core / Kestrel（D5）。

> **现状（2026-12-24）**：v1 代码已全部落盘（10 个系统/框架工程（含 App）+ 9 个运行时插件包 + 1 个 wwwroot 静态资产）；`build-server.cmd` 全量构建通过并产出可自包含运行的 `build/out/`（`xyl_server.exe` + 9 插件包）；正式产物已冒烟：9 包全部 `loaded`、`/api/v1/admin/features` 返回 37 条、`/api/v1/admin/plugins` 返回 9 条（记录见 `gaps/T08.md` §3b）。设计文档已按实现回填（`D:\Backup\Docs\XingYu-Launcher\server\00–07`）。未完成项/已知缺口见本文末「已知缺口」与 `gaps/Txx.md`。
> **2026-12-28 增补**：新增 FDD 开发/多开构建（`build-server.cmd fdd` → `build\out-fdd`）与启动守卫（`RuntimeFormGuard`）；**构建/静态验证已通过，运行测试留给用户**（运行期与卡顿表现尚未实测；详见下）。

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

前置：**自包含与 FDD 构建都用** `.NET 10.0.404` `D:\Backup\dotnet`（**FDD 不要求 x64 SDK**；apphost 架构由 RID 决定，关键是 `-r win-x64`）；自包含另需 `Microsoft.NETCore.App.Runtime.win-x64` 运行时包（本机 `packs\` 未预置，首次发布时从 NuGet 源拉取）；sha256 回填用 Windows PowerShell（2.0 兼容）。
>
> **本机环境事实（2026-12-28）**：`D:\Backup\dotnet` 是 x86 SDK；用它执行 `dotnet publish -r win-x64 --self-contained false` 产出的 apphost 仍是 **x64**（PE `0x8664`）。`D:\Backup\dotnet-x64` 的 **SDK/packs 多文件为全 NUL（损坏，不能用于构建）**，但其 **host/shared 完好**，可作 **x64 运行 host**。因此 FDD 构建同样用 `D:\Backup\dotnet`，运行可用 `D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll`。若 FDD 构建**不带 `-r win-x64`**，产出会是 **x86 apphost**（现 `bin\Release\net10.0\xyl_server.exe` 即 x86，守卫会以退出码 2 拒绝）——这是 RID 选择问题，不是所有机器必然如此。

> 本构建机（Win7）访问 `api.nuget.org` 时 TLS 握手失败（NU1301 / unexpected EOF），脚本默认改用已验证可用的华为云 NuGet 镜像 `https://repo.huaweicloud.com/repository/nuget/v3/index.json`；可用环境变量 `XYL_NUGET_SOURCE=<url>` 覆盖，设为 `default` 则走机器配置的源。win-x64 自包含发布已用等价 scratch 工程实测通过（192 文件 / 约 80MB，产物可运行）。

```cmd
REM 默认：自包含 win-x64（宿主 + 9 插件）-> build\out（发布用）
build-server.cmd
REM 先删整个 build\ 再自包含全量（语义不变）
build-server.cmd clean
REM FDD win-x64（-r win-x64；同一 D:\Backup\dotnet 构建）-> build\out-fdd（开发/多开用）
build-server.cmd fdd
REM 先删整个 build\ 再 FDD 构建
build-server.cmd fdd clean
```

**两种构建形态（不要混用）**

| | 自包含（默认） | FDD（`fdd`） |
|---|---|---|
| 命令 | `build-server.cmd` / `build-server.cmd clean` | `build-server.cmd fdd` / `build-server.cmd fdd clean` |
| 输出 | `build\out\` | `build\out-fdd\` |
| 构建 SDK | `D:\Backup\dotnet` | **`D:\Backup\dotnet`（同一个 x86 SDK，不要求 x64 SDK；关键参数 `-r win-x64 --self-contained false`）** |
| 运行 runtime | 自带（目标机无需 .NET；不要用 dotnet 运行自包含 DLL） | x64 .NET 10 runtime（本机可用 `D:\Backup\dotnet-x64` 的 host/shared；必要时 `DOTNET_ROOT=D:\Backup\dotnet-x64`） |
| publish 参数 | `-r win-x64 --self-contained true` | `-r win-x64 --self-contained false` |
| 产物 | `xyl_server.exe`（x64 apphost + 应用自包含运行时）+ `XingYu.*.dll` + `xyl_server.deps.json`/`xyl_server.runtimeconfig.json` + `wwwroot/` + `plugins/`（9 包）+ `LICENSE`/`README`/`server.example.json` | x64 apphost `xyl_server.exe` + `xyl_server.dll` + `XingYu.*.dll` + **framework 型** `xyl_server.runtimeconfig.json`（`framework`，无 `includedFrameworks`）+ `deps.json` + 同上资产（`wwwroot/`、`plugins/` 9 包、`LICENSE`/`README`/`server.example.json`）；**无** app-local `hostfxr.dll`/`hostpolicy.dll`/`coreclr.dll`/`clrjit.dll`/`System.Private.CoreLib.dll` |
| 用途 | **发布/交付（唯一发布形态）**、用户直接运行 | 开发机、多开联调；**不是发布形态** |
| 运行 | `build\out\xyl_server.exe`（直接运行；**不要用 dotnet 运行自包含 DLL**） | `D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll` 或 `build\out-fdd\xyl_server.exe`（需 x64 .NET 10 runtime 能被 apphost 解析；必要时设 `DOTNET_ROOT=D:\Backup\dotnet-x64`） |

- **参数契约**：`clean` 只能放在形态前（`build-server.cmd clean`），FDD 的 clean 写作 `build-server.cmd fdd clean`，**不接受 `clean fdd`**；其它/多余/拼错参数打印 usage 并以非零（脚本建议 2）退出，不静默忽略。
- **隔离**：`build\out`（自包含）与 `build\out-fdd`（FDD）互不写入；非 clean 的 FDD 构建会先清掉 `build\out-fdd`（防旧运行时/旧插件残留），但**不删** `build\out` / `build\package`。FDD 构建后脚本会强制校验 runtimeconfig 形态、根目录无 app-local 运行时文件、apphost 为 x64（PE `0x8664`）、9 插件与 `wwwroot`/`LICENSE`/`README`/`server.example.json` 齐备；失败即报错退出，不会报 OK。
- **⚠️ 数据丢失提醒**：**FDD 非 clean 构建会先清空 `build\out-fdd`**——如果曾在该目录运行过服务，运行后生成的 `server.json` / `admin.password` / `users.json` / `skins.json`+`skins/` / `backups/` / `cache/` / `audit.jsonl*` / `plugins-state.json` / `ratelimit.json` / `cert.pfx` / `*.log` 等**所有数据都会被删除**。请先备份，或把实例数据与构建输出分离（不要把唯一一份数据只留在 `build\out-fdd`）。`build-server.cmd fdd clean` / `build-server.cmd clean` 会删整个 `build\`，同样包含它们。
- **clean 语义**：两种形态的 `clean` 都是“先删整个 `build\` 再构建”（会连带删 `build\package` 与另一输出目录；发布包请先备份，**不要随意 clean**）。
- **x64-only**：服务端产品仅支持 win-x64；FDD 也必须产出 **x64 apphost**（`-r win-x64` 决定，不是构建 SDK 的宿主架构）并用 x64 runtime 运行，不能是 x86/ARM64（守卫会拒绝，见下）。不带 `-r win-x64` 的 FDD 构建会得到 x86 apphost（如 `bin\Release\net10.0\xyl_server.exe`），不要直接运行它。

> `DOTNET_CLI_HOME` 指向 `.scratch\dotnet-home`（构建机 CLI home + NuGet 缓存，实跑后约 322MB；含已下载的 win-x64 runtime pack，后续 clean 可复用；已 gitignore）。
>
> 脚本必须保持 **ASCII-only + CRLF** 行尾：cmd.exe 在 LF-only 的 .cmd 里找不到 `:label`（T01 已实测：`call :buildplugin` 报 “cannot find the batch label”），且 echo 里未转义的 `<`/`>` 会被当作重定向。
>
> **构建稳定性（task-44/47）**：本机 `dotnet publish` 偶发挂起（无 CPU、无日志；D7 的另一表现）。脚本已固化 `MSBUILDDISABLENODEREUSE=1`、`DOTNET_CLI_USE_MSBUILD_SERVER=0`、`UseSharedCompilation=false` 三个环境变量规避；`0x80131506` 偶发 CLR 错误仍由 3 次重试覆盖。无需手工设置。

脚本行为（继承 D7）：

1. 默认：`dotnet publish XingYu.Server.App -c Release -r win-x64 --self-contained true -o build\out`（**目录模式**，不启用单文件；`xyl_server.exe` + `XingYu.*.dll` + 运行时同目录）；`fdd` 模式：同样用 `D:\Backup\dotnet`（x86 SDK 亦可）执行 `-r win-x64 --self-contained false -o build\out-fdd`，`-r win-x64` 决定 x64 apphost（见上表；两种模式的 OUT 参数化，不会互相写入）。
2. 拷贝 `XingYu.Web.wwwroot\` -> `build\out\wwwroot\`。
3. 每个插件 `dotnet publish -c Release -o build\plugins-src\<id>`，再把 `Main.dll` + `manifest.json` + `pages/` + 其余 dll（`lib/`）拷到 `build\out\plugins\<id>\`；随后用 PowerShell 把 `manifest.json` 的 `sha256` 填成 `Main.dll` 的 SHA-256（64 位小写 hex，UTF-8 无 BOM）。
4. 每次 publish 失败重试至多 3 次、间隔 2s（Win7 构建机偶发 `0x80131506` 内部 CLR 错误，D7）；publish 挂起由上述三项环境变量规避（脚本已固化）。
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
├── server.example.json       # 随包提供（A4：无出厂口令；build-server.cmd 拷入）
├── LICENSE / README
└── （运行后生成）server.json / plugins-state.json / users.json / backups/ / cache/ ...
```

发布包白名单/黑名单见 06 §4；`plugins\` 是代码目录，不进 backups/export/trash（04 §4）。以上 `build\out` 是**默认自包含**产物；FDD 产物在 `build\out-fdd\`（仅开发/多开）：

```text
build/out-fdd/                 # FDD win-x64（build-server.cmd fdd 产出；不是发布包来源）
├── xyl_server.exe             # x64 apphost（PE32+ / machine=0x8664）
├── xyl_server.dll             # 应用主程序集（需 .NET 10 运行时）
├── xyl_server.deps.json
├── xyl_server.runtimeconfig.json  # framework 型（"framework"；无 "includedFrameworks"）
├── XingYu.*.dll               # 框架 + 系统层 dll 群
├── wwwroot/  plugins/（9 包）  LICENSE / README / server.example.json
└── （无 app-local 运行时：hostfxr.dll / hostpolicy.dll / coreclr.dll / clrjit.dll / System.Private.CoreLib.dll 等不应出现）
```

> `build\out` 与 `build\out-fdd` **不要混放/互相复制文件**：FDD 目录混入 app-local 运行时文件、自包含目录经 dotnet host 启动、非 x64 进程都会被启动守卫拒绝（见「运行」）。

## 运行

```cmd
build\out\xyl_server.exe
```

- 自包含产物：无需 `DOTNET_ROOT`（Win7 SP1 x64 起可运行；见 06 §7）；默认 HTTP 7010 / HTTPS 7011，数据文件与 exe 同目录（04 §2）。**必须直接运行 `xyl_server.exe`；不要用 dotnet 运行自包含的 `xyl_server.dll`**——.NET Host 会拒绝“自包含/混搭”启动（Host 层行为，不是应用层问题），且守卫在能进入应用时也会拒绝。
- **FDD 运行**（仅开发/多开；不替代发布）：`D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll`，或直接 `build\out-fdd\xyl_server.exe`（x64 apphost，需要能被解析到的 x64 .NET 10 runtime；必要时先 `set DOTNET_ROOT=D:\Backup\dotnet-x64`；**不要用 x86 的 `D:\Backup\dotnet\dotnet.exe` 作为运行 host**——它是构建用 x86 SDK；FDD 运行 host 需 x64）。FDD 输出无 app-local 运行时，不能靠复制到自包含目录来“修”缺失运行时。
- **发布仍只用自包含 `build\out`**（`package-server.cmd` 只按 06 §4 白名单从 `build\out` 取件）；FDD 产物不进发布包。
- 首次启动无 `server.json` / 无管理员凭据 → 生成 24 字符随机管理员口令，写入 `admin.password` 并在控制台一次性打印（日志文件不含口令，A4；06 §6）。用它在 `/admin` 登录（POST `/api/v1/admin/login` → `xyl_admin`）。`/auth/login` 是**玩家登录**。
- 启动时按 `plugins\` 下 manifest 装载 9 个插件：T1/T2 缺失或损坏 = 启动失败；T3 缺失/损坏 = 跳过 + ERROR；**A 级属主（feat.content/feat.tools/feat.admin）缺包/损坏/路由缺失 = 启动失败**；A 级属主显式停用需二次确认，重启后跳过其 A 级校验（01 §2、03 §2）。
- 插件操作：`/admin/plugins` 页 + `GET/POST /api/v1/admin/plugins{/reload,/enable,/disable}` + `XingYu>` 控制台（`plugins` / `reload <id>` / `enable <id>` / `disable <id>`）；v1 仅 T3 可启停重载。
- 详细配置、首启口令、TLS、插件操作见 06 §5/§5b/§6，契约见 03。

### 启动守卫（RuntimeFormGuard；stderr + 退出码 2）

`Program.Main` 在**取到 baseDir 之后、离线参数（--help/--hash-password/--gen-cert）执行之前**运行守卫；守卫不启动服务、不写日志文件、不建目录，只读入口程序集同目录的 `runtimeconfig`（`framework` ⇒ FDD；`includedFrameworks` ⇒ 自包含；两者同时存在、都缺失或 JSON 损坏/读失败 ⇒ fail-closed）。拒绝时向 **stderr 输出中文原因与修复方向，退出码 2**（不进入任何服务启动流程）：

| 组合 | 判定 | 处理 |
|---|---|---|
| **FDD 形态 + 部署根目录存在 app-local 运行时文件**（`hostfxr.dll` / `hostpolicy.dll` / `coreclr.dll` / `clrjit.dll` / `System.Private.CoreLib.dll` 任一，大小写不敏感） | 拒绝（列出命中的文件名） | 这是 FDD 目录混入自包含运行时；请用干净的 `build\out-fdd` 重新构建（守卫不会自动删文件） |
| **自包含形态 + 经 .NET Host 启动**（进程文件名为 `dotnet` 或 `dotnet.exe`） | 拒绝 | 自包含必须直接运行 `xyl_server.exe`；（.NET Host 通常更早拒绝这类 DLL，这是应用层纵深防御） |
| **非 x64 进程**（`RuntimeInformation.ProcessArchitecture != X64`） | 拒绝（两种形态都适用） | 产品仅支持 win-x64；请用 win-x64 apphost 或 `D:\Backup\dotnet-x64\dotnet.exe` |
| 合法 x64 自包含 apphost；干净的 x64 FDD（经 x64 apphost 或 x64 dotnet host） | **放行** | 不因 `DOTNET_ROOT`/`PATH` 指向而误报 |

- 守卫通过后，现有启动日志会额外记录：**进程架构 / runtime 形态（self-contained 或 framework-dependent） / 启动宿主（apphost 或 dotnet host）**，便于对比 AppHost 与 .NET Host 行为。
- 若看到「FDD 目录混入自包含运行时」：不要手工删几个文件凑合，重新 `build-server.cmd fdd`（非 clean 也会先清 `build\out-fdd`）；若看到“经 dotnet 启动自包含”：改用 `build\out\xyl_server.exe`。详见 Wiki Troubleshooting（`docs/wiki/Troubleshooting.md`）与 06 §2。

## 发布打包（06 §4 白名单 + A4 扫描）

`build-server.cmd` 会把 `LICENSE`、`README.md`（产物内命名 `README`）、`server.example.json` 一并拷到 `build\out`。随后：

```cmd
REM 默认 0.2.0：staging -> 扫描 -> zip + sha256
package-server.cmd
REM 指定版本
package-server.cmd 0.2.0
REM 只做 staging + 扫描，不动 zip
package-server.cmd --dry-run
REM 版本 + dry-run
package-server.cmd 0.2.0 --dry-run
```

- 产物：`build\package\XYL-Server-v<ver>.zip` 与 `XYL-Server-v<ver>.zip.sha256`（内容 `<sha256>  <zip 文件名>`，64 位小写 hex）；staging 在 `build\package\XYL-Server-v<ver>\`。旧同名包不会被直接覆盖：新包先写 `.zip.new`，条目数校验 + sha256 计算通过后才删旧包并按原名落位。
- 白名单（只从 `build\out` 复制）：`xyl_server.exe`、`createdump.exe`、`*.dll`（`XingYu.*` 框架 dll + 自包含运行时文件）、`xyl_server.deps.json`、`xyl_server.runtimeconfig.json`、`wwwroot/`、`plugins/`（9 包）、`server.example.json`、`LICENSE`、`README`。`build\out` 里白名单外的未知项直接失败（提示补分类）；服务运行后留在 `build\out` 的 `server.json` / `admin.password` / `users.json` / `skins.json` / `plugins-state.json` / `ratelimit.json` / `audit.jsonl*` / `cache/` / `backups/` / `trash/` / `skins/` / `*.log` / `*.pfx` / `*.corrupt-*` 与 `*.pdb` 一律跳过（并在报告里列出）。发布前建议先 `build-server.cmd clean`。
- A4 扫描（命中即失败，退出码 1）：staging 任意位置出现黑名单文件名/目录段；文本资产出现旧出厂测试口令字面量或凭据模式（GitHub / AWS / Slack 等 token、私钥块、非空 JSON 凭据字段、Bearer 长 token）；9 个插件包缺 `Main.dll` / `manifest.json`、`manifest.id` 与目录名不符、`manifest.sha256` 非 64 位小写 hex 或与 `Main.dll` 不符、插件目录携带 `XingYu.SDK.dll`；必需产物 / 框架 dll 缺失。
- A4 扫描**零例外**：旧出厂口令字面量（UTF-8 / UTF-16LE）在文本资产或二进制中出现即失败。v2 已改为 SHA-256 常量检测（T08/T11），正常产物不含该字面量；扫描器本身不再有例外表。
- 打包工具：`.NET Framework 4.5` 的 `ZipFile`（脚本内嵌 C# 助手，用系统 `csc.exe` 编到 `build\package\.tools\`）。本机 Windows PowerShell 2.0 没有 `Compress-Archive` / `Get-FileHash`，脚本不依赖 PowerShell 7；`package-server.ps1` 须保持 **UTF-8 with BOM + CRLF**（PS 2.0 解析中文需要 BOM）。`package-server.cmd` 保持 ASCII-only + CRLF。
- `server.example.json`：以旧版示例为底稿；`adminPassword` / `adminPasswordFile` 留空 —— 复制成 `server.json` 后首启会生成随机管理员口令并写 `admin.password`，不再有公开出厂口令。

## 测试现状

- 单工程编译：各任务均已 `dotnet build <csproj>` 通过（0 error）；`build-server.cmd` 全量发布通过（`gaps/T01.md`）；正式产物冒烟见 `gaps/T08.md` §3b。
- **A1/A2 门禁已入树（`tests/`，2026-12-24 R2）**：旧 `src/server-cs/panel_selftest.mjs` / `yggdrasil_selftest.ps1` 的可运行副本 + `panel_selftest.orig.mjs`（审计对照）+ `DIFFS.md`（差异冻结）+ `README.md`（运行方式）+ `baseline/*.log`。
  - **推荐门禁配置**：HTTPS 启用 + `server.json.adminPassword` 哈希 + `cert.pfx`；**临时部署目录**（勿在 `build/out`/生产实例上跑；基线端口 17010/17011）。命令与准备步骤见 `tests/README.md`。
  - **基线结果**：`panel 465 PASS / 0 FAIL / 3 SKIP`（退出码 0）、`yggdrasil 38 PASS / 0 FAIL`。3 条 SKIP = `tests/DIFFS.md` 冻结的 D-01/D-02/D-03（导航断言：功能页导航改客户端渲染 2 条；`/user/skin` 分组归属 1 条），原断言文本保留、未删除。
  - 最小配置（HTTP + `admin.password`）另有 3 条**环境依赖失败** E-01..E-03（安全自检 10 项 / 全 ok / 证书 daysLeft），换推荐配置即全过，不属功能回归（`tests/DIFFS.md` §2）。
- **R3 复跑（2026-12-25，含 N1 语言协商、A10 日志留存、限流阈值持久化、审计 trailing legacy、Pre 顺序的产物）**：留档 `tests/baseline/r3-20261225-*`。**warm 重启后** `panel 465 PASS / 0 FAIL / 3 SKIP`、`yggdrasil HTTP 38/0` 与 `HTTPS 38/0`（`-AllowSelfSigned`）；**干净部署先跑 A2 再跑 A1**（冷启动先 A1 实测 `462/3/3`：E-04 用户前置假设 `Steve`、E-05 冷启动 HTTPS 自检 5s 超时；已入 `tests/DIFFS.md` §6，未改断言）。N1 抽检：默认 zh-CN 文案不变；`X-XYL-Lang: en` / `Accept-Language: en*` 下 Web 管线 404/500/429、宿主内建（含插件操作）、Platform 账号/皮肤路由、Feat.Admin 部分 401 为英文；**Feat.Security / Observe / Data / Tools / Content / Ops 的管理员 401 仍中文**（N1 覆盖缺口，R3b 已关闭，见下）。
- **R3b 终验（2026-12-25 03:25 产物；task-58）**：留档 `tests/baseline/r3b-20261225-*`；**冷启动一次完成（未 warmup）**，先 A2 后 A1：A2 HTTP / HTTPS 各 `38 PASS / 0 FAIL`、A1 `465 PASS / 0 FAIL / 3 SKIP`（exit 0）。**E-05 已关闭**：HTTPS 自检改为预热 300ms + 单次 10s + 失败隔 500ms 最多重试 1 次（共 2 次尝试），仅 TLS 1.2 握手成功才通过（fail-closed）；冷启动日志第 1/2 次尝试即 Tls12 通过（`tls`/`https-protocol` ok）。**E-04 仍为顺序约定**（干净部署先 A2 创建 `Steve` 再 A1，或先 seed 账号；A1 先跑会 `462/3/3`；断言未改）。**N1 6 插件管理员 401 已本地化**：Security/Observe/Data/Tools/Content → `Admin token is missing, malformed, or expired`；Ops → `Admin token required`；zh 不变。发布包 `XYL-Server-v0.2.0.zip` SHA-256 `4aa0138245b11c52d009c2eee13aa58ba4d85bb862446ec593ad75035eae5147` 与 `.sha256` 一致（A4 零例外）；`--gen-cert` 复测 2s 生成并 exit 0（此前的慢/不退出为偶发环境时延）。详见 `tests/DIFFS.md` §6/§7、`tests/README.md` §7/§8。
- **旧数据切换/回滚演练（R2 A5，`gaps/T08.md`）**：旧 v0.1.1 数据 → v2 **切换通过**（旧管理员哈希登录、旧用户/皮肤/审计链 3206 条无链行兼容、37 功能、HTTPS 自检 Tls12）；**回滚不能原样换回旧 exe**——v2 自包含发布在部署目录新增约 187 个 x64 运行时文件（hostfxr/coreclr/System.* 等），旧 v0.1.1 是 x86 apphost，会报 `0x800700C1`；**移除 v2 运行时文件后回滚成功**，回滚期间旧版追加的无链审计行再切回 v2 按 trailing legacy 容忍（`chainOk` 仍 true）。详见 `D:\Backup\Docs\XingYu-Launcher\server\07-migration.md` §3 与 `gaps/T08.md` R2 章。
- 各任务临时自测（未入库）：SDK/Core/Web/PluginHost/Command/Task/Down.mgr 等有临时 harness/冒烟断言（见各 `gaps/Txx.md`）。
- **FDD（2026-12-28）**：**FDD 构建通过**（`build-server.cmd fdd` → `build\out-fdd`，exit 0），产物与守卫已完成**静态验证**：`out-fdd` 为 framework runtimeconfig（无 `includedFrameworks`）、apphost 为 x64（PE `0x8664`）、无 app-local 运行时文件、9 插件 manifest 的 sha256 复算 9/9 一致、静态资产齐备；`build\out` 仍为自包含且未被污染（与自包含同名程序集一致）；`RuntimeFormGuard` 代码评审通过。**运行期与卡顿表现仍未实测**（运行测试留给用户），**不宣称卡顿根因已证实/已解决**。
- **尚未完成**：xunit 插件单测工程、Web 协议一致性套件、A3 的 ×N 轮 ALC 卸载/泄漏断言仍无入库工程；A1/A2 目前为手工按 `tests/README.md` 运行，CI 未接；3 条导航 SKIP 待改「DOM 执行后断言」替换；A1/A2 之外专项（限流阈值跨重启、审计 trailing legacy、N3、维护 Pre 顺序）未做独立断言；N1 仅复核 6 插件管理员 401，插件内其它非管理员 401/403/503 文案未逐条审计；日志目录迁 `logs/` 为 backlog（`logRetentionDays` 已实现：默认 30、0=永久）。

## 已知缺口（摘要，详见 gaps/）

1. **测试工程/CI 门禁未全建**：A1/A2 脚本门禁已入树并跑出基线；但 01 §10 的插件 xunit 单测、Web 协议套件、A3 卸载/泄漏断言仍无入库工程，CI 自动化未接（当前手工按 `tests/README.md` 跑）。
2. **A1 保留 3 条冻结 SKIP / E 类环境差异**：D-01/D-02（功能页服务端导航改客户端渲染）、D-03（`/user/skin` 归「账号与访问」而非「内容与皮肤」，分组待产品确认），后续以 DOM 执行后断言替换；E-01..E-03（HTTP+`admin.password` 最小配置）换推荐配置即过；E-04（干净部署 A1 先跑缺 `Steve`）仍为顺序约定——**门禁按「先 A2 后 A1」**（或先 seed 账号）；E-05（冷启动 HTTPS 自检 5s 超时）**已关闭**（预热 300ms / 单次 10s / 最多重试 1 次；R3b 冷启动通过），记录保留在 `tests/DIFFS.md` §6/§7。A2 在 HTTP 与 HTTPS 均为 38/0（R3/R3b）。旧测试只读 GET/字符串断言，深业务路径与浏览器交互覆盖有限（`gaps/T06.md`、`tests/DIFFS.md`）。
3. **ALC 回收时机**：紧凑的「重载→立即停用」序列中 ALC 可能晚一两轮 GC 回收（`ALC 卸载后仍被引用` WARN）；形态 3 缓存删除有挂起重试 + 启动清理兜底；A3 专项测试待补（`gaps/T05.md` §3）。
4. **控制台/关停/HTTPS 真实终端未实测**：`XingYu>` TTY 输入、Ctrl+C/SIGTERM 优雅关停未在交互环境实测；HTTPS 已由 A1 推荐门禁（自签证书 + 握手自检）与 A5 演练覆盖（`gaps/T08.md` §4）。
5. **发布包**：`package-server.cmd` 已落地（白名单 + A4 扫描 + zip + sha256，见上）；形态 1/3 的旁路 `.sha256` 仍仅由打包环节生成，v1 发布只产形态 2。
6. **i18n**：已纳入范围（默认 zh-CN、显式切换、错误码不变，05 §6）；R1 先在客户端 `ui/i18n/` 落地 zh-CN/en 字典，面板页接入为后续项。
7. **其他**：T3 插件 `lib/` 静态资产在 PanelCore 启动后新增需重载 PanelCore 才登记（`gaps/T09.md` §4）；插件资产/页面浏览器端交互未做全量 DOM 实测；`/admin/plugins` 页面由宿主内建，未计 37 功能；旧版回滚需按 07 §3 先移除 v2 自包含 x64 运行时文件（勿只换 exe）；日志目录仍在部署根（迁 `logs/` 为 backlog）。
8. **FDD 开发形态（2026-12-28）**：`build-server.cmd fdd` → `build\out-fdd` 仅用于开发/多开，**不替代发布形态**（发布仍为自包含 `build\out`）；FDD 需要 x64 .NET 10 runtime（`D:\Backup\dotnet-x64`），且不能与自包含运行时文件混放（守卫拒绝，stderr + 退出码 2）。**FDD 运行期/卡顿修复效果未验证**（FDD 构建通过且静态校验完成，运行测试留给用户）；"自称经 dotnet 启动自包含 DLL" 通常在 .NET Host 层更早被拒，守卫是应用层纵深防御。
9. **错误文案语言协商（N1 Phase 0）**：默认 zh-CN；`X-XYL-Lang` → `Accept-Language`（按 q）→ zh-CN；`error.code`/HTTP 状态码/信封不变；CORS `Access-Control-Allow-Headers` 仍为冻结的 `Content-Type, Authorization`（不含 `X-XYL-Lang`）；Yggdrasil 协议 `error` 字段保持英文，仅 429 的 `errorMessage` 随语言。已覆盖 Web 管线 404/500/429、宿主内建（含插件操作）、Platform 账号/皮肤路由、Feat.Admin 部分 401、**6 插件管理员 401**（R3b：Security/Observe/Data/Tools/Content = `Admin token is missing, malformed, or expired`，Ops = `Admin token required`；zh 不变）；**未逐条审计**插件内其它非管理员 401/403/503 文案（N1 后续扩面，以实现为准）；界面 i18n（R1）与 API 错误文案语言相互独立（03 §1.1）。

## 约定

- 严格遵循 `AGENT-RULES.md`（含附录 A Lead 决策）：公共文件仅 T01/lead 可写；SDK 归 T02；不执行 git、不写记忆、不改旧代码（设计文档回填由 lead 指派的任务执行，见 `D:\Backup\Docs\XingYu-Launcher\server\00–07`）。
- **构建/测试约束**：**自包含与 FDD 构建都用 `D:\Backup\dotnet`**（FDD 关键参数 `-r win-x64`；不要求 x64 SDK）；FDD **运行**需 x64 runtime host（本机用 `D:\Backup\dotnet-x64\dotnet.exe` 或 x64 apphost）；FDD/自包含的**运行期与卡顿**测试由用户/lead 执行——**子代理不得自行启动服务做测试**（除非 lead/用户明确要求）；FDD 构建与静态校验已完成，运行期仍未验证。
- 编码：net10.0、只用 BCL + System.Text.Json、UTF-8 无 BOM、中文注释、跨程序集类型只放 SDK。
- 未决与假设记录在 `gaps/T01.md`（本任务）与各任务自己的 `gaps/<taskId>.md`。
