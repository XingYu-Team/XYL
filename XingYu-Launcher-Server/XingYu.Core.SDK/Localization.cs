// Localization.cs —— 服务端文案本地化默认实现（zh-CN / en）与语言协商算法。
// 纯字典 + InvariantCulture 格式化（Win7 无 ICU，不依赖 .NET 区域资源）；App 创建并注册为宿主服务 ILocalizer。
using System.Globalization;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>
/// 服务端文案本地化默认实现：zh-CN / en 两套字典。
/// 协商规则（<see cref="Negotiate"/>）：X-XYL-Lang（受支持语言）优先 → Accept-Language 中按 q 排序的首个受支持语言 → 默认 zh-CN。
/// 文案缺失时回退 zh-CN；仍缺失返回 key 本身（不抛异常）。
/// </summary>
public sealed class Localizer : ILocalizer
{
    private static readonly string[] Languages = { LanguageTags.ZhCn, LanguageTags.English };
    private static readonly IReadOnlyDictionary<string, string> Zh = BuildZh();
    private static readonly IReadOnlyDictionary<string, string> En = BuildEn();

    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => Languages;

    /// <inheritdoc />
    public string T(string language, string key, params object?[] args)
    {
        var lang = MatchSupported(language) ?? LanguageTags.Default;
        var k = key ?? "";
        var table = string.Equals(lang, LanguageTags.English, StringComparison.Ordinal) ? En : Zh;
        if (!table.TryGetValue(k, out var template))
        {
            if (!Zh.TryGetValue(k, out template)) return k;
        }
        if (args is null || args.Length == 0) return template;
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// 语言协商：X-XYL-Lang 命中受支持语言则用；否则 Accept-Language 按 q 降序（同 q 保持原顺序）取首个受支持语言；否则 zh-CN。
    /// 不受支持的显式 X-XYL-Lang 不直接吞掉请求，继续回落到 Accept-Language（都没有 → zh-CN）。
    /// </summary>
    public static string Negotiate(string xXylLang, string acceptLanguage)
    {
        var explicitLang = MatchSupported(xXylLang);
        if (explicitLang is not null) return explicitLang;

        if (!string.IsNullOrWhiteSpace(acceptLanguage))
        {
            var entries = new List<(string Tag, double Q, int Order)>();
            var parts = acceptLanguage.Split(',');
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i].Trim();
                if (part.Length == 0) continue;
                var tag = part;
                var q = 1.0;
                var semi = part.IndexOf(';');
                if (semi >= 0)
                {
                    tag = part[..semi].Trim();
                    foreach (var parameter in part[(semi + 1)..].Split(';'))
                    {
                        var kv = parameter.Trim();
                        if (kv.StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                            double.TryParse(kv[2..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        {
                            q = parsed;
                        }
                    }
                }
                if (tag.Length == 0 || q <= 0) continue;
                entries.Add((tag, q, i));
            }
            entries.Sort((a, b) =>
            {
                var byQ = b.Q.CompareTo(a.Q);
                return byQ != 0 ? byQ : a.Order.CompareTo(b.Order);
            });
            foreach (var e in entries)
            {
                var matched = MatchSupported(e.Tag);
                if (matched is not null) return matched;
            }
        }
        return LanguageTags.Default;
    }

    /// <summary>把语言标签归一为受支持的规范化标签（zh-CN / en）；不受支持返回 null。zh*/en* 前缀均映射到对应语言。</summary>
    private static string MatchSupported(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var tag = raw.Trim();
        var cut = tag.IndexOfAny(new[] { ',', ';' });
        if (cut >= 0) tag = tag[..cut].Trim();
        if (tag.Length == 0) return null;
        var lower = tag.ToLowerInvariant();
        if (lower == "en" || lower.StartsWith("en-", StringComparison.Ordinal) || lower.StartsWith("en_", StringComparison.Ordinal))
            return LanguageTags.English;
        if (lower == "zh" || lower.StartsWith("zh-", StringComparison.Ordinal) || lower.StartsWith("zh_", StringComparison.Ordinal))
            return LanguageTags.ZhCn;
        return null;
    }

    private static IReadOnlyDictionary<string, string> BuildZh() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [LocKeys.Internal] = "服务端内部错误",
        [LocKeys.NotFoundPath] = "路径不存在: {0} {1}",
        [LocKeys.MethodNotAllowed] = "方法不允许: {0} {1}",
        [LocKeys.RateLimitedLogin] = "登录失败次数过多，请 {0} 秒后再试",
        [LocKeys.InvalidJsonObject] = "请求体不是合法 JSON 对象",
        [LocKeys.TokenInvalid] = "token 缺失、格式错或已失效",
        [LocKeys.MissingFieldUsernamePassword] = "缺少字符串字段 username 或 password",
        [LocKeys.MissingFieldOldNewPassword] = "缺少字符串字段 oldPassword 或 newPassword",
        [LocKeys.MissingFieldPassword] = "缺少字符串字段 password",
        [LocKeys.MissingFieldUsernameOrNewPassword] = "缺少字符串字段 username 或 newPassword",
        [LocKeys.MissingFieldUsername] = "缺少字符串字段 username",

        [LocKeys.AdminDisabled] = "管理台未启用（未配置管理员凭据）",
        [LocKeys.AdminDisabledConfig] = "管理台未启用（server.json 未配置 adminPassword）",
        [LocKeys.AdminTokenInvalid] = "管理员令牌缺失、格式错或已过期",
        [LocKeys.AdminPasswordWrong] = "管理员密码错误",
        [LocKeys.AdminTokenRequired] = "需要管理员令牌",

        [LocKeys.AccountUsernameInvalid] = "用户名需为 3-16 位，仅允许字母、数字和下划线",
        [LocKeys.AccountPasswordLength] = "密码长度需为 1-64 位",
        [LocKeys.AccountBadCredentials] = "用户名或密码错误",
        [LocKeys.AccountStoreFailed] = "账号入库失败",
        [LocKeys.AccountUserNotFound] = "用户不存在: {0}",
        [LocKeys.AccountOldPasswordWrong] = "原密码错误",
        [LocKeys.AccountChangePasswordFailed] = "修改密码失败",
        [LocKeys.AccountResetPasswordFailed] = "重置密码失败",

        [LocKeys.HostPluginBadBody] = "请求体需为 JSON 对象且含字符串字段 id",
        [LocKeys.HostPluginNotFound] = "插件不存在: {0}",
        [LocKeys.HostPluginNotSupported] = "v1 仅允许对 T3 特性插件执行 {0}；{1} 为 T{2} 插件（固定随宿主运行）",
        [LocKeys.HostPluginConfirmationRequired] = "停用 {0} 将导致以下 A 级端点不可用：{1}。确认后请在请求体中加 \"confirm\":true 重试。",
        [LocKeys.HostPluginPrecheckPlaceholder] = "（见停用前置检查）",
        [LocKeys.HostPluginUnknownAction] = "未知操作: {0}",
        [LocKeys.HostPluginOperationFailed] = "操作失败",
    };

    private static IReadOnlyDictionary<string, string> BuildEn() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [LocKeys.Internal] = "Internal server error",
        [LocKeys.NotFoundPath] = "Path not found: {0} {1}",
        [LocKeys.MethodNotAllowed] = "Method not allowed: {0} {1}",
        [LocKeys.RateLimitedLogin] = "Too many failed login attempts. Please try again in {0} seconds.",
        [LocKeys.InvalidJsonObject] = "Request body must be a valid JSON object",
        [LocKeys.TokenInvalid] = "Token is missing, malformed, or invalid",
        [LocKeys.MissingFieldUsernamePassword] = "Missing string field: username or password",
        [LocKeys.MissingFieldOldNewPassword] = "Missing string field: oldPassword or newPassword",
        [LocKeys.MissingFieldPassword] = "Missing string field: password",
        [LocKeys.MissingFieldUsernameOrNewPassword] = "Missing string field: username or newPassword",
        [LocKeys.MissingFieldUsername] = "Missing string field: username",

        [LocKeys.AdminDisabled] = "Admin console is disabled (admin credentials are not configured)",
        [LocKeys.AdminDisabledConfig] = "Admin console is disabled (adminPassword is not configured in server.json)",
        [LocKeys.AdminTokenInvalid] = "Admin token is missing, malformed, or expired",
        [LocKeys.AdminPasswordWrong] = "Incorrect admin password",
        [LocKeys.AdminTokenRequired] = "Admin token required",

        [LocKeys.AccountUsernameInvalid] = "Username must be 3-16 characters, containing only letters, digits, and underscores",
        [LocKeys.AccountPasswordLength] = "Password must be 1-64 characters long",
        [LocKeys.AccountBadCredentials] = "Invalid username or password",
        [LocKeys.AccountStoreFailed] = "Failed to save the account",
        [LocKeys.AccountUserNotFound] = "User not found: {0}",
        [LocKeys.AccountOldPasswordWrong] = "Current password is incorrect",
        [LocKeys.AccountChangePasswordFailed] = "Failed to change password",
        [LocKeys.AccountResetPasswordFailed] = "Failed to reset password",

        [LocKeys.HostPluginBadBody] = "Request body must be a JSON object with a string field \"id\"",
        [LocKeys.HostPluginNotFound] = "Plugin not found: {0}",
        [LocKeys.HostPluginNotSupported] = "v1 only allows {0} on tier-3 feature plugins; {1} is a tier-{2} plugin (fixed with the host)",
        [LocKeys.HostPluginConfirmationRequired] = "Disabling {0} will make the following A-level endpoints unavailable: {1}. Add \"confirm\":true to the request body to confirm and retry.",
        [LocKeys.HostPluginPrecheckPlaceholder] = "(see disable precheck)",
        [LocKeys.HostPluginUnknownAction] = "Unknown action: {0}",
        [LocKeys.HostPluginOperationFailed] = "Operation failed",
    };
}
