// WebRequest.cs —— 传输无关的请求快照（Web.Server 解析后交给管线；管线再转成 SDK ReqCtx）。
using System.Text;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 一次 HTTP 请求的只读快照。由 Web.Server 从 TCP/TLS 连接解析构造，
/// 经管线转成 SDK ReqCtx 传给插件；插件永远拿不到本类型/裸连接。
/// </summary>
public sealed class WebRequest
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>HTTP 方法（原样，如 GET/POST/OPTIONS）。</summary>
    public string Method { get; init; } = "GET";

    /// <summary>解码后的路径（不含 query）。</summary>
    public string Path { get; init; } = "/";

    /// <summary>原始 query（不含前导 '?'，未解码）。</summary>
    public string Query { get; init; } = "";

    /// <summary>原始请求目标（如 /api/v1/health?x=1）。</summary>
    public string RawTarget { get; init; } = "/";

    /// <summary>协议版本（如 HTTP/1.1）。</summary>
    public string Version { get; init; } = "HTTP/1.1";

    /// <summary>解析后的请求头（名字大小写不敏感；重复头以 ", " 合并）。</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>请求体原始字节（Content-Length 或 chunked 解出的内容；无体 = 空数组）。</summary>
    public byte[] Body { get; init; } = Array.Empty<byte>();

    /// <summary>请求体 UTF-8 文本（无 BOM；空体 = 空串）。</summary>
    public string BodyText => Body.Length == 0 ? "" : Utf8NoBom.GetString(Body);

    /// <summary>连接对端 IP（未受信代理归一前）。</summary>
    public string PeerIp { get; init; } = "";

    /// <summary>
    /// 客户端 IP：连接对端为受信代理时取 X-Forwarded-For 最左项，否则一律连接对端。
    /// 由 Web.Server 用 <see cref="TrustedProxies"/> 在构造前解析。
    /// </summary>
    public string RemoteIp { get; init; } = "";

    /// <summary>是否经 HTTPS 连接。</summary>
    public bool IsHttps { get; init; }

    /// <summary>带前导 '?' 的 query（无 query 时为空串）。</summary>
    public string QueryString => Query.Length == 0 ? "" : "?" + Query;

    /// <summary>取请求头（不存在返回空串；名字大小写不敏感）。</summary>
    public string Header(string name)
    {
        return name is not null && Headers.TryGetValue(name, out var v) ? v ?? "" : "";
    }
}
