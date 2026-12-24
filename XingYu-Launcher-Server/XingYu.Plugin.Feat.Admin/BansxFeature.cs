// BansxFeature.cs —— 封禁检索（bansx）：/admin/bansx + GET /api/v1/admin/bansx{,/export.csv}；纯只读。
// 数据只来自 BanStore 快照与账号列表的存在性判断；绝不调用任何写方法。
using System.Text;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class BansxFeature
{
    private const string PagePath = "/admin/bansx";

    private sealed record Row(string Username, string Reason, long BannedAt, long ExpiresAt, long RemainingSec, string State, bool UserExists, bool UserCaseMismatch);

    private sealed record Table(List<Row> Items, int Total, int Active, int Expired, int Permanent, int Matched);

    private readonly IPluginContext _ctx;
    private readonly BanStore _bans;

    internal BansxFeature(IPluginContext ctx, BanStore bans)
    {
        _ctx = ctx;
        _bans = bans;
    }

    internal void Register()
    {
        _ctx.Nav("账号与访问", PagePath, "封禁检索");
        _ctx.Page(PagePath, "bansx");
        _ctx.Route("GET", "/api/v1/admin/bansx", ApiList);
        _ctx.Route("GET", "/api/v1/admin/bansx/export.csv", ApiExport);
    }

    private static string Classify(long expiresAt, long now)
    {
        if (expiresAt <= 0) return "permanent";
        return expiresAt <= now ? "expired" : "active";
    }

    private static string NormState(string raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "active" or "expired" or "permanent" ? v : "all";
    }

    private Table BuildTable(string q, string state)
    {
        var keyword = (q ?? "").Trim();
        var filter = NormState(state);
        var now = AdminCommon.NowSec();
        var entries = _bans.Snapshot(out _);

        var exact = new HashSet<string>(StringComparer.Ordinal);
        var loose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loaded = false;
        try
        {
            var accounts = AdminCommon.Accounts(_ctx);
            if (accounts != null)
            {
                foreach (var u in accounts.ListUsers())
                {
                    if (string.IsNullOrEmpty(u.Username)) continue;
                    exact.Add(u.Username);
                    loose.Add(u.Username);
                }
                loaded = true;
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("封禁检索：读取账号列表失败（账号存在性一栏一律按存在处理）: " + ex.Message);
        }

        var all = new List<Row>(entries.Count);
        var active = 0; var expired = 0; var permanent = 0;
        foreach (var ban in entries)
        {
            var st = Classify(ban.ExpiresAt, now);
            if (st == "permanent") permanent++;
            else if (st == "expired") expired++;
            else active++;
            var userExists = true;
            var caseMismatch = false;
            if (loaded)
            {
                if (exact.Contains(ban.Username)) userExists = true;
                else if (loose.Contains(ban.Username)) { userExists = true; caseMismatch = true; }
                else userExists = false;
            }
            all.Add(new Row(ban.Username, ban.Reason, ban.BannedAt, ban.ExpiresAt, BanStore.RemainingSec(ban, now), st, userExists, caseMismatch));
        }

        var items = new List<Row>(all.Count);
        foreach (var row in all)
        {
            if (filter != "all" && !string.Equals(row.State, filter, StringComparison.Ordinal)) continue;
            if (keyword.Length > 0 &&
                row.Username.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                row.Reason.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;
            items.Add(row);
        }
        return new Table(items, all.Count, active, expired, permanent, items.Count);
    }

    private async Task ApiList(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var table = BuildTable(AdminCommon.Query(req, "q"), AdminCommon.Query(req, "state"));
        var items = table.Items.Select(row => new
        {
            username = row.Username,
            reason = row.Reason,
            bannedAt = row.BannedAt,
            expiresAt = row.ExpiresAt,
            remainingSec = row.RemainingSec,
            state = row.State,
            userExists = row.UserExists,
            userCaseMismatch = row.UserCaseMismatch,
        }).ToArray();
        await req.WriteOkAsync(new
        {
            total = table.Total,
            active = table.Active,
            expired = table.Expired,
            permanent = table.Permanent,
            matched = table.Matched,
            items,
        });
    }

    private async Task ApiExport(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var table = BuildTable(AdminCommon.Query(req, "q"), AdminCommon.Query(req, "state"));
        var sb = new StringBuilder(16 * 1024);
        sb.Append("用户名,原因,封禁时间,到期时间,状态,剩余时长,账号是否还存在\r\n");
        foreach (var row in table.Items)
        {
            sb.Append(AdminCommon.Csv(row.Username)).Append(',')
              .Append(AdminCommon.Csv(row.Reason)).Append(',')
              .Append(AdminCommon.Csv(AdminCommon.TimeText(row.BannedAt))).Append(',')
              .Append(AdminCommon.Csv(row.ExpiresAt <= 0 ? "永久" : AdminCommon.TimeText(row.ExpiresAt))).Append(',')
              .Append(AdminCommon.Csv(StateText(row.State))).Append(',')
              .Append(AdminCommon.Csv(RemainingText(row))).Append(',')
              .Append(AdminCommon.Csv(ExistsText(row))).Append("\r\n");
        }
        var name = "xyl-bans-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".csv";
        req.SetHeader("Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteTextAsync(sb.ToString(), 200, "text/csv; charset=utf-8");
    }

    private static string StateText(string state) => state switch
    {
        "permanent" => "永久",
        "expired" => "已过期",
        _ => "生效中",
    };

    private static string RemainingText(Row row)
    {
        if (row.ExpiresAt <= 0) return "永久";
        return row.RemainingSec <= 0 ? "已过期" : AdminCommon.DurationText(row.RemainingSec);
    }

    private static string ExistsText(Row row)
    {
        if (!row.UserExists) return "账号已不存在";
        return row.UserCaseMismatch ? "存在（大小写不一致）" : "存在";
    }
}
