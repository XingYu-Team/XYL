# XYL Server 重写 · 波次 1 并行规则（AGENT-RULES）

> Lead 维护。所有并行实现者必读。设计依据：已冻结的 v1 文档 D:\Backup\Docs\XingYu-Launcher\server\00-goals.md … 07-migration.md（与本文冲突时以设计文档为准，并写入 gaps 报告）。

## 0. 本轮目标
把 v1 设计落成 `XingYu-Launcher-Server/` 源码树首版：框架/系统层骨架 + 9 个运行时插件 + 37 功能的路由/页面/数据迁移。优先「可集成编译、契约正确、结构正确」，不追求本轮完成全部验收；未完成项写进 gaps。

## 1. 路径与工具
- 源码根：`D:\Backup\XYL\XingYu-Launcher-Server\`（git 分支 server-v2）
- 设计文档（只读）：`D:\Backup\Docs\XingYu-Launcher\server\00-goals.md` … `07-migration.md`
- 旧实现（只读参考）：`D:\Backup\XYL\src\server-cs\`
- .NET：`D:\Backup\dotnet\dotnet.exe`（10.0.404，net10.0，Win7 SP1 x64 目标）
- 禁止执行 git 命令（lead 统一提交）；禁止写记忆；禁止修改设计文档与旧代码。
- 不运行整 sln 的 dotnet build（并发锁 obj）。自检只在依赖齐备时单工程 `dotnet build <你的工程>.csproj`；依赖未齐就跳过并在返回中说明。

## 2. 工程 / 命名空间表

| 目录 | 程序集 | 命名空间 | 归属 |
|---|---|---|---|
| XingYu.SDK | XingYu.SDK | XingYu.Sdk | T02 |
| XingYu.Core.SDK | XingYu.Core.SDK | XingYu.Core.Sdk | T03 |
| XingYu.Web.Server.Core | XingYu.Web.Server.Core | XingYu.Web.Server.Core | T04 |
| XingYu.Web.Server | XingYu.Web.Server | XingYu.Web.Server | T04 |
| XingYu.Plugin.System | XingYu.Plugin.System | XingYu.PluginSystem | T05 |
| XingYu.Command.System | XingYu.Command.System | XingYu.Commands | T06 |
| XingYu.Console | XingYu.Console | XingYu.Console | T06 |
| XingYu.Down.mgr | XingYu.Down.mgr | XingYu.Downloads | T07 |
| XingYu.Task.System | XingYu.Task.System | XingYu.Tasks | T07 |
| XingYu.Server.App | XingYu.Server.App（exe: xyl_server） | XingYu.Server.App | T08 |
| XingYu.Plugin.Platform | Main.dll | XingYu.Plugins.Platform | T10 |
| XingYu.Plugin.PanelCore | Main.dll | XingYu.Plugins.PanelCore | T09 |
| XingYu.Plugin.Feat.Admin | Main.dll | XingYu.Plugins.Feat.Admin | T11 |
| XingYu.Plugin.Feat.Security | Main.dll | XingYu.Plugins.Feat.Security | T11 |
| XingYu.Plugin.Feat.Data | Main.dll | XingYu.Plugins.Feat.Data | T12 |
| XingYu.Plugin.Feat.Content | Main.dll | XingYu.Plugins.Feat.Content | T13 |
| XingYu.Plugin.Feat.Observe | Main.dll | XingYu.Plugins.Feat.Observe | T14 |
| XingYu.Plugin.Feat.Ops | Main.dll | XingYu.Plugins.Feat.Ops | T15 |
| XingYu.Plugin.Feat.Tools | Main.dll | XingYu.Plugins.Feat.Tools | T16 |
| XingYu.Web.wwwroot | 静态资产（无 csproj） | — | T09 |

- 插件工程程序集名固定 `Main`（`<AssemblyName>Main</AssemblyName>`）；发布到 `plugins/<id>/Main.dll` + `manifest.json` + `pages/` + `lib/`（第三方库）。T1/T2 固定形态 2 目录。
- 插件 id：platform / panelcore / feat.admin / feat.security / feat.data / feat.content / feat.observe / feat.ops / feat.tools。
- T01 负责根文件、19 个 csproj 初版（wwwroot 除外）、sln。
- 依赖方向：SDK ← Core.SDK / Web.Server.Core ← Web.Server ← Plugin.System / Command.System+Console / Down.mgr / Task.System ← Server.App；插件只引用 SDK（+ BCL）。

## 3. 写入范围
- 严格只写自己 team_task 的 write_scopes；共享文件（sln、Directory.Build.props、build-server.cmd、AGENT-RULES.md、README）只有 T01 或 lead 可写。
- gaps：`XingYu-Launcher-Server/gaps/<taskId>.md`（可创建 gaps/ 目录，只写自己的文件）。
- 不碰 build/、build-server/、build-server-cs/、src/server-cs/ 等旧目录。

## 4. 契约基线（硬约束）
- A 级：客户端契约逐字节冻结（03 §1）。`/api/v1/*` 用信封 `{"ok":true,"data":…}` / `{"ok":false,"error":{"code","message"}}`；错误码 BAD_REQUEST(400)、BAD_CREDENTIALS(401)、UNAUTHORIZED(401)、NOT_FOUND(404)、UPSTREAM_ERROR(502)、INTERNAL(500)，可增不可改。
- `/api/yggdrasil/*` 原生 JSON，不套信封；204 语义按 03 §1.3（validate/invalidate/signout/join 为 204；profile 不存在 204；hasJoined 无结果 204）。
- B 级管理面：同路径、同信封、同语义，字段可增不可删。路由全表见 02 §2、03 §4。
- 管理接口未授权一律 401+信封，禁止 302；面板前端收到 401 清 `localStorage[xyl_admin]` 并 `location.replace('/admin')`。
- ALI 只加在 HTML 页面（宿主自动注入）；JSON 不加。
- 数据：旧读新写、只增不改不删（04 §1）。文件名/归属按 04 §2。插件经 IStore allow-list 读写自己数据；跨插件取数只经 Resolve<T>（SDK 服务接口）。
- 不使用 ASP.NET Core / Kestrel 任何引用（D5）；Web 层由 XingYu.Web.Server 自研。
- 模板：`{{var}}` 自动转义，`{{raw}}` 显式不转义；前端 ES5、零 innerHTML、无框架、无定时器；令牌只从 localStorage 读。
- 以旧实现迁移：路由、字段、状态码、错误码、行为保持一致；旧 static 访问改为实例/服务注入。

manifest.json（源模板放插件工程目录；sha256 留空，发布时由脚本填 Main.dll 的 sha256）：

```json
{
  "id": "feat.admin",
  "name": "账号与访问",
  "version": "0.2.0",
  "tier": 3,
  "depends": ["platform", "panelcore"],
  "entry": "XingYu.Plugins.Feat.Admin.AdminPlugin",
  "sha256": ""
}
```

## 5. 编码约定
- net10.0、ImplicitUsings enable、Nullable disable、LangVersion latest（T01 在 Directory.Build.props 统一）；可执行工程 `InvariantGlobalization=true`。
- 只用 BCL + System.Text.Json；UTF-8 无 BOM；中文注释；文件头 1–3 行用途说明。
- 跨程序集类型必须 public（集中在 SDK）；其余 internal。不得把插件内部类型放入 SDK 全局静态或持久化状态。

## 6. 接口并行防撞
- T02 拥有 XingYu.SDK；其他任务**只读** SDK 目录，不修改其中文件。
- ReqCtx 响应方法名固定（SDK 可加不可改）：WriteOkAsync(object? data, int status = 200)；WriteErrorAsync(string code, string message, int status)；WriteJsonAsync(object? payload, int status = 200)；WriteHtmlAsync(string html, int status = 200)；WriteTextAsync(string text, int status = 200, string contentType = "text/plain; charset=utf-8")；WriteBytesAsync(byte[] bytes, string contentType, int status = 200)；WriteEmptyAsync(int status = 204)。请求成员：Method、Path、Query、Headers、BodyText、RemoteIp、BearerToken。
- 服务接口（SDK 提供，Platform 实现）：IAccountStore、ISkinStore、IBanStore、IMessageStore、IAccessStore、INoticeStore 等；T3 用 `IPluginContext.Resolve<T>()` 取服务。若 SDK 尚未提供你需要的服务接口：不要修改 SDK；先按最接近的 SDK 接口编码，并在 gaps 写清需要的签名/用途，lead 汇总后统一补。
- 盘上 SDK 代码优先于本文猜测；与设计文档冲突写进 gaps。

## 7. 工作流
1) team_task_get 读取 → team_task_update claim（expected_revision）。
2) 读本文、相关设计文档、旧源码。
3) 写源码（先核心后细节；写完一个文件即落盘，不攒到最后）。
4) 自检文件已落盘（目录列表/行数）。
5) 能完成则 team_task_update complete；部分完成则保留 in_progress 并在返回中说明。
6) 最终消息给 lead 简报（≤20 行）：状态、落盘文件、未完成/缺口、编译验证情况、下一步建议。


---

## 附录 A：Lead 决策（波次 1，2026-12-24，随子代理提问补充）

1. **SDK 补充（T02 落盘）**：`XingYuManifestAttribute(string json)`（程序集级，AttributeTargets.Assembly）；`NavItem(Group, Href, Label, Owner)` + `INavCatalog { IReadOnlyList<NavItem> GetAll(); }`；`PluginInfo(Id, Name, Version, Tier, Enabled, RootDirectory, EntryType)` + `IPluginCatalog { IReadOnlyList<PluginInfo> GetAll(); PluginInfo? Find(string id); }`。由 Plugin.System 作为**宿主服务**注册；`ctx.Resolve<INavCatalog>()` / `ctx.Resolve<IPluginCatalog>()` 不带 pluginId 也要能取到宿主服务。
2. **路由表唯一真源**：Core.SDK 的 COW 路由/登记表（Owner 属主，含 Route/Page/Nav/Pre/Observe/LogTee）；Plugin.System 在装载/热重载/注销时对它做原子操作，可另做只读投影（供 /admin/plugins、停用影响分析），但不得维护第二张并行路由表。
3. **命令注册**：Command.System 提供 `XingYu.Commands.CommandRegistry`（实现 `ICommandRegistry`）：`Register(string owner, string name, string summary, Func<ConsoleCtx, Task> run)`、`UnregisterOwner(string owner)`；Plugin.System 引用并调用；`IPluginContext.Command` 转发到它。
4. **任务注册**：Task.System 提供 `XingYu.Tasks.TaskScheduler`（实现 `ITaskScheduler`）：`Register(string owner, string name, ScheduleSpec spec, Action<PluginScope> job)`、`UnregisterOwner(string owner)`；Plugin.System 引用并调用。
5. **sha256 语义**：形态 2 = manifest.sha256 必须等于 Main.dll 的 SHA-256（64 位小写 hex）；形态 3 = 解包后 manifest.sha256 同样校验 Main.dll，另需**旁路文件** `<包文件名>.sha256` 校验整包（缺失/不匹配 = 拒载）；形态 1 = 内嵌 manifest 的 sha256 字段忽略，另需旁路文件 `<dll 文件名>.sha256` 校验该 dll（缺失/不匹配 = 拒载）。sha 缺失/不匹配一律 ERROR。发布构建脚本负责填 manifest、生成旁路文件（T01）。
6. **A 级停用保护清单**：`/api/v1/notice`、`/api/v1/status`、`/api/v1/user/skin`、`/api/v1/user/skin/delete`（方法不限）；启动装载后校验 notices/status/userskin 三属主均已注册对应路由，缺失 = 启动失败。
7. **v1 插件操作范围**：仅 T3 插件允许启用/停用/重载；T1/T2 的停用/重载请求返回明确错误（NOT_SUPPORTED），记入 gaps，设计文档待同步。
8. **entry**：`manifest.entry` = IWebPlugin 实现类型全名；若含逗号（程序集限定名）取逗号前部分；必须在**插件自己的 ALC** 中解析（不能是默认 ALC），且实现 IWebPlugin。形态 1 的 manifest 用程序集级 `XingYuManifestAttribute`。
9. **页面与模板**：功能插件用 `ctx.Page(path, templateId, model)`；宿主（Plugin.System）用 Core.SDK 的 `TemplateRenderer`（{{var}} 自动转义、{{raw}} 不转义）渲染插件 `pages/<templateId>`。PanelCore 的 `/auth/login` `/admin` `/user` 三个基础页由 PanelCore 自己渲染（可内置小渲染器或 WriteHtmlAsync），通过 `Resolve<INavCatalog>()` 取导航、`Resolve<IPluginCatalog>()` 取插件目录；`/panel/asset/{owner}/{file}` 由 PanelCore 实现：`wwwroot` 在 `AppContext.BaseDirectory/wwwroot`，插件目录来自 IPluginCatalog。
10. **公共脚本**：wwwroot 提供 `/panel/asset/wwwroot/panel.js`（ES5：读 localStorage[xyl_admin]、401 清 token 并 location.replace('/admin')、fetch 封装），基础页与功能页统一引用。
11. **PanelCore 不 404 /admin**：v1 默认启用管理台，始终注册 /admin。
12. **TemplateRenderer 归属**：T03 在 XingYu.Core.Sdk 提供 `TemplateRenderer`（供宿主使用）；插件不引用 Core.SDK，只引用 SDK。
13. **规则文件与 SDK 落盘优先**：T02 先落 SDK 核心接口文件再补细节；T01 先落 sln/props/csproj。其它任务若发现 SDK 尚未出现，按 01 §3 草案 + 本附录编码并把差异写进 gaps。


---

## 附录 B：SDK 最小接口面（Lead 冻结；T02 落盘；其他任务据此编码；T02 可加类型/成员，本表名称与语义不得改）

命名空间 `XingYu.Sdk`；全部 public。盘上 SDK 落盘后以盘上为准（应已包含本表）。

```csharp
public interface IWebPlugin { string Id { get; } string Title { get; } int Version { get; } int Tier { get; } IReadOnlyList<string> Depends { get; } void Register(IPluginContext ctx); }
public interface IPluginContext {
    IAppConfig Config { get; } ILog Log { get; } IStore Store { get; }
    void Route(string method, string path, Func<ReqCtx, Task> handler);
    void Page(string path, string templateId, PageData? model = null);
    void Nav(string group, string href, string label);
    void Pre(Func<ReqCtx, Task<bool>> hook);
    void Observe(Action<ReqCtx, long> observer);
    void LogTee(Action<string> tee);
    void Schedule(string name, ScheduleSpec spec, Action<PluginScope> job);
    void Command(string name, string summary, Func<ConsoleCtx, Task> run);
    void Provide<T>(T service) where T : class;   // 本插件向宿主注册服务，供其他插件 Resolve<T>()
    T Resolve<T>(string? pluginId = null) where T : class;
}
public interface IResponseSink { Task WriteAsync(int status, string contentType, IReadOnlyDictionary<string, string> headers, byte[] body); }
public sealed class ReqCtx {
    public ReqCtx(string method, string path, IReadOnlyDictionary<string, string> query, IReadOnlyDictionary<string, string> headers, string bodyText, string remoteIp, string? bearerToken, string host, string scheme, IResponseSink sink);
    public string Method { get; } public string Path { get; } public string Host { get; } public string Scheme { get; }
    public IReadOnlyDictionary<string, string> Query { get; } public IReadOnlyDictionary<string, string> Headers { get; }
    public string BodyText { get; } public string RemoteIp { get; } public string? BearerToken { get; }
    public bool ResponseStarted { get; } public int StatusCode { get; }
    public void SetHeader(string name, string value);
    public Task WriteOkAsync(object? data, int status = 200);
    public Task WriteErrorAsync(string code, string message, int status = 400);
    public Task WriteJsonAsync(object? payload, int status = 200);
    public Task WriteHtmlAsync(string html, int status = 200);
    public Task WriteTextAsync(string text, int status = 200, string contentType = "text/plain; charset=utf-8");
    public Task WriteBytesAsync(byte[] bytes, string contentType, int status = 200);
    public Task WriteEmptyAsync(int status = 204);
}
public sealed class PageData { public Dictionary<string, string> Vars { get; } public object? Model { get; set; } }
public sealed class ScheduleSpec { public string Name { get; } public TimeSpan Interval { get; } public DateTimeOffset? FirstRunAt { get; } public ScheduleSpec(string name, TimeSpan interval, DateTimeOffset? firstRunAt = null); }
public sealed class PluginScope { public string PluginId { get; } public CancellationToken Cancelled { get; } }
public sealed class ConsoleCtx { public string Name { get; } public string[] Args { get; } public string RawLine { get; } public Action<string> WriteLine { get; } public Action<string> WriteError { get; } }
public interface IStore { Task<bool> ExistsAsync(string relativePath); Task<string?> ReadTextAsync(string relativePath); Task<byte[]?> ReadBytesAsync(string relativePath); Task WriteTextAsync(string relativePath, string text); Task WriteBytesAsync(string relativePath, byte[] bytes); Task<bool> DeleteAsync(string relativePath); Task<IReadOnlyList<string>> ListAsync(string relativeDir, string searchPattern = "*"); }
public interface ILog { void Debug(string m); void Info(string m); void Warn(string m); void Error(string m); }
public interface IAppConfig { string Bind { get; } int Port { get; } bool HttpsEnabled { get; } int HttpsPort { get; } int AdminTokenMinutes { get; } bool SecurityHeaders { get; } IReadOnlyList<string> TrustedProxies { get; } string? GetPluginValue(string pluginId, string key); IReadOnlyDictionary<string, string> GetPluginSection(string pluginId); }
public interface ICommandRegistry { void Register(string owner, string name, string summary, Func<ConsoleCtx, Task> run); void UnregisterOwner(string owner); }
public interface ITaskScheduler { void Register(string owner, string name, ScheduleSpec spec, Action<PluginScope> job); void UnregisterOwner(string owner); }
public sealed record NavItem(string Group, string Href, string Label, string Owner);
public interface INavCatalog { IReadOnlyList<NavItem> GetAll(); }
public sealed record PluginInfo(string Id, string Name, string Version, int Tier, bool Enabled, string RootDirectory, string EntryType);
public interface IPluginCatalog { IReadOnlyList<PluginInfo> GetAll(); PluginInfo? Find(string id); }
[AttributeUsage(AttributeTargets.Assembly)] public sealed class XingYuManifestAttribute : Attribute { public XingYuManifestAttribute(string json); public string Json { get; } }
public interface IAdminAuth { bool IsEnabled { get; } bool IsAdminToken(string? token); int ActiveTokenCount { get; } string? IssueToken(string password); Task<bool> ChangePasswordAsync(string? currentPassword, string newPassword); void RevokeAll(); }
public sealed class UserSummary { public string Username { get; set; } public string Uuid { get; set; } public DateTimeOffset CreatedAt { get; set; } public bool Online { get; set; } }
public sealed class UserIdentity { public string Username { get; set; } public string Uuid { get; set; } }
public interface IAccountStore { int UserCount { get; } int ActiveTokenCount { get; } IReadOnlyList<UserSummary> ListUsers(); bool UserExists(string username); bool TryGetUser(string username, out UserSummary? user); bool ValidatePassword(string username, string password); string? CreateUser(string username, string password); bool DeleteUser(string username); bool SetPassword(string username, string newPassword); void RevokeUserTokens(string username); void KickUser(string username); bool TryValidateUserToken(string token, out UserIdentity? identity); string? GetUuid(string username); }
public sealed class SkinInfo { public string Uuid { get; set; } public string Username { get; set; } public string Model { get; set; } }
public interface ISkinStore { IReadOnlyList<SkinInfo> List(); bool TryGetByUuid(string uuid, out SkinInfo? s); bool TryGetByUsername(string username, out SkinInfo? s); byte[]? ReadBytes(string uuid); string? Set(string username, byte[] png, string model); bool Delete(string uuid); }
public sealed class BanEntry { public string Username { get; set; } public string Reason { get; set; } public DateTimeOffset? ExpiresAt { get; set; } public DateTimeOffset? CreatedAt { get; set; } }
public interface IBanStore { IReadOnlyList<BanEntry> List(); bool IsBanned(string username); void Ban(string username, string? reason, DateTimeOffset? expiresAt); bool Unban(string username); }
```

- `CreateUser`/`Set` 成功返回 null，失败返回错误码字符串（如 `INVALID_USERNAME`、`USER_EXISTS`）。`TryGetUser` 等 out 参数可空。
- `IMessageStore`/`IAccessStore`/`INoticeStore`：由 T02 定义最小接口，owner 实现（messages/access→feat.admin；notices→feat.content）；消费者 `Resolve<T>()`；SDK 无则各插件写 gaps。
- 服务发现语义：`Resolve<T>()`（不带 pluginId）先查宿主服务（INavCatalog/IPluginCatalog 等），再查全部已启用插件 `Provide<T>` 的服务，跨插件同类型只允许一个提供者（重复=ERROR）；`Resolve<T>(pluginId)` 只查该插件服务。`Provide<T>` 随插件停用/注销一并摘除。
- 管理员鉴权：T3 各插件用 `Resolve<IAdminAuth>()`；`IsAdminToken(req.BearerToken)==false` 时自己写 `req.WriteErrorAsync("UNAUTHORIZED","...",401)`；用户令牌用 `Resolve<IAccountStore>().TryValidateUserToken(...)`。
- 页面：功能插件用 `ctx.Page(path, templateId, model)`；**pages/<templateId>.html 是完整 HTML 文档**（带 `<div id="xyl-nav"></div>`、`<link rel="stylesheet" href="/panel/asset/wwwroot/panel.css">`、`<script src="/panel/asset/wwwroot/panel.js"></script>`），由宿主做 `{{var}}`（转义）与 `{{raw:var}}`（不转义）替换后 `WriteHtmlAsync`；不做服务端套壳、不做 include。templateId 不带 `.html`（宿主也接受带 `.html`）。
- 导航：panel.js 请求 `GET /panel/nav`（PanelCore 注册，返回 `{ok:true,data:{items:[{group,href,label,owner}],fixed:[{href,label}]}}`，免鉴权）后渲染 `#xyl-nav`；PanelCore 三个基础页自己渲染，同样建议带 `#xyl-nav`。
- 模板引擎 `TemplateRenderer`（{{var}} 转义 / {{raw:var}} 不转义）在 XingYu.Core.Sdk（T03），供宿主（T05）使用；PanelCore 可自带简单渲染。

## 附录 C：其它 Lead 决策

1. `/auth/login` 保持**玩家登录**旧语义（用户名+密码→/api/v1/auth/login→localStorage[xyl_token]→/user）；管理员登录在 `/admin` 登录卡片（POST /api/v1/admin/login→xyl_admin）。05 文档该行表述待同步。
2. 指标不设宿主 IMetrics：T14 用 `ctx.Observe` 自行收集（dashboard/reqpulse/report/online 等），不重复计数。
3. audit.jsonl 由 feat.observe 经 IStore 自己写（sha 链+2MB 轮转），host 不写；host 业务日志走 logs/server-yyyyMMdd.log（T03 实现）。04 §2 表述待同步。
4. IStore allow-list 在 04 §2 基础上追加：feat.ops 可读写 backups/auto-users-*、cache/version_*、trash/users-*、audit.jsonl、cert.pfx、backups/cert-*、根目录 *.tmp；feat.observe 可写 audit.jsonl、report.json；data 模块只读多文件按 02 §4。由 T03 内置并允许宿主注入覆盖。
5. T01 已落盘 19 个 csproj 与 Directory.Build.props；各任务**不要**重建同名 csproj，可在自己目录 csproj 上补引用/属性（T01 不覆盖别人修改）；根 sln/props/build 脚本仍归 T01。
6. 发布构建（T01）负责：把插件输出放到 build/out/plugins/<id>/（Main.dll+manifest.json+pages/），并按附录 A 填 manifest.sha256；形态 1/3 的 `.sha256` 旁路文件由打包脚本生成（v1 发布仅形态 2，可后补）。
7. T1/T2 停用/重载请求返回 NOT_SUPPORTED（记 gaps，设计文档待同步）。


---

## 附录 D：Lead 落盘 SDK 核心 + 补充决策（2026-12-24 18:3x）

**SDK 核心已由 lead 直接落盘**：`XingYu.SDK/Envelope.cs`、`ReqCtx.cs`、`Store.cs`、`PluginContracts.cs`、`Catalog.cs`、`Services.cs`；单工程编译 0 错误。T02 作为 owner 继续校对/补缺，**不得改已有成员名与语义**；新增类型/成员写进 gaps/T02.md 并广播。盘上 SDK 即最终契约。

新增/变更（相对附录 B）：
- `IPluginContext.Feature(string id, string title, string? href = null)`：37 条功能目录登记（`/api/v1/admin/features` 来源；每个 T3 插件在 Register 里为它的每个功能 id 调一次）。
- `IAppConfig` 增加 `string Version`、`DateTimeOffset StartedAt`。
- `IMetaDownloader`（`FetchManifestAsync` / `FetchVersionJsonAsync`，原始 JSON 文本，失败 null）：Down.mgr 实现、App 注册宿主服务；meta 缓存仍由 platform 用 IStore 读写 `cache/`（01 §6 的 cache 归属表述待同步）。
- `IRateLimiter`（`MaxFailures`、`WindowSeconds`、`ActiveBuckets`、`Configure`）：Web.Server 实现 + 管线执行（POST /api/v1/auth/login 与 POST /api/v1/admin/login 的 401 计失败；超限 429+Retry-After；桶落盘 ratelimit.json）；App 注册宿主服务；feat.security 经 `Resolve<IRateLimiter>()` 配置。
- 不设 `IMessageStore`/`IAccessStore`/`INoticeStore`：messages/access/notices 由各自 owner 用 IStore 管理；doctor/export 等跨插件读走 IStore 只读 allow-list。
- 服务发现：`IPluginContext.Provide<T>(T)` 注册，`Resolve<T>()` 查宿主服务 + 已启用插件（同类型唯一）；`Resolve<T>(pluginId)` 只查该插件。宿主服务由 T05（INavCatalog/IPluginCatalog）、T04（IRateLimiter）、T07（IMetaDownloader）、T06（ICommandRegistry）、T07（ITaskScheduler）等通过 App 注册；插件用 `ctx.Resolve<T>()`。

其它：
- 版本号统一 `0.2.0`：`IAppConfig.Version`；导出/manifest 用 `ctx.Config.Version`。
- 数据模块（feat.data）读写一律走 IStore（不直接 File/Directory）；T03 的 allow-list 包含：feat.data 只读多文件（users.json/skins.json/bans.json/messages.json/notices.json/access.json + backups/ trash/ 目录枚举）与对 backups/、trash/ 的写。
- T03：`TemplateRenderer` 放 `XingYu.Core.Sdk`：`{{var}}` HTML 转义、`{{raw:var}}` 原样、未知变量替换为空；供 T05 渲染插件 pages。
- 页面壳体：功能页为完整 HTML；PanelCore 需提供 `GET /panel/nav`（JSON `{ok:true,data:{items:[{group,href,label,owner}],fixed:[{href,label}]}}`，免鉴权），panel.js 渲染 `#xyl-nav`。
- 登录限流：以 401 响应计失败；/api/v1/auth/login 与 /api/v1/admin/login 共用或分桶由 T04 按旧行为定（默认共用一个桶）。
- T01：SDK 已落盘；不要覆盖 SDK 文件；build 脚本产物流转继续。
- T02：请不要再整体重写 SDK；只增量补充（若你已有的草稿与盘上不同，以盘上为准并记录差异）。


---

## 附录 E：SDK 二次补充（按 T10/T12 反馈；已编译 0 错误）+ 定稿决策

- `IAppConfig` 增加：`string? AdminPassword`（生效管理员口令，明文或 `pbkdf2-sha256$…` 哈希串；App 解析 server.json/admin.password 后注入）、`string? AdminPasswordFile`、`string Origin`（bind 0.0.0.0 时按 127.0.0.1 计算）。
- `IAdminAuth` 增加：`int TtlMinutes`。
- `IAccountStore` 增加：`IReadOnlyList<TokenView> ListTokens()`、`bool RevokeToken(string token)`、`int RevokeAllUserTokens()`、`IReadOnlyList<UserSummary> SearchUsers(string? query = null)`、`bool ReloadFromDisk()`、`bool ReplaceUsersJson(string json, out string error)`、`bool TryMergeUserJson(string username, string salt, string hash, long createdAt, out string error)`；新增 `TokenView { Token, Username, Uuid, IssuedAt }`。
- `ISkinStore` 增加：`string? GetTexturesProperty(string username)`、`bool ValidatePng(byte[] bytes, out string? error)`。
- **IStore 语义定稿**：写失败抛异常（不静默）；`ListAsync(relativeDir, searchPattern)` 返回**数据根相对路径**（正斜杠、排序、仅限本插件 allow-list 可见项）。存储逻辑在 T03 FileStore；T03 内置 allow-list 扩展（见附录 C#4）。
- **Meta 定稿**：只用 `IMetaDownloader`（网络原语，失败 null），不再新增 IMojangMetaService；platform 通过 IStore 自管 `cache/`、坏文件隔离与 URL 重写；Down.mgr 的缓存类可保留但非 SDK 契约。
- **限流**：T04 在 Web 管线执行（POST /api/v1/auth/login 与 /api/v1/admin/login，401 计失败，超限 429+Retry-After，桶落盘 ratelimit.json），实现 `IRateLimiter` 并由 App 注册宿主服务；feat.security 用 `Resolve<IRateLimiter>()` 配置。
- **数据恢复**：feat.data 备份恢复调 `IAccountStore.ReplaceUsersJson`；trash 恢复调 `TryMergeUserJson`；失败 500/400（按旧语义）；不要直接写 users.json。storage 的磁盘容量/根目录扫描可用 AppContext.BaseDirectory 只读（写 gap）。
- **/auth/login 保持玩家登录**（见附录 C#1）。
- **T05 注入方式**：Plugin.System 构造函数接收 `ICommandRegistry`、`ITaskScheduler`（由 App 创建/注册），不直接引用 Command.System/Task.System 工程（除非已有则保留）；路由/钩子表以 Core.SDK 的 COW 注册表为唯一真源；页面渲染用 Core.SDK 的 TemplateRenderer 读插件 `pages/<templateId>.html`（完整 HTML），只做 `{{var}}`/`{{raw:var}}` 替换。
- **页面壳体/导航**：功能页完整 HTML + `<div id="xyl-nav"></div>` + panel.css/panel.js；PanelCore 提供 `GET /panel/nav`；panel.js 渲染；T09 负责给最小样例。
- **/admin/plugins** 宿主内建页由 T08 输出（可用 panel.css/panel.js）。
- **T02**：SDK 已由 lead 落盘并编译通过；你只做增量校对，不要重写已有文件；请尽快补：任何你已在其他任务约定的 SDK 缺口（先读附录 B–E 与盘上 SDK）。
