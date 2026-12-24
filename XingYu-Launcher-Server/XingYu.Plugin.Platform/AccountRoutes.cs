// AccountRoutes.cs —— 账号与管理员核心路由（platform·accounts）
// 对齐旧 Program.cs：/api/v1/auth/{login,me,logout}、/api/v1/user/password、
// /api/v1/admin/{login,stats,users,reset,kick}。全部 /api/v1/* 走统一信封。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal sealed class AccountRoutes
{
    private readonly AccountsService _accounts;
    private readonly AdminAuthService _admin;
    private readonly MetaService _meta;
    private readonly IAppConfig _config;
    private readonly ILocalizer _loc;

    public AccountRoutes(AccountsService accounts, AdminAuthService admin, MetaService meta, IAppConfig config, ILocalizer localizer)
    {
        _accounts = accounts;
        _admin = admin;
        _meta = meta;
        _config = config;
        _loc = localizer;
    }

    /// <summary>N1：取本地化文案（宿主 ILocalizer；未注册时回退内置中文表）。</summary>
    private string T(ReqCtx req, string key, params object[] args) => PlatformText.T(_loc, req, key, args);

    public void Register(IPluginContext ctx)
    {
        ctx.Route("POST", "/api/v1/auth/login", Login);
        ctx.Route("GET", "/api/v1/auth/me", Me);
        ctx.Route("POST", "/api/v1/auth/logout", Logout);
        ctx.Route("POST", "/api/v1/user/password", UserPassword);
        ctx.Route("POST", "/api/v1/admin/login", AdminLogin);
        ctx.Route("GET", "/api/v1/admin/stats", AdminStats);
        ctx.Route("GET", "/api/v1/admin/users", AdminUsers);
        ctx.Route("POST", "/api/v1/admin/reset", AdminReset);
        ctx.Route("POST", "/api/v1/admin/kick", AdminKick);
    }

    // ------------------------------ 玩家 /api/v1/auth/* ------------------------------

    private async Task Login(ReqCtx req)
    {
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.InvalidJsonObject));
            return;
        }
        if (!HttpJson.TryString(root, "username", out var username) ||
            !HttpJson.TryString(root, "password", out var password))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.MissingFieldUsernamePassword));
            return;
        }

        var lr = _accounts.Core.Login(username, password);
        if (lr.Ok)
        {
            await req.WriteOkAsync(new
            {
                token = lr.Token,
                uuid = lr.Uuid,
                username = lr.Username,
                accessToken = lr.Token,
                userType = "legacy",
            });
            return;
        }
        if (lr.BadRequest)
        {
            // AccountsCore 的校验串保持旧中文；这里按校验结果映射为 key，默认 zh-CN 文案不变。
            var key = !AccountsCore.IsValidUsername(username)
                ? LocKeys.AccountUsernameInvalid
                : LocKeys.AccountPasswordLength;
            await req.WriteErrorAsync(ErrorCodes.BadRequest, T(req, key), 400);
            return;
        }
        if (lr.BadCredentials)
        {
            await req.WriteErrorAsync(ErrorCodes.BadCredentials, T(req, LocKeys.AccountBadCredentials), 401);
            return;
        }
        var internalMessage = lr.Message == "账号入库失败"
            ? T(req, LocKeys.AccountStoreFailed)
            : string.IsNullOrEmpty(lr.Message) ? T(req, LocKeys.Internal) : lr.Message;
        await req.WriteErrorAsync(ErrorCodes.Internal, internalMessage, 500);
    }

    private async Task Me(ReqCtx req)
    {
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !_accounts.Core.Lookup(token, out var info))
        {
            await HttpJson.UnauthorizedAsync(req, T(req, LocKeys.TokenInvalid));
            return;
        }
        await req.WriteOkAsync(new { username = info.Username, uuid = info.Uuid, issuedAt = info.IssuedAt });
    }

    private async Task Logout(ReqCtx req)
    {
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !_accounts.Core.Lookup(token, out _))
        {
            await HttpJson.UnauthorizedAsync(req, T(req, LocKeys.TokenInvalid));
            return;
        }
        _accounts.Core.Logout(token);
        await req.WriteOkAsync(new { loggedOut = true });
    }

    /// <summary>用户自助改密：Bearer 用户令牌 + 旧密码校验；成功后该用户全部令牌失效。</summary>
    private async Task UserPassword(ReqCtx req)
    {
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !_accounts.Core.Lookup(token, out var info))
        {
            await HttpJson.UnauthorizedAsync(req, T(req, LocKeys.TokenInvalid));
            return;
        }
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.InvalidJsonObject));
            return;
        }
        if (!HttpJson.TryString(root, "oldPassword", out var oldPassword) ||
            !HttpJson.TryString(root, "newPassword", out var newPassword))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.MissingFieldOldNewPassword));
            return;
        }
        if (!AccountsCore.IsValidPassword(newPassword))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, T(req, LocKeys.AccountPasswordLength), 400);
            return;
        }
        if (!_accounts.Core.ChangePassword(info.Username, oldPassword, newPassword, out var badOldPassword))
        {
            if (badOldPassword)
                await req.WriteErrorAsync(ErrorCodes.BadCredentials, T(req, LocKeys.AccountOldPasswordWrong), 401);
            else
                await req.WriteErrorAsync(ErrorCodes.Internal, T(req, LocKeys.AccountChangePasswordFailed), 500);
            return;
        }
        await req.WriteOkAsync(new { changed = true });
    }

    // ------------------------------ 管理员 /api/v1/admin/* ------------------------------

    /// <summary>未配置 adminPassword 时，管理 API 一律按“未授权”处理（不暴露端点细节）。</summary>
    private async Task<bool> RequireAdmin(ReqCtx req)
    {
        if (!_admin.IsEnabled)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                T(req, LocKeys.AdminDisabledConfig), 401);
            return false;
        }
        var token = req.BearerToken;
        if (string.IsNullOrEmpty(token) || !_admin.IsAdminToken(token))
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                T(req, LocKeys.AdminTokenInvalid), 401);
            return false;
        }
        return true;
    }

    private async Task AdminLogin(ReqCtx req)
    {
        if (!_admin.IsEnabled)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                T(req, LocKeys.AdminDisabledConfig), 401);
            return;
        }
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.InvalidJsonObject));
            return;
        }
        if (!HttpJson.TryString(root, "password", out var password))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.MissingFieldPassword));
            return;
        }
        if (!_admin.Core.VerifyAdminPassword(password))
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized, T(req, LocKeys.AdminPasswordWrong), 401);
            return;
        }
        var token = _admin.Core.Issue();
        if (token is null)
        {
            await req.WriteErrorAsync(ErrorCodes.Unauthorized,
                T(req, LocKeys.AdminDisabledConfig), 401);
            return;
        }
        await req.WriteOkAsync(new { token });
    }

    private async Task AdminStats(ReqCtx req)
    {
        if (!await RequireAdmin(req)) return;
        var versionsCached = await _meta.CountCachedVersionsAsync();
        await req.WriteOkAsync(new
        {
            users = _accounts.Core.UserCount,
            activeTokens = _accounts.Core.ActiveTokenCount,
            versionsCached,
            bind = _config.Bind,
            port = _config.Port,
        });
    }

    private async Task AdminUsers(ReqCtx req)
    {
        if (!await RequireAdmin(req)) return;
        var users = _accounts.Core.ListUsers().Select(u => new
        {
            username = u.Username,
            uuid = u.Uuid,
            createdAt = u.CreatedAt,
            iconline = u.Online,   // 字段名按任务书字面（旧契约）；语义 = 当前是否有活跃令牌
        }).ToList();
        await req.WriteOkAsync(users);
    }

    private async Task AdminReset(ReqCtx req)
    {
        if (!await RequireAdmin(req)) return;
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.InvalidJsonObject));
            return;
        }
        if (!HttpJson.TryString(root, "username", out var username) ||
            !HttpJson.TryString(root, "newPassword", out var newPassword))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.MissingFieldUsernameOrNewPassword));
            return;
        }
        if (!AccountsCore.IsValidPassword(newPassword))
        {
            await req.WriteErrorAsync(ErrorCodes.BadRequest, T(req, LocKeys.AccountPasswordLength), 400);
            return;
        }
        if (!_accounts.Core.UserExists(username))
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, T(req, LocKeys.AccountUserNotFound, username), 404);
            return;
        }
        var revoked = _accounts.Core.RevokeAllForUser(username);
        if (!_accounts.Core.ResetPassword(username, newPassword))
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, T(req, LocKeys.AccountResetPasswordFailed), 500);
            return;
        }
        await req.WriteOkAsync(new { reset = true, username, revokedTokens = revoked });
    }

    private async Task AdminKick(ReqCtx req)
    {
        if (!await RequireAdmin(req)) return;
        if (!HttpJson.TryParseObject(req.BodyText, out var root))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.InvalidJsonObject));
            return;
        }
        if (!HttpJson.TryString(root, "username", out var username))
        {
            await HttpJson.BadRequestAsync(req, T(req, LocKeys.MissingFieldUsername));
            return;
        }
        if (!_accounts.Core.UserExists(username))
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, T(req, LocKeys.AccountUserNotFound, username), 404);
            return;
        }
        var revoked = _accounts.Core.RevokeAllForUser(username);
        await req.WriteOkAsync(new { kicked = true, username, revokedTokens = revoked });
    }
}
