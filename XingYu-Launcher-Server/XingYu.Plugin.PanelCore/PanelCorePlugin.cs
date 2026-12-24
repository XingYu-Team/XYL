// PanelCorePlugin.cs —— panelcore 插件入口（T2）：三个基础页、导航渲染与 /panel/nav、/panel/asset/{owner}/{file} 静态资产派发。
// 依赖 platform（tier=2）；只引用 XingYu.SDK；不直接提供业务服务。
using XingYu.Sdk;

namespace XingYu.Plugins.PanelCore;

/// <summary>面板核心：/auth/login、/admin、/user 三基础页 + 导航 + 模板/静态资产。</summary>
public sealed class PanelCorePlugin : IWebPlugin
{
    public string Id => "panelcore";

    public string Title => "面板核心";

    public int Version => 2;

    public int Tier => 2;

    public IReadOnlyList<string> Depends => new[] { "platform" };

    public void Register(IPluginContext ctx)
    {
        var assets = new AssetCatalog(ctx);
        var pages = new PanelPages(ctx, assets.PagesDir, assets.PartialDir);

        // 三个基础页（HTML；ALI 由 Web 层对 HTML 自动注入，不逐页手写）。
        ctx.Route("GET", "/auth/login", req => pages.LoginAsync(req));
        ctx.Route("GET", "/admin", req => pages.AdminAsync(req));
        ctx.Route("GET", "/user", req => pages.UserAsync(req));

        // 功能页客户端导航数据：{ok:true,data:{items:[{group,href,label,owner}],fixed:[{href,label}]}}，免鉴权。
        ctx.Route("GET", "/panel/nav", req => HandleNavAsync(ctx, req));

        // /panel/asset/{owner}/{file}：只服务已登记资产（wwwroot + 各插件包 pages/、lib/ 下的静态文件）。
        // 路由表为精确匹配（无通配），故按枚举结果逐条注册；未登记/路径穿越不会命中 → 宿主 404。
        var count = 0;
        foreach (var asset in assets.Discover())
        {
            var a = asset;
            ctx.Route("GET", a.UrlPath, req => ServeAssetAsync(req, a));
            count++;
        }

        ctx.Log?.Info("PanelCore 已注册 3 个基础页、/panel/nav 与 " + count + " 个静态资产");
    }

    private static async Task HandleNavAsync(IPluginContext pctx, ReqCtx req)
    {
        var items = NavRenderer.GetItems(pctx);
        var payload = new
        {
            items = items.Select(i => new
            {
                group = i.Group ?? "",
                href = i.Href ?? "",
                label = i.Label ?? "",
                owner = i.Owner ?? "",
            }).ToArray(),
            @fixed = NavRenderer.Fixed.Select(f => new { href = f.Href, label = f.Label }).ToArray(),
        };
        await req.WriteOkAsync(payload);
    }

    private static async Task ServeAssetAsync(ReqCtx req, PanelAsset asset)
    {
        // 精确路由已保证 Path == asset.UrlPath；再校验一次，避免未来路由实现变更带来穿越面。
        if (!string.Equals(req.Path, asset.UrlPath, StringComparison.Ordinal))
        {
            await req.WriteTextAsync("未找到", 404);
            return;
        }
        try
        {
            if (!File.Exists(asset.FullPath))
            {
                await req.WriteTextAsync("未找到", 404);
                return;
            }
            var bytes = await File.ReadAllBytesAsync(asset.FullPath);
            req.SetHeader("Cache-Control", "no-cache");
            await req.WriteBytesAsync(bytes, asset.ContentType, 200);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            await req.WriteTextAsync("未找到", 404);
        }
    }
}
