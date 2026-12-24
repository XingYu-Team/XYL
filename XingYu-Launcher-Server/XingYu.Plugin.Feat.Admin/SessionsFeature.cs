// SessionsFeature.cs —— 会话管理（sessions）：/admin/sessions + /api/v1/admin/sessions{/revoke,/revoke-all}。
// 只回传令牌前 8 位前缀；吊销按唯一前缀匹配（0 条 404、多条 409 AMBIGUOUS）。
using System.Globalization;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class SessionsFeature
{
    private const int PrefixLen = 8;
    private const int MinPrefixLen = 4;

    private readonly IPluginContext _ctx;
    internal SessionsFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("账号与访问", "/admin/sessions", "会话管理");
        _ctx.Page("/admin/sessions", "sessions");
        _ctx.Route("GET", "/api/v1/admin/sessions", List);
        _ctx.Route("POST", "/api/v1/admin/sessions/revoke", RevokeOne);
        _ctx.Route("POST", "/api/v1/admin/sessions/revoke-all", RevokeAll);
    }

    private static string PrefixOf(string token) => string.IsNullOrEmpty(token) ? "" : token.Substring(0, Math.Min(PrefixLen, token.Length));

    private static string Shorten(string prefix) => prefix.Length <= 12 ? prefix : prefix.Substring(0, 12) + "…";

    private async Task List(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var now = AdminCommon.NowSec();
        var tokens = accounts.ListTokens() ?? Array.Empty<TokenView>();
        var items = tokens.Select(t => new
        {
            tokenPrefix = PrefixOf(t.Token),
            username = t.Username,
            uuid = t.Uuid,
            issuedAt = t.IssuedAt.ToUnixTimeSeconds(),
            ageSec = Math.Max(0, now - t.IssuedAt.ToUnixTimeSeconds()),
        }).ToArray();

        var byUser = tokens.GroupBy(t => t.Username, StringComparer.Ordinal)
            .Select(g => new
            {
                username = g.Key,
                tokens = g.Count(),
                earliestIssuedAt = g.Min(t => t.IssuedAt.ToUnixTimeSeconds()),
            })
            .OrderByDescending(g => g.tokens)
            .ThenBy(g => g.username, StringComparer.Ordinal)
            .ToArray();

        long avgAge = tokens.Count == 0 ? 0 : (long)Math.Round(tokens.Average(t => (double)Math.Max(0, now - t.IssuedAt.ToUnixTimeSeconds())));
        var adminSessions = AdminCommon.Admin(_ctx)?.ActiveTokenCount ?? 0;
        long uptime = Math.Max(0, now - _ctx.Config.StartedAt.ToUnixTimeSeconds());

        await req.WriteOkAsync(new
        {
            total = tokens.Count,
            users = byUser.Length,
            adminSessions,
            uptimeSec = uptime,
            avgAgeSec = avgAge,
            items,
            byUser,
        });
    }

    private async Task RevokeOne(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "tokenPrefix", out var rawPrefix))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 tokenPrefix", 400);
            return;
        }
        var needle = rawPrefix.Trim().TrimEnd('…', '.');
        if (needle.Length < MinPrefixLen)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "令牌前缀至少 " + MinPrefixLen + " 位", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var matches = accounts.ListTokens()
            .Where(t => t.Token.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var echo = Shorten(needle);
        if (matches.Count == 0)
        {
            await req.WriteErrorAsync("NOT_FOUND", "没有匹配的活跃令牌: " + echo, 404);
            return;
        }
        if (matches.Count > 1)
        {
            await req.WriteErrorAsync("AMBIGUOUS", "前缀 " + echo + " 匹配到 " + matches.Count + " 个令牌，请输入更长的前缀", 409);
            return;
        }
        var hit = matches[0];
        if (!accounts.RevokeToken(hit.Token))
        {
            await req.WriteErrorAsync("NOT_FOUND", "该令牌已失效，请刷新后重试", 404);
            return;
        }
        _ctx.Log?.Info("会话管理：强制下线 " + hit.Username + " 的一个令牌（前缀 " + PrefixOf(hit.Token) + "）");
        await req.WriteOkAsync(new { revoked = 1, username = hit.Username });
    }

    private async Task RevokeAll(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        var hasUsername = AdminCommon.TryString(obj, "username", out var rawUsername);
        var username = hasUsername ? rawUsername.Trim() : "";
        if (hasUsername && username.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "username 不能为空（要全部下线请传 {\"confirm\":\"ALL\"}）", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        if (username.Length > 0)
        {
            var count = 0;
            try { count = accounts.ListTokens().Count(t => string.Equals(t.Username, username, StringComparison.Ordinal)); } catch { }
            accounts.RevokeUserTokens(username);
            _ctx.Log?.Info("会话管理：强制下线用户 " + username + " 的 " + count + " 个令牌");
            await req.WriteOkAsync(new { revoked = count, username });
            return;
        }
        if (!AdminCommon.TryString(obj, "confirm", out var rawConfirm) || !string.Equals(rawConfirm.Trim(), "ALL", StringComparison.Ordinal))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "不带 username 时必须传 {\"confirm\":\"ALL\"} 才执行全部下线", 400);
            return;
        }
        var allUsers = accounts.ListTokens().Select(t => t.Username).Distinct(StringComparer.Ordinal).ToArray();
        var total = accounts.RevokeAllUserTokens();
        _ctx.Log?.Info("会话管理：全部用户令牌已下线（" + total + " 个，涉及 " + allUsers.Length + " 个用户；管理员令牌不受影响）");
        await req.WriteOkAsync(new { revoked = total, all = true });
    }
}
