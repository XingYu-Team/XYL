// ReportFeature.cs —— 面板功能：访问报表（report）。
// 路由：GET /admin/report 页面；GET /api/v1/admin/report?hours= 数据；GET .../export.csv 导出。
// 观察者把每个请求折算进小时桶（168 桶 = 7 天）；计划任务每 5 分钟落盘 report.json，跨小时也会落盘。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>访问报表功能：Observe 观察者 + 小时桶查询 + CSV 导出 + 管理页。需管理员令牌。</summary>
internal sealed class ReportFeature
{
    private const string PagePath = "/admin/report";
    private const string ApiPath = "/api/v1/admin/report";
    private const string ExportPath = "/api/v1/admin/report/export.csv";

    private readonly IPluginContext _ctx;
    private readonly ReportStore _store;

    public ReportFeature(IPluginContext ctx, ReportStore store)
    {
        _ctx = ctx;
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void Register()
    {
        _ctx.Feature("report", "访问报表", PagePath);
        _ctx.Nav("观测", PagePath, "访问报表");
        _ctx.Page(PagePath, "report.html");
        _ctx.Route("GET", ApiPath, ApiData);
        _ctx.Route("GET", ExportPath, ApiExport);

        // 后置观察者：此刻响应已写完，只允许读、不允许写；异常自己吞掉。
        _ctx.Observe(Observe);

        // 周期落盘（旧版每 5 分钟；定时器由宿主 Task.System 托管，注销随插件停掉）
        try
        {
            _ctx.Schedule("report-flush", new ScheduleSpec("report-flush", TimeSpan.FromMinutes(5)), _ => _store.Save());
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("访问报表定时落盘未能登记（仍会在跨小时时落盘）: " + ex.Message);
        }
    }

    private void Observe(ReqCtx req, long ms)
    {
        try
        {
            var status = req.ResponseStarted ? req.StatusCode : 0;
            _store.Capture(ObserveCommon.NowUnix(), req.Method, req.Path, status, ms);
        }
        catch
        {
            // 观察者语义
        }
    }

    /// <summary>GET /api/v1/admin/report?hours=24 —— 所选区间的小时序列 + 汇总 + 最热路径。</summary>
    private async Task ApiData(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var hours = ObserveCommon.ClampInt(ObserveCommon.Q(req, "hours"), 24, 1, ReportStore.Capacity);
        var data = _store.Query(hours);
        var s = data.Summary;

        var body = new
        {
            hours,
            now = ObserveCommon.NowUnix(),
            summary = new
            {
                requests = s.Requests,
                c2xx = s.C2,
                c3xx = s.C3,
                c4xx = s.C4,
                c5xx = s.C5,
                loginAttempts = s.LoginAttempts,
                loginFailures = s.LoginFailures,
                notFound = s.NotFound,
                yggAuth = s.YggAuth,
                admin = s.AdminHits,
                avgMs = s.AvgMs,
                maxMs = s.MsMax,
            },
            series = data.Series.Select(b => new
            {
                hour = b.Hour,
                hourStart = b.HourStart,
                requests = b.Requests,
                c2xx = b.C2,
                c3xx = b.C3,
                c4xx = b.C4,
                c5xx = b.C5,
                loginAttempts = b.LoginAttempts,
                loginFailures = b.LoginFailures,
                notFound = b.NotFound,
                avgMs = b.AvgMs,
                maxMs = b.MsMax,
            }).ToArray(),
            topPaths = data.TopPaths.Select(p => new { path = p.Path, hits = p.Hits }).ToArray(),
        };
        await req.WriteOkAsync(body, 200);
    }

    /// <summary>GET /api/v1/admin/report/export.csv?hours=24 —— 导出所选区间的小时明细（新 → 旧）。</summary>
    private async Task ApiExport(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var hours = ObserveCommon.ClampInt(ObserveCommon.Q(req, "hours"), 24, 1, ReportStore.Capacity);
        var data = _store.Query(hours);

        var sb = new StringBuilder(4096);
        sb.Append("小时,总请求,2xx,3xx,4xx,5xx,404,登录尝试,登录失败,平均耗时ms,最大耗时ms,Yggdrasil认证,管理接口\r\n");
        // Query 返回的是旧 → 新，导出按报表习惯倒序（新在前）
        for (var i = data.Series.Length - 1; i >= 0; i--)
        {
            var b = data.Series[i];
            sb.Append(ObserveCommon.Csv(b.Hour)).Append(',')
              .Append(b.Requests).Append(',')
              .Append(b.C2).Append(',')
              .Append(b.C3).Append(',')
              .Append(b.C4).Append(',')
              .Append(b.C5).Append(',')
              .Append(b.NotFound).Append(',')
              .Append(b.LoginAttempts).Append(',')
              .Append(b.LoginFailures).Append(',')
              .Append(b.AvgMs.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(b.MsMax).Append(',')
              .Append(b.YggAuth).Append(',')
              .Append(b.AdminHits).Append("\r\n");
        }

        var name = "xyl-report-" + ObserveCommon.Stamp() + ".csv";
        ObserveCommon.SetHeader(req, "Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteTextAsync(sb.ToString(), 200, "text/csv; charset=utf-8");
    }
}
