// Localization.cs —— 用户可见 API 文案的语言协商契约与文案 key 常量（N1 Phase 0）。
// 默认 zh-CN；仅显式 X-XYL-Lang / Accept-Language 命中受支持语言时才切换（详见 WebPipeline 协商与 Core.SDK Localizer）。
namespace XingYu.Sdk;

/// <summary>语言标签常量（Phase 0 支持 zh-CN / en）。</summary>
public static class LanguageTags
{
    /// <summary>默认语言（无头请求/未协商成功时）。</summary>
    public const string Default = "zh-CN";
    public const string ZhCn = "zh-CN";
    public const string English = "en";
}

/// <summary>
/// 服务端文案本地化服务（宿主服务，由 App 注册；插件经 IPluginContext.Resolve&lt;ILocalizer&gt;() 取用）。
/// Phase 0 支持 zh-CN / en；错误码与 HTTP 状态码不随语言变化。
/// </summary>
public interface ILocalizer
{
    /// <summary>按语言取文案并格式化（args 对应文案里的 {0}/{1}…）；语言不受支持或 key 缺失时回退默认语言，再缺失返回 key 本身。</summary>
    string T(string language, string key, params object?[] args);

    /// <summary>受支持语言的规范化标签列表（zh-CN、en）。</summary>
    IReadOnlyList<string> SupportedLanguages { get; }
}

/// <summary>
/// 用户可见 API 文案 key 常量（新增 key 只增不改；与 03 文档的「message 可本地化」同步）。
/// 错误码（ErrorCodes）与状态码不随语言变化。
/// </summary>
public static class LocKeys
{
    // ---- 管线 / 宿主通用 ----
    public const string Internal = "error.internal";
    public const string NotFoundPath = "error.not_found_path";
    public const string MethodNotAllowed = "error.method_not_allowed";
    public const string RateLimitedLogin = "error.rate_limited_login";
    public const string InvalidJsonObject = "error.invalid_json_object";
    public const string TokenInvalid = "error.token_invalid";
    public const string MissingFieldUsernamePassword = "error.missing_field_username_password";
    public const string MissingFieldOldNewPassword = "error.missing_field_old_new_password";
    public const string MissingFieldPassword = "error.missing_field_password";
    public const string MissingFieldUsernameOrNewPassword = "error.missing_field_username_or_new_password";
    public const string MissingFieldUsername = "error.missing_field_username";

    // ---- 管理员（App 内建 + platform·accounts） ----
    public const string AdminDisabled = "admin.disabled";
    public const string AdminDisabledConfig = "admin.disabled_config";
    public const string AdminTokenInvalid = "admin.token_invalid";
    public const string AdminPasswordWrong = "admin.password_wrong";
    /// <summary>feat.ops 旧文案「需要管理员令牌」的 key（管理员校验失败统一 401）。</summary>
    public const string AdminTokenRequired = "admin.token_required";

    // ---- 账号（platform·accounts） ----
    public const string AccountUsernameInvalid = "account.username_invalid";
    public const string AccountPasswordLength = "account.password_length";
    public const string AccountBadCredentials = "account.bad_credentials";
    public const string AccountStoreFailed = "account.store_failed";
    public const string AccountUserNotFound = "account.user_not_found";
    public const string AccountOldPasswordWrong = "account.old_password_wrong";
    public const string AccountChangePasswordFailed = "account.change_password_failed";
    public const string AccountResetPasswordFailed = "account.reset_password_failed";

    // ---- 宿主插件操作（App 内建路由） ----
    public const string HostPluginBadBody = "host.plugin.bad_body";
    public const string HostPluginNotFound = "host.plugin.not_found";
    public const string HostPluginNotSupported = "host.plugin.not_supported";
    public const string HostPluginConfirmationRequired = "host.plugin.confirmation_required";
    public const string HostPluginPrecheckPlaceholder = "host.plugin.precheck_placeholder";
    public const string HostPluginUnknownAction = "host.plugin.unknown_action";
    public const string HostPluginOperationFailed = "host.plugin.operation_failed";
}
