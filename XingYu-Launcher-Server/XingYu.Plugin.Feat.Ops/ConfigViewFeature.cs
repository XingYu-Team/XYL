// ConfigViewFeature.cs —— 生效配置只读视图：脱敏展示当前进程真正生效的配置；绝不输出口令/令牌/证书口令。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class ConfigViewFeature
{
    private const string PagePath = "/admin/config";
    private const string ApiPath = "/api/v1/admin/config";

    private static readonly string[] RestartRequired =
    {
        "bind", "port", "https.*", "adminPassword", "adminTokenMinutes", "trustedProxies", "securityHeaders",
    };

    private readonly IPluginContext _ctx;

    internal ConfigViewFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("运维", PagePath, "生效配置");
        _ctx.Route("GET", ApiPath, ApiConfig);
        _ctx.Page(PagePath, "configview.html");
    }

    private async Task ApiConfig(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        await req.WriteOkAsync(Snapshot());
    }

    private object Snapshot()
    {
        var cfg = _ctx.Config;
        var now = OpsCommon.Now();

        var usersExists = OpsCommon.StoreExists(_ctx, "users.json");
        var usersBytes = OpsCommon.FileLength("users.json");

        var cacheFiles = OpsCommon.StoreList(_ctx, "cache", "version_*.json");
        long cacheBytes = 0;
        foreach (var f in cacheFiles) cacheBytes += OpsCommon.FileLength(f);

        var certPath = cfg.CertPath ?? "";
        var certFile = SafeFileName(certPath);
        var certExists = !string.IsNullOrWhiteSpace(certPath) && File.Exists(certPath);

        int skins = 0;
        try { skins = _ctx.Resolve<ISkinStore>()?.List()?.Count ?? 0; } catch { }

        var backups = OpsCommon.StoreList(_ctx, "backups", "*.json").Count;

        var adminPassword = cfg.AdminPassword ?? "";
        var source = cfg.AdminPasswordSource ?? "";
        if (source.Length == 0)
        {
            if (adminPassword.Length == 0 && string.IsNullOrEmpty(cfg.AdminPasswordFile)) source = "none";
            else if (!string.IsNullOrEmpty(cfg.AdminPasswordFile) && adminPassword.Length == 0) source = "file";
            else if (adminPassword.StartsWith("pbkdf2", StringComparison.OrdinalIgnoreCase)) source = "hash";
            else source = "plain";
        }
        var isHashed = adminPassword.StartsWith("pbkdf2", StringComparison.OrdinalIgnoreCase);
        var startedAt = cfg.StartedAt == default ? now : cfg.StartedAt.ToUnixTimeSeconds();
        var uptime = now - startedAt;
        if (uptime < 0) uptime = 0;

        return new
        {
            network = new
            {
                bind = cfg.Bind,
                port = cfg.Port,
                httpsEnabled = cfg.HttpsEnabled,
                httpsPort = cfg.HttpsPort,
                allowLegacyTls = cfg.AllowLegacyTls,
            },
            security = new
            {
                adminEnabled = cfg.AdminEnabled,
                adminPasswordSource = source,
                adminPasswordIsHashed = isHashed,
                adminTokenMinutes = cfg.AdminTokenMinutes,
                adminActiveTokens = OpsCommon.AdminTokenCount(_ctx),
                trustedProxies = cfg.TrustedProxies?.ToArray() ?? Array.Empty<string>(),
                securityHeaders = cfg.SecurityHeaders,
                certFile,
                certExists,
            },
            storage = new
            {
                baseDir = AppContext.BaseDirectory,
                usersFileExists = usersExists,
                usersBytes,
                skins,
                cacheBytes,
                cacheFiles = cacheFiles.Count,
                backups,
            },
            runtime = new
            {
                startedAt,
                uptimeSec = uptime,
                origin = cfg.Origin,
                rewriteHost = OpsCommon.ConfigString(_ctx, "RewriteHost"),
            },
            restartRequired = RestartRequired,
        };
    }

    private static string SafeFileName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFileName(path) ?? ""; } catch { return ""; }
    }
}
