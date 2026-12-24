// OpsPlugin.cs —— feat.ops 插件入口：注册运维 7 个功能（maintenance/tasks/schedule/cache/certlife/configview/deploy）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

/// <summary>运维（feat.ops）：维护模式、定时任务、维护计划、版本缓存、证书、生效配置、部署助手。</summary>
public sealed class OpsPlugin : IWebPlugin
{
    public string Id => "feat.ops";

    public string Title => "运维";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        // 功能目录（/api/v1/admin/features 的 37 条来源之一）：每个功能 id 登记一次。
        Feature(ctx, "maintenance", "维护模式", "/admin/maintenance");
        Feature(ctx, "tasks", "定时任务", "/admin/tasks");
        Feature(ctx, "schedule", "维护计划", "/admin/schedule");
        Feature(ctx, "cache", "版本缓存", "/admin/cache");
        Feature(ctx, "certlife", "证书", "/admin/cert");
        Feature(ctx, "configview", "生效配置", "/admin/config");
        Feature(ctx, "deploy", "部署助手", "/admin/deploy");

        // 每个功能自己注册路由/页面/导航；任一功能失败只记日志，不影响其余功能。
        RegisterOne(ctx, "maintenance", () => new MaintenanceFeature(ctx).Register());
        RegisterOne(ctx, "tasks", () => new TasksFeature(ctx).Register());
        RegisterOne(ctx, "schedule", () => new ScheduleFeature(ctx).Register());
        RegisterOne(ctx, "cache", () => new CacheFeature(ctx).Register());
        RegisterOne(ctx, "certlife", () => new CertLifeFeature(ctx).Register());
        RegisterOne(ctx, "configview", () => new ConfigViewFeature(ctx).Register());
        RegisterOne(ctx, "deploy", () => new DeployFeature(ctx).Register());
    }

    private static void Feature(IPluginContext ctx, string id, string title, string href)
    {
        try { ctx.Feature(id, title, href); }
        catch (Exception ex) { ctx.Log?.Error("功能目录登记失败 " + id + ": " + ex.Message); }
    }

    private static void RegisterOne(IPluginContext ctx, string id, Action run)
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
