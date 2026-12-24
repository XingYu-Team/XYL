// HostWiring.cs —— 把 Plugin.System / SDK 的真实类型适配到 App 的 Port（管理员鉴权、插件清单与操作、内建路由登记）。
// 内建路由的处理器以 IHostRequest 编写；这里用 SdkReqCtxAdapter 包一层 SDK ReqCtx，其余逻辑不感知外部类型。
using XingYu.Core.Sdk;
using XingYu.PluginSystem;
using XingYu.Sdk;

namespace XingYu.Server.App;

/// <summary>管理员鉴权适配：从插件宿主解析 platform 提供的 IAdminAuth（未装载/未提供时视为未启用）。</summary>
internal sealed class HostAdminGuard : IAdminGuard
{
    private readonly PluginHost _host;

    public HostAdminGuard(PluginHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private IAdminAuth Auth
    {
        get
        {
            try
            {
                return _host.Resolve<IAdminAuth>();
            }
            catch
            {
                return null;
            }
        }
    }

    public bool Enabled => Auth?.IsEnabled == true;

    public bool Validate(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var auth = Auth;
        return auth is not null && auth.IsAdminToken(token);
    }
}

/// <summary>插件宿主适配：清单/功能目录/停用前置检查/重载/启用/停用。</summary>
internal sealed class PluginHostGateway : IPluginGateway
{
    private readonly PluginHost _host;

    public PluginHostGateway(PluginHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public IReadOnlyList<PluginSummary> List()
    {
        var result = new List<PluginSummary>();
        foreach (var p in _host.GetPlugins())
        {
            result.Add(new PluginSummary
            {
                Id = p.Id,
                Name = p.Name,
                Version = p.Version,
                Tier = p.Tier,
                Enabled = p.Enabled,
                Status = p.Status,
                Depends = p.Depends ?? new List<string>(),
                RootDirectory = p.RootDirectory,
                EntryType = p.EntryType,
                PackageName = p.PackageName,
                PackageKind = p.PackageKind,
                Sha256 = p.Sha256,
                LoadedAt = p.LoadedAt,
                LastError = p.LastError,
                CanToggle = p.CanToggle,
                RouteCount = p.RouteCount,
                PageCount = p.PageCount,
                RecentLogs = p.RecentLogs ?? new List<string>(),
            });
        }
        return result;
    }

    public IReadOnlyList<PluginFeature> Features()
    {
        var result = new List<PluginFeature>();
        foreach (var f in _host.GetFeatures())
        {
            result.Add(new PluginFeature
            {
                Id = f.Id,
                Title = f.Title,
                Href = f.Href,
                Tier = f.Tier,
                Depends = f.Depends ?? new List<string>(),
                Version = f.Version,
            });
        }
        return result;
    }

    public PluginPrecheck PrecheckDisable(string pluginId)
    {
        var pre = _host.PrecheckDisable(pluginId);
        var endpoints = new List<string>();
        if (pre?.AffectedALevelEndpoints is not null)
        {
            foreach (var e in pre.AffectedALevelEndpoints)
                endpoints.Add($"{e.Method} {e.Path}");
        }
        return new PluginPrecheck
        {
            PluginId = pre?.PluginId ?? pluginId ?? "",
            RequiresConfirmation = pre?.RequiresConfirmation == true,
            ALevelEndpoints = endpoints,
            Message = pre?.Message ?? "",
        };
    }

    public async Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default)
        => Map(await _host.ReloadAsync(pluginId, cancellationToken).ConfigureAwait(false));

    public async Task<PluginOperationResult> EnableAsync(string pluginId, CancellationToken cancellationToken = default)
        => Map(await _host.EnableAsync(pluginId, cancellationToken).ConfigureAwait(false));

    public async Task<PluginOperationResult> DisableAsync(string pluginId, bool confirmed, CancellationToken cancellationToken = default)
        => Map(await _host.DisableAsync(pluginId, confirmed, cancellationToken).ConfigureAwait(false));

    private static PluginOperationResult Map(XingYu.PluginSystem.PluginOperationResult hostResult)
    {
        if (hostResult is null) return PluginOperationResult.Failure("INTERNAL", "插件宿主未返回结果");
        if (hostResult.Ok) return PluginOperationResult.Success(hostResult.Message);
        var code = (hostResult.Message ?? "").StartsWith("NOT_SUPPORTED", StringComparison.Ordinal) ? "NOT_SUPPORTED" : "";
        return PluginOperationResult.Failure(code, hostResult.Message ?? "操作失败");
    }
}

/// <summary>内建路由登记：owner 固定 host；处理器经 ReqCtx 适配器调用。</summary>
internal sealed class RouteTableRouteSink : IHostRouteSink
{
    private readonly RouteTable _routes;

    public RouteTableRouteSink(RouteTable routes)
    {
        _routes = routes ?? throw new ArgumentNullException(nameof(routes));
    }

    public void Map(string method, string path, Func<IHostRequest, Task> handler)
    {
        _routes.Route("host", method, path, ctx => handler(new SdkReqCtxAdapter(ctx)));
    }
}

/// <summary>SDK ReqCtx → App 侧 IHostRequest 的最小适配（响应方法一一转发）。</summary>
internal sealed class SdkReqCtxAdapter : IHostRequest
{
    private readonly ReqCtx _ctx;

    public SdkReqCtxAdapter(ReqCtx ctx)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
    }

    public string Method => _ctx.Method;
    public string Path => _ctx.Path;
    public string BodyText => _ctx.BodyText ?? "";
    public string BearerToken => _ctx.BearerToken ?? "";
    public string Language => _ctx.Language ?? "zh-CN";

    public Task WriteOkAsync(object data, int status = 200) => _ctx.WriteOkAsync(data, status);
    public Task WriteErrorAsync(string code, string message, int status) => _ctx.WriteErrorAsync(code, message, status);
    public Task WriteJsonAsync(object payload, int status = 200) => _ctx.WriteJsonAsync(payload, status);
    public Task WriteHtmlAsync(string html, int status = 200) => _ctx.WriteHtmlAsync(html, status);
}
