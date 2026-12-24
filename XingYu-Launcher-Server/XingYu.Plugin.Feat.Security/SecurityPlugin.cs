// SecurityPlugin.cs —— feat.security 插件入口：安全加固（security）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Security;

public sealed class SecurityPlugin : IWebPlugin
{
    public string Id => "feat.security";

    public string Title => "安全";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        try
        {
            ctx.Feature("security", "安全加固", "/admin/security");
            new SecurityFeature(ctx).Register();
        }
        catch (Exception ex)
        {
            ctx.Log?.Error("功能 security 注册失败: " + ex.Message);
        }
    }
}
