// 用途：插件宿主管理面：清单/功能目录/停用影响分析、启用/停用/热重载（影子切换失败保留旧版）、目录服务实现。
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.PluginSystem;

public sealed partial class PluginHost : INavCatalog, IPluginCatalog
{
    // ---------- 管理面只读投影 ----------

    /// <summary>插件清单（/admin/plugins 与 /api/v1/admin/plugins 的数据来源）。</summary>
    public IReadOnlyList<PluginManagementInfo> GetPlugins()
    {
        lock (_gate) return BuildManagementInfos();
    }

    public PluginManagementInfo? GetPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        return GetPlugins().FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.Ordinal));
    }

    /// <summary>已登记的功能目录（37 条；/api/v1/admin/features 来源，含 tier/depends/version 只读字段）。</summary>
    public IReadOnlyList<FeatureCatalogItem> GetFeatures()
    {
        lock (_gate)
        {
            var list = new List<FeatureCatalogItem>();
            foreach (var f in _features.Values)
            {
                var owner = f.Owner;
                var manifest = _loaded.TryGetValue(owner, out var rt) ? rt.Manifest
                    : _packages.FirstOrDefault(p => p.Manifest?.Id == owner)?.Manifest;
                list.Add(new FeatureCatalogItem
                {
                    Id = f.Id,
                    Title = f.Title,
                    Href = f.Href,
                    Owner = owner,
                    Tier = manifest?.Tier ?? 0,
                    Depends = manifest?.Depends?.ToList() ?? new List<string>(),
                    Version = manifest?.Version ?? "",
                });
            }
            return list.OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>停用前置检查：列出该插件全部受影响端点；持有 A 级路径时 RequiresConfirmation = true。</summary>
    public DisablePrecheck PrecheckDisable(string pluginId)
    {
        lock (_gate) return BuildPrecheck(pluginId);
    }

    private DisablePrecheck BuildPrecheck(string pluginId)
    {
        var result = new DisablePrecheck { PluginId = pluginId ?? "" };
        var snap = _routes.Current;
        foreach (var r in snap.Routes.Values.Where(r => string.Equals(r.Owner, pluginId, StringComparison.Ordinal)))
        {
            var ep = new AffectedEndpoint { Method = r.Method, Path = r.Path, IsAlevel = ALevelEndpoints.IsALevel(r.Path), Owner = r.Owner };
            result.AffectedEndpoints.Add(ep);
            if (ep.IsAlevel) result.AffectedALevelEndpoints.Add(ep);
        }
        foreach (var p in snap.Pages.Values.Where(p => string.Equals(p.Owner, pluginId, StringComparison.Ordinal)))
        {
            var ep = new AffectedEndpoint { Method = "GET", Path = p.Path, IsAlevel = ALevelEndpoints.IsALevel(p.Path), Owner = p.Owner };
            result.AffectedEndpoints.Add(ep);
            if (ep.IsAlevel) result.AffectedALevelEndpoints.Add(ep);
        }
        result.AffectedEndpoints = result.AffectedEndpoints.OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal).ToList();
        result.RequiresConfirmation = result.AffectedALevelEndpoints.Count > 0;
        result.Message = result.RequiresConfirmation
            ? "该插件持有 A 级（客户端契约冻结）端点；停用后这些端点将立即返回 404，必须二次确认"
            : "";
        return result;
    }

    /// <summary>宿主侧解析服务（App 用：如 platform 提供的 IAdminAuth）。不带 pluginId 先查宿主服务再查全部已启用插件。</summary>
    public T Resolve<T>(string? pluginId = null) where T : class
        => ResolveService<T>("host", pluginId);

    // ---------- 详细操作入口（结果含受影响端点，供 /admin/plugins 使用） ----------

    public Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(ReloadCore(pluginId));
    }

    public Task<PluginOperationResult> EnableAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(EnableCore(pluginId));
    }

    public Task<PluginOperationResult> DisableAsync(string pluginId, bool confirmed = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(DisableCore(pluginId, confirmed));
    }

    // 兼容旧命名（App 已按 *PluginAsync 接线）。
    public Task<PluginOperationResult> ReloadPluginAsync(string pluginId, CancellationToken cancellationToken = default)
        => ReloadAsync(pluginId, cancellationToken);

    public Task<PluginOperationResult> EnablePluginAsync(string pluginId, CancellationToken cancellationToken = default)
        => EnableAsync(pluginId, cancellationToken);

    public Task<PluginOperationResult> DisablePluginAsync(string pluginId, bool confirmed = false, CancellationToken cancellationToken = default)
        => DisableAsync(pluginId, confirmed, cancellationToken);

    // ---------- 热重载 ----------

    private PluginOperationResult ReloadCore(string pluginId)
    {
        RetryPendingCleanupCore();
        if (string.IsNullOrWhiteSpace(pluginId)) return PluginOperationResult.Failure("", "pluginId 为空");
        if (!_loaded.TryGetValue(pluginId, out var old))
        {
            if (_state.TryGetValue(pluginId, out var st) && !st.Enabled)
                return PluginOperationResult.Failure(pluginId, "插件已停用，请先启用再重载");
            return PluginOperationResult.Failure(pluginId, "插件未在运行（可能装载失败）：" + (_failed.TryGetValue(pluginId, out var f) ? f : "未找到"));
        }
        if (old.Manifest.Tier != 3 || _options.RequiredPluginIds.Contains(pluginId))
            return PluginOperationResult.Failure(pluginId, "NOT_SUPPORTED：v1 仅允许重载 T3 插件（T1/T2 为宿主必需，不可重载）");

        // 重扫磁盘找同 id 新包（不清理缓存，避免误删在用缓存）。
        var packages = PluginPackageDiscovery.Discover(_options.PluginsDirectory, cleanOrphanCache: false);
        var pkg = packages.FirstOrDefault(p => p.IsValid && string.Equals(p.Manifest!.Id, pluginId, StringComparison.Ordinal));
        if (pkg is null)
        {
            var bad = packages.FirstOrDefault(p => p.Manifest?.Id == pluginId || string.Equals(p.PackageName, pluginId, StringComparison.Ordinal));
            var why = bad is null ? "未找到插件包" : "新插件包校验失败：" + JoinMessages(bad.Errors);
            return PluginOperationResult.Failure(pluginId, "重载失败（旧版保留）：" + why);
        }
        var missingDeps = pkg.Manifest!.Depends.Where(d => !_loaded.ContainsKey(d)).ToList();
        if (missingDeps.Count > 0)
            return PluginOperationResult.Failure(pluginId, "重载失败（旧版保留）：依赖插件未装载：" + string.Join(", ", missingDeps));

        PluginRuntime rt = null;
        var routesSwitched = false;
        try
        {
            rt = LoadRuntime(pkg);
            if (!string.Equals(rt.Manifest.Version, old.Manifest.Version, StringComparison.Ordinal))
                rt.Log.Host("INFO", $"热重载版本变化：{old.Manifest.Version} → {rt.Manifest.Version}");

            // 唯一原子切换点：路由/页面/导航/钩子一次替换（旧快照的在途请求不受影响）。
            CommitRoutes(rt);
            routesSwitched = true;

            // 附属登记（命令/任务/服务/功能）：先摘旧属主，再装新；失败回滚旧版。
            try
            {
                UnregisterAux(pluginId);
                RegisterAux(rt);
            }
            catch
            {
                UnregisterAux(pluginId);
                try
                {
                    RegisterAux(old);
                }
                catch (Exception rex)
                {
                    _logBus.Error($"重载回滚附属登记失败（{pluginId}）：{rex.Message}", "plugin");
                }
                throw;
            }

            // 提交成功：旧实例注销（旧 ALC 卸载；同包缓存不删）。
            _loaded[pluginId] = rt;
            _failed.Remove(pluginId);
            UpdateStateForLoaded(rt);
            ReplacePackage(pkg);
            UnloadRuntime(old, old.Package, keepCacheDirectory: pkg.CacheDirectory);
            TryPersistState();
            rt.Log.Host("INFO", $"热重载成功：{rt.Manifest.Version}");
            return PluginOperationResult.Success(pluginId, $"已热重载 {pluginId}（{rt.Manifest.Version}）");
        }
        catch (Exception ex)
        {
            if (routesSwitched)
            {
                // 路由已切到新版但附属登记失败：把旧版路由重新原子换回（旧 ALC 尚未卸载）。
                try
                {
                    CommitRoutes(old);
                }
                catch (Exception rex)
                {
                    _logBus.Error($"重载回滚路由失败（{pluginId}）：{rex.Message}", "plugin");
                }
            }
            if (rt is not null) UnloadRuntime(rt, pkg, keepCacheDirectory: old.Package.CacheDirectory);
            if (old.Log is not null) old.Log.Host("WARN", $"热重载失败（旧版保留）：{Describe(ex)}");
            return PluginOperationResult.Failure(pluginId, "重载失败（旧版保留）：" + Describe(ex));
        }
    }

    // ---------- 启用 ----------

    private PluginOperationResult EnableCore(string pluginId)
    {
        RetryPendingCleanupCore();
        if (string.IsNullOrWhiteSpace(pluginId)) return PluginOperationResult.Failure("", "pluginId 为空");
        var existing = _packages.FirstOrDefault(p => p.Manifest?.Id == pluginId);
        if (existing is null)
            return PluginOperationResult.Failure(pluginId, "未找到插件包（或 manifest 无法解析），无法启用");
        if (existing.Tier != 3 || _options.RequiredPluginIds.Contains(pluginId))
            return PluginOperationResult.Failure(pluginId, "NOT_SUPPORTED：v1 仅允许启用 T3 插件");
        if (_loaded.ContainsKey(pluginId)) return PluginOperationResult.Success(pluginId, "插件已处于启用状态");

        var packages = PluginPackageDiscovery.Discover(_options.PluginsDirectory, cleanOrphanCache: false);
        var pkg = packages.FirstOrDefault(p => p.IsValid && string.Equals(p.Manifest!.Id, pluginId, StringComparison.Ordinal));
        if (pkg is null)
        {
            var bad = packages.FirstOrDefault(p => p.Manifest?.Id == pluginId || string.Equals(p.PackageName, pluginId, StringComparison.Ordinal));
            return PluginOperationResult.Failure(pluginId, "新插件包校验失败：" + (bad is null ? "未找到" : JoinMessages(bad.Errors)));
        }
        var missingDeps = pkg.Manifest!.Depends.Where(d => !_loaded.ContainsKey(d)).ToList();
        if (missingDeps.Count > 0)
            return PluginOperationResult.Failure(pluginId, "启用失败：依赖插件未装载：" + string.Join(", ", missingDeps));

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
                UnregisterAux(pluginId);
                throw;
            }
            _loaded[pluginId] = rt;
            _failed.Remove(pluginId);
            UpdateStateForLoaded(rt);
            ReplacePackage(pkg);
            TryPersistState();
            rt.Log.Host("INFO", $"已启用 {pluginId}（{rt.Manifest.Version}）");
            return PluginOperationResult.Success(pluginId, $"已启用 {pluginId}（{rt.Manifest.Version}）");
        }
        catch (Exception ex)
        {
            if (rt is not null) UnloadRuntime(rt, pkg);
            else
            {
                try { _commands.UnregisterOwner(pluginId); } catch { /* 忽略 */ }
                try { _tasks.UnregisterOwner(pluginId); } catch { /* 忽略 */ }
            }
            return PluginOperationResult.Failure(pluginId, "启用失败（保持停用）：" + Describe(ex));
        }
    }

    // ---------- 停用 ----------

    private PluginOperationResult DisableCore(string pluginId, bool confirmed)
    {
        RetryPendingCleanupCore();
        if (string.IsNullOrWhiteSpace(pluginId)) return PluginOperationResult.Failure("", "pluginId 为空");
        if (!_loaded.TryGetValue(pluginId, out var rt))
        {
            if (_packages.Any(p => p.Manifest?.Id == pluginId) && _state.TryGetValue(pluginId, out var st) && !st.Enabled)
                return PluginOperationResult.Success(pluginId, "插件已处于停用状态");
            return PluginOperationResult.Failure(pluginId, "插件未在运行（可能装载失败）");
        }
        if (rt.Manifest.Tier != 3 || _options.RequiredPluginIds.Contains(pluginId))
            return PluginOperationResult.Failure(pluginId, "NOT_SUPPORTED：v1 仅允许停用 T3 插件");

        var precheck = BuildPrecheck(pluginId);
        if (precheck.RequiresConfirmation && !confirmed)
        {
            return new PluginOperationResult
            {
                Ok = false,
                PluginId = pluginId,
                Message = precheck.Message,
                Precheck = precheck,
            };
        }

        try
        {
            // ① 停任务/摘命令/摘服务与功能；② 路由表原子摘除该属主全部条目；③ 释放 ALC。
            UnregisterAux(pluginId);
            _routes.UnregisterOwner(pluginId);
            _loaded.Remove(pluginId);
            _failed.Remove(pluginId);
            var loadedAt = rt.LoadedAt.ToString("o");
            UnloadRuntime(rt, rt.Package);
            if (_state.TryGetValue(pluginId, out var entry))
            {
                entry.Enabled = false;
                entry.LoadedAt = loadedAt;
                entry.LastError = "";
            }
            TryPersistState();
            return new PluginOperationResult
            {
                Ok = true,
                PluginId = pluginId,
                Message = $"已停用 {pluginId}（路由/页面/导航/钩子/任务/命令已摘除）",
                Precheck = precheck,
            };
        }
        catch (Exception ex)
        {
            return PluginOperationResult.Failure(pluginId, "停用失败：" + Describe(ex));
        }
    }

    // ---------- 管理投影构建 ----------

    private List<PluginManagementInfo> BuildManagementInfos()
    {
        var list = new List<PluginManagementInfo>();
        var snap = _routes.Current;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pkg in _packages)
        {
            if (pkg.Manifest is null)
            {
                var key = pkg.PackageName;
                if (!seen.Add(key)) continue;
                list.Add(new PluginManagementInfo
                {
                    Id = key,
                    Name = pkg.PackageName,
                    Status = PluginStatuses.Rejected,
                    Enabled = false,
                    CanToggle = false,
                    PackageName = pkg.PackageName,
                    PackageKind = pkg.Kind.ToString(),
                    RootDirectory = pkg.ContentDirectory,
                    Sha256 = pkg.Sha256,
                    LastError = JoinMessages(pkg.Errors),
                });
                continue;
            }
            var id = pkg.Manifest.Id;
            if (!seen.Add(id)) continue;
            var loaded = _loaded.TryGetValue(id, out var rt);
            var stateEntry = _state.TryGetValue(id, out var se) ? se : null;
            var enabled = loaded || (stateEntry?.Enabled ?? true);
            string status;
            string error = "";
            if (loaded) status = PluginStatuses.Loaded;
            else if (_failed.TryGetValue(id, out var f)) { status = PluginStatuses.Failed; error = f; }
            else if (_rejected.TryGetValue(id, out var r)) { status = PluginStatuses.Rejected; error = r; }
            else if (stateEntry is { Enabled: false }) status = PluginStatuses.Disabled;
            else { status = PluginStatuses.Failed; error = "未装载"; }

            var info = new PluginManagementInfo
            {
                Id = id,
                Name = pkg.Manifest.Name,
                Version = pkg.Manifest.Version,
                Tier = pkg.Manifest.Tier,
                Enabled = enabled,
                Status = status,
                PackageName = pkg.PackageName,
                PackageKind = pkg.Kind.ToString(),
                RootDirectory = pkg.ContentDirectory,
                EntryType = pkg.Manifest.EntryTypeName,
                Sha256 = pkg.Sha256,
                Depends = pkg.Manifest.Depends.ToList(),
                LoadedAt = loaded ? rt.LoadedAt.ToString("o") : (stateEntry?.LoadedAt ?? ""),
                LastError = error,
                RouteCount = snap.Routes.Values.Count(x => string.Equals(x.Owner, id, StringComparison.Ordinal)),
                PageCount = snap.Pages.Values.Count(x => string.Equals(x.Owner, id, StringComparison.Ordinal)),
                CanToggle = pkg.Manifest.Tier == 3 && !_options.RequiredPluginIds.Contains(id),
            };
            if (loaded) info.RecentLogs = rt.LogRing.Recent(20).ToList();
            list.Add(info);
        }
        return list;
    }

    // ---------- 目录服务（INavCatalog / IPluginCatalog） ----------

    IReadOnlyList<NavItem> INavCatalog.GetAll()
        => _routes.Current.Navs.Select(n => new NavItem(n.Group, n.Href, n.Label, n.Owner)).ToList();

    IReadOnlyList<PluginInfo> IPluginCatalog.GetAll()
        => GetPlugins().Select(ToPluginInfo).ToList();

    PluginInfo? IPluginCatalog.Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var info = GetPlugin(id);
        return info is null ? null : ToPluginInfo(info);
    }

    private static PluginInfo ToPluginInfo(PluginManagementInfo i)
        => new(i.Id, i.Name, i.Version, i.Tier, i.Enabled, i.RootDirectory, i.EntryType);

    // ---------- 内部工具 ----------

    private void ReplacePackage(PluginPackage pkg)
    {
        var id = pkg.Manifest?.Id;
        if (id is null) return;
        var idx = _packages.FindIndex(p => string.Equals(p.Manifest?.Id, id, StringComparison.Ordinal));
        if (idx >= 0) _packages[idx] = pkg;
        else _packages.Add(pkg);
    }

    private void UpdateStateForLoaded(PluginRuntime rt)
    {
        _state[rt.Id] = new PluginStateEntry
        {
            Version = rt.Manifest.Version,
            Name = rt.Manifest.Name,
            Tier = rt.Manifest.Tier,
            Enabled = true,
            RootDirectory = rt.Package.ContentDirectory,
            PackageKind = rt.Package.Kind.ToString(),
            PackageName = rt.Package.PackageName,
            Sha256 = rt.Package.Sha256,
            LoadedAt = rt.LoadedAt.ToString("o"),
            LastError = "",
        };
    }

    private void TryPersistState()
    {
        try
        {
            _stateStore.Write(_state);
        }
        catch (Exception ex)
        {
            _logBus.Warn("写 plugins-state.json 失败：" + ex.Message, "plugin");
        }
    }

    /// <summary>优雅关闭：停任务/摘命令/卸载全部 ALC（不删除记账与数据）。</summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            RetryPendingCleanupCore();
            foreach (var (id, rt) in _loaded.ToList())
            {
                UnregisterAux(id);
                try { _routes.UnregisterOwner(id); } catch { /* 忽略 */ }
                UnloadRuntime(rt, rt.Package);
            }
            _loaded.Clear();
            RetryPendingCleanupCore();
        }
    }
}