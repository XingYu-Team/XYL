// DataPlugin.cs —— feat.data 插件入口：注册数据与备份 6 个功能（backup/backupdiff/trash/export/doctor/storage）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

/// <summary>数据与备份（feat.data）：备份、恢复差异、删号快照、数据导出、数据体检、存储余量。</summary>
public sealed class DataPlugin : IWebPlugin
{
    public string Id => "feat.data";

    public string Title => "数据与备份";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        var svc = new DataServices
        {
            Ctx = ctx,
            Admin = TryResolve<IAdminAuth>(ctx, "IAdminAuth"),
            Accounts = TryResolve<IAccountStore>(ctx, "IAccountStore"),
            Skins = TryResolve<ISkinStore>(ctx, "ISkinStore"),
            Bans = TryResolve<IBanStore>(ctx, "IBanStore"),
        };

        // 每个功能自己注册路由/页面/导航；任一功能失败只记日志，不影响其余功能（旧版"单功能失败不拖垮全局"语义）。
        RegisterOne(ctx, "backup", () => new BackupFeature(svc).Register(ctx));
        RegisterOne(ctx, "backupdiff", () => new BackupDiffFeature(svc).Register(ctx));
        RegisterOne(ctx, "trash", () => new TrashFeature(svc).Register(ctx));
        RegisterOne(ctx, "export", () => new ExportFeature(svc).Register(ctx));
        RegisterOne(ctx, "doctor", () => new DoctorFeature(svc).Register(ctx));
        RegisterOne(ctx, "storage", () => new StorageFeature(svc).Register(ctx));
    }

    private static T TryResolve<T>(IPluginContext ctx, string name) where T : class
    {
        try
        {
            return ctx.Resolve<T>();
        }
        catch (Exception ex)
        {
            ctx.Log?.Warn($"feat.data 未能解析服务 {name}：{ex.Message}");
            return null;
        }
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
