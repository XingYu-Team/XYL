namespace XingYu.Sdk;

/// <summary>统一 API 错误码常量（03 §1.1：只增不改）。</summary>
public static class ErrorCodes
{
    public const string BadRequest = "BAD_REQUEST";
    public const string BadCredentials = "BAD_CREDENTIALS";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string NotFound = "NOT_FOUND";
    public const string UpstreamError = "UPSTREAM_ERROR";
    public const string Internal = "INTERNAL";

    // ↓ 以下为 B 级/功能层既有错误码（旧实现已在用；只增不改，便于各插件统一引用）
    public const string Forbidden = "FORBIDDEN";
    public const string UserExists = "USER_EXISTS";
    public const string AccountBanned = "ACCOUNT_BANNED";
    public const string AccountBlocked = "ACCOUNT_BLOCKED";
    public const string RegistrationClosed = "REGISTRATION_CLOSED";
    public const string RateLimited = "RATE_LIMITED";
    public const string FeatureDisabled = "FEATURE_DISABLED";
    public const string TooManyUploads = "TOO_MANY_UPLOADS";
    public const string LimitReached = "LIMIT_REACHED";
    public const string StoreFailed = "STORE_FAILED";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string TooLarge = "TOO_LARGE";
    public const string TooManyEntries = "TOO_MANY_ENTRIES";
    public const string ConfirmMismatch = "CONFIRM_MISMATCH";
    public const string Maintenance = "MAINTENANCE";
    public const string Busy = "BUSY";
    public const string Conflict = "CONFLICT";
    public const string AlreadyExists = "ALREADY_EXISTS";
    public const string Ambiguous = "AMBIGUOUS";
    public const string NotSupported = "NOT_SUPPORTED";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    /// <summary>N5：A 级属主停用等危险操作需二次确认（409）。</summary>
    public const string ConfirmationRequired = "CONFIRMATION_REQUIRED";
}

/// <summary>Yggdrasil 原生错误体（不套信封）的 error 字段常量：{"error":"…","errorMessage":"…"}。</summary>
public static class YggErrorCodes
{
    public const string ForbiddenOperation = "ForbiddenOperationException";
    public const string IllegalArgument = "IllegalArgumentException";
    public const string MethodNotAllowed = "MethodNotAllowedException";
    public const string InternalServerError = "InternalServerError";
}

/// <summary>统一信封里的错误对象。</summary>
public sealed class ApiError
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}
