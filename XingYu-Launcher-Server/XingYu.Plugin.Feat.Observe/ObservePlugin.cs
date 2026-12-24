// ObservePlugin.cs —— feat.observe 插件入口：观测 7 个功能（dashboard/logs/audit/report/reqpulse/online/growth）。
// 共享存储实例（指标/日志环/审计/报表/画像/进服）在本插件内创建，随插件卸载一起释放；
// 跨插件取数只经 Resolve<IAdminAuth>/Resolve<IAccountStore>/Resolve<IPluginCatalog>（SDK 契约）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>观测（feat.observe）：仪表盘、实时日志、审计留痕、访问报表、请求画像、最近进服、用户增长。</summary>
public sealed class ObservePlugin : IWebPlugin
{
    public string Id => "feat.observe";

    public string Title => "观测";

    public int Version => 2;

    public int Tier => 3;

    public IReadOnlyList<string> Depends => new[] { "platform", "panelcore" };

    public void Register(IPluginContext ctx)
    {
        // ---- 共享存储 ----
        var metrics = new MetricsStore();
        var logs = new LogRing();
        var reqPulse = new ReqPulseStore();
        var online = new OnlineStore();

        // 审计：经 IStore 读写 audit.jsonl（启动恢复链尾；落盘由每秒计划任务 Flush）
        var auditFile = new AuditFile
        {
            ReadAll = () => ObserveCommon.StoreReadText(ctx, "audit.jsonl"),
            WriteCurrent = text => ObserveCommon.StoreWriteText(ctx, "audit.jsonl", text),
            WriteRotated = text => ObserveCommon.StoreWriteText(ctx, "audit.jsonl.1", text),
        };
        var audit = new AuditStore(auditFile, msg => ctx.Log?.Warn(msg));
        try { audit.Load(); } catch (Exception ex) { ctx.Log?.Warn("审计启动恢复失败: " + ex.Message); }

        // 报表：经 IStore 读写 report.json（Store 负责原子写与坏文件隔离）
        var reportFile = new ReportFile
        {
            Read = () =>
            {
                var text = ObserveCommon.StoreReadText(ctx, "report.json");
                return string.IsNullOrEmpty(text) ? null : text;
            },
            Write = text =>
            {
                if (!ObserveCommon.StoreWriteText(ctx, "report.json", text))
                    throw new IOException("report.json 写入失败（IStore 拒绝或磁盘错误）");
            },
        };
        var report = new ReportStore(reportFile, msg => ctx.Log?.Warn(msg), msg => ctx.Log?.Info(msg));
        try { report.Initialize(); } catch (Exception ex) { ctx.Log?.Warn("访问报表初始化失败: " + ex.Message); }

        // 审计落盘兜底计划任务：观察者写入后会异步落盘，这里每 30 秒重试失败/补漏（注销时随插件停掉）
        try
        {
            ctx.Schedule("audit-flush", new ScheduleSpec("audit-flush", TimeSpan.FromSeconds(30)), _ => audit.Flush());
        }
        catch (Exception ex)
        {
            ctx.Log?.Warn("审计落盘定时任务登记失败（审计只保留内存缓冲）: " + ex.Message);
        }

        // ---- 功能注册（任一功能失败只记日志，不影响其余功能）----
        RegisterOne(ctx, "dashboard", "仪表盘", () => new DashboardFeature(ctx, metrics).Register());
        RegisterOne(ctx, "logs", "实时日志", () => new LogsFeature(ctx, logs).Register());
        RegisterOne(ctx, "audit", "审计留痕", () => new AuditFeature(ctx, audit).Register());
        RegisterOne(ctx, "report", "访问报表", () => new ReportFeature(ctx, report).Register());
        RegisterOne(ctx, "reqpulse", "请求画像", () => new ReqPulseFeature(ctx, reqPulse).Register());
        RegisterOne(ctx, "online", "最近进服", () => new OnlineFeature(ctx, online).Register());
        RegisterOne(ctx, "growth", "用户增长", () => new GrowthFeature(ctx).Register());
    }

    private static void RegisterOne(IPluginContext ctx, string id, string title, Action run)
    {
        try
        {
            run();
        }
        catch (Exception ex)
        {
            ctx.Log?.Error("功能 " + id + "（" + title + "）注册失败: " + ex.Message);
        }
    }
}
