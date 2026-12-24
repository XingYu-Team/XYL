// PlatformText.cs —— platform 插件错误文案本地化的统一入口。
// 正常路径用宿主注册的 ILocalizer（App 的 Core.SDK Localizer，zh-CN/en）；宿主未注册时退回内置中文表，
// 保证旧宿主/单测下 platform 仍能启动（不因 Resolve<ILocalizer>() 失败而让 T1 插件装载失败）。
using System;
using System.Collections.Generic;
using System.Globalization;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

internal static class PlatformText
{
    // 仅在宿主未提供 ILocalizer 时使用的中文回退（正常路径以宿主 Localizer 为准）。
    private static readonly Dictionary<string, string> ZhFallback = new(StringComparer.Ordinal)
    {
        [LocKeys.Internal] = "服务端内部错误",
        [LocKeys.NotFoundPath] = "路径不存在: {0} {1}",
        [LocKeys.InvalidJsonObject] = "请求体不是合法 JSON 对象",
        [LocKeys.TokenInvalid] = "token 缺失、格式错或已失效",
        [LocKeys.MissingFieldUsernamePassword] = "缺少字符串字段 username 或 password",
        [LocKeys.MissingFieldOldNewPassword] = "缺少字符串字段 oldPassword 或 newPassword",
        [LocKeys.MissingFieldPassword] = "缺少字符串字段 password",
        [LocKeys.MissingFieldUsernameOrNewPassword] = "缺少字符串字段 username 或 newPassword",
        [LocKeys.MissingFieldUsername] = "缺少字符串字段 username",
        [LocKeys.AdminDisabledConfig] = "管理台未启用（server.json 未配置 adminPassword）",
        [LocKeys.AdminTokenInvalid] = "管理员令牌缺失、格式错或已过期",
        [LocKeys.AdminPasswordWrong] = "管理员密码错误",
        [LocKeys.AccountUsernameInvalid] = "用户名需为 3-16 位，仅允许字母、数字和下划线",
        [LocKeys.AccountPasswordLength] = "密码长度需为 1-64 位",
        [LocKeys.AccountBadCredentials] = "用户名或密码错误",
        [LocKeys.AccountStoreFailed] = "账号入库失败",
        [LocKeys.AccountUserNotFound] = "用户不存在: {0}",
        [LocKeys.AccountOldPasswordWrong] = "原密码错误",
        [LocKeys.AccountChangePasswordFailed] = "修改密码失败",
        [LocKeys.AccountResetPasswordFailed] = "重置密码失败",
    };

    public static string T(ILocalizer localizer, ReqCtx req, string key, params object[] args)
    {
        if (localizer is not null)
        {
            return localizer.T(req?.Language, key, args);
        }
        if (key is not null && ZhFallback.TryGetValue(key, out var template))
        {
            if (args is null || args.Length == 0) return template;
            try { return string.Format(CultureInfo.InvariantCulture, template, args); }
            catch (FormatException) { return template; }
        }
        return key ?? "";
    }
}
