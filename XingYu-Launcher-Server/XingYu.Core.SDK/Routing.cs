// Routing.cs —— COW 路由/登记表：Route/Page/Nav/Pre/Observe/LogTee 的唯一真源（带 Owner 属主）。
// 每次变更生成新不可变快照原子替换；在途请求持有的旧快照不受影响；按 owner 一次性摘除。
using System.Collections.ObjectModel;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>一条精确匹配路由（method 已大写、path 已规范化）。</summary>
public sealed record RouteEntry(string Owner, string Method, string Path, Func<ReqCtx, Task> Handler);

/// <summary>一个 HTML 页面（GET，精确路径）；Handler 由宿主/插件以模板渲染器合成，模板与数据同时留档供投影。</summary>
public sealed record PageEntry(string Owner, string Path, string TemplateId, PageData Model, Func<ReqCtx, Task> Handler);

/// <summary>一个导航项（分组由插件申报）。</summary>
public sealed record NavEntry(string Owner, string Group, string Href, string Label);

/// <summary>一个前置钩子：返回 true 表示已写完响应、短路。</summary>
public sealed record PreEntry(string Owner, Func<ReqCtx, Task<bool>> Hook);

/// <summary>一个请求后置观察者（含 404，用于审计/统计）。</summary>
public sealed record ObserveEntry(string Owner, Action<ReqCtx, long> Observer);

/// <summary>一个日志行订阅者（LogTee）。</summary>
public sealed record LogTeeEntry(string Owner, Action<string> Tee);

/// <summary>不可变路由表快照。在途请求应持有自己的一份引用直到响应结束。</summary>
public sealed class RouteSnapshot
{
    internal RouteSnapshot(
        long version,
        Dictionary<string, RouteEntry> routes,
        Dictionary<string, PageEntry> pages,
        NavEntry[] navs,
        PreEntry[] preHooks,
        ObserveEntry[] observers,
        LogTeeEntry[] logTees)
    {
        Version = version;
        Routes = new ReadOnlyDictionary<string, RouteEntry>(routes);
        Pages = new ReadOnlyDictionary<string, PageEntry>(pages);
        Navs = Array.AsReadOnly(navs ?? Array.Empty<NavEntry>());
        PreHooks = Array.AsReadOnly(preHooks ?? Array.Empty<PreEntry>());
        Observers = Array.AsReadOnly(observers ?? Array.Empty<ObserveEntry>());
        LogTees = Array.AsReadOnly(logTees ?? Array.Empty<LogTeeEntry>());
    }

    /// <summary>快照版本号（每次发布 +1）。</summary>
    public long Version { get; }

    /// <summary>路由表：key = "METHOD path"（method 大写，path 精确，大小写敏感）。</summary>
    public IReadOnlyDictionary<string, RouteEntry> Routes { get; }

    /// <summary>页面表：key = path。</summary>
    public IReadOnlyDictionary<string, PageEntry> Pages { get; }

    public IReadOnlyList<NavEntry> Navs { get; }

    public IReadOnlyList<PreEntry> PreHooks { get; }

    public IReadOnlyList<ObserveEntry> Observers { get; }

    public IReadOnlyList<LogTeeEntry> LogTees { get; }

    /// <summary>按 method + path 精确查找（O(1)）；method 大小写不敏感，path 大小写敏感。</summary>
    public bool TryGetRoute(string method, string path, out RouteEntry entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(method) || path is null) return false;
        return Routes.TryGetValue(RouteTable.RouteKey(method, path), out entry);
    }

    /// <summary>按 path 查找页面（仅 GET 语义，由管线在路由未命中时判断）。</summary>
    public bool TryGetPage(string path, out PageEntry page)
    {
        page = null;
        if (path is null) return false;
        return Pages.TryGetValue(RouteTable.NormalizePath(path), out page);
    }
}

/// <summary>
/// COW 路由/登记表。宿主（Plugin.System）在装载/热重载/注销时调用；Web.Server 每请求读取
/// <see cref="Current"/> 并在整个请求期间持有该快照引用（在途请求零干扰）。
/// 热重载用 <see cref="BeginReplace"/>：把新插件的全部登记攒进事务，<see cref="RouteTransaction.Commit"/>
/// 一次性去掉旧属主条目并发布新快照（唯一原子切换点）。
/// </summary>
public sealed class RouteTable
{
    private readonly object _gate = new();
    private readonly LogBus _log;
    private RouteSnapshot _current;
    private long _version;
    private LogBus _attachedBus;
    private IDisposable _teeSubscription;

    public RouteTable(LogBus log = null)
    {
        _log = log;
        _current = new RouteSnapshot(
            0,
            new Dictionary<string, RouteEntry>(StringComparer.Ordinal),
            new Dictionary<string, PageEntry>(StringComparer.Ordinal),
            Array.Empty<NavEntry>(),
            Array.Empty<PreEntry>(),
            Array.Empty<ObserveEntry>(),
            Array.Empty<LogTeeEntry>());
        AttachLogBus(log);
    }

    /// <summary>当前快照。读取方每请求取一次并在请求期间持有。</summary>
    public RouteSnapshot Current => Volatile.Read(ref _current);

    public long Version => Current.Version;

    /// <summary>每次快照发布后触发（在锁外调用；订阅者异常被隔离）。</summary>
    public event Action<RouteSnapshot> Changed;

    // ---------- 直接登记（每条产生一个新快照；启动期顺序装载用） ----------

    public RouteSnapshot Route(string owner, string method, string path, Func<ReqCtx, Task> handler)
    {
        ValidateOwner(owner);
        var entry = MakeRoute(owner, method, path, handler);
        return Publish(b =>
        {
            var key = RouteKey(entry.Method, entry.Path);
            WarnIfConflict(b.Routes.TryGetValue(key, out var old) ? old.Owner : null, owner, key);
            b.Routes[key] = entry;
            return true;
        });
    }

    public RouteSnapshot Page(string owner, string path, string templateId, PageData model, Func<ReqCtx, Task> handler)
    {
        ValidateOwner(owner);
        var entry = MakePage(owner, path, templateId, model, handler);
        return Publish(b =>
        {
            WarnIfConflict(b.Pages.TryGetValue(entry.Path, out var old) ? old.Owner : null, owner, "PAGE " + entry.Path);
            b.Pages[entry.Path] = entry;
            return true;
        });
    }

    public RouteSnapshot Nav(string owner, string group, string href, string label)
    {
        ValidateOwner(owner);
        var entry = new NavEntry(owner, group ?? string.Empty, href ?? throw new ArgumentNullException(nameof(href)),
            label ?? string.Empty);
        return Publish(b =>
        {
            b.Navs.RemoveAll(n => string.Equals(n.Href, entry.Href, StringComparison.Ordinal));
            b.Navs.Add(entry);
            return true;
        });
    }

    public RouteSnapshot Pre(string owner, Func<ReqCtx, Task<bool>> hook)
    {
        ValidateOwner(owner);
        if (hook is null) throw new ArgumentNullException(nameof(hook));
        return Publish(b => { b.PreHooks.Add(new PreEntry(owner, hook)); return true; });
    }

    public RouteSnapshot Observe(string owner, Action<ReqCtx, long> observer)
    {
        ValidateOwner(owner);
        if (observer is null) throw new ArgumentNullException(nameof(observer));
        return Publish(b => { b.Observers.Add(new ObserveEntry(owner, observer)); return true; });
    }

    public RouteSnapshot LogTee(string owner, Action<string> tee)
    {
        ValidateOwner(owner);
        if (tee is null) throw new ArgumentNullException(nameof(tee));
        return Publish(b => { b.LogTees.Add(new LogTeeEntry(owner, tee)); return true; });
    }

    // ---------- 按属主原子替换 / 摘除 ----------

    /// <summary>开始一次按属主的原子替换（热重载）：登记全部攒在事务里，Commit 一次发布。</summary>
    public RouteTransaction BeginReplace(string owner)
    {
        ValidateOwner(owner);
        return new RouteTransaction(this, owner);
    }

    /// <summary>原子摘除某属主的全部登记（route/page/nav/Pre/Observe/LogTee）；无该属主时返回当前快照。</summary>
    public RouteSnapshot UnregisterOwner(string owner)
    {
        ValidateOwner(owner);
        return Publish(b => RemoveOwner(b, owner, out _));
    }

    /// <summary>判断某属主当前是否有任何登记（停用影响分析用）。</summary>
    public bool OwnerExists(string owner)
    {
        if (string.IsNullOrEmpty(owner)) return false;
        var s = Current;
        foreach (var r in s.Routes.Values) if (SameOwner(r.Owner, owner)) return true;
        foreach (var p in s.Pages.Values) if (SameOwner(p.Owner, owner)) return true;
        foreach (var n in s.Navs) if (SameOwner(n.Owner, owner)) return true;
        foreach (var p in s.PreHooks) if (SameOwner(p.Owner, owner)) return true;
        foreach (var o in s.Observers) if (SameOwner(o.Owner, owner)) return true;
        foreach (var t in s.LogTees) if (SameOwner(t.Owner, owner)) return true;
        return false;
    }

    // ---------- 供事务调用 ----------

    internal RouteSnapshot CommitReplace(
        string owner,
        List<RouteEntry> routes,
        List<PageEntry> pages,
        List<NavEntry> navs,
        List<PreEntry> pres,
        List<ObserveEntry> observers,
        List<LogTeeEntry> tees)
    {
        ValidateOwner(owner);
        return Publish(b =>
        {
            var removed = RemoveOwner(b, owner, out _);
            foreach (var n in navs) NavUpsert(b, n);
            foreach (var e in routes)
            {
                var key = RouteKey(e.Method, e.Path);
                WarnIfConflict(b.Routes.TryGetValue(key, out var old) ? old.Owner : null, owner, key);
                b.Routes[key] = e;
            }
            foreach (var e in pages)
            {
                WarnIfConflict(b.Pages.TryGetValue(e.Path, out var old) ? old.Owner : null, owner, "PAGE " + e.Path);
                b.Pages[e.Path] = e;
            }
            b.PreHooks.AddRange(pres);
            b.Observers.AddRange(observers);
            b.LogTees.AddRange(tees);
            return removed || routes.Count + pages.Count + navs.Count + pres.Count + observers.Count + tees.Count > 0;
        });
    }

    internal RouteEntry MakeRoute(string owner, string method, string path, Func<ReqCtx, Task> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        var m = NormalizeMethod(method);
        var p = NormalizePath(path);
        if (p.IndexOf('?') >= 0 || p.IndexOf('#') >= 0)
            throw new ArgumentException("路由路径不得包含 query/fragment: " + path, nameof(path));
        return new RouteEntry(owner, m, p, handler);
    }

    internal PageEntry MakePage(string owner, string path, string templateId, PageData model, Func<ReqCtx, Task> handler)
    {
        var p = NormalizePath(path);
        if (p.IndexOf('?') >= 0 || p.IndexOf('#') >= 0)
            throw new ArgumentException("页面路径不得包含 query/fragment: " + path, nameof(path));
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        if (string.IsNullOrWhiteSpace(templateId)) throw new ArgumentException("templateId 为空", nameof(templateId));
        return new PageEntry(owner, p, templateId, model, handler);
    }

    // ---------- 内部 ----------

    private RouteSnapshot Publish(Func<Buffer, bool> mutate)
    {
        RouteSnapshot next;
        lock (_gate)
        {
            var b = new Buffer(_current);
            if (!mutate(b)) return _current;
            _version++;
            next = b.ToSnapshot(_version);
            Volatile.Write(ref _current, next);
        }
        try { Changed?.Invoke(next); } catch { /* 投影订阅者异常不得影响登记 */ }
        return next;
    }

    private static void NavUpsert(Buffer b, NavEntry n)
    {
        b.Navs.RemoveAll(x => string.Equals(x.Href, n.Href, StringComparison.Ordinal));
        b.Navs.Add(n);
    }

    private static bool RemoveOwner(Buffer b, string owner, out int removed)
    {
        removed = 0;
        foreach (var key in b.Routes.Where(kv => SameOwner(kv.Value.Owner, owner)).Select(kv => kv.Key).ToList())
        {
            b.Routes.Remove(key);
            removed++;
        }
        foreach (var key in b.Pages.Where(kv => SameOwner(kv.Value.Owner, owner)).Select(kv => kv.Key).ToList())
        {
            b.Pages.Remove(key);
            removed++;
        }
        removed += b.Navs.RemoveAll(n => SameOwner(n.Owner, owner));
        removed += b.PreHooks.RemoveAll(p => SameOwner(p.Owner, owner));
        removed += b.Observers.RemoveAll(o => SameOwner(o.Owner, owner));
        removed += b.LogTees.RemoveAll(t => SameOwner(t.Owner, owner));
        return removed > 0;
    }

    private static bool SameOwner(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private void WarnIfConflict(string existingOwner, string owner, string what)
    {
        if (existingOwner is null || SameOwner(existingOwner, owner)) return;
        _log?.Warn($"路由/页面重复登记（后登记覆盖）: {what} [{owner}] 覆盖 [{existingOwner}]", "route");
    }

    private static void ValidateOwner(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("属主 owner 为空", nameof(owner));
    }

    /// <summary>路由 key：METHOD 大写 + 空格 + 规范化 path。</summary>
    public static string RouteKey(string method, string path) =>
        NormalizeMethod(method) + " " + NormalizePath(path);

    public static string NormalizeMethod(string method)
    {
        if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("method 为空", nameof(method));
        return method.Trim().ToUpperInvariant();
    }

    /// <summary>path 规范化：去空白、补前导 '/'、空则 '/'；不做解码与尾斜杠折叠（精确匹配语义）。</summary>
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        var p = path.Trim();
        if (p.Length == 0) return "/";
        if (p[0] != '/') p = "/" + p;
        return p;
    }

    private void AttachLogBus(LogBus bus)
    {
        if (bus is null) return;
        lock (_gate)
        {
            if (ReferenceEquals(_attachedBus, bus)) return;
            _teeSubscription?.Dispose();
            _attachedBus = bus;
            _teeSubscription = bus.Subscribe(InvokeTees);
        }
    }

    /// <summary>LogTee 桥：每次日志行到来时读取当前快照的 LogTees（注销即原子失效）。</summary>
    private void InvokeTees(string line)
    {
        var snapshot = Current;
        if (snapshot.LogTees.Count == 0) return;
        foreach (var t in snapshot.LogTees)
        {
            try { t.Tee(line); } catch { /* 订阅者异常隔离 */ }
        }
    }

    private sealed class Buffer
    {
        public Dictionary<string, RouteEntry> Routes;
        public Dictionary<string, PageEntry> Pages;
        public List<NavEntry> Navs;
        public List<PreEntry> PreHooks;
        public List<ObserveEntry> Observers;
        public List<LogTeeEntry> LogTees;

        public Buffer(RouteSnapshot s)
        {
            Routes = new Dictionary<string, RouteEntry>(s.Routes, StringComparer.Ordinal);
            Pages = new Dictionary<string, PageEntry>(s.Pages, StringComparer.Ordinal);
            Navs = new List<NavEntry>(s.Navs);
            PreHooks = new List<PreEntry>(s.PreHooks);
            Observers = new List<ObserveEntry>(s.Observers);
            LogTees = new List<LogTeeEntry>(s.LogTees);
        }

        public RouteSnapshot ToSnapshot(long version) => new(
            version, Routes, Pages,
            Navs.ToArray(), PreHooks.ToArray(), Observers.ToArray(), LogTees.ToArray());
    }
}

/// <summary>
/// 按属主的原子替换事务：先攒下新插件的全部登记，Commit 时一次性摘掉旧属主条目并发布新快照。
/// 失败路径不 Commit（旧快照原样保留）。事务只能用一次。
/// </summary>
public sealed class RouteTransaction
{
    private readonly RouteTable _table;
    private readonly string _owner;
    private readonly List<RouteEntry> _routes = new();
    private readonly List<PageEntry> _pages = new();
    private readonly List<NavEntry> _navs = new();
    private readonly List<PreEntry> _pres = new();
    private readonly List<ObserveEntry> _observers = new();
    private readonly List<LogTeeEntry> _tees = new();
    private bool _finished;

    internal RouteTransaction(RouteTable table, string owner)
    {
        _table = table;
        _owner = owner;
    }

    public string Owner => _owner;

    public RouteTransaction Route(string method, string path, Func<ReqCtx, Task> handler)
    {
        EnsureOpen();
        _routes.Add(_table.MakeRoute(_owner, method, path, handler));
        return this;
    }

    public RouteTransaction Page(string path, string templateId, PageData model, Func<ReqCtx, Task> handler)
    {
        EnsureOpen();
        _pages.Add(_table.MakePage(_owner, path, templateId, model, handler));
        return this;
    }

    public RouteTransaction Nav(string group, string href, string label)
    {
        EnsureOpen();
        if (string.IsNullOrEmpty(href)) throw new ArgumentException("href 为空", nameof(href));
        _navs.Add(new NavEntry(_owner, group ?? string.Empty, href, label ?? string.Empty));
        return this;
    }

    public RouteTransaction Pre(Func<ReqCtx, Task<bool>> hook)
    {
        EnsureOpen();
        if (hook is null) throw new ArgumentNullException(nameof(hook));
        _pres.Add(new PreEntry(_owner, hook));
        return this;
    }

    public RouteTransaction Observe(Action<ReqCtx, long> observer)
    {
        EnsureOpen();
        if (observer is null) throw new ArgumentNullException(nameof(observer));
        _observers.Add(new ObserveEntry(_owner, observer));
        return this;
    }

    public RouteTransaction LogTee(Action<string> tee)
    {
        EnsureOpen();
        if (tee is null) throw new ArgumentNullException(nameof(tee));
        _tees.Add(new LogTeeEntry(_owner, tee));
        return this;
    }

    /// <summary>原子发布：去掉旧属主全部条目 + 应用本事务全部登记（一次快照替换）。</summary>
    public RouteSnapshot Commit()
    {
        EnsureOpen();
        _finished = true;
        return _table.CommitReplace(_owner, _routes, _pages, _navs, _pres, _observers, _tees);
    }

    /// <summary>放弃事务：不改变路由表（热重载失败路径用）。</summary>
    public void Abort()
    {
        _finished = true;
    }

    private void EnsureOpen()
    {
        if (_finished) throw new InvalidOperationException("事务已结束（Commit/Abort 后不可再登记）");
    }
}
