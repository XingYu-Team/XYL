// HttpResponseWriter.cs —— 响应写出：统一追加 CORS / 安全头（HTTPS 加 HSTS）/ ALI（仅 HTML）/ Content-Length / Connection: close。
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using XingYu.Web.Server.Core;

namespace XingYu.Web.Server.Http;

/// <summary>
/// 把一个 <see cref="WebResponse"/> 写成 HTTP/1.1 响应。宿主头在此统一追加（实现者不逐页手写）：
/// CORS 恒有；安全头受 securityHeaders 开关；HSTS 仅 HTTPS；ALI 仅 text/html；一律 Connection: close。
/// 204/304/1xx 强制无正文（Content-Length: 0）。
/// </summary>
internal static class HttpResponseWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> TransportHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Connection", "Transfer-Encoding", "Trailer", "Upgrade", "Keep-Alive", "Proxy-Connection", "TE", "Content-Type",
    };

    /// <summary>写响应并 flush。includeBody=false 用于 HEAD（当前不路由 HEAD，保留能力）。</summary>
    public static async Task WriteAsync(
        Stream stream,
        WebResponse response,
        bool isHttps,
        bool securityHeaders,
        CancellationToken ct,
        bool includeBody = true)
    {
        var status = response.StatusCode;
        if (status < 100 || status > 599) status = 500;
        var body = response.Body ?? Array.Empty<byte>();
        var contentType = response.ContentType ?? "";
        if (status == 204 || status == 304 || (status >= 100 && status < 200))
        {
            body = Array.Empty<byte>();
            if (status == 204 || status == 304) contentType = "";
        }

        var headers = new List<KeyValuePair<string, string>>();

        void Set(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) return;
            var clean = (value ?? "").Replace("\r", "").Replace("\n", "");
            for (var i = 0; i < headers.Count; i++)
            {
                if (string.Equals(headers[i].Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    headers[i] = new KeyValuePair<string, string>(name, clean);
                    return;
                }
            }
            headers.Add(new KeyValuePair<string, string>(name, clean));
        }

        // 业务/插件自定义头（传输类与 Content-Type 由宿主接管）
        foreach (var kv in response.Headers)
        {
            if (TransportHeaders.Contains(kv.Key ?? "")) continue;
            Set(kv.Key, kv.Value);
        }
        if (contentType.Length > 0) Set("Content-Type", contentType);
        Set("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture));
        Set("Connection", "close");

        WebHeaders.ApplyCors(Set);
        if (securityHeaders) WebHeaders.ApplySecurityHeaders(Set, isHttps);
        if (WebHeaders.IsHtml(contentType)) WebHeaders.ApplyAli(Set);

        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        foreach (var kv in headers)
        {
            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }
        sb.Append("\r\n");

        var head = Encoding.UTF8.GetBytes(sb.ToString());
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (includeBody && body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>构造 v1 信封错误响应（解析失败等传输层错误用）。</summary>
    public static WebResponse BuildError(int status, string code, string message)
    {
        var payload = new Dictionary<string, object>
        {
            ["ok"] = false,
            ["error"] = new Dictionary<string, object> { ["code"] = code ?? "BAD_REQUEST", ["message"] = message ?? "" },
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var response = new WebResponse();
        response.SetBody(bytes, "application/json; charset=utf-8", status);
        return response;
    }

    /// <summary>状态码原因短语（常见码；未知回落 Status）。</summary>
    public static string ReasonPhrase(int status)
    {
        switch (status)
        {
            case 100: return "Continue";
            case 200: return "OK";
            case 201: return "Created";
            case 204: return "No Content";
            case 206: return "Partial Content";
            case 301: return "Moved Permanently";
            case 302: return "Found";
            case 304: return "Not Modified";
            case 307: return "Temporary Redirect";
            case 308: return "Permanent Redirect";
            case 400: return "Bad Request";
            case 401: return "Unauthorized";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 405: return "Method Not Allowed";
            case 408: return "Request Timeout";
            case 409: return "Conflict";
            case 411: return "Length Required";
            case 413: return "Payload Too Large";
            case 415: return "Unsupported Media Type";
            case 417: return "Expectation Failed";
            case 429: return "Too Many Requests";
            case 431: return "Request Header Fields Too Large";
            case 500: return "Internal Server Error";
            case 501: return "Not Implemented";
            case 502: return "Bad Gateway";
            case 503: return "Service Unavailable";
            case 504: return "Gateway Timeout";
            default: return "Status";
        }
    }
}
