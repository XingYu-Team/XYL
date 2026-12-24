// WebHeaders.cs —— 宿主统一响应头：CORS / 安全响应头（HTTPS 加 HSTS）/ ALI 注入（仅 HTML）。
// 实现者不得逐页手写 ALI；Server 在写出响应前统一调用这里。
namespace XingYu.Web.Server.Core;

/// <summary>响应头写入委托：由 Web 层响应对象提供（同名头后写覆盖先写）。</summary>
public delegate void HeaderSetter(string name, string value);

/// <summary>
/// 统一响应头规则（契约 03 §1.1/§1.2，旧 Program.AccessMiddleware 语义）：
/// CORS 与 Connection: close 恒定；安全头受 securityHeaders 开关控制；HTTPS 才加 HSTS；ALI 只加在 HTML 响应。
/// </summary>
public static class WebHeaders
{
    public const string CorsAllowOrigin = "*";
    public const string CorsAllowHeaders = "Content-Type, Authorization";
    public const string CorsAllowMethods = "GET, POST, OPTIONS";

    /// <summary>ALI（API 地址指示）头名与固定值（相对路径）。</summary>
    public const string AliHeaderName = "X-Authlib-Injector-API-Location";
    public const string AliHeaderValue = "/api/yggdrasil/";

    /// <summary>与旧版逐字节一致的 CSP。</summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; " +
        "style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    public const string HstsValue = "max-age=31536000";

    /// <summary>是否为 HTML 响应（决定是否注入 ALI）。</summary>
    public static bool IsHtml(string contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;
        return contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>写 CORS 头（所有响应，含 204/错误响应）。</summary>
    public static void ApplyCors(HeaderSetter set)
    {
        set("Access-Control-Allow-Origin", CorsAllowOrigin);
        set("Access-Control-Allow-Headers", CorsAllowHeaders);
        set("Access-Control-Allow-Methods", CorsAllowMethods);
    }

    /// <summary>写安全响应头；仅当 securityHeaders 开启。HTTPS 额外加 HSTS。</summary>
    public static void ApplySecurityHeaders(HeaderSetter set, bool isHttps)
    {
        set("X-Content-Type-Options", "nosniff");
        set("X-Frame-Options", "DENY");
        set("Referrer-Policy", "no-referrer");
        set("Permissions-Policy", "geolocation=(), microphone=(), camera=()");
        set("Content-Security-Policy", ContentSecurityPolicy);
        if (isHttps) set("Strict-Transport-Security", HstsValue);
    }

    /// <summary>写 ALI 头（仅 HTML 响应）。</summary>
    public static void ApplyAli(HeaderSetter set)
    {
        set(AliHeaderName, AliHeaderValue);
    }

    /// <summary>
    /// 一次性应用全部宿主头：CORS → 安全头（开关）→ ALI（contentType 为 HTML 时）。
    /// Connection: close 由传输层单独写，保持「成败都带」。
    /// </summary>
    public static void Apply(HeaderSetter set, bool isHttps, bool securityHeaders, string contentType)
    {
        ApplyCors(set);
        if (securityHeaders) ApplySecurityHeaders(set, isHttps);
        if (IsHtml(contentType)) ApplyAli(set);
    }
}
