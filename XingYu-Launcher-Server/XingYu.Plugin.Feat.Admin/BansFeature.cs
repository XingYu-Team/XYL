// BansFeature.cs —— 封禁管理（bans）：/admin/bans + GET /api/v1/admin/bans + add/lift/extend + 登录 Pre 钩子。
// 账号一个字节不动，只在登录入口拦下；新增封禁同时踢下线；过期条目惰性清理。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class BansFeature
{
    private const string PagePath = "/admin/bans";
    private const string LoginPath = "/api/v1/auth/login";
    private const string YggAuthenticatePath = "/api/yggdrasil/authserver/authenticate";
    private const int MaxBodyBytes = 64 * 1024;

    private readonly IPluginContext _ctx;
    private readonly BanStore _bans;

    internal BansFeature(IPluginContext ctx, BanStore bans)
    {
        _ctx = ctx;
        _bans = bans;
    }

    internal void Register()
    {
        _ = _bans.Snapshot(out _);
        _ctx.Nav("账号与访问", PagePath, "封禁管理");
        _ctx.Page(PagePath, "bans");
        _ctx.Route("GET", "/api/v1/admin/bans", ApiList);
        _ctx.Route("POST", "/api/v1/admin/bans/add", ApiAdd);
        _ctx.Route("POST", "/api/v1/admin/bans/lift", ApiLift);
        _ctx.Route("POST", "/api/v1/admin/bans/extend", ApiExtend);
        _ctx.Pre(Hook);
    }

    private static long Remaining(BanEntry entry, long now)
    {
        if (entry.ExpiresAt == null) return 0;
        var exp = entry.ExpiresAt.Value.ToUnixTimeSeconds();
        return Math.Max(0, exp - now);
    }

    private static long UnixOrZero(DateTimeOffset? t) => t.HasValue ? t.Value.ToUnixTimeSeconds() : 0;

    private async Task<bool> Hook(ReqCtx req)
    {
        try
        {
            var path = req.Path ?? "/";
            var isYgg = string.Equals(path, YggAuthenticatePath, StringComparison.Ordinal);
            var isLogin = string.Equals(path, LoginPath, StringComparison.Ordinal);
            if (!isYgg && !isLogin) return false;
            if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
            if (req.BodyText.Length > MaxBodyBytes) return false;
            var parsed = AdminCommon.ParseObject(req.BodyText);
            if (parsed == null) return false;
            if (!AdminCommon.TryString(parsed.Value, "username", out var username)) return false;
            if (username.Length == 0 || username.Length > 64) return false;

            var ban = _bans.FindActiveRow(username);
            if (ban == null) return false;

            var reason = ban.Reason.Length > 0 ? ban.Reason : "未填写原因";
            var until = ban.ExpiresAt <= 0 ? "永久" : AdminCommon.TimeText(ban.ExpiresAt);
            _ctx.Log?.Warn("拒绝登录（账号封禁）: 用户名 " + username + " 来源 " + req.RemoteIp + " 路径 " + path + " 到期 " + until);
            try
            {
                if (isYgg)
                    await req.WriteJsonAsync(new { error = "ForbiddenOperationException", errorMessage = "该账号已被封禁" }, 403);
                else
                    await req.WriteErrorAsync("ACCOUNT_BANNED", "该账号已被封禁：" + reason + "（到期：" + until + "）", 403);
            }
            catch (Exception ex)
            {
                _ctx.Log?.Error("写封禁拒绝响应失败: " + ex.Message);
            }
            return true;
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("封禁钩子异常（已按放行处理，本次未做任何拦截）: " + ex.Message);
            return false;
        }
    }

    private async Task ApiList(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var now = AdminCommon.NowSec();
        var items = _bans.Snapshot(out var expired);
        var array = new List<object>(items.Count);
        var active = 0;
        var permanent = 0;
        foreach (var ban in items)
        {
            if (BanStore.IsExpired(ban, now)) continue;
            active++;
            if (ban.ExpiresAt <= 0) permanent++;
            array.Add(new
            {
                username = ban.Username,
                reason = ban.Reason,
                bannedAt = ban.BannedAt,
                expiresAt = ban.ExpiresAt,
                remainingSec = BanStore.RemainingSec(ban, now),
                byIp = ban.ByIp,
            });
        }
        var users = new List<string>();
        var userCount = 0;
        try
        {
            var accounts = AdminCommon.Accounts(_ctx);
            if (accounts != null)
            {
                foreach (var u in accounts.ListUsers()) users.Add(u.Username);
                userCount = accounts.UserCount;
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("读取账号列表失败（下拉与总账号数按空处理）: " + ex.Message);
        }
        await req.WriteOkAsync(new { active, permanent, expired, items = array, users, userCount });
    }

    private async Task ApiAdd(ReqCtx req)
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
        var username = rawUsername.Trim();
        if (username.Length == 0 || !AdminCommon.IsValidUsername(username))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "用户名需为 3-16 位，仅允许字母、数字和下划线", 400);
            return;
        }
        var reason = "";
        if (obj.TryGetProperty("reason", out var reasonEl))
        {
            if (reasonEl.ValueKind != JsonValueKind.String)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "reason 必须是字符串（纯文本）", 400);
                return;
            }
            reason = (reasonEl.GetString() ?? "").Trim();
        }
        if (reason.Length > BanStore.MaxReasonLength)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "原因最多 " + BanStore.MaxReasonLength + " 字（当前 " + reason.Length + " 字）", 400);
            return;
        }
        if (!obj.TryGetProperty("durationMinutes", out var durationEl) || durationEl.ValueKind != JsonValueKind.Number || !durationEl.TryGetInt32(out var durationMinutes))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "durationMinutes 必须是整数（0 表示永久）", 400);
            return;
        }
        if (durationMinutes != 0 && (durationMinutes < BanStore.MinDurationMinutes || durationMinutes > BanStore.MaxDurationMinutes))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "时长必须是 0（永久）或 " + BanStore.MinDurationMinutes + ".." + BanStore.MaxDurationMinutes + " 分钟", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null || !accounts.UserExists(username))
        {
            await req.WriteErrorAsync("NOT_FOUND", "账号不存在: " + username + "（封禁只针对已有账号；保留账号是本能功能的前提）", 404);
            return;
        }
        var byIp = req.RemoteIp ?? "";
        if (!_bans.TryAdd(username, reason, durationMinutes, byIp, out var entry, out var saveError))
        {
            await req.WriteErrorAsync("INTERNAL", "保存 bans.json 失败: " + saveError, 500);
            return;
        }
        var revoked = 0;
        try
        {
            revoked = accounts.ListTokens().Count(t => string.Equals(t.Username, username, StringComparison.Ordinal));
            accounts.RevokeUserTokens(username);
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("封禁 " + username + " 后吊销令牌失败（账号已封禁，登录仍会被拦）: " + ex.Message);
        }
        var exp = entry?.ExpiresAt?.ToUnixTimeSeconds() ?? 0;
        _ctx.Log?.Info("封禁管理：封禁 " + username + "（" + (exp <= 0 ? "永久" : "到期 " + AdminCommon.TimeText(exp)) + "），同时吊销 " + revoked + " 个令牌，来源 " + byIp);
        await req.WriteOkAsync(new { banned = true, username, expiresAt = exp, revokedTokens = revoked });
    }

    private async Task ApiLift(ReqCtx req)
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
        var username = rawUsername.Trim();
        if (username.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "username 不能为空", 400);
            return;
        }
        if (!_bans.TryLift(username, out var found, out var saveError))
        {
            if (!found)
            {
                await req.WriteErrorAsync("NOT_FOUND", "该账号当前不在封禁列表中: " + username, 404);
                return;
            }
            await req.WriteErrorAsync("INTERNAL", "保存 bans.json 失败: " + saveError, 500);
            return;
        }
        _ctx.Log?.Info("封禁管理：解封 " + username);
        await req.WriteOkAsync(new { lifted = true, username });
    }

    private async Task ApiExtend(ReqCtx req)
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
        var username = rawUsername.Trim();
        if (username.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "username 不能为空", 400);
            return;
        }
        if (!obj.TryGetProperty("extraMinutes", out var extraEl) || extraEl.ValueKind != JsonValueKind.Number || !extraEl.TryGetInt32(out var extraMinutes))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "extraMinutes 必须是整数", 400);
            return;
        }
        if (extraMinutes <= 0 || extraMinutes > BanStore.MaxDurationMinutes)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "extraMinutes 必须在 1.." + BanStore.MaxDurationMinutes + " 之间", 400);
            return;
        }
        if (!_bans.TryExtend(username, extraMinutes, out var entry, out var found, out var saveError))
        {
            if (!found)
            {
                await req.WriteErrorAsync("NOT_FOUND", "该账号当前不在封禁列表中: " + username, 404);
                return;
            }
            await req.WriteErrorAsync("INTERNAL", "保存 bans.json 失败: " + saveError, 500);
            return;
        }
        var updated = entry;
        var now = AdminCommon.NowSec();
        var exp = updated?.ExpiresAt?.ToUnixTimeSeconds() ?? 0;
        _ctx.Log?.Info("封禁管理：" + username + " 的封禁延长 " + extraMinutes + " 分钟" + (exp <= 0 ? "（永久封禁，保持不变）" : "，新到期 " + AdminCommon.TimeText(exp)));
        await req.WriteOkAsync(new
        {
            extended = true,
            username = updated?.Username ?? username,
            reason = updated?.Reason ?? "",
            bannedAt = UnixOrZero(updated?.CreatedAt),
            expiresAt = exp,
            remainingSec = updated == null ? 0 : Remaining(updated, now),
            permanent = exp <= 0,
        });
    }
}
