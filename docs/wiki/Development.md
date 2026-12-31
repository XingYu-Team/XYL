# Development

> 面向 **v2 服务端**（`XingYu-Launcher-Server/`，v0.2.0）：最小宿主 + 自研 Web 层 + **运行时插件**。
> 设计基线：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md`（01 架构/03 契约/05 面板/06 部署为常用）；**v2 契约权威是 `03-api-contract.md`**（仓库 `docs/API.md` 为 v0.1 历史对照，不再作为 v2 唯一权威）；契约代码：`XingYu.SDK/`；实现约定见 `AGENT-RULES.md`。
> 旧 C# 服务端的"一个 `FeatureXxx.cs` 反射装配"流程已废弃，仅保留在 [HANDOFF](../HANDOFF.md)（历史归档）。

## 加一个面板功能的完整流程（v2）

v2 里功能以**运行时插件包**交付（9 包：`platform` / `panelcore` / 7 个 `feat.*`）。新增一个面板功能 = 在对应特性插件工程里加一个 Feature 类，并在 `Register(ctx)` 里登记；跨插件依赖走 `ctx.Resolve<T>()`。

### 1. 在所属插件里实现并登记

以 `XingYu.Plugin.Feat.Tools` 为例（`pages/hello.html` 是完整 HTML 文档）：

```csharp
// XingYu.Plugin.Feat.Tools/HelloFeature.cs
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

internal sealed class HelloFeature
{
    private readonly IPluginContext _ctx;
    public HelloFeature(IPluginContext ctx) { _ctx = ctx; }

    public void Register()
    {
        _ctx.Feature("hello", "示例", "/admin/hello");   // 37 条功能目录的来源
        _ctx.Page("/admin/hello", "hello");              // 读插件包 pages/hello.html
        _ctx.Nav("工具", "/admin/hello", "示例");

        _ctx.Route("GET", "/api/v1/admin/hello", async req =>
        {
            if (!_ctx.Resolve<IAdminAuth>().IsAdminToken(req.BearerToken))
            {
                await req.WriteErrorAsync("UNAUTHORIZED", "管理员令牌缺失、格式错或已过期", 401);
                return;
            }
            await req.WriteOkAsync(new { greeting = "hello" });
        });
    }
}
```

在插件入口 `ToolsPlugin.Register(ctx)` 里调用 `new HelloFeature(ctx).Register()`（可沿用现有 `RegisterOne` 的"单功能失败只记日志、不影响其余功能"包装；`ctx.Feature` 记得登记，否则 `/api/v1/admin/features` 少一条）。

`pages/hello.html` 是**完整 HTML**（`<html lang="zh-CN">`、`<div id="xyl-nav"></div>`、`/panel/asset/wwwroot/panel.css`、`/panel/asset/wwwroot/panel.js`）；宿主用 `TemplateRenderer` 做 `{{var}}`（转义）/ `{{raw:var}}`（不转义）替换，模板只消费 `PageData.Vars`（在 `Register` 时构造，静态）。

### 2. 构建与运行

```bat
cd XingYu-Launcher-Server
REM 默认：自包含 win-x64 -> build\out（发布用）
build-server.cmd
REM FDD win-x64（同一 D:\Backup\dotnet + -r win-x64）-> build\out-fdd（开发/多开）
build-server.cmd fdd
REM 自包含直接运行（不要用 dotnet 运行自包含 DLL）
build\out\xyl_server.exe
REM FDD 运行（x64 .NET 10 runtime；运行测试留给用户）：
REM D:\Backup\dotnet-x64\dotnet.exe build\out-fdd\xyl_server.dll
```

- 两种形态各自把插件输出到 `<out>\plugins\<id>\`（`Main.dll` + `manifest.json` + `pages/` + `lib/`），并回填 `manifest.sha256 = Main.dll 的 SHA-256`；`<out>` 为 `build\out`（自包含）或 `build\out-fdd`（FDD）。
- 参数：`build-server.cmd fdd` / `build-server.cmd fdd clean`；`clean fdd` 不支持；其它未知参数打印 usage 后非零退出。`clean` 会删整个 `build\`（含 `build\package` 与另一输出目录）。
- 构建/隔离：**FDD 构建与自包含同样用 `D:\Backup\dotnet`**（FDD 不要求 x64 SDK；关键是 `-r win-x64 --self-contained false`，apphost 架构由 RID 决定）；FDD **运行**需 x64 runtime（本机 `D:\Backup\dotnet-x64` 的 host/shared；其 SDK/packs 本机损坏不可构建）。不带 `-r win-x64` 的 FDD 构建会产出 x86 apphost（`bin\Release\net10.0\xyl_server.exe` 即 x86，守卫拒绝）。两个输出目录不要互相复制运行时文件。启动时 `RuntimeFormGuard` 会拒绝 FDD+app-local 运行时、自包含经 dotnet host、非 x64 进程（stderr 中文说明 + 退出码 2，不启动服务）；合法 x64 自包含 apphost 与干净 x64 FDD 放行。守卫细节见 `XingYu-Launcher-Server/README.md` 与 06 §2。
改了已装载插件后：`/admin/plugins` 点重载、`XingYu> reload <id>`，或 `POST /api/v1/admin/plugins/reload {"id":"feat.tools"}`（热重载为影子路由表原子切换；失败保留旧版）。**v1 仅 T3 可启停/重载**（T1/T2 返回 `NOT_SUPPORTED`）。

### 3. 验证

- 管理接口：无令牌 401 信封；`Bearer <管理员令牌>` 200。
- `GET /api/v1/admin/features` 37 条里出现新功能；`/admin/plugins` 中插件 `status=loaded`。
- 旧 A1（`panel_selftest.mjs`）门禁已入树 `XingYu-Launcher-Server/tests/` 并跑出基线（R3b：A1 465/0/3、A2 HTTP/HTTPS 各 38/0；先 A2 后 A1）；差异冻结见 `tests/DIFFS.md` 与 07 §4（D6 功能页导航客户端渲染、D7 插件入口、D8 `/auth/login` 玩家登录、D9 测试入树、D10 R3 复跑）；详见本页「测试约定」。

---

## 插件接口速查（`IPluginContext`，见 `D:\Backup\Docs\XingYu-Launcher\server\01-architecture.md` §3）

| 成员 | 说明 |
|---|---|
| `Config` / `Log` / `Store` | `server.json` 只读视图（含 `plugins:{id}` 节）/ 带插件 id 前缀的 `ILog` / 按 allow-list 隔离的 `IStore`（原子写 + 坏文件隔离） |
| `Route(method, path, handler)` | 精确路由（无通配；method 大写规范化）。A 级路径参数端点在 platform 的 `Pre` 里前缀匹配 |
| `Page(path, templateId, model?)` | 页面（完整 HTML 模板 `pages/<templateId>.html`，`PageData.Vars` 静态） |
| `Nav(group, href, label)` | 导航申报；`INavCatalog` 可读当前项；`/panel/nav` 供 `panel.js` 客户端渲染 |
| `Pre(hook)` / `Observe(observer)` / `LogTee(tee)` | 前置（true=短路）/ 请求后置（含 404）/ 日志行订阅 |
| `Schedule(name, spec, job)` | 计划任务；注销/停用时取消（Task.System，宽限默认 3s） |
| `Command(name, summary, run)` | 向 `XingYu>` 注册命令；随属主摘除 |
| `Feature(id, title, href?)` | 面板功能目录登记（37 条；全进程唯一；随属主摘除） |
| `Provide<T>(service)` / `Resolve<T>(pluginId?)` | 服务登记/解析（同类型唯一；不带 pluginId 先宿主服务再已启用插件；`Resolve(pluginId)` 只查该插件） |

**可解析的宿主/插件服务（SDK 接口）**：`IAdminAuth`、`IAccountStore`、`ISkinStore`、`IBanStore`、`INavCatalog`、`IPluginCatalog`、`ICommandRegistry`、`ITaskScheduler`、`IMetaDownloader`、`IRateLimiter`、`IAppConfig` 等（以盘上 `XingYu.SDK/` 为准）。

**钩子绝不能抛异常**：宿主对 Pre/Observe/LogTee/页面渲染会 catch 并继续（fail-open）；自己包 try/catch，并在异常时选择明确的安全行为 + 记 `ERROR`。

---

## 硬性约定（v2）

1. **插件只引用 `XingYu.SDK`**（+ BCL）；禁止引用 Web 层/主进程/其他插件的内部类型；跨插件取数只经 `Resolve`（SDK 接口）。跨 ALC 只允许传 SDK 契约类型。
2. `manifest.json`（`id/name/version/tier/depends/entry/sha256`）是插件身份；目录名/包名只是展示名。`entry` 类型必须在插件自己的 ALC（`Main.dll`）里解析且实现 `IWebPlugin`；实例的 `Id/Tier/Depends` 必须与 manifest 一致，否则拒载。
3. 动态文本进 HTML 必须转义（模板 `{{var}}`）；前端一律 `createElement` + `textContent`，**禁止 `innerHTML` 拼数据**；ES5、无框架、无构建链、无定时器（按需执行）；令牌只从 `localStorage` 读。
4. **401 契约**：`/api/v1/*` 未授权一律 `401` + 统一信封，**禁止 302/HTML 替代**；面板 JS 收到 401 清 `localStorage[xyl_admin]` 并 `location.replace('/admin')`（用户侧清 `xyl_token` → `/auth/login`）。
5. 管理接口第一行鉴权：`Resolve<IAdminAuth>().IsAdminToken(req.BearerToken)`；用户接口用 `IAccountStore.TryValidateUserToken`。未配置管理员时管理台禁用，仍按 401 语义。
6. 危险操作（删号/删备份/清缓存/全部下线）服务端必须校验 `confirm` 字面量（如用户名/APPLY），不只靠前端弹窗。
7. 数据只经 `IStore` 读写（allow-list；原子写；坏文件隔离）；不要直接 `File.*` 写数据文件。跨插件只读文件走 allow-list 或 `Resolve`（如 `ISkinStore`/`IBanStore`/`IAccountStore`）。
8. **不改 37 功能编号**（v1 不加第 38 号功能）；宿主内建页 `/admin/plugins` 不计入 37；`ctx.Feature` 与 `/api/v1/admin/features` 一致。
9. **A 级契约不可动**：`/api/yggdrasil/*`、`/api/v1/*`、ALI、皮肤语义、令牌共享；A 级路径属主是 `feat.content`（/api/v1/notice）、`feat.tools`（/api/v1/status）、`feat.admin`（/api/v1/user/skin*）——**缺包/损坏/对应路由缺失 = 启动失败**，显式停用需二次确认。
10. **i18n 与错误文案语言协商**：界面语言默认 `zh-CN`、用户显式切换（不按 `Accept-Language` 自动切换；切换只影响文案与 `<html lang>`）；前端字典键值（`data-i18n`），缺键回退中文。**API 错误文案**（N1 Phase 0）：默认 `zh-CN`；`X-XYL-Lang`（受支持 zh-CN/en，前缀归一）→ `Accept-Language`（按 q）→ zh-CN；只本地化 `error.message`（与 429 的 Yggdrasil `errorMessage`），`error.code`/HTTP 状态码/信封不变；Yggdrasil 协议 `error` 保持英文；CORS 允许头仍为 `Content-Type, Authorization`（不加 `X-XYL-Lang`）。插件需 `Resolve<ILocalizer>()` 并用 `req.Language` 的 key 返回文案；R3b 起 6 插件管理员 401 已本地化（Security/Observe/Data/Tools/Content 用 `admin.token_invalid`，Ops 用 `admin.token_required`；zh 文案不变）；**未逐条审计**插件内其它非管理员 401/403/503 文案（N1 后续扩面），新代码请接 `ILocalizer`。
11. **日志**：用 `ctx.Log`（LogBus）写部署根 `server-yyyyMMdd.log`；留存由 `server.json` 的 `logRetentionDays` 控制（默认 30；`0`=永久；负数/非整数→30+WARN；启动/跨天清理部署根顶层 `server-*.log`，不删当天/非匹配）；插件不要自建日志轮转，日志目录迁 `logs/` 为 backlog。

---

## 测试约定

- **A1/A2 门禁脚本已入树**（`XingYu-Launcher-Server/tests/`，R2）：`panel_selftest.mjs`（旧脚本 + DIFFS 补丁）、`panel_selftest.orig.mjs`（审计对照）、`yggdrasil_selftest.ps1`、`DIFFS.md`、`README.md`、`baseline/*.log`。运行方式见 `tests/README.md`。
  - **推荐门禁配置**：HTTPS + `server.json.adminPassword` 哈希 + `cert.pfx`，**临时部署目录**（17010/17011；勿在 `build/out`/生产实例跑）。基线：`panel 465 PASS / 0 FAIL / 3 SKIP`、`yggdrasil 38 PASS / 0 FAIL`。
  - 3 条 SKIP = `tests/DIFFS.md` 冻结的 D-01/D-02（功能页导航改客户端渲染）、D-03（`/user/skin` 分组归属），原断言保留、后续改 DOM 断言替换。
  - HTTP + `admin.password` 最小配置的 E-01..E-03（安全自检 10 项/全 ok/证书 daysLeft）是环境依赖失败，换推荐配置即过，**不要改断言**。
  - **R3 复跑（2026-12-25）**：留档 `tests/baseline/r3-20261225-*`；**warm 重启后** panel `465/0/3`，yggdrasil **HTTP 与 HTTPS 均 `38/0`**（HTTPS 用 `-AllowSelfSigned`）。**干净部署先跑 A2 再跑 A1**（或先 seed 账号 `Steve`）：冷启动先 A1 实测 `462/3/3` —— E-04（A1 假设已有真实账号 `Steve`，A2 的 authenticate 会自动注册）与 E-05（冷启动 HTTPS 自检 5s 超时；warm 后通过），已入 `tests/DIFFS.md` §6，未改断言。N1 抽检见 `baseline/r3-20261225-l10n.log`。
  - **R3b 终验（2026-12-25 03:25 产物）**：留档 `tests/baseline/r3b-20261225-*`；**冷启动一次完成（未 warmup）**，先 A2 后 A1：A2 HTTP/HTTPS 各 `38/0`、A1 `465/0/3`（exit 0）。**E-05 已关闭**：HTTPS 自检 = 预热 300ms + 单次 10s + 失败隔 500ms 最多重试 1 次（共 2 次尝试），仅 TLS 1.2 成功才 Ok（fail-closed）；冷启动第 1/2 次尝试即通过。**E-04 仍为顺序约定**（先 A2 后 A1；断言未改）。**6 插件管理员 401 已本地化**（Security/Observe/Data/Tools/Content：`Admin token is missing, malformed, or expired`；Ops：`Admin token required`；zh 不变）。发布包 zip SHA-256 `4aa01382…e5147`（A4 零例外）；`--gen-cert` 复测 2s 生成 exit 0。详见 `tests/DIFFS.md` §7、`tests/README.md` §8。
- **仍无**：xunit 插件单测工程、Web 协议套件、A3 卸载/泄漏断言；A1/A2 目前手工运行、CI 未接；A1/A2 之外专项（限流阈值跨重启、审计 trailing legacy、N3、维护 Pre 顺序）无独立断言；N1 仅复核 6 插件管理员 401，其它非管理员 401/403/503 文案未逐条审计（见下）。临时 harness/冒烟（未入库）与正式产物冒烟记录仍是补充证据（见项目缺口记录与服务端冒烟记录）。
- **FDD 测试边界（2026-12-28）**：`build-server.cmd fdd` → `build\out-fdd` 是开发/多开形态（不替代发布）；**FDD 构建通过，产物与守卫静态校验完成**（framework、x64 apphost、无 app-local、9 插件 sha 复算 9/9、静态资产齐备；`build\out` 未污染；守卫代码评审通过）；FDD/自包含的**运行期与卡顿**测试由用户/维护者手动执行；**未经明确授权不要自行启动服务做测试**——运行期与卡顿表现仍未实测，不宣称卡顿根因已证实。
- 写这类 HTTP 测试的已知坑（沿用旧经验，v2 仍适用）：
  1. **不能用「随机用户名 + 错密码」测限流**：未知用户名会**自动注册并返回 200**；必须用**已存在账号 + 错密码**（401 才计失败）。
  2. **不能用「`after=最大seq` 应返回空」测日志增量**：请求自身也会追加 ACCESS 行；断言应是"返回行的 `seq` 全部 > `after`"。
  3. **改密会吊销全部管理员令牌**：`POST /api/v1/admin/password` 成功（含"改回原密码"）后必须重新登录并重新赋值 token（且运行期改密仅本进程生效、不回写配置）。
  4. **测试必须可重复运行**：开头预清理测试账号，结束时恢复被改的配置（`maxPerDay`、`registration`、`maintenance` 等）。
  5. **写读同名一致性**：皮肤写入/读取统一 `skins/{uuid 无横线}.png`；端到端走一遍写→读链路。
- **A3 需补**：插件生命周期（装载→重载→停用→ALC 卸载）与 ×N 轮泄漏断言；已知 ALC 回收可能晚一两轮 GC（见项目缺口记录）。旧数据切换/回滚演练（R2 A5）显示回滚需按 07 §3 先移除 v2 自包含 x64 运行时文件（见 [Security & Deployment](Security-and-Deployment) / [Troubleshooting](Troubleshooting)）。

---

## 并行开发（v2 实践）

1. **按任务划分 write scope**（目录级）：SDK/Core.SDK/Web/Plugin.System/Command/Task/App/各插件互不越界；共享文件（sln/props/build 脚本）只由维护者统一修改。
2. **契约先行**：接口/字段/路由以 `XingYu.SDK/` 与 01/03 文档为准；发现的缺口写进项目缺口记录，不擅自改 SDK 或他人目录。
3. **尽早落盘、写完一个文件就返回**：宿主进程崩溃时已落盘成果可保留；重启先核实文件状态再补齐。
4. **统一构建由维护者统一做**：并行 `dotnet build` 会抢 `obj` 锁；开发者只做单工程 build（依赖齐备时）。Win7 构建偶发 `0x80131506`，重试即可。
5. 代码评审红线：跨 ALC 传内部类型、插件 static 持全局状态、热重载只切一半、注销漏摘命令/任务/服务/功能、A 级契约被改动。

---

## 客户端开发

- **不要跨 DLL 传 `std::string`/STL 容器**（`/MT` 静态 CRT）。跨模块用 `XY::String` 或调用方缓冲区。
- 只有 `XingYu.CEF.API` 链接 `libcef_dll_wrapper`；`XYL.exe` 不静态链接任何 XYL DLL、本身 CEF-free（运行时 `LoadLibraryExW` `XYLData\bin\XingYu.Main.dll`，CEF 子进程 `--type=` 同链；另以 `/MT` 静态链接 zlib 1.3.1，仅用于内嵌 bin 解包）。产物名/路径：`XYLData/bin/XingYu.Main.dll`、`XingYu.CEF.API.dll`、`XingYu.Logger.dll`、`XingYu.Core.dll`、`API.OS.dll`；根目录只有 `XYL.exe`（设计权威 `docs/CLIENT-LAYOUT.md` v2 §1/§2.2/§6）。
- **内嵌 bin 包（2026-12-30）**：`XYLData/bin` 全部文件由 `xyl_rc_embed` 打包为 `build/xyl_rc/rc.zip` 并以 RCDATA 101 注入 `XYL.exe`；改 bin 内容会自动重打/注入（指纹=名字+大小+mtime；极端时间戳/替换 exe 场景可能漏检，见 `docs/PITFALLS.md`）。`XYL.exe` 内嵌包**只有 bin**，`WebUI`/`Tools`/`Config`/`.minecraft` 不内嵌；真实缺 bin 解包未实测。
- **客户端插件运行时（首版，2026-12-30）**：`XYLData/bin/pkhost.exe` + `XingYu.Plugin.System.dll`（out-of-process，C ABI `pkPlugin*`/`PkEmbed*`）；插件放 `XYLData/Plugins/<id>/plugin.ini + dll`；首版不提供 CEF 集成；XYL 提供运行时托管（启动/停止/日志/状态）与宿主“插件”管理页（列表/加载/卸载/重启，经 `/xyl/plugin/list`、`/xyl/plugin/job`、`/xyl/plugin/job/result`；`call` 后端可用但页面未用）；插件可直接使用公开 C ABI（`API.OS` `xyos_*`、`XingYu.Core` `xyjson_*`，公共头 `xyl_os_c_api.h`/`xyl_json_c_api.h`/`xyl_c_api.h`，ABI v1；SDK staging `build/plugin-sdk`；`XYL_ROOT_DIR` 继承）；`CEF.API`/`Main`/`Plugin.System` 不在 C ABI、Logger 走 host log；插件自带页面/通用插件页面 UI、启动游戏/账号/服务端业务宿主 API 未实现。详见 `docs/PLUGIN-SYSTEM.md` 与 `sdk/plugin/README.md`。
- **所有 CEF 的 browser/frame 调用必须在 UI 线程**。从 raw 线程调用请走 `CefPostTask(TID_UI)`。
- 改 `ui/` 后构建会由 `xyl_ui_sync` 同步到 `build\out\XYLData\WebUI`（每次 `cmake --build`；scheme 根为 `XYLData/WebUI`，host 仍 `ui`）；改 DOM 的 id/class 时同步更新 `src/cef/xyl_client.cpp` 的 `kAutoTestJs`。
- 新增客户端路径/产物：DLL 与 CEF 运行时只进 `XYLData/bin`，前端只进 `XYLData/WebUI`，工具 jar 进 `XYLData/Tools`；路径统一走 `API.OS`（`XY::OS::BinDir()/WebUIDir()/ToolsDir()/ConfigDir()/ChromiumDataDir()`），不要自己拼 exe 路径。旧布局（`XY.*.dll` 在 exe 同级）不再使用；旧根目录产物由构建清理 target 处理（`build.cmd clean` 是旧布局升级的标准路径）。
- 客户端只读 CLI（`--version`/`--help`/`--diagnose`，退出码 0/2）见 [Client](Client)「只读 CLI」；不要在 CLI 路径引入 CEF/窗口/网络/写运行数据。注意 `XYLData\bin` 缺失时 `XYL.exe` 会在加载 Main 前先解包内嵌 bin，因此“CLI 不写运行数据”只在 bin 已存在时成立。
- **版本号硬编码（backlog）**：客户端 `0.1.0` 硬编码在三处——`src/main/xy_main.cpp`（CLI `kClientVersion`）、`src/main/xyl_command.cpp`（`ClientVersionString`）、`src/main/xyl_launch.cpp`（`launcher_version`）；服务端为 `0.2.0`。统一版本来源（单一常量/构建注入）列为后续项；新增客户端版本输出请复用其中一处，不要新增第四处。
- 客户端模块与命令见 [Client](Client) 与 `docs/CLIENT-LAYOUT.md`。
