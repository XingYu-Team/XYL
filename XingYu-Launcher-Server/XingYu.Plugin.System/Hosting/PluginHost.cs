// 用途：插件宿主核心：发现/校验/拓扑装载/注册到 COW 路由表/根 ALC 注销/plugins-state.json；管理操作见其它 partial 文件。
using System.Reflection;
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>插件宿主：ALC 管理、manifest 校验、拓扑装载、路由属主治理、热重载/停用、记账与服务目录。</summary>
public sealed partial class PluginHost
{
    private readonly PluginHostOptions _options;
    private readonly object _gate = new();
    private readonly LogBus _logBus;
    private readonly RouteTable _routes;
    private readonly ICommandRegistry _commands;
    private readonly ITaskScheduler _tasks;
    private readonly IAppConfig _config;
    private readonly Func<string, IStore> _createStore;
    private readonly PluginStateStore _stateStore;

    private readonly Dictionary<string, PluginRuntime> _loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginStateEntry> _state = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _rejected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServiceBinding> _services = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FeatureBinding> _features = new(StringComparer.Ordinal);
    private List<PluginPackage> _packages = new();
    private readonly List<string> _pendingCacheDeletes = new();
    private PluginHostReport _report = new();

    public PluginHost(PluginHostOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.Routes is null) throw new ArgumentException("PluginHostOptions.Routes 未设置（需要 Core.SDK RouteTable）", nameof(options));
        if (options.Commands is null) throw new ArgumentException("PluginHostOptions.Commands 未设置", nameof(options));
        if (options.Tasks is null) throw new ArgumentException("PluginHostOptions.Tasks 未设置", nameof(options));
        if (options.Config is null) throw new ArgumentException("PluginHostOptions.Config 未设置", nameof(options));
        if (options.CreateStore is null) throw new ArgumentException("PluginHostOptions.CreateStore 未设置", nameof(options));
        _logBus = options.LogBus ?? LogBus.Shared;
        _routes = options.Routes;
        _commands = options.Commands;
        _tasks = options.Tasks;
        _config = options.Config;
        _createStore = options.CreateStore;
        _stateStore = new PluginStateStore(options.StateFilePath);
    }

    public string PluginsDirectory => _options.PluginsDirectory;

    public PluginHostReport Report
    {
        get { lock (_gate) return _report; }
    }

    // ---------- 启动 ----------

    /// <summary>
    /// 扫描 plugins/ 并装载：T1/T2 缺失或损坏 → Fatal（调用方应终止启动）；T3 缺失/损坏 → 跳过 + ERROR。
    /// 不抛异常：结果见返回报告。
    /// </summary>
    public PluginHostReport Start()
    {
        lock (_gate)
        {
            var report = StartCore();
            _report = report;
            return report;
        }
    }

    private PluginHostReport StartCore()
    {
        var report = new PluginHostReport();
        RetryPendingCleanupCore();
        _failed.Clear();
        _rejected.Clear();

        var packages = PluginPackageDiscovery.Discover(_options.PluginsDirectory, _options.CleanOrphanCache);
        _packages = packages;
        var resolution = PluginDependencyResolver.Resolve(packages);

        var requiredIds = new HashSet<string>(_options.RequiredPluginIds ?? new List<string>(), StringComparer.Ordinal);
        var rejectedAsRequired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pkg in packages.Where(p => p.IsRequired))
        {
            var key = pkg.Manifest?.Id ?? pkg.PackageName;
            rejectedAsRequired.Add(key);
        }
        foreach (var kv in resolution.Rejected)
        {
            _rejected[kv.Key] = kv.Value;
            if (!rejectedAsRequired.Contains(kv.Key))
                report.Errors.Add($"插件 {kv.Key} 拒载：{kv.Value}");
        }

        // 记账文件（上次的启用/停用意图）。
        var stateFile = _stateStore.Load(out var stateWarning);
        if (!string.IsNullOrEmpty(stateWarning)) report.Warnings.Add(stateWarning);
        _state.Clear();
        foreach (var kv in stateFile.Plugins) _state[kv.Key] = kv.Value;

        // T1/T2：任何校验失败/拒载都是启动失败（指明包名）。
        foreach (var pkg in packages)
        {
            if (!pkg.IsRequired) continue;
            var idOrName = pkg.Manifest?.Id ?? pkg.PackageName;
            if (!pkg.IsValid)
            {
                AddFatal(report, $"必需插件包 {pkg.PackageName} 校验失败：{JoinMessages(pkg.Errors)}");
            }
            else if (resolution.Rejected.TryGetValue(idOrName, out var reason))
            {
                AddFatal(report, $"必需插件 {idOrName} 无法装载：{reason}");
            }
        }
        foreach (var req in requiredIds)
        {
            if (!packages.Any(p => p.IsValid && string.Equals(p.Manifest!.Id, req, StringComparison.Ordinal)))
                AddFatal(report, $"缺少必需插件 {req}（T1/T2 缺失 = 宿主启动失败，请检查 plugins/{req}/）");
        }

        // 按拓扑序装载。
        foreach (var id in resolution.LoadOrder)
        {
            var pkg = resolution.Accepted[id];
            var isRequired = requiredIds.Contains(id) || pkg.Tier <= 2;
            var enabled = GetEnabledIntent(id, isRequired, report);
            if (!enabled)
            {
                report.Skipped.Add(id);
                continue;
            }

            // 依赖必须都已成功装载（被停用/失败的 T3 依赖 → 该插件也拒载）。
            var missingDeps = pkg.Manifest!.Depends.Where(d => !_loaded.ContainsKey(d)).ToList();
            if (missingDeps.Count > 0)
            {
                var reason = "依赖插件未成功装载：" + string.Join(", ", missingDeps);
                _failed[id] = reason;
                report.Errors.Add($"插件 {id} 跳过：{reason}");
                if (isRequired) AddFatal(report, $"必需插件 {id} 装载失败：{reason}");
                continue;
            }

            PluginRuntime rt = null;
            try
            {
                rt = LoadRuntime(pkg);
                RegisterAux(rt);
                try
                {
                    CommitRoutes(rt);
                }
                catch
                {
                    UnregisterAux(id);
                    throw;
                }
                _loaded[id] = rt;
                _failed.Remove(id);
                report.Loaded.Add(id);
                rt.Log.Host("INFO", $"已装载 {rt.Manifest.Name} {rt.Manifest.Version}（{pkg.Kind}，{pkg.PackageName}）");
            }
            catch (Exception ex)
            {
                if (rt is not null)
                {
                    UnregisterAux(id);
                    UnloadRuntime(rt, pkg);
                }
                var reason = Describe(ex);
                _failed[id] = reason;
                report.Errors.Add($"插件 {id} 装载失败：{reason}");
                if (isRequired) AddFatal(report, $"必需插件 {id} 装载失败：{reason}");
            }
        }

        if (_options.ValidateALevelRoutes) ValidateALevelRoutes(report);

        if (!report.Fatal)
        {
            RebuildState();
            try
            {
                _stateStore.Write(_state);
            }
            catch (Exception ex)
            {
                report.Warnings.Add("写 plugins-state.json 失败：" + ex.Message);
            }
        }
        if (report.Fatal)
        {
            _logBus.Error("插件宿主启动检查失败：" + string.Join("；", report.FatalErrors));
        }
        return report;
    }

    private bool GetEnabledIntent(string id, bool isRequired, PluginHostReport report)
    {
        if (isRequired)
        {
            if (_state.TryGetValue(id, out var e0) && !e0.Enabled)
                report.Warnings.Add($"必需插件 {id} 在 plugins-state.json 中标记为停用；v1 仅 T3 可停用，已忽略并启用");
            return true;
        }
        return !_state.TryGetValue(id, out var e) || e.Enabled;
    }

    // ---------- 装载单个包（影子阶段：不触碰线上表） ----------

    private PluginRuntime LoadRuntime(PluginPackage pkg)
    {
        var manifest = pkg.Manifest ?? throw new InvalidOperationException("manifest 为空");
        var conflict = PluginLoadContext.ValidateNoContractConflict(pkg.ContentDirectory);
        if (conflict.Count > 0) throw new InvalidOperationException(string.Join("；", conflict));

        var alc = new PluginLoadContext(manifest.Id, pkg.ContentDirectory);
        try
        {
            var entryAssembly = alc.LoadFromAssemblyPath(Path.GetFullPath(pkg.EntryAssemblyPath));
            var type = entryAssembly.GetType(manifest.EntryTypeName, throwOnError: false);
            if (type is null)
                throw new InvalidOperationException($"entry 类型未在入口程序集中找到：{manifest.EntryTypeName}");
            if (!typeof(IWebPlugin).IsAssignableFrom(type))
                throw new InvalidOperationException($"entry 类型未实现 IWebPlugin：{manifest.EntryTypeName}");

            var instance = (IWebPlugin)Activator.CreateInstance(type)!;
            if (!string.Equals(instance.Id, manifest.Id, StringComparison.Ordinal))
                throw new InvalidOperationException($"插件实例 Id（{instance.Id}）与 manifest.id（{manifest.Id}）不一致");
            if (instance.Tier != manifest.Tier)
                throw new InvalidOperationException($"插件实例 Tier（{instance.Tier}）与 manifest.tier（{manifest.Tier}）不一致");
            if (!SetEquals(instance.Depends, manifest.Depends))
                throw new InvalidOperationException("插件实例 Depends 与 manifest.depends 不一致");

            var ring = new PluginLogRing(100);
            var log = new PluginLog(_logBus, manifest.Id, ring);
            var store = _createStore(manifest.Id);
            var batch = new PluginRegistrationBatch(manifest.Id);
            var ctx = new PluginContext(this, manifest.Id, batch, _config, log, store);
            try
            {
                instance.Register(ctx);
            }
            finally
            {
                ctx.Seal();
            }

            return new PluginRuntime
            {
                Package = pkg,
                Manifest = manifest,
                Alc = alc,
                Instance = instance,
                Batch = batch,
                Context = ctx,
                Log = log,
                LogRing = ring,
                EntryTypeName = manifest.EntryTypeName,
                LoadedAt = DateTimeOffset.UtcNow,
                AlcWeak = new WeakReference(alc),
            };
        }
        catch
        {
            try { alc.Unload(); } catch { /* 忽略 */ }
            throw;
        }
    }

    private void UnloadRuntime(PluginRuntime rt, PluginPackage pkg, string? keepCacheDirectory = null)
    {
        var log = rt.Log;
        try
        {
            var collected = rt.Unload();
            if (!collected) log?.Host("WARN", "ALC 卸载后仍被引用（GC 未回收），可能泄漏");
        }
        catch
        {
            // 卸载异常不得影响宿主其余插件。
        }
        if (pkg.Kind == PluginPackageKind.Archive && !string.IsNullOrEmpty(pkg.CacheDirectory)
            && !string.Equals(pkg.CacheDirectory, keepCacheDirectory, StringComparison.OrdinalIgnoreCase))
        {
            // ALC 回收可能晚于本次卸载（GC 需在调用栈退出后再跑一轮）；本次删不掉则挂起，后续操作/关闭时重试。
            PluginPackageDiscovery.TryDeleteDirectory(pkg.CacheDirectory);
            if (Directory.Exists(pkg.CacheDirectory))
            {
                lock (_gate)
                {
                    if (!_pendingCacheDeletes.Contains(pkg.CacheDirectory, StringComparer.OrdinalIgnoreCase))
                        _pendingCacheDeletes.Add(pkg.CacheDirectory);
                }
            }
        }
    }

    // ---------- 路由/页面提交 ----------

    private void CommitRoutes(PluginRuntime rt)
    {
        var tx = _routes.BeginReplace(rt.Id);
        try
        {
            foreach (var r in rt.Batch.Routes) tx.Route(r.Method, r.Path, r.Handler);
            foreach (var p in rt.Batch.Pages) tx.Page(p.Path, p.TemplateId, p.Model, BuildPageHandler(rt, p));
            foreach (var n in rt.Batch.Navs) tx.Nav(n.Group, n.Href, n.Label);
            foreach (var pre in rt.Batch.Pres) tx.Pre(pre);
            foreach (var o in rt.Batch.Observes) tx.Observe(o);
            foreach (var tee in rt.Batch.LogTees) tx.LogTee(tee);
            tx.Commit();
        }
        catch
        {
            tx.Abort();
            throw;
        }
    }

    /// <summary>页面登记 → 请求处理器：读取插件包 pages/&lt;templateId&gt;.html（完整 HTML），用 TemplateRenderer 替换变量后 WriteHtmlAsync。</summary>
    private Func<ReqCtx, Task> BuildPageHandler(PluginRuntime rt, PageRegistration page)
    {
        var pagesDir = Path.GetFullPath(Path.Combine(rt.Package.ContentDirectory, "pages"));
        var pagesRoot = pagesDir.EndsWith(Path.DirectorySeparatorChar) ? pagesDir : pagesDir + Path.DirectorySeparatorChar;
        var templateId = page.TemplateId;
        if (templateId.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) templateId = templateId[..^5];
        if (templateId.Length == 0 || templateId.StartsWith('/') || templateId.Contains(':') || templateId.Contains(".."))
            throw new InvalidOperationException("非法页面 templateId：" + page.TemplateId);
        var templatePath = Path.GetFullPath(Path.Combine(pagesRoot, templateId + ".html"));
        if (!templatePath.StartsWith(pagesRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("页面模板路径越界：" + page.TemplateId);
        if (!File.Exists(templatePath))
            throw new InvalidOperationException($"页面模板不存在：pages/{templateId}.html（插件 {rt.Id}）");

        var model = page.Model;
        var pluginId = rt.Id;
        var log = rt.Log;

        return async req =>
        {
            try
            {
                var template = await File.ReadAllTextAsync(templatePath).ConfigureAwait(false);
                var data = new PageData();
                if (model?.Vars is not null)
                {
                    foreach (var kv in model.Vars) data.Vars[kv.Key] = kv.Value;
                }
                data.Vars.TryAdd("path", req.Path);
                data.Vars.TryAdd("method", req.Method);
                data.Vars.TryAdd("remoteIp", req.RemoteIp);
                data.Vars.TryAdd("host", req.Host);
                data.Vars.TryAdd("scheme", req.Scheme);
                data.Vars.TryAdd("owner", pluginId);
                data.Vars.TryAdd("pluginId", pluginId);
                data.Model = model?.Model;
                var html = TemplateRenderer.Render(template, data);
                if (!req.ResponseStarted) await req.WriteHtmlAsync(html).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.Host("ERROR", $"页面渲染失败（{page.TemplateId}）：{Describe(ex)}");
                if (!req.ResponseStarted)
                    await req.WriteErrorAsync(ErrorCodes.Internal, "页面渲染失败", 500).ConfigureAwait(false);
            }
        };
    }

    // ---------- 附属登记（命令/任务/服务/功能目录） ----------

    private void RegisterAux(PluginRuntime rt)
    {
        var owner = rt.Id;
        foreach (var c in rt.Batch.Commands)
            _commands.Register(owner, c.Name, c.Summary, c.Run);
        foreach (var s in rt.Batch.Schedules)
            _tasks.Register(owner, s.Name, s.Spec, s.Job);
        foreach (var svc in rt.Batch.ProvidedServices)
        {
            var key = ServiceKey(svc.ServiceType);
            if (_services.TryGetValue(key, out var existing) && !string.Equals(existing.Owner, owner, StringComparison.Ordinal))
                throw new InvalidOperationException($"服务 {svc.ServiceType.Name} 已被插件 {existing.Owner} 提供（同类型只允许一个提供者）");
            _services[key] = new ServiceBinding(svc.ServiceType, svc.Instance, owner);
        }
        foreach (var f in rt.Batch.Features)
        {
            if (_features.TryGetValue(f.Id, out var existing) && !string.Equals(existing.Owner, owner, StringComparison.Ordinal))
                throw new InvalidOperationException($"功能 id {f.Id} 已被插件 {existing.Owner} 登记");
            _features[f.Id] = new FeatureBinding(f.Id, f.Title, f.Href, owner);
        }
    }

    private void UnregisterAux(string owner)
    {
        try { _commands.UnregisterOwner(owner); } catch (Exception ex) { _logBus.Warn($"注销命令失败（{owner}）：{ex.Message}", "plugin"); }
        try { _tasks.UnregisterOwner(owner); } catch (Exception ex) { _logBus.Warn($"注销任务失败（{owner}）：{ex.Message}", "plugin"); }
        foreach (var key in _services.Where(kv => kv.Value.Owner == owner).Select(kv => kv.Key).ToList())
            _services.Remove(key);
        foreach (var key in _features.Where(kv => kv.Value.Owner == owner).Select(kv => kv.Key).ToList())
            _features.Remove(key);
    }

    // ---------- 服务解析 / Provide ----------

    internal void CheckProvideConflict(string owner, Type serviceType)
    {
        var key = ServiceKey(serviceType);
        lock (_gate)
        {
            if (_services.TryGetValue(key, out var existing) && !string.Equals(existing.Owner, owner, StringComparison.Ordinal))
                throw new InvalidOperationException($"服务 {serviceType.Name} 已被插件 {existing.Owner} 提供（同类型只允许一个提供者）");
        }
    }

    internal T ResolveService<T>(string requester, string? pluginId) where T : class
    {
        var target = typeof(T);
        if (string.IsNullOrEmpty(pluginId))
        {
            var hostService = ResolveHostService(target, requester);
            if (hostService is T hostT) return hostT;
            lock (_gate)
            {
                foreach (var binding in _services.Values)
                {
                    if (target.IsAssignableFrom(binding.ServiceType) && binding.Instance is T t) return t;
                }
            }
        }
        else
        {
            lock (_gate)
            {
                foreach (var binding in _services.Values)
                {
                    if (string.Equals(binding.Owner, pluginId, StringComparison.Ordinal)
                        && target.IsAssignableFrom(binding.ServiceType) && binding.Instance is T t) return t;
                }
            }
        }
        throw new InvalidOperationException($"未找到服务 {target.FullName}" + (string.IsNullOrEmpty(pluginId) ? "" : $"（限定插件 {pluginId}）"));
    }

    private object ResolveHostService(Type target, string requester)
    {
        if (target == typeof(INavCatalog) || target == typeof(IPluginCatalog)) return this;
        try
        {
            return _options.HostServiceResolver?.Invoke(requester, target);
        }
        catch
        {
            return null;
        }
    }

    // ---------- A 级启动校验 ----------

    private void ValidateALevelRoutes(PluginHostReport report)
    {
        var snapshot = _routes.Current;
        foreach (var (owner, paths) in ALevelEndpoints.RequiredOwners)
        {
            // 用户显式停用（T3）时该属主路由按设计缺席，不视为启动失败；其余缺失 = A 级契约缺口 = 启动失败。
            var disabledByUser = _state.TryGetValue(owner, out var st) && !st.Enabled && !_options.RequiredPluginIds.Contains(owner);
            if (disabledByUser && _packages.Any(p => p.Manifest?.Id == owner))
            {
                report.Warnings.Add($"A 级属主 {owner} 已被手动停用，跳过其 A 级路径启动校验");
                continue;
            }
            foreach (var path in paths)
            {
                var found = snapshot.Routes.Values.Any(r =>
                    string.Equals(r.Owner, owner, StringComparison.Ordinal)
                    && string.Equals(r.Path, path, StringComparison.Ordinal));
                if (!found)
                    AddFatal(report, $"A 级路径校验失败：属主 {owner} 未注册 {path}（A 级契约缺失 = 启动失败）");
            }
        }
    }

    // ---------- 记账 ----------

    private void RebuildState()
    {
        var next = new Dictionary<string, PluginStateEntry>(StringComparer.Ordinal);
        foreach (var pkg in _packages)
        {
            if (pkg.Manifest is null) continue; // 无 id 的坏包无法按 id 记账；管理面仍会展示
            var id = pkg.Manifest.Id;
            var isRequired = _options.RequiredPluginIds.Contains(id) || pkg.Tier <= 2;
            var prev = _state.TryGetValue(id, out var p) ? p : null;
            var entry = new PluginStateEntry
            {
                Version = pkg.Manifest.Version,
                Name = pkg.Manifest.Name,
                Tier = pkg.Manifest.Tier,
                Enabled = isRequired || (prev?.Enabled ?? true),
                RootDirectory = pkg.ContentDirectory,
                PackageKind = pkg.Kind.ToString(),
                PackageName = pkg.PackageName,
                Sha256 = pkg.Sha256,
                LoadedAt = _loaded.TryGetValue(id, out var rt) ? rt.LoadedAt.ToString("o") : (prev?.LoadedAt ?? ""),
                LastError = _failed.TryGetValue(id, out var f) ? f : (_rejected.TryGetValue(id, out var r) ? r : ""),
            };
            next[id] = entry;
        }
        _state.Clear();
        foreach (var kv in next) _state[kv.Key] = kv.Value;
    }

    /// <summary>重试删除挂起的解包缓存（卸载时 ALC 尚未回收导致删不掉）；可在 GC 后或轮询时调用。</summary>
    public void RetryPendingCleanup()
    {
        lock (_gate) RetryPendingCleanupCore();
    }

    internal void RetryPendingCleanupCore()
    {
        if (_pendingCacheDeletes.Count == 0) return;
        for (var i = 0; i < 4 && _pendingCacheDeletes.Count > 0; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            foreach (var dir in _pendingCacheDeletes.ToList())
            {
                PluginPackageDiscovery.TryDeleteDirectory(dir);
                if (!Directory.Exists(dir)) _pendingCacheDeletes.Remove(dir);
            }
        }
    }

    // ---------- 工具 ----------

    private static void AddFatal(PluginHostReport report, string message)
    {
        report.Fatal = true;
        if (!report.FatalErrors.Contains(message)) report.FatalErrors.Add(message);
    }

    private static string JoinMessages(IEnumerable<string> messages) => string.Join("；", messages.Where(m => !string.IsNullOrEmpty(m)));

    private static string ServiceKey(Type type) => type.FullName ?? type.Name;

    private static bool SetEquals(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var sa = new HashSet<string>(a ?? Array.Empty<string>(), StringComparer.Ordinal);
        var sb = new HashSet<string>(b ?? Array.Empty<string>(), StringComparer.Ordinal);
        return sa.SetEquals(sb);
    }

    private static string Describe(Exception ex)
    {
        var e = ex;
        while (e.InnerException is not null && e is TargetInvocationException or TypeInitializationException) e = e.InnerException;
        return e.GetType().Name + ": " + e.Message;
    }

    private sealed class ServiceBinding
    {
        public ServiceBinding(Type serviceType, object instance, string owner)
        {
            ServiceType = serviceType;
            Instance = instance;
            Owner = owner;
        }
        public Type ServiceType { get; }
        public object Instance { get; }
        public string Owner { get; }
    }

    private sealed class FeatureBinding
    {
        public FeatureBinding(string id, string title, string href, string owner)
        {
            Id = id;
            Title = title;
            Href = href;
            Owner = owner;
        }
        public string Id { get; }
        public string Title { get; }
        public string Href { get; }
        public string Owner { get; }
    }
}