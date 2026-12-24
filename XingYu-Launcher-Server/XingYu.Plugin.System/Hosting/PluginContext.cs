// 用途：IPluginContext 实现：插件 Register() 期间的登记全部进入本实例的影子批次（提交前不触碰线上表）。
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>插件上下文：按属主归集 Route/Page/Nav/Pre/Observe/LogTee/Schedule/Command/Feature/Provide。</summary>
public sealed class PluginContext : IPluginContext
{
    private readonly PluginHost _host;
    private readonly string _owner;
    private readonly PluginRegistrationBatch _batch;
    private readonly IAppConfig _config;
    private readonly ILog _log;
    private readonly IStore _store;
    private readonly object _gate = new();
    private bool _sealed;

    internal PluginContext(PluginHost host, string owner, PluginRegistrationBatch batch, IAppConfig config, ILog log, IStore store)
    {
        _host = host;
        _owner = owner;
        _batch = batch;
        _config = config;
        _log = log;
        _store = store;
    }

    internal PluginRegistrationBatch Batch => _batch;

    public IAppConfig Config => _config;

    public ILog Log => _log;

    public IStore Store => _store;

    public void Route(string method, string path, Func<ReqCtx, Task> handler)
    {
        EnsureOpen();
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        var m = NormalizeMethod(method);
        var p = NormalizePath(path);
        if (p.IndexOf('?') >= 0 || p.IndexOf('#') >= 0)
            throw new ArgumentException("路由路径不得包含 query/fragment：" + path, nameof(path));
        lock (_gate)
        {
            if (_batch.Routes.Any(r => r.Method == m && r.Path == p))
                throw new InvalidOperationException($"插件 {_owner} 重复注册路由：{m} {p}");
            _batch.Routes.Add(new RouteRegistration { Method = m, Path = p, Handler = handler });
        }
    }

    public void Page(string path, string templateId, PageData? model = null)
    {
        EnsureOpen();
        var p = NormalizePath(path);
        if (p.IndexOf('?') >= 0 || p.IndexOf('#') >= 0)
            throw new ArgumentException("页面路径不得包含 query/fragment：" + path, nameof(path));
        if (string.IsNullOrWhiteSpace(templateId))
            throw new ArgumentException("templateId 为空", nameof(templateId));
        lock (_gate)
        {
            if (_batch.Pages.Any(x => x.Path == p))
                throw new InvalidOperationException($"插件 {_owner} 重复注册页面：{p}");
            _batch.Pages.Add(new PageRegistration { Path = p, TemplateId = templateId.Trim(), Model = model });
        }
    }

    public void Nav(string group, string href, string label)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(href)) throw new ArgumentException("href 为空", nameof(href));
        lock (_gate) _batch.Navs.Add(new NavRegistration { Group = group ?? "", Href = href.Trim(), Label = label ?? "" });
    }

    public void Pre(Func<ReqCtx, Task<bool>> hook)
    {
        EnsureOpen();
        if (hook is null) throw new ArgumentNullException(nameof(hook));
        lock (_gate) _batch.Pres.Add(hook);
    }

    public void Observe(Action<ReqCtx, long> observer)
    {
        EnsureOpen();
        if (observer is null) throw new ArgumentNullException(nameof(observer));
        lock (_gate) _batch.Observes.Add(observer);
    }

    public void LogTee(Action<string> tee)
    {
        EnsureOpen();
        if (tee is null) throw new ArgumentNullException(nameof(tee));
        lock (_gate) _batch.LogTees.Add(tee);
    }

    public void Schedule(string name, ScheduleSpec spec, Action<PluginScope> job)
    {
        EnsureOpen();
        if (spec is null) throw new ArgumentNullException(nameof(spec));
        if (job is null) throw new ArgumentNullException(nameof(job));
        var key = (name ?? "").Trim();
        if (key.Length == 0) throw new ArgumentException("任务名不能为空", nameof(name));
        lock (_gate)
        {
            if (_batch.Schedules.Any(s => string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"插件 {_owner} 重复注册任务：{key}");
            _batch.Schedules.Add(new ScheduleRegistration { Name = key, Spec = spec, Job = job });
        }
    }

    public void Command(string name, string summary, Func<ConsoleCtx, Task> run)
    {
        EnsureOpen();
        if (run is null) throw new ArgumentNullException(nameof(run));
        var key = (name ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) throw new ArgumentException("命令名不能为空", nameof(name));
        lock (_gate)
        {
            if (_batch.Commands.Any(c => string.Equals(c.Name, key, StringComparison.Ordinal)))
                throw new InvalidOperationException($"插件 {_owner} 重复注册命令：{key}");
            _batch.Commands.Add(new CommandRegistration { Name = key, Summary = summary ?? "", Run = run });
        }
    }

    public void Feature(string id, string title, string? href = null)
    {
        EnsureOpen();
        var key = (id ?? "").Trim();
        if (key.Length == 0) throw new ArgumentException("功能 id 不能为空", nameof(id));
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("功能标题不能为空", nameof(title));
        lock (_gate)
        {
            if (_batch.Features.Any(f => string.Equals(f.Id, key, StringComparison.Ordinal)))
                throw new InvalidOperationException($"插件 {_owner} 重复登记功能：{key}");
            _batch.Features.Add(new FeatureRegistration { Id = key, Title = title.Trim(), Href = (href ?? "").Trim() });
        }
    }

    public void Provide<T>(T service) where T : class
    {
        EnsureOpen();
        if (service is null) throw new ArgumentNullException(nameof(service));
        _host.CheckProvideConflict(_owner, typeof(T));
        lock (_gate)
        {
            if (_batch.ProvidedServices.Any(s => s.ServiceType == typeof(T)))
                throw new InvalidOperationException($"插件 {_owner} 重复 Provide<{typeof(T).Name}>()");
            _batch.ProvidedServices.Add(new ProvidedService { ServiceType = typeof(T), Instance = service });
        }
    }

    public T Resolve<T>(string? pluginId = null) where T : class
        => _host.ResolveService<T>(_owner, pluginId);

    /// <summary>封口：Register() 返回后不再允许登记。</summary>
    internal void Seal() => _sealed = true;

    private void EnsureOpen()
    {
        if (_sealed) throw new InvalidOperationException($"插件 {_owner} 的 Register() 已返回，不能再登记");
    }

    private static string NormalizeMethod(string method)
    {
        if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("method 为空", nameof(method));
        return method.Trim().ToUpperInvariant();
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        var p = path.Trim();
        if (p.Length == 0) return "/";
        if (p[0] != '/') p = "/" + p;
        return p;
    }
}
