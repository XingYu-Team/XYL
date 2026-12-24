// PwCheckFeature.cs —— 弱口令体检（pwcheck）：/admin/pwcheck + GET /api/v1/admin/pwcheck + POST …/reset。
// 只复算 hash（经 IAccountStore.ValidatePassword），绝不把候选明文写进响应/日志；对外只给命中类型。
using System.Diagnostics;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class PwCheckFeature
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 500;

    private static readonly string[] NumericGuesses =
    {
        "123456", "12345678", "123456789", "111111", "000000", "666666", "888888",
        "123123", "112233", "5201314",
    };

    private static readonly string[] CommonGuesses =
    {
        "password", "passw0rd", "abc123", "qwerty", "qwerty123", "admin", "admin123",
        "minecraft", "iloveyou", "letmein", "woaini",
    };

    private static readonly string[] ShortGuesses =
    {
        "", "a", "0", "1", "11", "12", "123", "0000", "1111", "1234", "12345",
    };

    private static readonly Dictionary<string, string> KindDetail = new(StringComparer.Ordinal)
    {
        ["equal-username"] = "密码与用户名完全相同（类型：等于用户名）",
        ["username-suffix"] = "密码在用户名后面追加了常见数字后缀（类型：用户名加后缀）",
        ["numeric"] = "命中高频弱口令（类型：纯数字）",
        ["common"] = "命中高频弱口令（类型：常见英文或键盘序列）",
        ["too-short"] = "命中高频短串（类型：长度明显偏短）",
    };

    private sealed record ScanHit(string Username, string Kind, string Detail);

    private readonly IPluginContext _ctx;
    private readonly object _gate = new();
    private readonly List<ScanHit> _sessionHits = new();
    private readonly HashSet<string> _sessionHitNames = new(StringComparer.Ordinal);
    private int _sessionTotal = -1;

    internal PwCheckFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("账号与访问", "/admin/pwcheck", "弱口令体检");
        _ctx.Page("/admin/pwcheck", "pwcheck");
        _ctx.Route("GET", "/api/v1/admin/pwcheck", Scan);
        _ctx.Route("POST", "/api/v1/admin/pwcheck/reset", Reset);
    }

    private static IEnumerable<KeyValuePair<string, string>> CandidatesFor(string username)
    {
        yield return new KeyValuePair<string, string>(username, "equal-username");
        yield return new KeyValuePair<string, string>(username + "123", "username-suffix");
        yield return new KeyValuePair<string, string>(username + "1", "username-suffix");
        foreach (var s in NumericGuesses) yield return new KeyValuePair<string, string>(s, "numeric");
        foreach (var s in CommonGuesses) yield return new KeyValuePair<string, string>(s, "common");
        foreach (var s in ShortGuesses) yield return new KeyValuePair<string, string>(s, "too-short");
    }

    private static ScanHit CheckOne(IAccountStore accounts, string username)
    {
        foreach (var c in CandidatesFor(username))
        {
            bool matched;
            try { matched = accounts.ValidatePassword(username, c.Key); } catch { matched = false; }
            if (!matched) continue;
            var detail = KindDetail.TryGetValue(c.Value, out var d) ? d : "命中高频弱口令";
            return new ScanHit(username, c.Value, detail);
        }
        return null;
    }

    private static int Clamp(string raw, int fallback, int min, int max)
    {
        if (!int.TryParse((raw ?? "").Trim(), out var n)) return fallback;
        if (n < min) return min;
        return n > max ? max : n;
    }

    private async Task Scan(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var sw = Stopwatch.StartNew();
        var offset = Clamp(AdminCommon.Query(req, "offset"), 0, 0, int.MaxValue);
        var limit = Clamp(AdminCommon.Query(req, "limit"), DefaultLimit, 1, MaxLimit);
        var all = (accounts.SearchUsers(null) ?? Array.Empty<UserSummary>())
            .Select(u => u.Username).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var total = all.Count;
        if (offset > total) offset = total;
        var end = Math.Min(offset + limit, total);

        var batch = new List<ScanHit>();
        for (var i = offset; i < end; i++)
        {
            var hit = CheckOne(accounts, all[i]);
            if (hit != null) batch.Add(hit);
        }

        int hitsTotal;
        lock (_gate)
        {
            if (offset == 0 || _sessionTotal != total)
            {
                _sessionHits.Clear();
                _sessionHitNames.Clear();
                _sessionTotal = total;
            }
            foreach (var h in batch)
                if (_sessionHitNames.Add(h.Username)) _sessionHits.Add(h);
            hitsTotal = _sessionHits.Count;
        }

        var hits = batch.Select(h => new { username = h.Username, kind = h.Kind, detail = h.Detail }).ToArray();
        _ctx.Log?.Info("弱口令体检：扫描账号 " + offset + "-" + end + "/" + total + "，本批命中 " + hits.Length + " 个（累计 " + hitsTotal + " 个）");
        await req.WriteOkAsync(new
        {
            total,
            scanned = end,
            offset,
            limit,
            done = end >= total,
            hits,
            hitsTotal,
            elapsedMs = (int)sw.ElapsedMilliseconds,
        });
    }

    private async Task Reset(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "username", out var rawUsername))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 username", 400);
            return;
        }
        if (!AdminCommon.TryString(obj, "newPassword", out var newPassword))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 newPassword", 400);
            return;
        }
        if (!AdminCommon.TryString(obj, "confirm", out var rawConfirm) || !string.Equals(rawConfirm.Trim(), "RESET", StringComparison.Ordinal))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "重置弱口令账号必须传 {\"confirm\":\"RESET\"}（大小写敏感）", 400);
            return;
        }
        var username = rawUsername.Trim();
        if (!AdminCommon.IsValidPassword(newPassword))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "新密码长度需为 1-64 位", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        if (!accounts.UserExists(username))
        {
            await req.WriteErrorAsync("NOT_FOUND", "账号不存在: " + username, 404);
            return;
        }
        var revoked = 0;
        try { revoked = accounts.ListTokens().Count(t => string.Equals(t.Username, username, StringComparison.Ordinal)); } catch { }
        if (!accounts.SetPassword(username, newPassword))
        {
            if (!accounts.UserExists(username))
            {
                await req.WriteErrorAsync("NOT_FOUND", "账号不存在: " + username, 404);
                return;
            }
            await req.WriteErrorAsync("INTERNAL", "重置密码失败（写入账号库失败），请查看服务端日志", 500);
            return;
        }
        _ctx.Log?.Info("弱口令体检：管理员重置了 " + username + " 的密码，吊销 " + revoked + " 个令牌");
        lock (_gate)
        {
            if (_sessionHitNames.Remove(username))
                _sessionHits.RemoveAll(h => string.Equals(h.Username, username, StringComparison.Ordinal));
        }
        await req.WriteOkAsync(new { reset = true, username, revokedTokens = revoked });
    }
}
