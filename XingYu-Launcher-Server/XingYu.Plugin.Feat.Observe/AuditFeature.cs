// AuditFeature.cs —— 面板功能：审计留痕（audit）。
// 路由：GET /admin/audit 页面；GET /api/v1/admin/audit 明细；GET /api/v1/admin/audit/export.csv 导出。
// 观察者：响应写完后记录"有副作用或涉及认证"的请求（POST/非 GET + 认证类路径），
// 写 AuditStore（内存环 1000 + audit.jsonl sha 链 + 2MB 轮转 ×1）。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>审计留痕功能：Observe 观察者 + 明细查询 + CSV 导出 + 管理页。需管理员令牌。</summary>
internal sealed class AuditFeature
{
    private const string PagePath = "/admin/audit";
    private const string ApiPath = "/api/v1/admin/audit";
    private const string ExportPath = "/api/v1/admin/audit/export.csv";

    private readonly IPluginContext _ctx;
    private readonly AuditStore _store;

    public AuditFeature(IPluginContext ctx, AuditStore store)
    {
        _ctx = ctx;
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void Register()
    {
        _ctx.Feature("audit", "审计留痕", PagePath);
        _ctx.Nav("观测", PagePath, "审计留痕");
        _ctx.Page(PagePath, "audit.html");
        _ctx.Route("GET", ApiPath, ApiList);
        _ctx.Route("GET", ExportPath, ApiExport);
        // 后置观察者：此刻响应已写完，只允许读、不允许写响应；内部异常自己吞掉。
        _ctx.Observe(Observe);
    }

    private void Observe(ReqCtx req, long ms)
    {
        try
        {
            var status = req.ResponseStarted ? req.StatusCode : 0;
            _store.Capture(ObserveCommon.NowUnix(), req.Method, req.Path, status, ms, req.RemoteIp ?? "");
        }
        catch
        {
            // 观察者语义：任何异常自己吞掉
        }
    }

    /// <summary>GET /api/v1/admin/audit?limit=&amp;action=&amp;ip=&amp;result=&amp;q= —— 明细列表（新 → 旧）。</summary>
    private async Task ApiList(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var limit = ObserveCommon.ClampInt(ObserveCommon.Q(req, "limit"), 100, 1, 500);
        var action = ObserveCommon.Q(req, "action").Trim();
        var ip = ObserveCommon.Q(req, "ip").Trim();
        var result = NormResult(ObserveCommon.Q(req, "result"));
        var keyword = ObserveCommon.Q(req, "q").Trim();

        var items = _store.Query(action, ip, result, keyword, limit, out var total);
        var st = _store.Snapshot();

        var body = new
        {
            total,
            items = items.Select(e => new
            {
                at = e.At,
                method = e.Method,
                path = e.Path,
                status = e.Status,
                ms = e.Ms,
                ip = e.Ip,
                action = e.Action,
                result = e.Result,
            }).ToArray(),
            stats = new
            {
                records = st.Records,
                denied = st.Denied,
                authFailed = st.AuthFailed,
                oldestAt = st.OldestAt,
                // additive（v1 新增）：G5c 落盘链校验结果
                chainOk = st.ChainOk,
                chainBroken = st.ChainBroken,
                chainLegacy = st.ChainLegacy,
            },
        };
        await req.WriteOkAsync(body, 200);
    }

    /// <summary>GET /api/v1/admin/audit/export.csv —— 导出当前过滤条件下的全部记录（新 → 旧）。</summary>
    private async Task ApiExport(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var action = ObserveCommon.Q(req, "action").Trim();
        var ip = ObserveCommon.Q(req, "ip").Trim();
        var result = NormResult(ObserveCommon.Q(req, "result"));
        var keyword = ObserveCommon.Q(req, "q").Trim();

        // 缓冲上限就是 1000，取满即等于"全部匹配记录"
        var items = _store.Query(action, ip, result, keyword, AuditStore.Capacity, out _);

        var sb = new StringBuilder(64 * 1024);
        sb.Append("时间,动作,方法,路径,结果,状态码,耗时ms,IP\r\n");
        foreach (var e in items)
        {
            sb.Append(ObserveCommon.Csv(ObserveCommon.Time(e.At))).Append(',')
              .Append(ObserveCommon.Csv(e.Action)).Append(',')
              .Append(ObserveCommon.Csv(e.Method)).Append(',')
              .Append(ObserveCommon.Csv(e.Path)).Append(',')
              .Append(ObserveCommon.Csv(e.Result)).Append(',')
              .Append(e.Status).Append(',')
              .Append(e.Ms).Append(',')
              .Append(ObserveCommon.Csv(e.Ip)).Append("\r\n");
        }

        var name = "xyl-audit-" + ObserveCommon.Stamp() + ".csv";
        // 必须在 WriteTextAsync 开始写正文之前设置响应头
        ObserveCommon.SetHeader(req, "Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteTextAsync(sb.ToString(), 200, "text/csv; charset=utf-8");
    }

    /// <summary>结果过滤值归一化；未知值视为"不过滤"，避免拼写错误把页面过滤成全空。</summary>
    private static string NormResult(string raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "ok" or "denied" or "error" or "fail" ? v : "";
    }
}
