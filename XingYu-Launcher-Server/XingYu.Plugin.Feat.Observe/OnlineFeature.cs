// OnlineFeature.cs —— 面板功能：最近进服（online，近似活跃，不是在线人数）。
// 路由：GET /admin/online 页面；GET /api/v1/admin/online?hours= 数据（需管理员）。
// 采集：GET /api/yggdrasil/sessionserver/session/minecraft/hasJoined 返回 200 时，
//       从 query 的 username 取玩家名记"最近一次成功进服握手"（一次性消费语义保留）。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>最近进服功能：hasJoined 观察者 + 汇总接口 + 管理页。需管理员令牌。</summary>
internal sealed class OnlineFeature
{
    private const string PagePath = "/admin/online";
    private const string ApiPath = "/api/v1/admin/online";
    private const string HasJoinedPath = "/api/yggdrasil/sessionserver/session/minecraft/hasJoined";

    private const int HoursDefault = 24;
    private const int HoursMin = 1;
    private const int HoursMax = 168;
    private const long Sec5Min = 300;
    private const long Sec1Hour = 3600;
    private const long Sec24Hour = 86400;

    private readonly IPluginContext _ctx;
    private readonly OnlineStore _store;

    public OnlineFeature(IPluginContext ctx, OnlineStore store)
    {
        _ctx = ctx;
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void Register()
    {
        _ctx.Feature("online", "最近进服", PagePath);
        _ctx.Nav("观测", PagePath, "最近进服");
        _ctx.Page(PagePath, "online.html");
        _ctx.Route("GET", ApiPath, OnlineApi);
        _ctx.Observe(Observe);
    }

    /// <summary>请求后置观察者：只处理"hasJoined 成功（200）"这一条路径。</summary>
    private void Observe(ReqCtx req, long ms)
    {
        try
        {
            if (!req.ResponseStarted || req.StatusCode != 200) return;
            if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(req.Path, HasJoinedPath, StringComparison.Ordinal)) return;

            var name = ObserveCommon.Q(req, "username");
            if (name.Length == 0 || name.Length > 64) return;

            _store.Record(name, ObserveCommon.NowUnix());
        }
        catch
        {
            // 观察者语义：任何异常自己吞掉
        }
    }

    /// <summary>
    /// GET /api/v1/admin/online?hours=24
    /// 字段名一律用 lastSeenAt（最近进服时间），绝不出现 onlineAt 之类会误读成"在线"的名字。
    /// </summary>
    private async Task OnlineApi(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        var now = ObserveCommon.NowUnix();
        var hours = ClampHours(ObserveCommon.Q(req, "hours"));

        var snapshot = _store.Snapshot(now);

        var last5m = 0;
        var last1h = 0;
        var last24h = 0;
        foreach (var s in snapshot)
        {
            var age = now - s.LastSeenAt;
            if (age < 0) age = 0;               // 时钟回拨时按"刚刚"处理
            if (age <= Sec5Min) last5m++;
            if (age <= Sec1Hour) last1h++;
            if (age <= Sec24Hour) last24h++;
        }

        // 令牌标记：来自账号库的 Online（= 有活跃登录令牌），不是"客户端在线"
        var tokenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var accounts = ObserveCommon.Accounts(_ctx);
            if (accounts != null)
            {
                foreach (var u in accounts.ListUsers() ?? Array.Empty<UserSummary>())
                {
                    if (u != null && u.Online) tokenNames.Add(u.Username ?? "");
                }
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("最近进服：读取账号列表失败（hasToken 一律按 false 输出）: " + ex.Message);
        }

        var items = snapshot
            .OrderByDescending(s => s.LastSeenAt)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .Take(OnlineStore.ItemsMax)
            .Select(s =>
            {
                var age = now - s.LastSeenAt;
                if (age < 0) age = 0;
                return new
                {
                    username = s.Name,
                    lastSeenAt = s.LastSeenAt,
                    ageSec = age,
                    hitsToday = s.HitsToday,
                    hasToken = tokenNames.Contains(s.Name),
                };
            })
            .ToArray();

        var series = _store.HourSeries(now, hours)
            .Select(h => new
            {
                hour = HourLabel(h.HourStart),
                hourStart = h.HourStart,
                hits = h.Hits,
            })
            .ToArray();

        var data = new
        {
            now,
            hours,
            counts = new
            {
                last5m,
                last1h,
                last24h,
                tracked = snapshot.Count,
            },
            series,
            items,
        };
        await req.WriteOkAsync(data, 200);
    }

    /// <summary>hours 解析：非数字回落 24；越界夹到 [1,168]（不报错，响应里回显生效值）。</summary>
    private static int ClampHours(string raw)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var v)) return HoursDefault;
        if (v < HoursMin) return HoursMin;
        if (v > HoursMax) return HoursMax;
        return v;
    }

    /// <summary>小时起点 unix → 本地时间 "yyyy-MM-ddTHH"（与页面横轴一致）。</summary>
    private static string HourLabel(long hourStart)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(hourStart).ToLocalTime()
                .ToString("yyyy-MM-ddTHH", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "-";
        }
    }
}
