// StatusFeature.cs —— 功能 status：公开状态页（GET /status + GET /api/v1/status，A 级、免鉴权）。
// 只输出聚合数字、固定端点与占位提示，绝不输出绑定地址/端口、内网 IP、管理员开关、密码/令牌、文件路径、日志。
// 管理页（/admin/status 之类）按设计文档不注册：公开页与公开 API 分离。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

internal sealed class StatusFeature
{
    private const string ServiceName = "XYL";
    private const string ImplementationName = "xyl-server";
    private const string EpMetadata = "/api/yggdrasil/";
    private const string EpAuthenticate = "/api/yggdrasil/authserver/authenticate";
    private const string EpSessions = "/api/yggdrasil/sessionserver/session/minecraft/";
    private const string EpProfiles = "/api/yggdrasil/api/profiles/minecraft";
    private const string EpHealth = "/api/v1/health";
    private const string InjectorHint = "-javaagent:authlib-injector.jar=<本服务地址>";

    private readonly IPluginContext _ctx;

    internal StatusFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Feature("status", "公开状态页", "/status");
        _ctx.Nav("工具", "/status", "公开状态页");
        var model = new PageData();
        model.Vars["version"] = _ctx.Config.Version;
        _ctx.Page("/status", "status", model);
        _ctx.Route("GET", "/api/v1/status", StatusApiAsync);
    }

    /// <summary>GET /api/v1/status —— 公开只读快照；字段名与旧版/客户端约定一致。</summary>
    private async Task StatusApiAsync(ReqCtx req)
    {
        var now = ToolsCommon.Now();
        var cfg = _ctx.Config;
        var accounts = ToolsCommon.ResolveSafe<IAccountStore>(_ctx);
        var users = 0;
        var online = 0;
        try
        {
            if (accounts != null)
            {
                users = accounts.UserCount;
                var list = accounts.ListUsers();
                if (list != null) online = list.Count(u => u.Online);
            }
        }
        catch
        {
            // 账号服务不可用时按 0 报，绝不让公开状态接口 500
        }

        await req.WriteOkAsync(new
        {
            name = ServiceName,
            version = cfg.Version,
            implementation = ImplementationName,
            uptimeSec = ToolsCommon.Uptime(cfg.StartedAt, now),
            startedAt = cfg.StartedAt.ToUnixTimeSeconds(),
            now,
            users,
            online,
            // 旧版来自 Metrics 快照与 Meta 缓存统计；SDK 未提供宿主计数/缓存查询接口，先输出 0（见 gaps/T16.md）
            versionsCached = 0,
            requests60 = 0,
            requestsTotal = 0,
            ali = EpMetadata,
            endpoints = new
            {
                metadata = EpMetadata,
                authenticate = EpAuthenticate,
                sessions = EpSessions,
                profiles = EpProfiles,
                health = EpHealth,
            },
            injectorHint = InjectorHint,
        });
    }
}
