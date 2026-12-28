# Troubleshooting

按症状查。带 ⚠️ 的是**本项目实际踩过**的坑，不是猜测。
服务端部分以 **v2（`XingYu-Launcher-Server/`，v0.2.0）** 为准；旧 C# 服务端（`build-server-cs`）已 deprecated，其 `DOTNET_ROOT` 等历史说明见 [HANDOFF](../HANDOFF.md)。

---

## 服务端起不来 / 闪退（v2）

⚠️ 先看 exe 同级的 `server-yyyyMMdd.log`（启动早期日志在控制台，绑定 LogBus 后写该文件）。常见原因：

1. **必需插件缺失/损坏**：`platform`（T1）或 `panelcore`（T2）目录不存在、`manifest.json` 校验失败、`sha256` 不匹配 → 宿主启动失败（日志含「插件宿主(致命)」与包名）。先跑 `XingYu-Launcher-Server\build-server.cmd clean` 重新产出完整的 `build\out\plugins\` 9 包再启动。
2. **A 级属主缺失**：`feat.content`（/api/v1/notice）、`feat.tools`（/api/v1/status）、`feat.admin`（/api/v1/user/skin*）缺包/损坏/对应路由缺失 = 启动失败（A3 隔离例外，见 01 §2、03 §2）。非 A 级 T3 插件缺失/损坏只是跳过 + ERROR，不影响启动。
3. **端口被占用 / 单实例**：同一部署目录已有 `xyl_server` 在运行 → 新实例终止（单实例锁）。
4. **v2 产物是 self-contained**：**不需要** `DOTNET_ROOT`（那是旧 C# 服务端的坑，已归档）。如果你在跑旧 `build-server-cs\out\xyl_server.exe`，请改用 `XingYu-Launcher-Server\build\out\xyl_server.exe`。

启动日志正常应能看到 `插件装载完成: 9 个已装载` 与 `xyl_server 就绪，监听 …`。

---

## dotnet 跑自包含 DLL 被拒 / 启动守卫报错（stderr + 退出码 2）

`xyl_server.exe` 启动时先做**运行时形态守卫**（`RuntimeFormGuard`，在离线参数 `--help/--hash-password/--gen-cert` 之前）：只读同目录的 `xyl_server.runtimeconfig.json` 判定形态，不启动服务、不写日志、不建目录；失败时向 **stderr 输出中文原因（前缀 `[运行时形态守卫]`）并以退出码 2 结束**（所以日志里可能什么都没有，属预期）。`build\out` 是自包含（发布形态），`build\out-fdd` 是 FDD（开发/多开）；两者**不能混放/互拷文件**。

| 现象 | 原因 | 处理 |
|---|---|---|
| 用 `dotnet build\out\xyl_server.dll` 启动自包含产物失败，日志无应用启动记录 | 自包含必须由其 apphost 直接跑；.NET Host 会拒绝自包含/混搭（Host 层，不是应用层问题）。即使能进到应用，守卫也会因“自包含经 dotnet host 启动”拒绝 | 直接运行 `build\out\xyl_server.exe`；**不要用 dotnet 运行自包含 DLL** |
| stderr 报 FDD 目录混入 app-local 运行时（列出 `hostfxr.dll`/`hostpolicy.dll`/`coreclr.dll`/`clrjit.dll`/`System.Private.CoreLib.dll` 等命中名），退出码 2 | `build\out-fdd` 被混入自包含文件（或把自包含文件拷进了 FDD 目录） | 用干净的 FDD 重建：`build-server.cmd fdd`（非 clean 也会先清 `build\out-fdd`）；**不要**就地删几个文件凑合，也不要把自包含目录当 FDD 用 |
| stderr 报“只能使用 win-x64 / 当前进程架构…”并退出 2 | 用了 x86/ARM64 的 apphost，或 x86 `dotnet` 运行 host；**FDD 构建不带 `-r win-x64` 也会产出 x86 apphost**（如 `bin\Release\net10.0\xyl_server.exe` 即 x86，守卫会拒绝；RID 选择，不是所有机器必然） | 用 `build-server.cmd fdd`（内部 `-r win-x64`）重建，或用 x64 apphost；FDD 运行用 x64 host **`D:\Backup\dotnet-x64\dotnet.exe`**；产品仅支持 win-x64 |
| stderr 报“自包含必须直接运行 xyl_server.exe / 经 .NET Host 启动”并退出 2 | 自包含 DLL 被 dotnet 启动（守卫兜底；通常 Host 更早拒绝） | 改用 `xyl_server.exe` |
| 守卫通过但 FDD apphost `build\out-fdd\xyl_server.exe` 报找不到运行时 | 同机没有可被 apphost 解析的 x64 .NET 10 runtime（或 `DOTNET_ROOT`/PATH 指向不对） | 用 `D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll`，或设 `set DOTNET_ROOT=D:\Backup\dotnet-x64` 后再用 apphost。**FDD 构建本来就用 `D:\Backup\dotnet`（x86 SDK，`-r win-x64` 即可）；`D:\Backup\dotnet-x64` 只是本机 x64 运行 host**（其 SDK/packs 本机损坏，不能构建；本机环境事实，非普遍要求）——不要用 `D:\Backup\dotnet\dotnet.exe` 作 FDD **运行** host |
| 启动日志出现进程架构 / runtime 形态 / 启动宿主行 | 守卫通过后的正常记录（self-contained 或 framework-dependent；apphost 或 dotnet host） | 无需处理；用于对比 AppHost 与 .NET Host 行为 |
| 执行 `--help` / `--hash-password` / `--gen-cert` 也报守卫错误 | 守卫在离线参数之前执行（离线命令也从部署目录的形态判断开始） | 先修正形态（重建/换 x64 host），再跑离线命令 |

- **判定矩阵**：FDD 目录 + app-local 运行时文件 ⇒ 拒绝；自包含 + 经 dotnet host ⇒ 拒绝；非 x64 进程 ⇒ 拒绝（两种形态）；**合法 x64 自包含 apphost、干净 x64 FDD（x64 apphost 或 x64 dotnet host）⇒ 放行**。`DOTNET_ROOT`/`PATH` 指向本身不导致误报。
- **构建 vs 运行（别混淆）**：FDD **构建**与自包含同样用 `D:\Backup\dotnet`，关键参数 `-r win-x64 --self-contained false`（apphost 由 RID 决定为 x64，不需 x64 SDK）；FDD **运行**需 x64 runtime host（本机 `D:\Backup\dotnet-x64` 的 host/shared 完好；其 SDK/packs 本机损坏不能构建）。只在本机：`D:\Backup\dotnet-x64` 不能当构建器，`D:\Backup\dotnet` 不要当 FDD 运行 host。
- **FDD 状态**：FDD 仅开发/多开；**FDD 构建通过且产物/守卫静态校验完成**（framework、x64 apphost、无 app-local、9 插件 sha 复算 9/9、静态资产齐备；`build\out` 未污染；守卫代码评审通过），**运行期与卡顿问题仍由用户手动测试**；本页的守卫行为按源码/静态校验记录，不宣称运行期已验证。详见 `XingYu-Launcher-Server/README.md`「启动守卫」与 06 §2。

---

## 回滚到旧版（v0.1.1）后起不来：`hostfxr.dll` / `0x800700C1`

⚠️ R2 A5 演练实测：只把旧的 `xyl_server.exe`（0.1.1，**x86** 框架依赖）与 dll/deps/runtimeconfig 换回部署目录、保留 v2 自包含新增的 **x64** 运行时文件 → 启动失败：

```text
Failed to load [...\hostfxr.dll], HRESULT: 0x800700C1
... Ensure the library matches the current process architecture: x86.
```

- **修复**：回滚前先移除 v2 新增的 x64 运行时文件（`hostfxr.dll` / `coreclr.dll` / `clrjit.dll` / `System.*.dll` / `createdump.exe` 等约 187 个，只保留旧部署原有文件），再换回旧 exe/dll/deps/runtimeconfig；旧版是框架依赖，**设 `DOTNET_ROOT=D:\Backup\dotnet`** 后启动（旧版不需要这些 v2 运行时文件）。
- **数据不动**：`users.json`/`skins.json`/`audit.jsonl` 等原样保留；旧版忽略 `plugins/`、`plugins-state.json`、`ratelimit.json`、`XingYu.*`。v2 新用户、v2 追加的审计行在旧版仍可见。
- 回滚期间旧版写出的**无链审计行**再切回 v2 时按 trailing legacy 容忍（`chainOk` 仍 true）；完整步骤见设计文档 07 §3 与 [Security & Deployment](Security-and-Deployment)。

---

## 管理台打不开 / 401

- v2 **没有出厂口令**。首次启动若 `server.json` 未配置管理员凭据，随机口令已写入 `admin.password`，且**只在控制台打印一次**（日志文件里没有）；忘了就改 `admin.password` 或 `server.json` 后重启。
- `/auth/login` 是**玩家登录**；管理员登录在 `/admin` 登录卡片（POST `/api/v1/admin/login` → `localStorage[xyl_admin]`）。
- `/api/v1/*` 未授权一律 401 + 统一信封（不 302）；面板 JS 收到 401 会清 `xyl_admin` 并跳回 `/admin`。旧版"提示去 /admin 重登"文案已作废。

---

## 客户端起不来 / 闪退 / 白屏（v2 新布局）

- **弹框提示找不到 `XYLData\\bin\\XingYu.Main.dll`，或 `LoadLibraryEx` 失败（含路径 + `GetLastError`）**：
  - 确认用当前源码 `build.cmd`（旧布局升级先 `build.cmd clean`）完整构建；`build/out/` 根目录只应有 `XYL.exe`，`XYLData/bin/` 应有 `XingYu.Main.dll`、`XingYu.CEF.API.dll`、`XingYu.Logger.dll`、`XingYu.Core.dll`、`API.OS.dll` 及 CEF 运行时。
  - 不要从旧布局只复制 `XYL.exe`；旧 `XY*.dll` 已不再使用（v2 改名为 `XingYu.*`，且都在 `XYLData/bin`）。移动/分发程序要整目录带上 `XYL.exe` + `XYLData/` + `.minecraft/`。
  - 排查杀软隔离/误删 `XYLData`，或只拷贝了 exe 没带 `XYLData`。
- **白屏 / scheme 加载失败 / CEF 无法启动**：
  - CEF 运行时必须在 `XYLData/bin`（`libcef.dll`、`*.pak`、`icudtl.dat`、`locales/`（即 `bin/locales`）、swiftshader 等）；前端必须在 `XYLData/WebUI`（scheme 根）。
  - 根目录若残留**旧布局的 `libcef.dll`**（升级没 clean 干净），可能被抢先加载；执行 `build.cmd clean`（构建期清理 target 按白名单删除旧根目录产物，并保留 `.minecraft`/`XYLData/Config`/`ChromiumData` 等）。
  - 看 `XYLData/Config/logs/xyl.log` 与 `cef.log`；`XYL.exe --diagnose` 可确认 `exeDir`/`dataDir`/`logPath`/`cefVersion`（`cefVersion` 从 `XYLData/bin/libcef.dll` 读取）。
- **旧布局升级（≤v0.1.0）**：不做全量自动迁移——`build.cmd clean` 重建；首次启动把 `XYLData/ChromiumData` **best-effort** 改名为 `XYLData/Chromium`；`.minecraft`、配置/日志不动。详见 `docs/CLIENT-LAYOUT.md` §8。

## 浏览器打不开 https 端口：`ERR_SSL_VERSION_OR_CIPHER_MISMATCH`

⚠️ 这是 Win7 上最容易踩的坑（旧版 Kestrel 与 v2 自研 Web 层都踩过同一根因）。

- **现象**：`https://127.0.0.1:7011` 显示"此网站无法提供安全连接 / 客户端和服务器不支持一般 SSL 协议版本或加密套件"
- **根因**：Win7 SChannel 不指定协议版本时会挑 **TLS 1.0** 协商；现代浏览器已彻底移除 TLS 1.0/1.1。
- **v2 现状**：自研 Web 层用 `SslStream` **显式钉死 TLS 1.2**（`allowLegacyTls=false` 时 fail-closed），并在启动后做真实握手自检。排查三件事：
  1. `server.json` 里 `https.allowLegacyTls` 为 `false`（不要改成 true）；
  2. 启动日志没有「HTTPS 自检未通过：本机 SslStream 不能以 TLS 1.2 握手」；
  3. `/admin/security` 的 `tls` 与 `https-protocol` 均为 `ok`。
- 若 SslStream 自检失败：改用反向代理终结 TLS（见 [Security & Deployment](Security-and-Deployment)），或只用 HTTP 并限制在本机/内网。

---

### 冷启动时 HTTPS 自检失败（E-05，已修复，R3b）

- 旧现象（旧产物/≤R3）：冷启动日志 `ERROR [web] HTTPS 自检失败：本机 SChannel 无法以 TLS 1.2 提供服务（The operation was canceled.）`（5s 自检超时）；`/admin/security` 的 `tls` / `https-protocol` 为 `err`，但外部 `https://…/api/v1/health` 200、证书正常。
- 现行行为（R3b 03:25 产物起）：自检 = **预热 300ms → 单次超时 10s → 失败隔 500ms 最多重试 1 次（共 2 次尝试）**；只有 TLS 1.2 握手成功才置 `Ok=true`（fail-closed，不静默降级；两次仍失败记 ERROR + `Ok=false`，`https-protocol` 仍 `err`）。冷启动日志：`HTTPS 自检通过：第 1/2 次尝试（单次超时 10000ms，预热 300ms，重试 0 次）：本机可用 Tls12（…）`，无需 warmup 重启；R3b 冷启动 A1 465/0/3、A2 38/0×2 一次通过。
- 若仍失败：看日志是否两次尝试都失败（坏证书/协议不兼容，属真实故障，不要当环境问题）；旧构建可临时 warm 重启对照（`tests/DIFFS.md` §6/§7）。

## 客户端连不上 HTTPS 服务端 / 证书错误

- 客户端 RPC 与下载统一走 **WinINet**（系统代理；回环直连）；Win7 的 `winhttp.dll` 6.1.7600 不支持 TLS 1.2，因此**不要**再用 WinHTTP 路径。
- 自签证书需先让 Windows 信任（或换受信任证书）；客户端不提供"关闭证书校验"开关。证书不受信时界面会显示可读错误。
- 服务端地址填**根地址**（如 `https://xyl.example.com/`），不要带 `/api/yggdrasil/` 后缀。

---

## 跑 A1 门禁失败（干净部署先跑 A2 再跑 A1，E-04）

⚠️ 干净部署（无 `users.json`）上直接先跑 `tests/panel_selftest.mjs` 会有 2 条失败：快照用户列表里没有真实账号 `Steve`、恢复 `Steve` 返回 404。原因：A1 section 33 假定 `users.json` 已有 `Steve`；A2（`yggdrasil_selftest.ps1`）的 `authserver/authenticate` 会用 `Steve/pw123` 自动注册。

**正确顺序**：临时部署 → 先跑 A2（HTTP 与 HTTPS 均 38/0；HTTPS 加 `-AllowSelfSigned`）→ 再跑 A1（465/0/3）。不要为此改断言（`tests/DIFFS.md` §6 E-04；`tests/README.md` §3/§7）。

---

## 日志文件越来越大 / 清理日志（logRetentionDays）

- `server.json` 新增 `logRetentionDays`：**默认 30**；`0` = 永久保留（跳过清理）；负数/非整数/非法 → 回退 30 并 WARN。
- 清理范围：**部署根顶层 `server-*.log`**；启动时清理一次，跨天 rollover 时再清理一次；**不删当天文件**、不删非匹配文件；文件名日期可解析时要求「文件名日期与 mtime 都早于截止日」才删（保守），不可解析时只看 mtime；结果记一行 INFO（删除/保留数量）。
- 日志目录仍在**部署根**（不是 `logs/`）；`server-*.log` 之外的文件（如 `audit.jsonl`、`lead-start*.log`）不归此机制处理。迁 `logs/` 为 backlog（04 §3、06 §5）。

---

## 构建卡住不动（CPU 个位数、长时间无输出）

⚠️ 残留的 Roslyn 编译器服务（`VBCSCompiler`）卡死。杀掉它：

```powershell
Get-Process VBCSCompiler | Stop-Process -Force
```

或在手动 `dotnet publish` 时加 `-p:UseSharedCompilation=false`（`build-server.cmd` 内部 publish 可同样加；通常杀进程即可）。

## 构建报"文件被锁定"

⚠️ `xyl_server.exe` 正在运行。先 `taskkill /F /IM xyl_server.exe /T` 再构建；`build-server.cmd` 的 publish 阶段也会遇到。

## 偶发 `Fatal error. Internal CLR error. (0x80131506)`

⚠️ 这台机器（Win7）的已知环境问题，与代码无关。`build-server.cmd` 与 `build.cmd` 已内置重试（服务端 publish 至多 3 次）。

## 构建机拉不到 NuGet 运行时包（NU1301 / TLS 握手失败）

⚠️ 本机构建 `XingYu-Launcher-Server` 需要 `Microsoft.NETCore.App.Runtime.win-x64`（self-contained）；`api.nuget.org` 在 dotnet 内 TLS 握手失败。
`build-server.cmd` 默认改用华为云镜像 `https://repo.huaweicloud.com/repository/nuget/v3/index.json`；可用 `XYL_NUGET_SOURCE=<url>` 覆盖，`default` = 走机器配置源。首次会下载到 `.scratch\dotnet-home`（已 gitignore，约 322MB）。

---

## 控制台中文乱码 / `chcp 65001` 之后连 echo 都报错

⚠️ Win7 上 `chcp 65001` 有缺陷：切过去后连 `echo` 都报 "The system cannot write to the specified device"。

- 服务端**不要**设 `Console.OutputEncoding`：.NET 在真实控制台下本来就以 Unicode 写控制台，
  重定向到文件时也写 UTF-8 字节，都不需要代码页配合。
- 启动器的日志模块对真实控制台走 `WriteConsoleW`、对重定向走 UTF-8 字节，两条通道分开处理。

---

## 游戏启动后一闪而过，面板毫无反应

已修。`xyl_launch.cpp` 把进程句柄交给独立的 `ProcessWatcher` 线程，
退出码带中文解释推给页面（`window.__xylGameExit`），例如：

```
游戏异常退出：0xC0000005（访问冲突），请查看上方日志
```

常见退出码：`0xC0000005` 访问冲突 / `0xC0000135` 缺少 DLL / `0xC00000FD` 栈溢出 / `1` 一般错误。

---

## 明确"正在准备版本"卡很久

分两种情况：

1. **正常**：首次安装 `client.jar`(23MB) + libraries + assets，确实要几分钟。
   日志会滚动出现下载条目；面板显示"正在准备/启动中"。
2. **异常**：半开 TCP / IE 代理失效导致下载不返回。WinINet 已有三档超时 + 总时限兜底，
   超时会写 `download timeout after N ms` 并删掉半截文件。

若再次出现"永远不动"，看日志有没有进度；没有就是网络层卡住。

---

## 点了"开始游戏"没反应，或者游戏起了两份

- **重复点击已被拦**：native 侧有 `g_launching` 原子闸门，第二次会返回
  `{"ok":false,"error":{"code":"BUSY",...}}`，日志里带"上一轮已进行 N 秒"。
- 若长时间 BUSY 不动：worker 可能真卡死了。**恢复手段是重启客户端**——刻意不做超时自动放闸，
  因为自动放闸会把"双 worker 并写 `assets/objects`"的原始缺陷重新引回来。

---

## 改了 `ui/` 却没生效

`ui/` 由独立 ALL 目标 `xyl_ui_sync` 在每次 `cmake --build` 时同步到 `build\out\XYLData\WebUI\`（v2 新布局；不再输出 `build\out\ui\`，scheme 根为 `XYLData/WebUI`）。不需要重新链接 `XYL.exe`，但**必须触发一次构建/同步**；不要直接改 `build\out\XYLData\WebUI`，下次构建会被覆盖。

---

## 登录"随便填都能成功"

这是**设计行为**，不是漏洞：`/api/v1/auth/login` 对不存在的用户名会**自动注册**（离线服语义）。

若你不想这样，用面板的 `/admin/access` 切到 `closed`（只允许已存在账号）或 `whitelist`。

---

## 端口 7010 被占用

```powershell
Get-Process -Name xyl_server | Stop-Process -Force
```

或改 `server.json` 的 `port`（**改了要重启**），客户端设置页的服务端地址也要同步改。

---

## 客户端找不到 Java

面板的「版本设置」页有「自动探测」按钮，会列出候选（`JAVA_HOME` / `runtime/` / `ProgramFiles` / `PATH`）。
候选链按版本号从新到旧，`javaw.exe` 优先、`java.exe` 兜底。

⚠️ Win7 上**只有 Liberica JDK 17 实测可用**，标准 Temurin 17 不行。

另外启动前会按版本 JSON 的 `java_major` 做预检：低于要求的候选会跳过并记 INFO；
探测失败仍然放行（宁可让它试，也不要把游戏挡死）。

---

## API 错误文案语言（N1）：发了 `X-XYL-Lang: en` 仍返回中文？

- 规则：默认 `zh-CN`；`X-XYL-Lang`（`zh-CN`/`en`，前缀归一）优先，否则 `Accept-Language`（按 q）取首个受支持语言，否则 `zh-CN`；不受支持的 `X-XYL-Lang` 会回落 `Accept-Language`。**只本地化 `error.message`**（及 429 的 Yggdrasil `errorMessage`）；`error.code`/状态码/信封不变；Yggdrasil 协议 `error` 保持英文协议串。
- 已覆盖：Web 管线 404/500/429、宿主内建（含插件操作）、Platform 账号/皮肤路由、Feat.Admin 部分 401。
- **6 插件管理员 401 已本地化（R3b 终验）**：`Feat.Security` / `Feat.Observe` / `Feat.Data` / `Feat.Tools` / `Feat.Content` → en `Admin token is missing, malformed, or expired`（zh 不变）；`Feat.Ops` → en `Admin token required`（zh「需要管理员令牌」）；状态码 401 / 信封 `UNAUTHORIZED` 不变。**未逐条审计**：插件内其它非管理员 401/403/503 等文案仍可能为中文（N1 后续扩面，以实现为准）。CORS 允许头仍冻结为 `Content-Type, Authorization`（不含 `X-XYL-Lang`）；跨域页面用 `Accept-Language` 或同源请求带自定义头。
- 详见 03 §1.1 与 `tests/baseline/r3-20261225-l10n.log`。

---

## 皮肤不显示

v2 皮肤链路：`platform·skins` 提供 `GET /skins/{uuid}.png`（A 级）与 `ISkinStore`；`feat.content` 管 `/admin/skins`、`/admin/skinpool`；`feat.admin` 管玩家自助 `/api/v1/user/skin*` 与 `/admin/skinupload` 开关/配额。

1. 对应插件是否 `loaded`（`/admin/plugins` 或 `GET /api/v1/admin/plugins`）？`feat.content` 缺失只会跳过（非 A 级），但皮肤管理就没了；`feat.admin` 是 A 级属主，缺包会让宿主启动失败。
2. `GET /skins/{uuid}.png` 能不能取到？（404 检查 `skins.json` 与 `skins/{uuid 无横线}.png` 是否一致）
3. 玩家用的是**离线 UUID**（由用户名派生）；改名 = 换号，皮肤不会跟着走。
4. 玩家自助上传默认**关闭**（`skinupload.json` 未配置 = 关闭，上传 403 `FEATURE_DISABLED`），需在 `/admin/skinupload` 开启；删除不受开关限制。

---

## 面板某项功能消失了 / 插件没装上

v2 里 37 个功能由 7 个 `feat.*` 插件经 `ctx.Feature()` 登记：

1. 先看 `/admin/plugins`（或 `GET /api/v1/admin/plugins`）的 `status`：`loaded` / `disabled` / `failed` / `rejected`，以及 `lastError`。
2. 非 A 级 T3 插件缺失/损坏/依赖失败 = 跳过 + ERROR（其余功能不受影响）；检查 `plugins-state.json` 是否被记成 `enabled=false`（停用过），用 `enable <id>` / `POST /api/v1/admin/plugins/enable` 恢复。
3. `feat.content` / `feat.tools` / `feat.admin` 缺失或对应 A 级路由缺失 = **启动失败**，必须补齐包（重新 `build-server.cmd`）。
4. 插件内部某个功能注册失败只会记 ERROR（"功能 xxx 注册失败"），看 `server-*.log`；`GET /api/v1/admin/features` 返回当前已装配的 37 条 id。
5. 改了插件文件要 `reload <id>`（或面板重载）才生效；sha 校验不通过会拒载并保留旧版。
