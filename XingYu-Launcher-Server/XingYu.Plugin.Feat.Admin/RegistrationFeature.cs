// RegistrationFeature.cs —— 访问控制（registration）：/admin/access + GET/POST /api/v1/admin/access + 登录 Pre 钩子。
// 模式语义：open 自动注册 / closed 仅已有账号 / whitelist 已有且在名单 / blacklist 名单内禁止；钩子异常一律放行（fail-open）并记 ERROR。
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class RegistrationFeature
{
    private const string PagePath = "/admin/access";
    private const string ApiPath = "/api/v1/admin/access";
    private const string LoginPath = "/api/v1/auth/login";
    private const string YggAuthenticatePath = "/api/yggdrasil/authserver/authenticate";
    private const int MaxBodyBytes = 64 * 1024;

    private readonly IPluginContext _ctx;
    private readonly AccessStore _store;

    internal RegistrationFeature(IPluginContext ctx, AccessStore store)
    {
        _ctx = ctx;
        _store = store;
    }

    internal void Register()
    {
        _ = _store.Current;
        _ctx.Nav("账号与访问", PagePath, "访问控制");
        _ctx.Page(PagePath, "access");
        _ctx.Route("GET", ApiPath, ApiGet);
        _ctx.Route("POST", ApiPath, ApiPost);
        _ctx.Pre(Hook);
    }

    private static (string Code, string Message) Describe(AccessDecision d) => d switch
    {
        AccessDecision.RegistrationClosed => ("REGISTRATION_CLOSED", "该用户名不可用：服务器当前不允许新用户注册"),
        AccessDecision.NotInWhitelist => ("ACCOUNT_BLOCKED", "该账号不在白名单内，禁止登录"),
        AccessDecision.Blocked => ("ACCOUNT_BLOCKED", "该账号已被列入黑名单，禁止登录"),
        _ => ("ACCOUNT_BLOCKED", "该账号当前禁止登录"),
    };

    private async Task<bool> Hook(ReqCtx req)
    {
        try
        {
            var path = req.Path ?? "/";
            var isYgg = string.Equals(path, YggAuthenticatePath, StringComparison.Ordinal);
            if (!isYgg && !string.Equals(path, LoginPath, StringComparison.Ordinal)) return false;
            if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;

            var state = _store.Current;
            if (string.Equals(state.Mode, AccessModes.Open, StringComparison.Ordinal)) return false;
            if (req.BodyText.Length > MaxBodyBytes) return false;
            var parsed = AdminCommon.ParseObject(req.BodyText);
            if (parsed == null) return false;
            if (!AdminCommon.TryString(parsed.Value, "username", out var username)) return false;
            if (username.Length == 0 || username.Length > 64) return false;

            var accounts = AdminCommon.Accounts(_ctx);
            var exists = accounts != null && accounts.UserExists(username);
            var decision = AccessStore.Decide(state, exists, username);
            if (decision == AccessDecision.Allow) return false;

            var (code, message) = Describe(decision);
            _ctx.Log?.Warn("拒绝登录（" + AccessModes.Zh(state.Mode) + "）: 用户名 " + username + " 来源 " + req.RemoteIp + " 路径 " + path + " 原因 " + code);
            try
            {
                if (isYgg) await req.WriteJsonAsync(new { error = "ForbiddenOperationException", errorMessage = message }, 403);
                else await req.WriteErrorAsync(code, message, 403);
            }
            catch (Exception ex)
            {
                _ctx.Log?.Error("写访问控制拒绝响应失败: " + ex.Message);
            }
            return true;
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error("注册开关钩子异常（已按放行处理，本次未做任何拦截）: " + ex.Message);
            return false;
        }
    }

    private object Overview()
    {
        var state = _store.Current;
        var accounts = AdminCommon.Accounts(_ctx);
        var userCount = 0;
        var createdToday = 0;
        try
        {
            if (accounts != null)
            {
                userCount = accounts.UserCount;
                var now = DateTimeOffset.Now;
                var start = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).ToUnixTimeSeconds();
                foreach (var u in accounts.ListUsers())
                    if (u.CreatedAt.ToUnixTimeSeconds() >= start) createdToday++;
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn("读取账号统计失败（按 0 处理）: " + ex.Message);
        }
        return new
        {
            mode = state.Mode,
            list = state.List,
            userCount,
            allowedModes = AccessModes.All,
            createdToday,
        };
    }

    private async Task ApiGet(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        await req.WriteOkAsync(Overview());
    }

    private async Task ApiPost(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        var hasMode = obj.TryGetProperty("mode", out var modeEl);
        var hasList = obj.TryGetProperty("list", out var listEl);
        if (!hasMode && !hasList)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "至少提供 mode 或 list 之一", 400);
            return;
        }
        string mode = null;
        if (hasMode)
        {
            var raw = modeEl.ValueKind == JsonValueKind.String ? (modeEl.GetString() ?? "").Trim() : "";
            if (!AccessModes.IsKnown(raw))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "mode 必须是 open / closed / whitelist / blacklist 之一", 400);
                return;
            }
            mode = raw;
        }
        string[] list = null;
        if (hasList)
        {
            if (listEl.ValueKind != JsonValueKind.Array)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "list 必须是字符串数组（一行一个用户名）", 400);
                return;
            }
            var rawList = new List<string>();
            foreach (var el in listEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String)
                {
                    await req.WriteErrorAsync("BAD_REQUEST", "list 里只能出现字符串（用户名）", 400);
                    return;
                }
                rawList.Add(el.GetString() ?? "");
            }
            if (!AccessStore.TryNormalizeList(rawList, out var normalized, out var error))
            {
                await req.WriteErrorAsync("BAD_REQUEST", error, 400);
                return;
            }
            list = normalized;
        }
        if (!_store.TryUpdate(mode, list, out var saveError))
        {
            await req.WriteErrorAsync("INTERNAL", "保存 access.json 失败: " + saveError, 500);
            return;
        }
        await req.WriteOkAsync(Overview());
    }
}
