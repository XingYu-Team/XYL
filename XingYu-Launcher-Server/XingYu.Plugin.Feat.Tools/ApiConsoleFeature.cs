// ApiConsoleFeature.cs —— 功能 apiconsole：API 调试台（GET /admin/apiconsole + GET /api/v1/admin/apiconsole/info）。
// 浏览器同源 fetch 直调，服务端零转发（防 SSRF）；本模块只有静态页 + 只读 info 接口。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

internal sealed class ApiConsoleFeature
{
    private const string PagePath = "/admin/apiconsole";
    private const string InfoPath = "/api/v1/admin/apiconsole/info";

    private static readonly (string Label, string Method, string Path)[] Shortcuts =
    {
        ("健康检查", "GET", "/api/v1/health"),
        ("管理统计", "GET", "/api/v1/admin/stats"),
        ("功能清单", "GET", "/api/v1/admin/features"),
        ("用户列表", "GET", "/api/v1/admin/users/list?size=10"),
        ("在线会话", "GET", "/api/v1/admin/sessions"),
        ("审计日志", "GET", "/api/v1/admin/audit?limit=20"),
        ("版本缓存", "GET", "/api/v1/admin/cache"),
        ("安全配置", "GET", "/api/v1/admin/security"),
        ("公开状态", "GET", "/api/v1/status"),
        ("Yggdrasil 元数据", "GET", "/api/yggdrasil/"),
        ("版本清单", "GET", "/api/v1/meta/versions"),
    };

    private readonly IPluginContext _ctx;

    internal ApiConsoleFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Feature("apiconsole", "API 调试台", PagePath);
        _ctx.Nav("工具", PagePath, "API 调试台");
        // 页面为完整 HTML（pages/apiconsole.html），宿主只做模板变量替换后写出
        _ctx.Page(PagePath, "apiconsole");
        _ctx.Route("GET", InfoPath, InfoAsync);
    }

    /// <summary>
    /// GET /api/v1/admin/apiconsole/info —— 只输出页面本来就公开可见的内容：
    /// 同源相对基准、是否启用 HTTPS、固定常用端点清单、已装配功能 id/title。
    /// 不含绑定地址、端口、密码、令牌、文件路径。
    /// </summary>
    private async Task InfoAsync(ReqCtx req)
    {
        if (!await ToolsCommon.RequireAdminAsync(req, _ctx)) return;

        var features = await ToolsCommon.GetFeatureItemsAsync(req, _ctx).ConfigureAwait(false);
        await req.WriteOkAsync(new
        {
            origin = "/",
            httpsEnabled = _ctx.Config.HttpsEnabled,
            shortcuts = Shortcuts.Select(s => new { label = s.Label, method = s.Method, path = s.Path }).ToArray(),
            features = features.Select(f => new { id = f.Id, title = f.Title }).ToArray(),
        });
    }
}
