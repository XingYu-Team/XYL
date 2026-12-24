// HostPorts.cs —— 主进程与外部系统（Web 层 / 插件宿主 / 管理员鉴权）之间的最小接线口。
// 内建路由只面向这些 Port 编程；HostWiring.cs 把 Plugin.System 的真实类型适配进来。
namespace XingYu.Server.App;

/// <summary>宿主视角的一次 HTTP 请求/响应（与 SDK ReqCtx 的响应方法一一对应，便于直接适配）。</summary>
internal interface IHostRequest
{
    string Method { get; }
    string Path { get; }
    string BodyText { get; }
    string BearerToken { get; }
    /// <summary>N1：请求协商语言（zh-CN / en）。内建路由的文案用 ILocalizer.T(Language, …) 本地化。</summary>
    string Language { get; }

    Task WriteOkAsync(object data, int status = 200);
    Task WriteErrorAsync(string code, string message, int status);
    Task WriteJsonAsync(object payload, int status = 200);
    Task WriteHtmlAsync(string html, int status = 200);
}

/// <summary>宿主内建路由的登记口（由 Web 层路由表以 owner="host" 登记；精确匹配、大小写敏感）。</summary>
internal interface IHostRouteSink
{
    void Map(string method, string path, Func<IHostRequest, Task> handler);
}

/// <summary>管理员令牌校验口。由 platform·accounts 的管理员令牌表提供；管理台未启用时 Enabled=false。</summary>
internal interface IAdminGuard
{
    bool Enabled { get; }
    bool Validate(string token);
}

/// <summary>插件清单摘要（/api/v1/admin/plugins 用）。</summary>
internal sealed class PluginSummary
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public int Tier { get; init; }
    public bool Enabled { get; init; }
    public string Status { get; init; } = "";
    public IReadOnlyList<string> Depends { get; init; } = Array.Empty<string>();
    public string RootDirectory { get; init; } = "";
    public string EntryType { get; init; } = "";
    public string PackageName { get; init; } = "";
    public string PackageKind { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string LoadedAt { get; init; } = "";
    public string LastError { get; init; } = "";
    public bool CanToggle { get; init; }
    public int RouteCount { get; init; }
    public int PageCount { get; init; }
    public IReadOnlyList<string> RecentLogs { get; init; } = Array.Empty<string>();
}

/// <summary>已装配功能目录项（/api/v1/admin/features 用；由各插件经 ctx.Feature 登记）。</summary>
internal sealed class PluginFeature
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Href { get; init; } = "";
    public int Tier { get; init; }
    public IReadOnlyList<string> Depends { get; init; } = Array.Empty<string>();
    public string Version { get; init; } = "";
}

/// <summary>停用前置检查（持有 A 级端点时必须二次确认）。</summary>
internal sealed class PluginPrecheck
{
    public string PluginId { get; init; } = "";
    public bool RequiresConfirmation { get; init; }
    public IReadOnlyList<string> ALevelEndpoints { get; init; } = Array.Empty<string>();
    public string Message { get; init; } = "";
}

/// <summary>一次插件操作结果（App 侧形态）。</summary>
internal sealed class PluginOperationResult
{
    public bool Ok { get; init; }
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";

    public static PluginOperationResult Success(string message = "") => new() { Ok = true, Message = message ?? "" };
    public static PluginOperationResult Failure(string code, string message) =>
        new() { Ok = false, Code = code ?? "INTERNAL", Message = message ?? "" };
}

/// <summary>插件宿主操作口（清单/功能目录/停用检查/重载/启用/停用）。由 XingYu.Plugin.System 适配。</summary>
internal interface IPluginGateway
{
    IReadOnlyList<PluginSummary> List();
    IReadOnlyList<PluginFeature> Features();
    PluginPrecheck PrecheckDisable(string pluginId);

    Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<PluginOperationResult> EnableAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<PluginOperationResult> DisableAsync(string pluginId, bool confirmed, CancellationToken cancellationToken = default);
}
