// LogsFeature.cs —— 面板功能：实时日志（logs）。
// 路由：GET /admin/logs 页面；GET /api/v1/admin/logs 增量查询；GET /api/v1/admin/logs/download 下载。
// 日志行来自 ctx.LogTee（宿主日志总线格式化后的整行），存进程内 LogRing（上限 2000 行）。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>实时日志功能：LogTee 订阅 + 增量查询 + 纯文本下载 + 管理页。需管理员令牌。</summary>
internal sealed class LogsFeature
{
    private const string PagePath = "/admin/logs";
    private const string ApiPath = "/api/v1/admin/logs";
    private const string DownloadPath = "/api/v1/admin/logs/download";

    private readonly IPluginContext _ctx;
    private readonly LogRing _ring;

    public LogsFeature(IPluginContext ctx, LogRing ring)
    {
        _ctx = ctx;
        _ring = ring ?? throw new ArgumentNullException(nameof(ring));
    }

    public void Register()
    {
        _ctx.Feature("logs", "实时日志", PagePath);
        _ctx.Nav("观测", PagePath, "实时日志");
        _ctx.Page(PagePath, "logs.html");
        // 订阅日志行（注册即生效；本插件是唯一订阅者，避免重复入队）
        _ctx.LogTee(_ring.Capture);
        _ctx.Route("GET", ApiPath, ApiList);
        _ctx.Route("GET", DownloadPath, ApiDownload);
    }

    /// <summary>
    /// GET /api/v1/admin/logs?after=&amp;level=&amp;q=&amp;limit=
    /// after 只取 seq 更大的行；level 缺省 ALL（大小写不敏感）；q 为正文子串；limit 1-500 缺省 200。
    /// 返回按 seq 升序（旧 → 新），便于前端直接追加。
    /// </summary>
    private async Task ApiList(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var after = ObserveCommon.ParseSeq(ObserveCommon.Q(req, "after"));
        var level = ObserveCommon.Q(req, "level");
        var keyword = ObserveCommon.Q(req, "q").Trim();
        var limit = ObserveCommon.ClampInt(ObserveCommon.Q(req, "limit"), 200, 1, 500);

        var page = _ring.Query(after, level, keyword, limit);

        var body = new
        {
            seq = page.MaxSeq,
            total = page.Total,
            dropped = page.Dropped,
            lines = page.Lines.Select(l => new
            {
                seq = l.Seq,
                ts = l.Ts,
                level = l.Level,
                text = l.Text,
            }).ToArray(),
        };
        await req.WriteOkAsync(body, 200);
    }

    /// <summary>GET /api/v1/admin/logs/download?level=&amp;q= —— 导出过滤后的全部缓冲行（纯文本）。</summary>
    private async Task ApiDownload(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var level = ObserveCommon.Q(req, "level");
        var keyword = ObserveCommon.Q(req, "q").Trim();

        // 缓冲上限就是 2000，取满即等于"全部匹配行"
        var page = _ring.Query(0, level, keyword, LogRing.Capacity);

        var sb = new StringBuilder(64 * 1024);
        foreach (var line in page.Lines)
        {
            sb.Append(FormatLine(line)).Append("\r\n");
        }

        var name = "xyl-logs-" + ObserveCommon.Stamp() + ".txt";
        // 必须在 WriteTextAsync 开始写正文之前设置响应头
        ObserveCommon.SetHeader(req, "Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteTextAsync(sb.ToString(), 200, "text/plain; charset=utf-8");
    }

    /// <summary>把一条记录还原成原始日志行形态："[ts] LEVEL 正文"（未解析的成功行即原文）。</summary>
    private static string FormatLine(LogLine line)
    {
        if (line.Ts.Length == 0) return line.Text;
        return "[" + line.Ts + "] " + line.Level.PadRight(5) + " " + line.Text;
    }
}
