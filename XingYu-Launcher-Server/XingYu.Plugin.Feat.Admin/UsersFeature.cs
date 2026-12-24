// UsersFeature.cs —— 用户管理（users）：/admin/users + /api/v1/admin/users/{list,create,delete,batch,export.csv}。
// 删除是不可恢复操作：单个删除 confirm 必须原样等于用户名，批量删除 confirm 必须为 DELETE（服务端自校验）。
using System.Globalization;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class UsersFeature
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    private const int MaxBatch = 200;

    private readonly IPluginContext _ctx;
    internal UsersFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("账号与访问", "/admin/users", "用户管理");
        _ctx.Page("/admin/users", "users");
        _ctx.Route("GET", "/api/v1/admin/users/list", List);
        _ctx.Route("POST", "/api/v1/admin/users/create", Create);
        _ctx.Route("POST", "/api/v1/admin/users/delete", Delete);
        _ctx.Route("POST", "/api/v1/admin/users/batch", Batch);
        _ctx.Route("GET", "/api/v1/admin/users/export.csv", ExportCsv);
    }

    private static int ClampInt(string raw, int fallback, int min, int max)
    {
        if (!int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return fallback;
        if (n < min) return min;
        return n > max ? max : n;
    }

    private static string NormSort(string raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "name" or "created" or "online" ? v : "name";
    }

    private static Dictionary<string, int> TokenCounts(IAccountStore accounts)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var t in accounts.ListTokens())
                counts[t.Username] = counts.TryGetValue(t.Username, out var c) ? c + 1 : 1;
        }
        catch { }
        return counts;
    }

    private static List<UserSummary> SortUsers(IEnumerable<UserSummary> users, string sort)
    {
        var list = users.ToList();
        if (sort == "created")
            return list.OrderByDescending(u => u.CreatedAt).ThenBy(u => u.Username, StringComparer.Ordinal).ToList();
        if (sort == "online")
            return list.OrderByDescending(u => u.Online).ThenByDescending(u => u.CreatedAt).ThenBy(u => u.Username, StringComparer.Ordinal).ToList();
        return list.OrderBy(u => u.Username, StringComparer.Ordinal).ToList();
    }

    private async Task List(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var keyword = (AdminCommon.Query(req, "q") ?? "").Trim();
        var sort = NormSort(AdminCommon.Query(req, "sort"));
        var size = ClampInt(AdminCommon.Query(req, "size"), DefaultPageSize, 1, MaxPageSize);
        var page = ClampInt(AdminCommon.Query(req, "page"), 1, 1, int.MaxValue);

        var counts = TokenCounts(accounts);
        var ordered = SortUsers(accounts.SearchUsers(keyword) ?? Array.Empty<UserSummary>(), sort);
        var total = ordered.Count;
        var pages = total == 0 ? 0 : (total + size - 1) / size;
        if (pages > 0 && page > pages) page = pages;
        if (pages == 0) page = 1;

        var items = ordered.Skip((page - 1) * size).Take(size).Select(u => new
        {
            username = u.Username,
            uuid = u.Uuid,
            createdAt = u.CreatedAt.ToUnixTimeSeconds(),
            online = u.Online,
            tokenCount = counts.TryGetValue(u.Username, out var c) ? c : 0,
        }).ToArray();

        await req.WriteOkAsync(new { items, total, page, size, pages });
    }

    private async Task Create(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "username", out var rawName))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 username", 400);
            return;
        }
        if (!AdminCommon.TryString(obj, "password", out var password))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 password", 400);
            return;
        }
        var username = rawName.Trim();
        if (!AdminCommon.IsValidUsername(username))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "用户名需为 3-16 位，仅允许字母、数字和下划线", 400);
            return;
        }
        if (!AdminCommon.IsValidPassword(password))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "密码长度需为 1-64 位", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        if (accounts.UserExists(username))
        {
            await req.WriteErrorAsync("USER_EXISTS", "用户已存在: " + username, 400);
            return;
        }
        var error = accounts.CreateUser(username, password);
        if (error != null)
        {
            if (error == "USER_EXISTS")
            {
                await req.WriteErrorAsync("USER_EXISTS", "用户已存在: " + username, 400);
                return;
            }
            if (error == "INVALID_USERNAME")
            {
                await req.WriteErrorAsync("BAD_REQUEST", "用户名需为 3-16 位，仅允许字母、数字和下划线", 400);
                return;
            }
            if (error == "INVALID_PASSWORD")
            {
                await req.WriteErrorAsync("BAD_REQUEST", "密码长度需为 1-64 位", 400);
                return;
            }
            await req.WriteErrorAsync("INTERNAL", "创建用户失败: " + error, 500);
            return;
        }
        _ctx.Log?.Info("用户管理：创建用户 " + username);
        var uuid = accounts.GetUuid(username) ?? "";
        await req.WriteOkAsync(new { created = true, username, uuid });
    }

    private async Task Delete(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "username", out var rawName))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 username", 400);
            return;
        }
        if (!AdminCommon.TryString(obj, "confirm", out var rawConfirm))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "缺少 confirm 字段：需原样输入要删除的用户名", 400);
            return;
        }
        var username = rawName.Trim();
        if (username.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "username 不能为空", 400);
            return;
        }
        if (!string.Equals(rawConfirm.Trim(), username, StringComparison.Ordinal))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "confirm 与用户名不一致，删除已取消", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        if (!accounts.TryGetUser(username, out var detail))
        {
            await req.WriteErrorAsync("NOT_FOUND", "用户不存在: " + username, 404);
            return;
        }
        var revoked = 0;
        try { revoked = accounts.ListTokens().Count(t => string.Equals(t.Username, username, StringComparison.Ordinal)); } catch { }
        if (!accounts.DeleteUser(username))
        {
            await req.WriteErrorAsync("INTERNAL", "删除用户失败（已回滚）: " + username, 500);
            return;
        }
        _ctx.Log?.Info("用户管理：删除用户 " + username + "（连带吊销 " + revoked + " 个令牌）");
        await req.WriteOkAsync(new { deleted = true, revokedTokens = revoked });
    }

    private async Task Batch(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "action", out var rawAction))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 action（kick 或 delete）", 400);
            return;
        }
        var action = rawAction.Trim().ToLowerInvariant();
        if (action != "kick" && action != "delete")
        {
            await req.WriteErrorAsync("BAD_REQUEST", "action 只能是 kick 或 delete", 400);
            return;
        }
        if (!obj.TryGetProperty("usernames", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串数组字段 usernames（元素必须是字符串）", 400);
            return;
        }
        var raw = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串数组字段 usernames（元素必须是字符串）", 400);
                return;
            }
            raw.Add(el.GetString() ?? "");
        }
        if (raw.Count == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "usernames 不能为空", 400);
            return;
        }
        if (raw.Count > MaxBatch)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "一次最多处理 " + MaxBatch + " 个用户（本次 " + raw.Count + " 个）", 400);
            return;
        }
        if (action == "delete" && (!AdminCommon.TryString(obj, "confirm", out var rawConfirm) || !string.Equals(rawConfirm.Trim(), "DELETE", StringComparison.Ordinal)))
        {
            await req.WriteErrorAsync("CONFIRM_MISMATCH", "批量删除必须传 {\"confirm\":\"DELETE\"}", 400);
            return;
        }
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failed = new List<string>();
        var affected = 0;
        var revoked = 0;
        foreach (var name in raw)
        {
            var username = (name ?? "").Trim();
            if (username.Length == 0) { failed.Add(name ?? ""); continue; }
            if (!seen.Add(username)) continue;
            if (!accounts.UserExists(username)) { failed.Add(username); continue; }
            if (action == "kick")
            {
                try { revoked += accounts.ListTokens().Count(t => string.Equals(t.Username, username, StringComparison.Ordinal)); } catch { }
                accounts.RevokeUserTokens(username);
                affected++;
                continue;
            }
            if (!accounts.DeleteUser(username)) { failed.Add(username); continue; }
            affected++;
        }
        _ctx.Log?.Info("用户管理：批量 " + action + " 影响 " + affected + " 个用户（吊销 " + revoked + " 个令牌，失败 " + failed.Count + " 个）");
        await req.WriteOkAsync(new { action, affected, revokedTokens = revoked, failed });
    }

    private async Task ExportCsv(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        var keyword = (AdminCommon.Query(req, "q") ?? "").Trim();
        var counts = TokenCounts(accounts);
        var users = accounts.SearchUsers(keyword) ?? Array.Empty<UserSummary>();
        var sb = new StringBuilder(16 * 1024);
        sb.Append("用户名,UUID,创建时间,在线,令牌数\r\n");
        foreach (var u in users.OrderBy(x => x.Username, StringComparer.Ordinal))
        {
            sb.Append(AdminCommon.Csv(u.Username)).Append(',')
              .Append(AdminCommon.Csv(u.Uuid)).Append(',')
              .Append(AdminCommon.Csv(AdminCommon.TimeText(u.CreatedAt.ToUnixTimeSeconds()))).Append(',')
              .Append(u.Online ? "是" : "否").Append(',')
              .Append(counts.TryGetValue(u.Username, out var c) ? c : 0).Append("\r\n");
        }
        var name = "xyl-users-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv";
        req.SetHeader("Content-Disposition", "attachment; filename=\"" + name + "\"");
        await req.WriteTextAsync(sb.ToString(), 200, "text/csv; charset=utf-8");
    }
}
