// ToolsPlugin.cs —— feat.tools 插件入口：注册工具 5 个功能（apiconsole/probe/ygtest/about/status）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Tools;

/// <summary>工具（feat.tools）：API 调试台、请求调试台、Yggdrasil 自检、关于、公开状态页。</summary>
public sealed class ToolsPlugin : IWebPlugin
{
    public string Id => "feat.tools";

    public string Title => "工具";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        // 每个功能独立注册；单个功能失败只记日志，不影响其余功能。
        RegisterOne(ctx, "apiconsole", "API 调试台", () => new ApiConsoleFeature(ctx).Register());
        RegisterOne(ctx, "probe", "请求调试台", () => new ProbeFeature(ctx).Register());
        RegisterOne(ctx, "ygtest", "Yggdrasil 自检", () => new YgTestFeature(ctx).Register());
        RegisterOne(ctx, "about", "关于", () => new AboutFeature(ctx).Register());
        RegisterOne(ctx, "status", "公开状态页", () => new StatusFeature(ctx).Register());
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
