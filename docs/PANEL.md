# 面板功能模块（Panel Features）

> ⚠️ **v0.1 历史文档（已归档，仅作旧 C# 实现对照）**
> 本文说明旧 C# 服务端（`src/server-cs/`，已 deprecated）的 `Features.cs` / `IFeature` 反射装配机制；v2 服务端已废弃该机制，面板功能以运行时插件交付。v2 机制与新增功能模板见 [Development](wiki/Development.md)、[Server](wiki/Server.md)、[Panel Features](wiki/Panel-Features.md)（设计基线 `D:\Backup\Docs\XingYu-Launcher\server\` 01/02/05）。以下内容不适用于 v2。
>
> 本文件说明 `src/server-cs` 内置 Web 面板的**功能模块机制**，以及如何新增/删除一个功能。
> 面板页面全部内嵌（无 CDN、无外部资源），只依赖 `GET /assets/panel.css`。

## 1. 为什么要有这层机制

最初面板是三个写死的页面（`/auth/login`、`/user`、`/admin`）加一段 `if/else` 路由链。
功能一多，`Program.cs` 会变成一个巨型 switch，而且**多人/多 agent 并行开发必然互相覆盖**同一个文件。

因此把面板拆成"功能模块"：

- 一个功能 = **一个 `.cs` 文件** + 一个 `IFeature` 实现
- 启动时用**反射**扫描本程序集自动装配（`Features.Load()`），**新增功能不需要改任何既有文件**
- 每个功能自己声明路由、页面、导航项，互不干涉
- 单个功能注册或渲染出错只影响它自己（框架捕获异常、打 ERROR、继续跑）

代价：多一次反射扫描（微秒级）、路由是运行期表（不可静态分析）。对内置面板完全值得。

## 2. 装配与分发（`Features.cs`）

```
启动 → Features.Load()
        ├─ 反射取本程序集所有非抽象 IFeature 实现
        ├─ 按 FullName 排序（保证装配顺序确定）
        ├─ 无参构造实例化 → Register(new FeatureRouter(owner))
        └─ 单个失败：Log.Error，跳过该功能（不影响其他功能）
分发 → AccessMiddleware
        ├─ CORS / OPTIONS 204
        ├─ Features.PreHandle()   ← 前置钩子（限流等），可短路
        ├─ Dispatch()             ← 核心路由优先，功能模块补位
        └─ finally: 访问日志 + Metrics.Record + Features.Observe()  ← 后置观察（审计等）
```

**路由优先级**：`Program.Dispatch` 里的核心路由（`/api/v1/*`、Yggdrasil、核心页面）**永远优先**；
功能模块的分发放在整条链的**最后**，因此功能模块只能补位、不可能覆盖核心接口。

**匹配方式**：功能路由是**精确匹配**（`METHOD + path`），走字典 O(1)。
不支持通配——需要参数一律用 query string。这样避免"谁的路径前缀吃掉谁"的排序歧义。

## 3. 三类钩子

| 钩子 | 注册方法 | 时机 | 能力 | 典型用途 |
|---|---|---|---|---|
| 前置 | `r.Pre(fn)` | CORS 之后、路由之前 | 返回 `true` = 已写响应，框架短路 | 登录失败限流（429） |
| 后置 | `r.OnRequest(fn)` | 每个请求分发结束（含 404/5xx） | 只观察，**不能再写响应** | 审计留痕、统计 |
| 日志 | `r.LogTee(fn)` | 每次 `Log.*` 输出一行 | 收到已格式化整行 | 实时日志页 |

钩子内部抛异常会被框架捕获并打 ERROR，不会影响正常请求。
`LogTee` 用 `[ThreadStatic]` 防递归：tee 里再调 `Log.*` 不会无限套娃。

## 4. 共享原语（功能模块可以直接用，改它们才是改共享文件）

| 位置 | 提供 |
|---|---|
| `Accounts` | `ListUsers/SearchUsers/TryGetUser/CreateUser/DeleteUser/ResetPassword/RevokeAllForUser(s)/ListTokens/RevokeToken` |
| `Meta` | `Stats/CacheUsage/ManifestInfo/ListCachedVersions/DeleteCachedVersion/WarmVersionAsync/VersionsAsync` |
| `AdminAuth` | `Enabled/VerifyPassword/Issue/Validate/ActiveCount/ChangePassword` |
| `Metrics` | `Snapshot()`（总量/分状态码/耗时/60 秒序列/最近请求/TOP 路径）、`Count`、`RecentFrom` |
| `Shell` | `Admin/User/Custom` 页面外壳、`Esc`、`Ms/Duration/Bytes/Time` 格式化 |
| `Program` | `RequireAdmin`、`TryParseObject/TryString`、`Resp.*`、`Json.Ok/Error` |
| `Features` | `ClientIp`、`All`（已装配功能清单）、`NavHtml` |

**约定**：功能模块**不要**直接改这些共享文件。真需要一个新原语，应先加到 `Accounts`/`Meta` 这类
"能力层"，再让功能模块调用——这样才能保持并行开发不冲突。

## 5. 新增一个功能（模板）

```csharp
// src/server-cs/FeatureHello.cs
namespace Xyl;

internal sealed class FeatureHello : IFeature
{
    public string Id => "hello";           // 全小写 ASCII，唯一
    public string Title => "示例";          // 中文短名

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/hello", "示例");                                  // 管理台导航项
        r.Page("/admin/hello", _ => Shell.Admin("示例", "/admin/hello", Body, script: Script));
        r.Get("/api/v1/admin/hello", async (ctx, app) =>
        {
            if (!await Program.RequireAdmin(ctx, app)) return;           // 鉴权必须先做
            await Resp.Json(ctx, 200, Json.Ok(new { greeting = "hello" }));
        });
    }

    private const string Body = """
<div class="card"><h1>示例</h1><div id="out" class="muted">加载中…</div></div>
""";

    private const string Script = """
(function(){
  fetch('/api/v1/admin/hello',{headers:{'Authorization':'Bearer '+localStorage.getItem('xyl_admin')}})
    .then(function(r){return r.json();})
    .then(function(j){document.getElementById('out').textContent = j.ok ? j.data.greeting : '失败';});
})();
""";
}
```

**注意点**

1. 动态文本进 HTML 必须过 `Shell.Esc()`；前端一律 `textContent` / `createElement`，禁止 `innerHTML` 拼数据。
2. 管理接口第一行做 `Program.RequireAdmin`；未配置 `adminPassword` 时它会自动 401。
3. 页面里的 `<style>` 留在**本页**，不要改 `Panel.Css`（共享文件，会冲突）；可复用 CSS 里的 `.card/.grid/.stat/.badge/.table-wrap/...`。
4. 需要读请求体用 `Resp.ReadBody`（64KB 上限，超限返回 `null`），解析用 `Program.TryParseObject/TryString`。
5. 令牌类敏感信息**只出前缀**，不要在页面上展示完整凭据。
6. 危险操作（删除用户、清空缓存、全部下线）必须有二次确认字段（服务端也要校验，不能只靠前端弹窗）。

## 6. 已装配的功能

见 `GET /api/v1/admin/features`（需管理员令牌）或启动日志里的
`已装配 N 个面板功能: ...`。该清单随代码自动更新，本文不再手工维护。
