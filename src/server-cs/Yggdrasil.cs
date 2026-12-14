// Yggdrasil.cs —— Yggdrasil / authlib-injector 外置登录 API
// 职责：实现 docs/API.md 第 8 节全部端点，路径均在根路径（无 /api/v1 前缀），
// 响应是 Yggdrasil 原生 JSON（不套 {ok,data} 信封），204 表示"无结果/成功无正文"。
// 与 /api/v1/auth/* 共用同一套账号库与令牌表（界面登录的 token 可直接当 --accessToken）。
// 行为逐条对齐 src/server/yggdrasil.cpp。
using System.Text.Json;

namespace Xyl;

internal sealed class Yggdrasil
{
    /// <summary>Yggdrasil 全部端点统一挂在此前缀下（根路径留给面板）。</summary>
    private const string RoutePrefix = "/api/yggdrasil";
    private const string ProfilePrefix = "/sessionserver/session/minecraft/profile/";
    /// <summary>进服会话有效期（秒）。</summary>
    private const int SessionTtlSeconds = 30;
    /// <summary>/api/profiles/minecraft 单次最多查询的名字数。</summary>
    private const int MaxProfileQuery = 10;

    private Accounts _accounts = null!;
    private readonly object _lock = new();
    private readonly Dictionary<string, (string? Profile, long ExpiresAt)> _sessions = new(StringComparer.Ordinal);

    internal void Bind(Accounts accounts) => _accounts = accounts;

    // ------------------------------ 路由 ------------------------------

    /// <summary>命中 Yggdrasil 路径返回 true（响应已写完）；否则 false 交给上层继续分发。</summary>
    internal async Task<bool> TryHandle(HttpContext ctx, string path, string method)
    {
        // 只在 /api/yggdrasil 前缀下生效（避免 /api/yggdrasilXXX 被误匹配）
        if (!path.StartsWith(RoutePrefix, StringComparison.Ordinal)) return false;
        var rest = path[RoutePrefix.Length..];
        if (rest.Length > 0 && rest[0] != '/') return false;

        // 元数据：/api/yggdrasil 与 /api/yggdrasil/ 都要支持
        // （authlib-injector 的 base 是带尾斜杠的 http://host:port/api/yggdrasil/）
        if (rest.Length == 0 || rest == "/")
        {
            await Metadata(ctx, method);
            return true;
        }

        switch (rest)
        {
            case "/authserver/authenticate": await Authenticate(ctx, method); return true;
            case "/authserver/refresh": await Refresh(ctx, method); return true;
            case "/authserver/validate": await Validate(ctx, method); return true;
            case "/authserver/invalidate": await Invalidate(ctx, method); return true;
            case "/authserver/signout": await Signout(ctx, method); return true;
            case "/sessionserver/session/minecraft/join": await Join(ctx, method); return true;
            case "/sessionserver/session/minecraft/hasJoined": await HasJoined(ctx, method); return true;
            case "/api/profiles/minecraft": await ProfilesByNames(ctx, method); return true;
        }
        if (rest.StartsWith(ProfilePrefix, StringComparison.Ordinal))
        {
            var uuid = rest[ProfilePrefix.Length..];
            // 只接受单段 UUID；带多余路径的按"角色不存在"处理
            if (uuid.Contains('/')) await Resp.NoContent(ctx);
            else await Profile(ctx, method, uuid);
            return true;
        }
        return false;
    }

    // ------------------------------ 1) 元数据 ------------------------------

    private static async Task Metadata(HttpContext ctx, string method)
    {
        if (method != "GET") { await MethodNotAllowed(ctx, method); return; }
        // feature.non_email_login=true：允许用角色名（非邮箱）登录——本项目账号即角色名。
        // 不输出 signaturePublickey（不做属性签名，规范允许省略）。
        const string body = "{\"meta\":{\"serverName\":\"XYL\",\"implementationName\":\"xyl-server\"," +
                            "\"implementationVersion\":\"0.1.0\",\"feature.non_email_login\":true}," +
                            "\"skinDomains\":[\"*\"]}";
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 2) authenticate ------------------------------

    private async Task Authenticate(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !Program.TryParseObject(body, out var root)) { await IllegalArgument(ctx, "请求体不是合法 JSON 对象"); return; }
        if (!Program.TryString(root, "username", out var username) ||
            !Program.TryString(root, "password", out var password))
            { await IllegalArgument(ctx, "缺少字符串字段 username 或 password"); return; }

        var clientToken = Program.TryString(root, "clientToken", out var ct) && ct.Length > 0 ? ct : null;
        var requestUser = root.TryGetProperty("requestUser", out var ru) && ru.ValueKind == JsonValueKind.True;

        // agent 字段仅作兼容接收（不区分 Minecraft/Scrolls）
        var lr = _accounts.Login(username, password);
        if (!lr.Ok)
        {
            if (lr.BadCredentials || lr.BadRequest) { await InvalidCredentials(ctx); return; }
            { await Raw(ctx, 500, ErrorBody("InternalServerError",
                lr.Message.Length == 0 ? "服务端内部错误" : lr.Message)); return; }
        }

        var token = clientToken ?? Convert.ToHexStringLower(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        await Raw(ctx, 200, TokenPayload(lr.Username, lr.Token, token, withAvailableProfiles: true, withUser: requestUser));
    }

    // ------------------------------ 3) refresh ------------------------------

    private async Task Refresh(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !Program.TryParseObject(body, out var root)) { await IllegalArgument(ctx, "请求体不是合法 JSON 对象"); return; }
        if (!Program.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0)
            { await IllegalArgument(ctx, "缺少字符串字段 accessToken"); return; }

        var clientToken = Program.TryString(root, "clientToken", out var ct) && ct.Length > 0 ? ct : null;
        var requestUser = root.TryGetProperty("requestUser", out var ru) && ru.ValueKind == JsonValueKind.True;

        if (!_accounts.Lookup(accessToken, out var old)) { await InvalidToken(ctx); return; }
        if (!_accounts.IssueTokenFor(old.Username, out var newToken, out _)) { await InvalidToken(ctx); return; }
        _accounts.Logout(accessToken);   // 旧令牌吊销

        var token = clientToken ?? Convert.ToHexStringLower(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        await Raw(ctx, 200, TokenPayload(old.Username, newToken, token, withAvailableProfiles: false, withUser: requestUser));
    }

    // ------------------------------ 4) validate / invalidate / signout ------------------------------

    private async Task Validate(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !Program.TryParseObject(body, out var root)) { await IllegalArgument(ctx, "请求体不是合法 JSON 对象"); return; }
        if (!Program.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0)
            { await IllegalArgument(ctx, "缺少字符串字段 accessToken"); return; }
        if (!_accounts.Lookup(accessToken, out _)) { await InvalidToken(ctx); return; }
        await Resp.NoContent(ctx);
    }

    private async Task Invalidate(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        // 规范：invalidate 恒 204，无论令牌是否存在
        var body = await Resp.ReadBody(ctx);
        if (body is not null && Program.TryParseObject(body, out var root) &&
            Program.TryString(root, "accessToken", out var accessToken) && accessToken.Length > 0)
        {
            _accounts.Logout(accessToken);
        }
        await Resp.NoContent(ctx);
    }

    private async Task Signout(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !Program.TryParseObject(body, out var root)) { await IllegalArgument(ctx, "请求体不是合法 JSON 对象"); return; }
        if (!Program.TryString(root, "username", out var username) ||
            !Program.TryString(root, "password", out var password))
            { await IllegalArgument(ctx, "缺少字符串字段 username 或 password"); return; }
        if (!_accounts.VerifyCredentials(username, password)) { await InvalidCredentials(ctx); return; }
        _accounts.RevokeAllForUser(username);
        await Resp.NoContent(ctx);
    }

    // ------------------------------ 5) profile ------------------------------

    private async Task Profile(HttpContext ctx, string method, string uuid)
    {
        if (method != "GET") { await MethodNotAllowed(ctx, method); return; }
        // unsigned 参数无需处理：从不签名属性（properties 恒为 []）
        if (_accounts is null || !_accounts.FindUsernameByUuid(uuid, out var username))
        {
            // 规范：角色不存在返回 204（不是 404）
            await Resp.NoContent(ctx);
            return;
        }
        await Raw(ctx, 200, ProfileJson(username));
    }

    // ------------------------------ 6) join / hasJoined ------------------------------

    private async Task Join(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        if (body is null || !Program.TryParseObject(body, out var root)) { await IllegalArgument(ctx, "请求体不是合法 JSON 对象"); return; }
        if (!Program.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0 ||
            !Program.TryString(root, "selectedProfile", out var selectedProfile) || selectedProfile.Length == 0 ||
            !Program.TryString(root, "serverId", out var serverId) || serverId.Length == 0)
            { await IllegalArgument(ctx, "缺少 accessToken / selectedProfile / serverId"); return; }

        if (!_accounts.Lookup(accessToken, out var info)) { await InvalidToken(ctx); return; }
        if (Accounts.StripDashes(selectedProfile) != Accounts.StripDashes(info.Uuid)) { await InvalidToken(ctx); return; }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            PurgeSessionsLocked(now);
            _sessions[serverId] = (Accounts.StripDashes(info.Uuid), now + SessionTtlSeconds);
        }
        await Resp.NoContent(ctx);
    }

    private async Task HasJoined(HttpContext ctx, string method)
    {
        if (method != "GET") { await MethodNotAllowed(ctx, method); return; }
        var username = ctx.Request.Query["username"].ToString();
        var serverId = ctx.Request.Query["serverId"].ToString();
        // ip 参数仅按规范接收，不做绑定校验（本机联调场景下客户端与服务端同机）
        if (username.Length == 0 || serverId.Length == 0)
        {
            await Resp.NoContent(ctx);
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (string? Profile, long ExpiresAt) found = (null, 0);
        lock (_lock)
        {
            PurgeSessionsLocked(now);
            if (_sessions.Remove(serverId, out var s)) found = s;   // 一次性使用
        }
        if (found.Profile is null ||
            found.Profile != Accounts.StripDashes(Accounts.OfflineUuid(username)))
        {
            await Resp.NoContent(ctx);
            return;
        }
        await Raw(ctx, 200, ProfileJson(username));
    }

    // ------------------------------ 7) profiles/minecraft ------------------------------

    private async Task ProfilesByNames(HttpContext ctx, string method)
    {
        if (method != "POST") { await MethodNotAllowed(ctx, method); return; }
        var body = await Resp.ReadBody(ctx);
        JsonDocument? doc = null;
        try
        {
            if (body is not null) doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            doc = null;
        }
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            doc?.Dispose();
            { await IllegalArgument(ctx, "请求体必须是字符串数组"); return; }
        }
        using (doc)
        {
            if (doc.RootElement.GetArrayLength() > MaxProfileQuery)
                { await IllegalArgument(ctx, "一次最多查询 10 个名字"); return; }

            var items = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.String) items.Add(e.GetString() ?? "");
            }
            var existing = items.Where(n => n.Length > 0 && _accounts.UserExists(n)).ToList();
            var payload = Json.Serialize(existing.Select(n => new
            {
                id = Accounts.StripDashes(Accounts.OfflineUuid(n)),
                name = n,
            }));
            await Raw(ctx, 200, payload);
        }
    }

    // ------------------------------ 输出工具 ------------------------------

    private static string ProfileJson(string name)
    {
        var id = Accounts.StripDashes(Accounts.OfflineUuid(name));
        // 有皮肤时才输出 textures 属性；没有则保持 properties 为空数组（与旧行为完全一致）
        var textures = SkinStore.TexturesProperty(name);
        if (textures is null)
        {
            return Json.Serialize(new
            {
                id,
                name,
                properties = Array.Empty<object>(),
            });
        }
        // 手工拼接：textures 已是 base64（只含 A-Za-z0-9+/=），且不输出 signature 字段
        // （本项目不对属性签名，Yggdrasil 规范允许省略 signature）。
        return "{\"id\":\"" + id + "\",\"name\":" + Json.Serialize(name) +
               ",\"properties\":[{\"name\":\"textures\",\"value\":\"" + textures + "\"}]}";
    }

    private static string TokenPayload(string username, string accessToken, string clientToken,
        bool withAvailableProfiles, bool withUser)
    {
        var id = Accounts.StripDashes(Accounts.OfflineUuid(username));
        var profile = Json.Serialize(new { id, name = username });
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"accessToken\":").Append(Json.Serialize(accessToken));
        sb.Append(",\"clientToken\":").Append(Json.Serialize(clientToken));
        if (withAvailableProfiles) sb.Append(",\"availableProfiles\":[").Append(profile).Append(']');
        sb.Append(",\"selectedProfile\":").Append(profile);
        if (withUser) sb.Append(",\"user\":{\"id\":\"").Append(id).Append("\",\"properties\":[]}");
        sb.Append('}');
        return sb.ToString();
    }

    private static string ErrorBody(string error, string message) =>
        Json.Serialize(new { error, errorMessage = message });

    private static Task Raw(HttpContext ctx, int status, string body) => Resp.Json(ctx, status, body);

    private static Task InvalidToken(HttpContext ctx) =>
        Raw(ctx, 403, ErrorBody("ForbiddenOperationException", "Invalid token."));

    private static Task InvalidCredentials(HttpContext ctx) =>
        Raw(ctx, 403, ErrorBody("ForbiddenOperationException", "Invalid credentials. Invalid username or password."));

    private static Task IllegalArgument(HttpContext ctx, string message) =>
        Raw(ctx, 400, ErrorBody("IllegalArgumentException", message));

    private static Task MethodNotAllowed(HttpContext ctx, string method) =>
        Raw(ctx, 405, ErrorBody("MethodNotAllowedException", $"不支持的请求方法: {method}"));

    private void PurgeSessionsLocked(long now)
    {
        foreach (var key in _sessions.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList())
        {
            _sessions.Remove(key);
        }
    }
}
