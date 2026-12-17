// Features.cs —— 面板功能模块骨架：注册表、路由分发、钩子、反射装配
//
// 设计目标：一个面板功能 = 一个独立 .cs 文件 + 一个 IFeature 实现。
//   新增功能**不需要**改任何既有文件（不加 switch 分支、不改导航表），
//   因此多人/多 agent 并行开发时天然无冲突，也便于单独删掉某个功能。
//
// 装配：启动时 Features.Load() 反射扫描本程序集，按 Id 排序逐个 Register。
// 路由：全部精确匹配（METHOD + path），不支持通配；需要参数一律走 query。
//   这样分发是 O(1) 字典查找，也避免"谁的路径前缀吃掉谁"的排序问题。
using System.Reflection;
using System.Text;

namespace Xyl;

/// <summary>
/// 面板功能模块。实现类必须是非抽象类、具备无参构造；进程内单例，Register 只调用一次。
/// 约定：Id 全小写 ASCII（用于日志与 /api/v1/admin/features 列表），Title 为中文短名。
/// </summary>
internal interface IFeature
{
    string Id { get; }
    string Title { get; }
    void Register(FeatureRouter r);
}

/// <summary>交给 IFeature.Register 的注册句柄：只能注册自己拥有的东西。</summary>
internal sealed class FeatureRouter
{
    private readonly IFeature _owner;

    internal FeatureRouter(IFeature owner) => _owner = owner;

    /// <summary>注册一条精确匹配路由（method 大小写不敏感，内部统一大写）。</summary>
    internal void Map(string method, string path, Func<HttpContext, AppCtx, Task> handler) =>
        Features.AddRoute(_owner.Id, method, path, handler);

    internal void Get(string path, Func<HttpContext, AppCtx, Task> handler) => Map("GET", path, handler);

    internal void Post(string path, Func<HttpContext, AppCtx, Task> handler) => Map("POST", path, handler);

    /// <summary>
    /// 注册一个 HTML 页面（GET，精确路径）。响应自动带 ALI 头与 UTF-8 精确长度。
    /// 页面抛异常时框架兜底 500，不会打挂进程。
    /// </summary>
    internal void Page(string path, Func<AppCtx, string> html) =>
        Features.AddPage(_owner.Id, path, html);

    /// <summary>往管理台导航栏追加一项（顺序 = 注册顺序；同一 Href 只留一个）。</summary>
    internal void Nav(string href, string label) => Features.AddNav(_owner.Id, href, label);

    /// <summary>
    /// 请求前置钩子：在 CORS/OPTIONS 之后、路由分发之前执行。
    /// 返回 true 表示"我已写完响应"（例如 429 限流），框架不再分发。
    /// </summary>
    internal void Pre(Func<HttpContext, AppCtx, Task<bool>> hook) => Features.AddPre(_owner.Id, hook);

    /// <summary>请求后置观察者：每个请求分发结束后调用（含 404），用于审计/统计。</summary>
    internal void OnRequest(Action<HttpContext, AppCtx, long> observer) => Features.AddObserver(_owner.Id, observer);

    /// <summary>订阅服务端日志行（已格式化的一整行，带时间戳与级别）。</summary>
    internal void LogTee(Action<string> tee) => Log.AddTee(tee);
}

internal sealed record FeatureInfo(string Id, string Title);

internal sealed record NavItem(string Id, string Href, string Label);

internal sealed record FeatureRoute(string Owner, string Method, string Path, Func<HttpContext, AppCtx, Task> Handler);

internal sealed record FeaturePage(string Owner, string Path, Func<AppCtx, string> Html);

internal static class Features
{
    private static readonly Dictionary<string, FeatureRoute> Routes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, FeaturePage> Pages = new(StringComparer.Ordinal);
    private static readonly List<NavItem> Navs = new();
    private static readonly List<(string Owner, Func<HttpContext, AppCtx, Task<bool>> Hook)> PreHooks = new();
    private static readonly List<(string Owner, Action<HttpContext, AppCtx, long> Observer)> Observers = new();
    private static readonly List<FeatureInfo> Catalog = new();
    private static readonly object Gate = new();
    private static bool _loaded;

    /// <summary>已装配的功能清单（供 /api/v1/admin/features 与文档页展示）。</summary>
    internal static IReadOnlyList<FeatureInfo> All
    {
        get { lock (Gate) return Catalog.ToArray(); }
    }

    /// <summary>管理台导航项（由各功能注册）。</summary>
    internal static IReadOnlyList<NavItem> Nav
    {
        get { lock (Gate) return Navs.ToArray(); }
    }

    internal static void AddRoute(string owner, string method, string path, Func<HttpContext, AppCtx, Task> handler)
    {
        var key = RouteKey(method, path);
        var route = new FeatureRoute(owner, method.ToUpperInvariant(), path, handler);
        lock (Gate)
        {
            if (Routes.ContainsKey(key)) Log.Warn($"功能路由重复注册（后注册者覆盖）: {key} [{owner}]");
            Routes[key] = route;
        }
    }

    internal static void AddPage(string owner, string path, Func<AppCtx, string> html)
    {
        lock (Gate)
        {
            if (Pages.ContainsKey(path)) Log.Warn($"功能页面重复注册（后注册者覆盖）: {path} [{owner}]");
            Pages[path] = new FeaturePage(owner, path, html);
        }
    }

    internal static void AddNav(string owner, string href, string label)
    {
        lock (Gate)
        {
            Navs.RemoveAll(n => n.Href == href);
            Navs.Add(new NavItem(owner, href, label));
        }
    }

    internal static void AddPre(string owner, Func<HttpContext, AppCtx, Task<bool>> hook)
    {
        lock (Gate) PreHooks.Add((owner, hook));
    }

    internal static void AddObserver(string owner, Action<HttpContext, AppCtx, long> observer)
    {
        lock (Gate) Observers.Add((owner, observer));
    }

    private static string RouteKey(string method, string path) =>
        method.ToUpperInvariant() + " " + path;

    /// <summary>启一次装配。重复调用无副作用；单个功能抛异常只打 ERROR，不影响其他功能。</summary>
    internal static void Load()
    {
        if (_loaded) return;
        _loaded = true;

        var asm = typeof(Features).Assembly;
        Type?[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }
        var impls = types
            .Where(t => t is not null && t.IsClass && !t.IsAbstract && typeof(IFeature).IsAssignableFrom(t))
            .OrderBy(t => t!.FullName, StringComparer.Ordinal)
            .ToList();

        var ok = 0;
        foreach (var t in impls)
        {
            IFeature? f = null;
            try
            {
                f = (IFeature?)Activator.CreateInstance(t!);
            }
            catch (Exception ex)
            {
                Log.Error($"功能 {t!.Name} 实例化失败: {ex.Message}");
            }
            if (f is null) continue;
            try
            {
                f.Register(new FeatureRouter(f));
                lock (Gate)
                {
                    Catalog.RemoveAll(c => c.Id == f.Id);
                    Catalog.Add(new FeatureInfo(f.Id, f.Title));
                }
                ok++;
            }
            catch (Exception ex)
            {
                Log.Error($"功能 {f.Id} 注册失败（该功能的页面/接口将缺失）: {ex}");
            }
        }
        lock (Gate) Catalog.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        Log.Info($"已装配 {ok} 个面板功能: {string.Join(", ", Catalog.Select(c => c.Id))}");
    }

    /// <summary>前置钩子链。任一钩子返回 true（响应已写完）即短路。</summary>
    internal static async Task<bool> PreHandle(HttpContext ctx, AppCtx app)
    {
        foreach (var (owner, hook) in PreHooks.ToArray())
        {
            try
            {
                if (await hook(ctx, app)) return true;
            }
            catch (Exception ex)
            {
                // 钩子自身出错不能影响正常请求
                Log.Error($"前置钩子异常 [{owner}]: {ex.Message}");
            }
        }
        return false;
    }

    /// <summary>后置观察者链（吞掉异常，绝不影响已被写完的响应）。</summary>
    internal static void Observe(HttpContext ctx, AppCtx app, long ms)
    {
        foreach (var (owner, observer) in Observers.ToArray())
        {
            try
            {
                observer(ctx, app, ms);
            }
            catch (Exception ex)
            {
                Log.Error($"请求观察者异常 [{owner}]: {ex.Message}");
            }
        }
    }

    /// <summary>分发到功能页面/接口。命中返回 true（响应已写完）。</summary>
    internal static async Task<bool> Dispatch(HttpContext ctx, AppCtx app, string method, string path)
    {
        FeaturePage? page = null;
        FeatureRoute? route = null;
        lock (Gate)
        {
            if (method == "GET") Pages.TryGetValue(path, out page);
            Routes.TryGetValue(RouteKey(method, path), out route);
        }

        if (page is not null)
        {
            string html;
            try
            {
                html = page.Html(app);
            }
            catch (Exception ex)
            {
                Log.Error($"页面 {path} 渲染失败 [{page.Owner}]: {ex}");
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", "页面渲染失败"));
                return true;
            }
            await Resp.Html(ctx, 200, html);
            return true;
        }
        if (route is not null)
        {
            await route.Handler(ctx, app);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 客户端 IP：只有当连接对端在受信反向代理白名单里时才采信 X-Forwarded-For，
    /// 否则一律用连接对端地址 —— 防止攻击者直接伪造该头绕过限流。
    /// 白名单由 server.json 的 trustedProxies 配置，默认为空（一个都不信）。
    /// </summary>
    internal static string ClientIp(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress?.ToString() ?? "-";
        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (fwd.Length > 0 && TrustedProxies.IsTrusted(remote))
        {
            var comma = fwd.IndexOf(',');
            var first = (comma < 0 ? fwd : fwd[..comma]).Trim();
            if (first.Length > 0) return first;
        }
        return remote;
    }

    /// <summary>导航 HTML 片段（供 Shell 使用）。</summary>
    /// <summary>
    /// 导航分组表：只影响"全部功能"下拉里的归类与顺序，不影响功能注册。
    /// 未列入的功能会自动归到「其他」并排在最后——所以新增功能不需要改这张表。
    /// </summary>
    private static readonly (string Title, string[] Hrefs)[] NavGroups =
    {
        ("账号与访问", new[]
        {
            "/admin/users", "/admin/sessions", "/admin/pwcheck", "/admin/access",
            "/admin/bans", "/admin/bansx", "/admin/messages", "/user/messages",
        }),
        ("数据与备份", new[]
        {
            "/admin/backup", "/admin/backupdiff", "/admin/trash", "/admin/export",
            "/admin/doctor", "/admin/storage",
        }),
        ("内容与皮肤", new[]
        {
            "/admin/notices", "/admin/skins", "/admin/skinpool", "/admin/skinupload",
            "/user/skin",
        }),
        ("观测", new[]
        {
            "/admin/dashboard", "/admin/logs", "/admin/audit", "/admin/report",
            "/admin/reqpulse", "/admin/online", "/admin/growth",
        }),
        ("运维", new[]
        {
            "/admin/maintenance", "/admin/tasks", "/admin/schedule", "/admin/cache",
            "/admin/cert", "/admin/config", "/admin/deploy",
        }),
        ("安全", new[] { "/admin/security" }),
        ("工具", new[] { "/admin/apiconsole", "/admin/probe", "/admin/ygtest", "/admin/about", "/status" }),
    };

    private static void AppendNavGroup(StringBuilder sb, string title, IEnumerable<NavItem> items, string? activeHref)
    {
        sb.Append("<div class=\"nav-group\"><div class=\"nav-group-title\">")
          .Append(Shell.Esc(title)).Append("</div><div class=\"nav-group-links\">");
        foreach (var item in items)
        {
            sb.Append("<a href=\"").Append(Shell.Esc(item.Href)).Append('"');
            if (activeHref == item.Href) sb.Append(" class=\"active\"");
            sb.Append('>').Append(Shell.Esc(item.Label)).Append("</a>");
        }
        sb.Append("</div></div>");
    }

    /// <summary>
    /// 导航 HTML：头部只留「总览 / 全部功能▾ / 我的账号」三项，其余功能收进分组的可搜索面板。
    /// 功能一多（现在 37 个）平铺在一行会换行成两三排，既难找也挤压标题栏。
    /// 面板里的链接仍然是普通 &lt;a&gt;，所以无 JS 时只是"看不到"，不影响任何直接访问。
    /// </summary>
    internal static string NavHtml(string? activeHref)
    {
        var items = Nav;
        var sb = new StringBuilder(8192);
        sb.Append("<a href=\"/admin\"");
        if (activeHref == "/admin") sb.Append(" class=\"active\"");
        sb.Append(">总览</a>");

        sb.Append("<div class=\"nav-more\">");
        sb.Append("<button type=\"button\" class=\"nav-more-btn\" id=\"navAllBtn\" aria-expanded=\"false\">")
          .Append("全部功能 <span class=\"caret\">&#9662;</span>")
          .Append("<span class=\"nav-count\">").Append(items.Count).Append("</span></button>");
        sb.Append("<div class=\"nav-more-panel hidden\" id=\"navAllPanel\">");
        sb.Append("<input type=\"search\" id=\"navAllSearch\" class=\"nav-more-search\" ")
          .Append("placeholder=\"搜索功能（Ctrl+K）\" autocomplete=\"off\">");
        sb.Append("<div class=\"nav-more-list\" id=\"navAllList\">");

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (title, hrefs) in NavGroups)
        {
            var group = items.Where(i => hrefs.Contains(i.Href)).ToList();
            if (group.Count == 0) continue;
            AppendNavGroup(sb, title, group, activeHref);
            foreach (var g in group) used.Add(g.Href);
        }
        var rest = items.Where(i => !used.Contains(i.Href))
                        .OrderBy(i => i.Label, StringComparer.Ordinal)
                        .ToList();
        if (rest.Count > 0) AppendNavGroup(sb, "其他", rest, activeHref);

        sb.Append("<div class=\"nav-more-empty hidden\" id=\"navAllEmpty\">没有匹配的功能</div>");
        sb.Append("</div></div></div>");

        sb.Append("<a href=\"/user\"");
        if (activeHref == "/user") sb.Append(" class=\"active\"");
        sb.Append(">我的账号</a>");
        return sb.ToString();
    }
}
