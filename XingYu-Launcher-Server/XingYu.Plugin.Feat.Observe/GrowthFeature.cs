// GrowthFeature.cs —— 面板功能：用户增长（growth，按天聚合的账号增长统计）。
// 路由：GET /admin/growth 页面；GET /api/v1/admin/growth?days= 数据（需管理员）。
// 数据源只有 IAccountStore.ListUsers()：不新增计数器、不落盘，每次请求现算。
// 按服务器本地时区切天（与旧版 Shell.Time 展示口径一致），series 覆盖完整区间，无新增补 0。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>用户增长功能：按天聚合接口 + 管理页。需管理员令牌。</summary>
internal sealed class GrowthFeature
{
    private const string PagePath = "/admin/growth";
    private const string ApiPath = "/api/v1/admin/growth";

    /// <summary>days 缺省值（与页面默认区间一致）。</summary>
    private const int DaysDefault = 30;
    private const int DaysMin = 7;
    private const int DaysMax = 365;

    private readonly IPluginContext _ctx;

    public GrowthFeature(IPluginContext ctx)
    {
        _ctx = ctx;
    }

    public void Register()
    {
        _ctx.Feature("growth", "用户增长", PagePath);
        _ctx.Nav("观测", PagePath, "用户增长");
        _ctx.Page(PagePath, "growth.html");
        _ctx.Route("GET", ApiPath, Growth);
    }

    /// <summary>
    /// 按天聚合的账号增长。days 越界时夹到 [7,365]（不报错），响应里的 days 回显生效值。
    /// </summary>
    private async Task Growth(ReqCtx req)
    {
        if (!await ObserveCommon.RequireAdminAsync(req, _ctx)) return;

        List<UserSummary> users;
        try
        {
            var accounts = ObserveCommon.Accounts(_ctx);
            users = accounts != null
                ? (accounts.ListUsers() ?? Array.Empty<UserSummary>()).Where(u => u != null).ToList()
                : new List<UserSummary>();
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("用户增长：读取账号列表失败: " + ex.Message);
            users = new List<UserSummary>();
        }

        var days = ClampDays(ObserveCommon.Q(req, "days"));

        // 以"今天（本地时区零点）"为右端点向左取 days 天，series 顺序为旧 → 新
        var today = DateTime.Today;
        var start = today.AddDays(-(days - 1));
        var sevenAgo = today.AddDays(-6);
        var thirtyAgo = today.AddDays(-29);

        var added = new int[days];
        var carry = 0;              // 区间之前就已存在、但窗口内不显示为"新增"的账号数
        var todayAdded = 0;
        var last7 = 0;
        var last30 = 0;
        var firstCreated = 0L;      // 最早的可解析创建时间；0 表示没有可用时间戳

        foreach (var u in users)
        {
            // CreatedAt 缺省（0 / default）说明账号是历史遗留或数据脏了：
            // 无法定位到具体哪一天，统一计入窗口最早一天，保证 cumulative 总和仍等于账号总数。
            var day = LocalDay(u.CreatedAt, out var unix);
            if (day is null)
            {
                added[0]++;
                continue;
            }
            if (firstCreated == 0 || unix < firstCreated) firstCreated = unix;

            var d = day.Value;
            // 未来时间（时钟回拨/脏数据）先夹到今天，保证各处口径一致
            if (d > today) d = today;

            // 近 7 / 近 30 天与今日新增是固定口径，与 days 区间无关：
            // 必须放在"早于区间"的判断之前，否则 days=7 时 last30 会被窗口截断成 7 天。
            if (d >= sevenAgo) last7++;
            if (d >= thirtyAgo) last30++;
            if (d == today) todayAdded++;

            if (d < start)
            {
                // 早于统计区间：不进 added，只进累计基数
                carry++;
                continue;
            }

            var idx = (d - start).Days;
            if (idx < 0) idx = 0;
            if (idx >= days) idx = days - 1;
            added[idx]++;
        }

        var series = new List<object>(days);
        var cumulative = carry;
        for (var i = 0; i < days; i++)
        {
            cumulative += added[i];
            series.Add(new
            {
                date = start.AddDays(i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                added = added[i],
                cumulative,
            });
        }

        var online = 0;
        foreach (var u in users) if (u.Online) online++;

        var data = new
        {
            days,
            total = users.Count,
            todayAdded,
            last7,
            last30,
            online,
            series = series.ToArray(),
            firstCreatedAt = firstCreated == 0 ? (long?)null : firstCreated,
        };
        await req.WriteOkAsync(data, 200);
    }

    /// <summary>
    /// days 解析：非数字回落缺省 30；小于 7 抬到 7；大于 365 压到 365。
    /// 选择"夹取"而不是 400，是为了 days 切换/手改 URL 时页面永远能出图，同时回显生效值。
    /// </summary>
    private static int ClampDays(string raw)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var v)) return DaysDefault;
        if (v < DaysMin) return DaysMin;
        if (v > DaysMax) return DaysMax;
        return v;
    }

    /// <summary>
    /// UserSummary.CreatedAt → 本地日期（零点）与 unix 秒。
    /// 未设置（default）或时间戳越界时返回 null，由调用方按"无创建时间"处理，绝不因为一条脏数据让整个接口 500。
    /// </summary>
    private static DateTime? LocalDay(DateTimeOffset createdAt, out long unix)
    {
        unix = 0;
        if (createdAt == default) return null;
        try
        {
            unix = createdAt.ToUnixTimeSeconds();
            if (unix <= 0) return null;
            return createdAt.ToLocalTime().Date;
        }
        catch
        {
            return null;
        }
    }
}
