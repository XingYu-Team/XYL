// BuiltInRoutes.cs —— 宿主内建路由：/、/api/v1/health、/api/v1/admin/features、
// /admin/plugins 与 /api/v1/admin/plugins（清单 + 重载/启用/停用）。
// 形状依据：03 §1.3 / §4.1、01 §6、06 §5b、02 §2；不承载任何业务逻辑，业务全部在插件。
using System.Text.Json;
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.Server.App;

internal sealed class BuiltInRoutes
{
    private readonly IAdminGuard _admin;
    private readonly IPluginGateway _plugins;
    private readonly long _startedAtUnix;
    private readonly ILocalizer _loc;

    public BuiltInRoutes(IAdminGuard admin, IPluginGateway plugins, long startedAtUnix, ILocalizer localizer)
    {
        _admin = admin ?? throw new ArgumentNullException(nameof(admin));
        _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
        _startedAtUnix = startedAtUnix;
        _loc = localizer ?? new Localizer();
    }

    /// <summary>把全部宿主内建路由登记到 Web 层路由表（owner = "host"）。</summary>
    public void Map(IHostRouteSink sink)
    {
        sink.Map("GET", "/", RootAsync);
        sink.Map("GET", "/api/v1/health", HealthAsync);
        sink.Map("GET", "/api/v1/admin/features", FeaturesAsync);
        sink.Map("GET", "/admin/plugins", PluginsPageAsync);
        sink.Map("GET", "/api/v1/admin/plugins", PluginsListAsync);
        sink.Map("POST", "/api/v1/admin/plugins/reload", req => PluginActionAsync(req, "reload"));
        sink.Map("POST", "/api/v1/admin/plugins/enable", req => PluginActionAsync(req, "enable"));
        sink.Map("POST", "/api/v1/admin/plugins/disable", req => PluginActionAsync(req, "disable"));
    }

    // ------------------------------ 页面 ------------------------------

    private Task RootAsync(IHostRequest req) =>
        req.WriteHtmlAsync(BuiltInPages.RootPage(_admin.Enabled), 200);

    private Task PluginsPageAsync(IHostRequest req) =>
        req.WriteHtmlAsync(BuiltInPages.PluginsPage, 200);

    // ------------------------------ /api/v1 公开/内建 ------------------------------

    private Task HealthAsync(IHostRequest req)
    {
        var uptime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _startedAtUnix;
        // 形状冻结：{"server":"xyl","version":"…","uptimeSec":n}（信封由 WriteOkAsync 包）
        return req.WriteOkAsync(new { server = BuildInfo.ServerName, version = BuildInfo.Version, uptimeSec = uptime });
    }

    private async Task FeaturesAsync(IHostRequest req)
    {
        if (!await RequireAdminAsync(req)) return;

        // 已装配功能清单来自插件宿主的功能登记（插件 ctx.Feature）；新增只读字段 tier/depends/version。
        var features = new List<object>();
        foreach (var f in _plugins.Features())
        {
            features.Add(new
            {
                id = f.Id,
                title = f.Title,
                tier = f.Tier,
                depends = f.Depends,
                version = f.Version,
            });
        }

        await req.WriteOkAsync(new { count = features.Count, features });
    }

    // ------------------------------ /api/v1/admin/plugins ------------------------------

    private async Task PluginsListAsync(IHostRequest req)
    {
        if (!await RequireAdminAsync(req)) return;

        var items = new List<object>();
        foreach (var p in _plugins.List())
        {
            items.Add(new
            {
                id = p.Id,
                name = p.Name,
                version = p.Version,
                tier = p.Tier,
                enabled = p.Enabled,
                status = p.Status,
                depends = p.Depends,
                rootDirectory = p.RootDirectory,
                entry = p.EntryType,
                packageName = p.PackageName,
                packageKind = p.PackageKind,
                sha256 = p.Sha256,
                loadedAt = p.LoadedAt,
                lastError = p.LastError,
                canToggle = p.CanToggle,
                routeCount = p.RouteCount,
                pageCount = p.PageCount,
                recentLogs = p.RecentLogs,
                lastLog = p.RecentLogs.Count > 0 ? p.RecentLogs[^1] : "",
            });
        }

        await req.WriteOkAsync(new { count = items.Count, plugins = items });
    }

    private async Task PluginActionAsync(IHostRequest req, string action)
    {
        if (!await RequireAdminAsync(req)) return;

        if (!TryReadActionBody(req.BodyText, out var id, out var confirm))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest,
                _loc.T(req.Language, LocKeys.HostPluginBadBody), 400);
            return;
        }

        PluginSummary target = null;
        foreach (var p in _plugins.List())
        {
            if (string.Equals(p.Id, id, StringComparison.Ordinal)) { target = p; break; }
        }
        if (target is null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound,
                _loc.T(req.Language, LocKeys.HostPluginNotFound, id), 404);
            return;
        }

        // 附录 A-7：v1 仅 T3 允许启用/停用/重载；T1/T2 是宿主固定组件
        if (target.Tier != 3)
        {
            await req.WriteErrorAsync(ErrorCodes.NotSupported,
                _loc.T(req.Language, LocKeys.HostPluginNotSupported, action, id, target.Tier), 400);
            return;
        }

        // 附录 A-6：停用持有 A 级端点的插件需二次确认，并列出受影响端点。
        // 影响分析以插件宿主的路由投影为唯一真源（不维护第二张路由表）。
        if (action == "disable" && !confirm)
        {
            var precheck = _plugins.PrecheckDisable(id);
            if (precheck.RequiresConfirmation)
            {
                var separator = IsEnglish(req.Language) ? ", " : "、";
                var list = precheck.ALevelEndpoints.Count > 0
                    ? string.Join(separator, precheck.ALevelEndpoints)
                    : _loc.T(req.Language, LocKeys.HostPluginPrecheckPlaceholder);
                await req.WriteErrorAsync(ErrorCodes.ConfirmationRequired,
                    _loc.T(req.Language, LocKeys.HostPluginConfirmationRequired, id, list), 409);
                return;
            }
        }

        PluginOperationResult result = action switch
        {
            "reload" => await _plugins.ReloadAsync(id),
            "enable" => await _plugins.EnableAsync(id),
            "disable" => await _plugins.DisableAsync(id, confirm),
            _ => PluginOperationResult.Failure(ErrorCodes.BadRequest,
                _loc.T(req.Language, LocKeys.HostPluginUnknownAction, action)),
        };

        if (!result.Ok)
        {
            var code = string.IsNullOrEmpty(result.Code) ? ErrorCodes.Internal : result.Code;
            var status = code == ErrorCodes.NotSupported ? 400 : code == ErrorCodes.NotFound ? 404 : 500;
            // 宿主插件系统的结果文案（result.Message）保持原样透传；为空时用本地化的兜底文案。
            var message = string.IsNullOrEmpty(result.Message)
                ? _loc.T(req.Language, LocKeys.HostPluginOperationFailed)
                : result.Message;
            await req.WriteErrorAsync(code, message, status);
            return;
        }

        await req.WriteOkAsync(new { id, action, message = result.Message });
    }

    // ------------------------------ 内部工具 ------------------------------

    private static bool IsEnglish(string language) =>
        !string.IsNullOrEmpty(language) && language.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> RequireAdminAsync(IHostRequest req)
    {
        if (!_admin.Enabled)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                _loc.T(req.Language, LocKeys.AdminDisabled), 401);
            return false;
        }
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !_admin.Validate(token))
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                _loc.T(req.Language, LocKeys.AdminTokenInvalid), 401);
            return false;
        }
        return true;
    }

    private static bool TryReadActionBody(string body, out string id, out bool confirm)
    {
        id = "";
        confirm = false;
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String) return false;
            id = (idEl.GetString() ?? "").Trim();
            if (id.Length == 0) return false;
            if (root.TryGetProperty("confirm", out var cEl) && cEl.ValueKind == JsonValueKind.True) confirm = true;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
