// AdminPlugin.cs —— feat.admin 插件入口：账号与访问（users/sessions/pwcheck/registration/bans/bansx/messages/userskin）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

public sealed class AdminPlugin : IWebPlugin
{
    public string Id => "feat.admin";

    public string Title => "账号与访问";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        // 本插件自持的存储（bans/messages/access/skinupload）与对外服务（IBanStore 供 bansx/doctor 只读）
        var bans = new BanStore(ctx.Store, ctx.Log);
        try { ctx.Provide<IBanStore>(bans); }
        catch (Exception ex) { ctx.Log?.Error("注册 IBanStore 服务失败: " + ex.Message); }

        var access = new AccessStore(ctx.Store, ctx.Log);
        var messages = new MessagesStore(ctx.Store, ctx.Log);
        var skins = new SkinUploadStore(ctx.Store, ctx.Log);

        RegisterOne(ctx, "users", "用户管理", "/admin/users", () => new UsersFeature(ctx).Register());
        RegisterOne(ctx, "sessions", "会话管理", "/admin/sessions", () => new SessionsFeature(ctx).Register());
        RegisterOne(ctx, "pwcheck", "弱口令体检", "/admin/pwcheck", () => new PwCheckFeature(ctx).Register());
        // Pre 钩子顺序对齐旧实现：封禁先于访问控制（bans 的 Pre 先登记）
        RegisterOne(ctx, "bans", "封禁管理", "/admin/bans", () => new BansFeature(ctx, bans).Register());
        RegisterOne(ctx, "bansx", "封禁检索", "/admin/bansx", () => new BansxFeature(ctx, bans).Register());
        RegisterOne(ctx, "registration", "访问控制", "/admin/access", () => new RegistrationFeature(ctx, access).Register());
        RegisterOne(ctx, "messages", "站内信", "/admin/messages", () => new MessagesFeature(ctx, messages).Register());
        RegisterOne(ctx, "userskin", "皮肤自助上传", "/user/skin", () => new UserSkinFeature(ctx, skins).Register());
    }

    private void RegisterOne(IPluginContext ctx, string id, string title, string href, Action run)
    {
        try
        {
            ctx.Feature(id, title, href);
            run();
        }
        catch (Exception ex)
        {
            ctx.Log?.Error("功能 " + id + " 注册失败: " + ex.Message);
        }
    }
}