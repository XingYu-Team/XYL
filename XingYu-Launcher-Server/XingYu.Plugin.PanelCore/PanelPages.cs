// PanelPages.cs —— PanelCore 三个基础页（/auth/login、/admin、/user）的模板加载与渲染。
// 模板在插件包 pages/*.html；共享 partial 与样式/脚本在 wwwroot；导航由 NavRenderer 服务端注入 {{raw:nav}}。
using XingYu.Sdk;

namespace XingYu.Plugins.PanelCore;

/// <summary>基础页渲染器（登录=玩家登录；管理台登录卡片内联在 /admin；/user=玩家自助）。</summary>
internal sealed class PanelPages
{
    private readonly IPluginContext _ctx;
    private readonly TemplateEngine _engine;
    private readonly string _pagesDir;

    public PanelPages(IPluginContext ctx, string pagesDir, string partialDir)
    {
        _ctx = ctx;
        _pagesDir = pagesDir;
        _engine = new TemplateEngine(name => LoadPartial(partialDir, name));
    }

    private static string? LoadPartial(string partialDir, string name)
    {
        try
        {
            var path = Path.Combine(partialDir, name + ".html");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string? LoadPage(string file)
    {
        try
        {
            var path = Path.Combine(_pagesDir, file);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Render(string file, string title, string brand, string nav)
    {
        var template = LoadPage(file);
        if (template == null)
        {
            _ctx.Log?.Warn("页面模板缺失: " + Path.Combine(_pagesDir, file));
            return MissingTemplatePage(title);
        }
        var model = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title"] = title,
            ["brand"] = brand,
            ["nav"] = nav,
        };
        return _engine.Render(template, model);
    }

    private static string MissingTemplatePage(string title)
    {
        var t = TemplateEngine.Escape(title);
        return "<!doctype html>\n<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
             + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
             + "<title>" + t + "</title>"
             + "<link rel=\"stylesheet\" href=\"/panel/asset/wwwroot/panel.css\"></head>"
             + "<body><header><span class=\"brand\">XYL</span></header>"
             + "<main><div class=\"card\"><h1>" + t + "</h1>"
             + "<p>页面模板缺失（pages/ 未随插件包发布）。</p></div></main></body></html>";
    }

    /// <summary>/auth/login —— 玩家登录（保持旧语义；管理员登录在 /admin 卡片）。</summary>
    public string RenderLogin() => Render("login.html", "XYL 登录", "XYL", NavRenderer.LoginNav());

    /// <summary>/admin —— 管理台总览（登录卡片内联；v1 始终注册，不再 404）。</summary>
    public string RenderAdmin() => Render("admin.html", "XYL 管理台", "XYL 管理台", NavRenderer.AdminNav(_ctx, "/admin"));

    /// <summary>/user —— 玩家自助页。</summary>
    public string RenderUser() => Render("user.html", "XYL 我的账号", "XYL", NavRenderer.UserNav("/user"));

    public Task LoginAsync(ReqCtx req) => req.WriteHtmlAsync(RenderLogin());

    public Task AdminAsync(ReqCtx req) => req.WriteHtmlAsync(RenderAdmin());

    public Task UserAsync(ReqCtx req) => req.WriteHtmlAsync(RenderUser());
}
