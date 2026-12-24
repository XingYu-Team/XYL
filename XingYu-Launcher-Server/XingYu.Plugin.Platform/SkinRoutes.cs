// SkinRoutes.cs —— GET /skins/{uuid}.png（platform·skins，A 级）
// 200 image/png + Cache-Control: public, max-age=60；无此皮肤 404（v1 信封 JSON）。
// 路径参数端点由 Pre 钩子处理（路由表精确匹配，无通配）。
using System;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal sealed class SkinRoutes
{
    private const string Prefix = "/skins/";
    private readonly SkinStoreCore _skins;
    private readonly ILocalizer _loc;

    public SkinRoutes(SkinStoreCore skins, ILocalizer localizer)
    {
        _skins = skins;
        _loc = localizer;
    }

    public async Task<bool> TryHandlePngPreAsync(ReqCtx req)
    {
        var path = req.Path ?? "";
        if (!path.StartsWith(Prefix, StringComparison.Ordinal) ||
            !path.EndsWith(".png", StringComparison.Ordinal)) return false;
        // 旧版只有 GET 命中此分支；其它方法落到 404
        if (req.Method != "GET") return false;

        var uuid = path[Prefix.Length..^".png".Length];
        if (uuid.Length == 0 || uuid.IndexOf('/') >= 0)
        {
            await HttpJson.NotFoundAsync(req, PlatformText.T(_loc, req, LocKeys.NotFoundPath, req.Method, req.Path));
            return true;
        }
        var png = _skins.ReadBytesByUuid(uuid);
        if (png is null)
        {
            await HttpJson.NotFoundAsync(req, PlatformText.T(_loc, req, LocKeys.NotFoundPath, req.Method, req.Path));
            return true;
        }
        req.SetHeader("Cache-Control", "public, max-age=60");
        await req.WriteBytesAsync(png, "image/png", 200);
        return true;
    }
}
