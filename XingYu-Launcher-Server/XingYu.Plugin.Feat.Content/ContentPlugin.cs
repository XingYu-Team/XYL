// ContentPlugin.cs —— feat.content 插件入口：注册内容与皮肤 3 个功能（notices/skins/skinpool）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Content;

/// <summary>内容与皮肤（feat.content）：公告栏、皮肤管理、皮肤批处理与默认皮肤池。</summary>
public sealed class ContentPlugin : IWebPlugin
{
    public string Id => "feat.content";

    public string Title => "内容与皮肤";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        // 每个功能自己注册路由/页面/导航；任一功能失败只记日志，不影响其余功能（旧版"单功能失败不拖垮全局"语义）。
        RegisterOne(ctx, "notices", "公告栏", () => new NoticesFeature(ctx).Register());
        RegisterOne(ctx, "skins", "皮肤管理", () => new SkinsFeature(ctx).Register());
        RegisterOne(ctx, "skinpool", "皮肤批处理", () => new SkinPoolFeature(ctx).Register());
    }

    private void RegisterOne(IPluginContext ctx, string id, string title, Action run)
    {
        try
        {
            run();
        }
        catch (Exception ex)
        {
            ctx.Log?.Error("功能 " + id + " 注册失败: " + ex.Message);
        }
    }
}
