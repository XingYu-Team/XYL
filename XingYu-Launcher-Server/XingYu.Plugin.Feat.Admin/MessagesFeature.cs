// MessagesFeature.cs —— 站内信（messages）：管理端发送/删除/列表 + 玩家端 /api/v1/messages 读与标已读。
// 玩家侧用户名只从 Bearer 令牌推导；{id} 标记已读必须同时命中 id 与收件人，命中不了统一 404。
using System.Globalization;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class MessagesFeature
{
    private const string AdminPagePath = "/admin/messages";
    private const string UserPagePath = "/user/messages";
    private const int MaxBroadcast = 500;
    private const int DefaultListLimit = 100;
    private const int MaxListLimit = 200;

    private readonly IPluginContext _ctx;
    private readonly MessagesStore _store;

    internal MessagesFeature(IPluginContext ctx, MessagesStore store)
    {
        _ctx = ctx;
        _store = store;
    }

    internal void Register()
    {
        _ = _store.Snapshot();
        _ctx.Nav("账号与访问", AdminPagePath, "站内信");
        _ctx.Nav("账号与访问", UserPagePath, "我的消息");
        _ctx.Page(AdminPagePath, "messages-admin");
        _ctx.Page(UserPagePath, "messages-user");
        _ctx.Route("GET", "/api/v1/admin/messages", AdminList);
        _ctx.Route("POST", "/api/v1/admin/messages/send", AdminSend);
        _ctx.Route("POST", "/api/v1/admin/messages/delete", AdminDelete);
        _ctx.Route("GET", "/api/v1/messages", UserList);
        _ctx.Route("POST", "/api/v1/messages/read", UserRead);
    }

    private static long TodayStart()
    {
        var now = DateTimeOffset.Now;
        return new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).ToUnixTimeSeconds();
    }

    private async Task AdminList(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var limit = DefaultListLimit;
        var rawLimit = AdminCommon.Query(req, "limit");
        if (rawLimit.Length > 0 && int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            limit = Math.Clamp(parsed, 1, MaxListLimit);
        var todayStart = TodayStart();
        var all = _store.Snapshot();
        var total = all.Count;
        var unread = all.Count(m => m.Unread);
        var today = all.Count(m => m.CreatedAt >= todayStart);
        var items = all.Take(limit).Select(m => new
        {
            id = m.Id,
            to = m.To,
            title = m.Title,
            createdAt = m.CreatedAt,
            readAt = m.ReadAt,
            hasBody = m.Body.Length > 0,
        }).ToArray();
        var accounts = 0;
        try
        {
            var store = AdminCommon.Accounts(_ctx);
            if (store != null) accounts = store.ListUsers().Count;
        }
        catch { }
        await req.WriteOkAsync(new { total, unread, today, limit, accounts, items });
    }

    private async Task AdminSend(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "title", out var rawTitle))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 title", 400);
            return;
        }
        if (!AdminCommon.TryString(obj, "body", out var rawBody))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 body（无正文时传空串）", 400);
            return;
        }
        var title = MessagesStore.Clean(rawTitle, false).Trim();
        if (title.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "标题不能为空", 400);
            return;
        }
        if (title.Length > MessagesStore.MaxTitleLength)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "标题最多 " + MessagesStore.MaxTitleLength + " 字（当前 " + title.Length + " 字）", 400);
            return;
        }
        var body = MessagesStore.Clean(rawBody, true).Trim();
        if (body.Length > MessagesStore.MaxBodyLength)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "正文最多 " + MessagesStore.MaxBodyLength + " 字（当前 " + body.Length + " 字）", 400);
            return;
        }
        var broadcast = false;
        if (obj.TryGetProperty("all", out var allEl))
        {
            if (allEl.ValueKind == JsonValueKind.True) broadcast = true;
            else if (allEl.ValueKind == JsonValueKind.False) broadcast = false;
            else
            {
                await req.WriteErrorAsync("BAD_REQUEST", "all 必须是布尔值", 400);
                return;
            }
        }

        var accounts = AdminCommon.Accounts(_ctx);
        if (accounts == null)
        {
            await req.WriteErrorAsync("INTERNAL", "账号服务不可用", 500);
            return;
        }
        string[] targets;
        if (broadcast)
        {
            var users = accounts.ListUsers().Select(u => u.Username).ToArray();
            if (users.Length == 0)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "当前没有任何账号，无法群发", 400);
                return;
            }
            if (users.Length > MaxBroadcast)
            {
                await req.WriteErrorAsync("TOO_MANY", "群发账号过多（" + users.Length + " 个，上限 " + MaxBroadcast + " 个），请改为定向发送", 400);
                return;
            }
            targets = users;
        }
        else
        {
            if (!AdminCommon.TryString(obj, "to", out var rawTo))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 to（群发请传 all:true）", 400);
                return;
            }
            var to = rawTo.Trim();
            if (to.Length == 0)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "收件人用户名不能为空", 400);
                return;
            }
            if (to.Length > 64)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "收件人用户名过长", 400);
                return;
            }
            if (!accounts.UserExists(to))
            {
                await req.WriteErrorAsync("NOT_FOUND", "账号不存在: " + to, 404);
                return;
            }
            targets = new[] { to };
        }

        var outcome = _store.Send(targets, title, body, AdminCommon.NowSec());
        if (outcome.FailCode.Length > 0)
        {
            var status = outcome.FailCode == "LIMIT_REACHED" ? 400 : 500;
            await req.WriteErrorAsync(outcome.FailCode, outcome.FailMessage, status);
            return;
        }
        var targetText = targets.Length == 1 ? targets[0] : "群发（" + targets.Length + " 个账号）";
        _ctx.Log?.Info("管理台发送站内信: " + targetText + "，sent=" + outcome.Sent + "，skipped=" + outcome.Skipped);
        await req.WriteOkAsync(new { sent = outcome.Sent, skipped = outcome.Skipped });
    }

    private async Task AdminDelete(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        if (!AdminCommon.TryString(root.Value, "id", out var rawId) || rawId.Trim().Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 id", 400);
            return;
        }
        var id = rawId.Trim();
        var outcome = _store.Delete(id);
        if (outcome.NotFound)
        {
            await req.WriteErrorAsync("NOT_FOUND", "站内信不存在: " + id, 404);
            return;
        }
        if (outcome.FailMessage.Length > 0)
        {
            await req.WriteErrorAsync("STORE_FAILED", outcome.FailMessage, 500);
            return;
        }
        _ctx.Log?.Info("管理台删除站内信: " + id);
        await req.WriteOkAsync(new { deleted = true });
    }

    private async Task UserList(ReqCtx req)
    {
        var me = AdminCommon.ResolveUser(req, _ctx);
        if (me == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录", 401);
            return;
        }
        var mine = _store.Snapshot().Where(m => string.Equals(m.To, me.Username, StringComparison.Ordinal)).ToList();
        var items = mine.Select(m => new
        {
            id = m.Id,
            title = m.Title,
            body = m.Body,
            createdAt = m.CreatedAt,
            readAt = m.ReadAt,
        }).ToArray();
        await req.WriteOkAsync(new
        {
            username = me.Username,
            unread = mine.Count(m => m.Unread),
            total = mine.Count,
            items,
        });
    }

    private async Task UserRead(ReqCtx req)
    {
        var me = AdminCommon.ResolveUser(req, _ctx);
        if (me == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录", 401);
            return;
        }
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        var markAll = false;
        if (obj.TryGetProperty("all", out var allEl))
        {
            if (allEl.ValueKind == JsonValueKind.True) markAll = true;
            else if (allEl.ValueKind == JsonValueKind.False) markAll = false;
            else
            {
                await req.WriteErrorAsync("BAD_REQUEST", "all 必须是布尔值", 400);
                return;
            }
        }
        var id = "";
        if (AdminCommon.TryString(obj, "id", out var rawId)) id = rawId.Trim();
        if (!markAll && id.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 id（全部标记已读请传 all:true）", 400);
            return;
        }
        var outcome = _store.MarkRead(me.Username, id, markAll, AdminCommon.NowSec());
        if (outcome.NotFound)
        {
            await req.WriteErrorAsync("NOT_FOUND", "消息不存在", 404);
            return;
        }
        if (outcome.FailMessage.Length > 0)
        {
            await req.WriteErrorAsync("STORE_FAILED", outcome.FailMessage, 500);
            return;
        }
        await req.WriteOkAsync(new { marked = outcome.Marked });
    }
}
