// ReqPulseFeature.cs —— 面板功能：请求画像（reqpulse）。
// 路由：GET /admin/reqpulse 页面；GET /api/v1/admin/reqpulse 汇总（需管理员）。
// 隐私：IP/UA 只存内存、不落盘；观察者采集来源 IP、User-Agent、启动器家族与可疑来源。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>请求画像功能：Observe 观察者 + 汇总接口 + 管理页。需管理员令牌。</summary>
internal sealed class ReqPulseFeature
{
    private const string PagePath = "/admin/reqpulse";
    private const string ApiPath = "/api/v1/admin/reqpulse";

    private readonly IPluginContext _ctx;
    private readonly ReqPulseStore _store;

    public ReqPulseFeature(IPluginContext ctx, ReqPulseStore store)
    {
        _ctx = ctx;
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void Register()
    {
        _ctx.Feature("reqpulse", "请求画像", PagePath);
        _ctx.Nav("观测", PagePath, "请求画像");
        _ctx.Page(PagePath, "reqpulse.html");
        _ctx.Route("GET", ApiPath, ApiData);
        _ctx.Observe(Observe);
    }

    private void Observe(ReqCtx req, long ms)
    {
        try
        {
            var status = req.ResponseStarted ? req.StatusCode : 0;
            var ua = ObserveCommon.Header(req, "User-Agent");
            _store.Capture(req.RemoteIp ?? "", ua, status, req.Method, req.Path, ObserveCommon.NowUnix());
        }
        catch
        {
            // 观察者语义
        }
    }

    /// <summary>GET /api/v1/admin/reqpulse —— 来源 IP / UA / 启动器家族 / 可疑来源 的汇总快照。</summary>
    private async Task ApiData(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var snap = _store.Snapshot();

        var body = new
        {
            now = snap.Now,
            ips = snap.Ips.Select(x => new
            {
                ip = x.Ip,
                count = x.Count,
                failed = x.Failed,
                firstAt = x.FirstAt,
                lastAt = x.LastAt,
            }).ToArray(),
            uas = snap.Uas.Select(x => new
            {
                ua = x.Ua,
                count = x.Count,
                lastAt = x.LastAt,
            }).ToArray(),
            families = snap.Families.Select(x => new
            {
                family = x.Family,
                count = x.Count,
            }).ToArray(),
            suspicious = snap.Suspicious.Select(x => new
            {
                ip = x.Ip,
                failed = x.Failed,
                lastAt = x.LastAt,
            }).ToArray(),
            counts = new
            {
                ips = snap.CountIps,
                uas = snap.CountUas,
                suspicious = snap.CountSuspicious,
                failed10m = snap.Failed10m,
            },
        };
        await req.WriteOkAsync(body, 200);
    }
}
