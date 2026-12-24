// DashboardFeature.cs —— 面板功能：仪表盘（dashboard）。
// 路由：GET /admin/dashboard 页面；GET /api/v1/admin/metrics 指标 + 进程/系统信息（需管理员 Bearer）。
// 指标来自本插件 MetricsStore（Observe 观察者收集），不自己再记一份。
using System.Diagnostics;
using System.Runtime.InteropServices;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>仪表盘功能：请求指标接口 + 页面。需管理员令牌。</summary>
internal sealed class DashboardFeature
{
    private readonly IPluginContext _ctx;
    private readonly MetricsStore _metrics;

    public DashboardFeature(IPluginContext ctx, MetricsStore metrics)
    {
        _ctx = ctx;
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
    }

    public void Register()
    {
        _ctx.Feature("dashboard", "仪表盘", "/admin/dashboard");
        _ctx.Nav("观测", "/admin/dashboard", "仪表盘");
        _ctx.Page("/admin/dashboard", "dashboard.html");
        _ctx.Route("GET", "/api/v1/admin/metrics", MetricsApi);
        // 观察者：每个请求结束后记一条指标（响应已写完，只读请求/响应既有值）
        _ctx.Observe(Observe);
    }

    private void Observe(ReqCtx req, long ms)
    {
        try
        {
            var status = req.ResponseStarted ? req.StatusCode : 0;
            _metrics.Record(req.Method, req.Path, status, ms, req.RemoteIp ?? "");
        }
        catch
        {
            // 观察者语义：任何异常自己吞掉
        }
    }

    private async Task MetricsApi(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var snap = _metrics.Snapshot();
        var now = ObserveCommon.NowUnix();
        var startedAt = _ctx.Config?.StartedAt ?? DateTimeOffset.UtcNow;
        var uptimeSec = now - startedAt.ToUnixTimeSeconds();
        if (uptimeSec < 0) uptimeSec = 0;

        var features = new List<object>();
        try
        {
            var catalog = _ctx.Resolve<IPluginCatalog>();
            if (catalog != null)
            {
                foreach (var p in catalog.GetAll() ?? Array.Empty<PluginInfo>())
                {
                    if (p == null) continue;
                    features.Add(new { id = p.Id, title = p.Name });
                }
            }
        }
        catch
        {
            // 插件目录不可用时不拖垮指标接口
        }

        // 字段名是契约，手工展开成小写驼峰（与旧版一致；只增不删）
        var data = new
        {
            total = snap.Total,
            count2xx = snap.Count2xx,
            count3xx = snap.Count3xx,
            count4xx = snap.Count4xx,
            count5xx = snap.Count5xx,
            avgMs = snap.AvgMs,
            maxMs = snap.MaxMs,
            req60 = snap.RequestsLast60s,
            series = snap.Series,
            topPaths = snap.TopPaths.Select(p => new { path = p.Path, hits = p.Hits }).ToArray(),
            recent = snap.Recent.Select(s => new
            {
                at = s.At,
                method = s.Method,
                path = s.Path,
                status = s.Status,
                ms = s.Ms,
                ip = s.Ip,
            }).ToArray(),
            sys = new
            {
                os = RuntimeInformation.OSDescription,
                framework = RuntimeInformation.FrameworkDescription,
                cores = Environment.ProcessorCount,
                workingSetMb = ReadWorkingSetMb(),
                gcMb = ReadGcMb(),
                startedAt = startedAt.ToUnixTimeSeconds(),
                uptimeSec,
                bind = _ctx.Config?.Bind ?? "",
                port = _ctx.Config?.Port ?? 0,
                baseDir = AppContext.BaseDirectory,
                adminSessions = ObserveCommon.AdminSessions(_ctx),
                features = features.ToArray(),
            },
        };
        await req.WriteOkAsync(data, 200);
    }

    /// <summary>进程工作集内存（MB，1 位小数）。读不到时返回 0，绝不让接口 500。</summary>
    private static double ReadWorkingSetMb()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return Math.Round(proc.WorkingSet64 / 1048576.0, 1);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>GC 托管堆内存（MB，1 位小数）。</summary>
    private static double ReadGcMb()
    {
        try
        {
            return Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1);
        }
        catch
        {
            return 0;
        }
    }
}
