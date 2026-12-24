// WebServerOptions.cs —— Web 层启动参数（由 App 解析 server.json 后注入；Web 层不直接读 server.json）。
namespace XingYu.Web.Server;

/// <summary>
/// Web 服务配置。默认值对应旧版 server.json 缺省：127.0.0.1:7010，HTTPS 关，trustedProxies 空（忽略 XFF），安全头开。
/// </summary>
public sealed class WebServerOptions
{
    /// <summary>监听地址（默认 127.0.0.1；反代终结 TLS 时也只听本机）。</summary>
    public string Bind { get; set; } = "127.0.0.1";

    /// <summary>HTTP 端口（默认 7010；0 = 临时端口，测试用）。</summary>
    public int Port { get; set; } = 7010;

    /// <summary>是否启用 HTTPS 监听（默认关）。</summary>
    public bool HttpsEnabled { get; set; }

    /// <summary>HTTPS 端口（默认 7011）。</summary>
    public int HttpsPort { get; set; } = 7011;

    /// <summary>PFX 证书路径（相对路径按 AppContext.BaseDirectory）。</summary>
    public string CertPath { get; set; } = "";

    /// <summary>PFX 证书口令。</summary>
    public string CertPassword { get; set; } = "";

    /// <summary>
    /// 是否允许降到 TLS 1.0/1.1（默认 false = 只钉 TLS 1.2，fail-closed；对应 server.json https.allowLegacyTls）。
    /// </summary>
    public bool AllowLegacyTls { get; set; }

    /// <summary>受信反向代理地址（默认空 = 完全忽略 X-Forwarded-For）。</summary>
    public IReadOnlyList<string> TrustedProxies { get; set; } = Array.Empty<string>();

    /// <summary>是否附加安全响应头（CSP / X-Frame-Options 等；默认 true）。</summary>
    public bool SecurityHeaders { get; set; } = true;

    /// <summary>请求行最大字节数（默认 8192；超长拒 400）。</summary>
    public int MaxRequestLineBytes { get; set; } = 8192;

    /// <summary>请求行 + 请求头总字节预算（默认 32KB；超长拒 400）。</summary>
    public int MaxHeaderBytes { get; set; } = 32 * 1024;

    /// <summary>请求头最大条数（默认 100；超多拒 400）。</summary>
    public int MaxHeaderCount { get; set; } = 100;

    /// <summary>请求体上限（默认 8MB；skinpool import 的 4MB zip 需 ≥4MB；超限拒 413）。</summary>
    public int MaxBodyBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>读取请求行/头的超时（默认 15s；超时关连接，防慢速攻击）。</summary>
    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>读取请求体的超时（默认 30s）。</summary>
    public TimeSpan BodyTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>TLS 握手超时（默认 10s）。</summary>
    public TimeSpan TlsHandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>写响应的超时（默认 30s）。</summary>
    public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>校验取值；非法抛 ArgumentException（App 应在启动阶段暴露）。</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Bind)) Bind = "127.0.0.1";
        if (Port < 0 || Port > 65535) throw new ArgumentException($"port 非法: {Port}");
        if (HttpsPort < 0 || HttpsPort > 65535) throw new ArgumentException($"https.port 非法: {HttpsPort}");
        if (HttpsEnabled && HttpsPort == Port && Port != 0) throw new ArgumentException("https.port 不能与 port 相同");
        if (MaxRequestLineBytes < 64) throw new ArgumentException("MaxRequestLineBytes 过小");
        if (MaxHeaderBytes < 1024) throw new ArgumentException("MaxHeaderBytes 过小");
        if (MaxHeaderCount < 1) throw new ArgumentException("MaxHeaderCount 过小");
        // skinpool import 的 zip 上限 4MB：请求体上限不得低于 4MB（默认 8MB）
        if (MaxBodyBytes < 4 * 1024 * 1024) throw new ArgumentException("MaxBodyBytes 不得小于 4MB（skinpool import 需要）");
        if (HeaderTimeout <= TimeSpan.Zero || BodyTimeout <= TimeSpan.Zero || TlsHandshakeTimeout <= TimeSpan.Zero || WriteTimeout <= TimeSpan.Zero)
            throw new ArgumentException("超时时间必须为正");
    }
}
