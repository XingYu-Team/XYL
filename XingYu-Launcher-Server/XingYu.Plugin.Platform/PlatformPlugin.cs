// PlatformPlugin.cs —— 运行时插件 platform（T1）入口：装配 accounts / yggdrasil / meta / skins
// 提供 IAccountStore / IAdminAuth / ISkinStore 三个 SDK 服务供其它插件 Resolve；注册 A 级与 B 级路由。
// 路径参数端点（/profile/{uuid}、/api/v1/meta/version/{id}、/skins/{uuid}.png）由 Pre 钩子接管：
// 宿主 RouteTable 是精确匹配（01 §3），无通配路由。
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

public sealed class PlatformPlugin : IWebPlugin
{
    public string Id => "platform";
    public string Title => "平台核心";
    public int Version => 2;
    public int Tier => 1;
    public IReadOnlyList<string> Depends => Array.Empty<string>();

    public void Register(IPluginContext ctx)
    {
        var cfg = ctx.Config;
        var log = ctx.Log;

        // N1：宿主 ILocalizer（App 注册的 Core.SDK Localizer）。未注册时（旧宿主/单测）回退 PlatformText 内置中文表。
        ILocalizer localizer = null;
        try { localizer = ctx.Resolve<ILocalizer>(); }
        catch (Exception ex) { log?.Warn("ILocalizer 未注册，platform 错误文案回退内置中文: " + ex.Message); }

        var accounts = new AccountsService(ctx.Store, log);
        var admin = new AdminAuthService(cfg, log);
        var skins = new SkinStoreService(ctx.Store, log, cfg.Origin);
        var meta = new MetaService(ctx.Store, log, () => ctx.Resolve<IMetaDownloader>());

        // 跨插件服务（SDK 契约；随插件注销摘除）
        ctx.Provide<IAccountStore>(accounts);
        ctx.Provide<IAdminAuth>(admin);
        ctx.Provide<ISkinStore>(skins);

        // 精确路由
        new AccountRoutes(accounts, admin, meta, cfg, localizer).Register(ctx);
        var ygg = new YggdrasilRoutes(accounts.Core, skins.Core, cfg);
        ygg.Register(ctx);
        var metaRoutes = new MetaRoutes(meta, cfg);
        metaRoutes.Register(ctx);
        var skinRoutes = new SkinRoutes(skins.Core, localizer);

        // 路径参数端点 + Yggdrasil 错误方法 405（Pre 早于路由表）
        ctx.Pre(async req =>
        {
            try
            {
                if (await ygg.TryHandlePreAsync(req)) return true;
                if (await metaRoutes.TryHandleVersionPreAsync(req)) return true;
                if (await skinRoutes.TryHandlePngPreAsync(req)) return true;
                return false;
            }
            catch (Exception ex)
            {
                log?.Error($"platform Pre 处理异常: {ex}");
                if (!req.ResponseStarted)
                    await req.WriteErrorAsync(ErrorCodes.Internal,
                        PlatformText.T(localizer, req, LocKeys.Internal), 500);
                return true;
            }
        });

        log?.Info($"platform 插件已注册：accounts(yggdrasil 共享令牌) / meta / skins；origin={cfg.Origin}");
    }
}
