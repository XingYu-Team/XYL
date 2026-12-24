// YggdrasilRoutes.cs —— Yggdrasil / authlib-injector 外置登录 API（platform·yggdrasil，A 级冻结）
// 对齐旧 Yggdrasil.cs：/api/yggdrasil/* 全部端点；原生 JSON 不套信封；204 语义按 03 §1.3；
// profile 不存在 204、hasJoined 无结果 204；账号库与令牌表与 /api/v1/auth/* 完全共享。
// 注意：/profile/{uuid} 为路径参数端点，ROUTE 表是精确匹配，故由 Pre 钩子处理（见 TryHandlePreAsync）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal sealed class YggdrasilRoutes
{
    private const string RoutePrefix = "/api/yggdrasil";
    private const string ProfilePrefix = "/sessionserver/session/minecraft/profile/";
    private const int SessionTtlSeconds = 30;
    private const int MaxProfileQuery = 10;

    private readonly AccountsCore _accounts;
    private readonly SkinStoreCore _skins;
    private readonly string _implementationVersion;

    private readonly object _lock = new();
    private readonly Dictionary<string, (string Profile, long ExpiresAt)> _sessions = new(StringComparer.Ordinal);

    /// <summary>已知精确端点 → 允许的方法（Pre 钩子据此对错方法返回 405，与旧 TryHandle 一致）。</summary>
    private static readonly Dictionary<string, string> ExactMethods = new(StringComparer.Ordinal)
    {
        ["/authserver/authenticate"] = "POST",
        ["/authserver/refresh"] = "POST",
        ["/authserver/validate"] = "POST",
        ["/authserver/invalidate"] = "POST",
        ["/authserver/signout"] = "POST",
        ["/sessionserver/session/minecraft/join"] = "POST",
        ["/sessionserver/session/minecraft/hasJoined"] = "GET",
        ["/api/profiles/minecraft"] = "POST",
    };

    public YggdrasilRoutes(AccountsCore accounts, SkinStoreCore skins, IAppConfig config)
    {
        _accounts = accounts;
        _skins = skins;
        _implementationVersion = string.IsNullOrEmpty(config?.Version) ? "0.2.0" : config.Version;
    }

    // ------------------------------ 路由登记（精确端点） ------------------------------

    public void Register(IPluginContext ctx)
    {
        ctx.Route("GET", "/api/yggdrasil", Metadata);
        ctx.Route("GET", "/api/yggdrasil/", Metadata);
        ctx.Route("POST", "/api/yggdrasil/authserver/authenticate", Authenticate);
        ctx.Route("POST", "/api/yggdrasil/authserver/refresh", Refresh);
        ctx.Route("POST", "/api/yggdrasil/authserver/validate", Validate);
        ctx.Route("POST", "/api/yggdrasil/authserver/invalidate", Invalidate);
        ctx.Route("POST", "/api/yggdrasil/authserver/signout", Signout);
        ctx.Route("POST", "/api/yggdrasil/sessionserver/session/minecraft/join", Join);
        ctx.Route("GET", "/api/yggdrasil/sessionserver/session/minecraft/hasJoined", HasJoined);
        ctx.Route("POST", "/api/yggdrasil/api/profiles/minecraft", ProfilesByNames);
    }

    /// <summary>
    /// Pre 钩子：处理路径参数端点 /profile/{uuid}，以及已知端点的错误方法（405）；
    /// 其它情况返回 false 交给精确路由表 / 404。只在 /api/yggdrasil 前缀下生效（含边界校验）。
    /// </summary>
    public async Task<bool> TryHandlePreAsync(ReqCtx req)
    {
        var path = req.Path ?? "";
        if (path == RoutePrefix || path == RoutePrefix + "/")
        {
            if (req.Method != "GET")
            {
                await MethodNotAllowed(req, req.Method);
                return true;
            }
            return false;
        }
        if (!path.StartsWith(RoutePrefix + "/", StringComparison.Ordinal)) return false;

        var rest = path[(RoutePrefix.Length)..];
        if (rest.StartsWith(ProfilePrefix, StringComparison.Ordinal))
        {
            var uuid = rest[ProfilePrefix.Length..];
            if (uuid.IndexOf('/') >= 0)
            {
                // 带多余路径的按“角色不存在”处理（旧语义）
                await req.WriteEmptyAsync(204);
                return true;
            }
            await Profile(req, uuid);
            return true;
        }
        if (ExactMethods.TryGetValue(rest, out var expected) && req.Method != expected)
        {
            await MethodNotAllowed(req, req.Method);
            return true;
        }
        return false;
    }

    // ------------------------------ 1) 元数据 ------------------------------

    private async Task Metadata(ReqCtx req)
    {
        var meta = new Dictionary<string, object>
        {
            ["serverName"] = "XYL",
            ["implementationName"] = "xyl-server",
            ["implementationVersion"] = _implementationVersion,
            ["feature.non_email_login"] = true,
        };
        await req.WriteJsonAsync(new Dictionary<string, object>
        {
            ["meta"] = meta,
            ["skinDomains"] = new[] { "*" },
        });
    }

    // ------------------------------ 2) authenticate ------------------------------

    private async Task Authenticate(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await IllegalArgument(req, "请求体不是合法 JSON 对象");
            return;
        }
        if (!HttpJson.TryString(root, "username", out var username) ||
            !HttpJson.TryString(root, "password", out var password))
        {
            await IllegalArgument(req, "缺少字符串字段 username 或 password");
            return;
        }

        var clientToken = HttpJson.TryString(root, "clientToken", out var ct) && ct.Length > 0 ? ct : null;
        var requestUser = HttpJson.TryTrue(root, "requestUser");

        var lr = _accounts.Login(username, password);
        if (!lr.Ok)
        {
            if (lr.BadCredentials || lr.BadRequest) { await InvalidCredentials(req); return; }
            await Raw(req, 500, ErrorBody("InternalServerError",
                lr.Message.Length == 0 ? "服务端内部错误" : lr.Message));
            return;
        }

        var token = clientToken ?? NewClientToken();
        await Raw(req, 200, TokenPayload(lr.Username, lr.Token, token,
            withAvailableProfiles: true, withUser: requestUser));
    }

    // ------------------------------ 3) refresh ------------------------------

    private async Task Refresh(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await IllegalArgument(req, "请求体不是合法 JSON 对象");
            return;
        }
        if (!HttpJson.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0)
        {
            await IllegalArgument(req, "缺少字符串字段 accessToken");
            return;
        }

        var clientToken = HttpJson.TryString(root, "clientToken", out var ct) && ct.Length > 0 ? ct : null;
        var requestUser = HttpJson.TryTrue(root, "requestUser");

        if (!_accounts.Lookup(accessToken, out var old)) { await InvalidToken(req); return; }
        if (!_accounts.IssueTokenFor(old.Username, out var newToken, out _)) { await InvalidToken(req); return; }
        _accounts.Logout(accessToken);   // 旧令牌吊销

        var token = clientToken ?? NewClientToken();
        await Raw(req, 200, TokenPayload(old.Username, newToken, token,
            withAvailableProfiles: false, withUser: requestUser));
    }

    private static string NewClientToken() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    // ------------------------------ 4) validate / invalidate / signout ------------------------------

    private async Task Validate(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await IllegalArgument(req, "请求体不是合法 JSON 对象");
            return;
        }
        if (!HttpJson.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0)
        {
            await IllegalArgument(req, "缺少字符串字段 accessToken");
            return;
        }
        if (!_accounts.Lookup(accessToken, out _)) { await InvalidToken(req); return; }
        await req.WriteEmptyAsync(204);
    }

    private async Task Invalidate(ReqCtx req)
    {
        // 规范：invalidate 恒 204，无论令牌是否存在；请求体非法也不报错
        if (HttpJson.TryParseObject(req.BodyText, out var root) &&
            HttpJson.TryString(root, "accessToken", out var accessToken) && accessToken.Length > 0)
        {
            _accounts.Logout(accessToken);
        }
        await req.WriteEmptyAsync(204);
    }

    private async Task Signout(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await IllegalArgument(req, "请求体不是合法 JSON 对象");
            return;
        }
        if (!HttpJson.TryString(root, "username", out var username) ||
            !HttpJson.TryString(root, "password", out var password))
        {
            await IllegalArgument(req, "缺少字符串字段 username 或 password");
            return;
        }
        if (!_accounts.VerifyCredentials(username, password)) { await InvalidCredentials(req); return; }
        _accounts.RevokeAllForUser(username);
        await req.WriteEmptyAsync(204);
    }

    // ------------------------------ 5) profile ------------------------------

    private async Task Profile(ReqCtx req, string uuid)
    {
        if (req.Method != "GET") { await MethodNotAllowed(req, req.Method); return; }
        if (!_accounts.FindUsernameByUuid(uuid, out var username))
        {
            // 规范：角色不存在返回 204（不是 404）
            await req.WriteEmptyAsync(204);
            return;
        }
        await Raw(req, 200, ProfileJson(username));
    }

    // ------------------------------ 6) join / hasJoined ------------------------------

    private async Task Join(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await IllegalArgument(req, "请求体不是合法 JSON 对象");
            return;
        }
        if (!HttpJson.TryString(root, "accessToken", out var accessToken) || accessToken.Length == 0 ||
            !HttpJson.TryString(root, "selectedProfile", out var selectedProfile) || selectedProfile.Length == 0 ||
            !HttpJson.TryString(root, "serverId", out var serverId) || serverId.Length == 0)
        {
            await IllegalArgument(req, "缺少 accessToken / selectedProfile / serverId");
            return;
        }

        if (!_accounts.Lookup(accessToken, out var info)) { await InvalidToken(req); return; }
        if (AccountsCore.StripDashes(selectedProfile) != AccountsCore.StripDashes(info.Uuid))
        {
            await InvalidToken(req);
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            PurgeSessionsLocked(now);
            _sessions[serverId] = (AccountsCore.StripDashes(info.Uuid), now + SessionTtlSeconds);
        }
        await req.WriteEmptyAsync(204);
    }

    private async Task HasJoined(ReqCtx req)
    {
        var username = QueryValue(req, "username");
        var serverId = QueryValue(req, "serverId");
        // ip 参数仅按规范接收，不做绑定校验（旧语义）
        if (username.Length == 0 || serverId.Length == 0)
        {
            await req.WriteEmptyAsync(204);
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var found = (Profile: (string)null, ExpiresAt: 0L);
        lock (_lock)
        {
            PurgeSessionsLocked(now);
            if (_sessions.Remove(serverId, out var s)) found = s;   // 一次性使用
        }
        if (found.Profile is null ||
            found.Profile != AccountsCore.StripDashes(AccountsCore.OfflineUuid(username)))
        {
            await req.WriteEmptyAsync(204);
            return;
        }
        await Raw(req, 200, ProfileJson(username));
    }

    // ------------------------------ 7) profiles/minecraft ------------------------------

    private async Task ProfilesByNames(ReqCtx req)
    {
        System.Text.Json.JsonDocument doc = null;
        try
        {
            if (!string.IsNullOrEmpty(req.BodyText)) doc = System.Text.Json.JsonDocument.Parse(req.BodyText);
        }
        catch (System.Text.Json.JsonException)
        {
            doc = null;
        }
        if (doc is null || doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            doc?.Dispose();
            await IllegalArgument(req, "请求体必须是字符串数组");
            return;
        }
        using (doc)
        {
            if (doc.RootElement.GetArrayLength() > MaxProfileQuery)
            {
                await IllegalArgument(req, "一次最多查询 10 个名字");
                return;
            }
            var items = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind == System.Text.Json.JsonValueKind.String) items.Add(e.GetString() ?? "");
            }
            var existing = items.Where(n => n.Length > 0 && _accounts.UserExists(n)).ToList();
            var payload = existing.Select(n => new
            {
                id = AccountsCore.StripDashes(AccountsCore.OfflineUuid(n)),
                name = n,
            }).ToList();
            await Raw(req, 200, payload);
        }
    }

    // ------------------------------ 输出工具 ------------------------------

    private object ProfileJson(string name)
    {
        var id = AccountsCore.StripDashes(AccountsCore.OfflineUuid(name));
        // 有皮肤时才输出 textures 属性；没有则保持 properties 为空数组（与旧行为完全一致）
        var textures = _skins.TexturesProperty(name);
        if (textures is null)
        {
            return new
            {
                id,
                name,
                properties = Array.Empty<object>(),
            };
        }
        // 不对属性签名，因此不带 signature 字段（Yggdrasil 规范允许省略）
        return new
        {
            id,
            name,
            properties = new object[]
            {
                new { name = "textures", value = textures },
            },
        };
    }

    private static Dictionary<string, object> TokenPayload(string username, string accessToken, string clientToken,
        bool withAvailableProfiles, bool withUser)
    {
        var id = AccountsCore.StripDashes(AccountsCore.OfflineUuid(username));
        var profile = new Dictionary<string, object> { ["id"] = id, ["name"] = username };
        var d = new Dictionary<string, object>
        {
            ["accessToken"] = accessToken,
            ["clientToken"] = clientToken,
        };
        if (withAvailableProfiles) d["availableProfiles"] = new[] { profile };
        d["selectedProfile"] = profile;
        if (withUser) d["user"] = new Dictionary<string, object> { ["id"] = id, ["properties"] = Array.Empty<object>() };
        return d;
    }

    private static string ErrorBody(string error, string message) =>
        System.Text.Json.JsonSerializer.Serialize(new { error, errorMessage = message });

    private static Task Raw(ReqCtx req, int status, object body) => req.WriteJsonAsync(body, status);

    private static async Task Raw(ReqCtx req, int status, string json)
    {
        await req.WriteTextAsync(json, status, ReqCtx.JsonContentType);
    }

    private static Task InvalidToken(ReqCtx req) =>
        Raw(req, 403, ErrorBody("ForbiddenOperationException", "Invalid token."));

    private static Task InvalidCredentials(ReqCtx req) =>
        Raw(req, 403, ErrorBody("ForbiddenOperationException", "Invalid credentials. Invalid username or password."));

    private static Task IllegalArgument(ReqCtx req, string message) =>
        Raw(req, 400, ErrorBody("IllegalArgumentException", message));

    private static Task MethodNotAllowed(ReqCtx req, string method) =>
        Raw(req, 405, ErrorBody("MethodNotAllowedException", $"不支持的请求方法: {method}"));

    private static string QueryValue(ReqCtx req, string key)
    {
        try
        {
            if (req.Query is not null && req.Query.TryGetValue(key, out var v) && v is not null) return v;
        }
        catch
        {
            // 查询参数异常按空串处理
        }
        return "";
    }

    private void PurgeSessionsLocked(long now)
    {
        foreach (var key in _sessions.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList())
            _sessions.Remove(key);
    }
}
