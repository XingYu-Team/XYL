// RequestHead.cs —— 解析后的 HTTP 请求头阶段结果（正文由 ReadBodyAsync 另读，便于分段超时与 100-continue）。
namespace XingYu.Web.Server.Http;

/// <summary>请求行 + 请求头解析结果。</summary>
internal sealed class RequestHead
{
    public string Method { get; init; } = "GET";
    public string RawTarget { get; init; } = "/";
    public string Path { get; init; } = "/";
    public string Query { get; init; } = "";
    public string Version { get; init; } = "HTTP/1.1";
    public HttpHeaderCollection Headers { get; init; } = new();
    public long ContentLength { get; init; }
    public bool IsChunked { get; init; }
    public bool ExpectContinue { get; init; }

    public bool HasBody => IsChunked || ContentLength > 0;
    public bool IsHttp11 => string.Equals(Version, "HTTP/1.1", StringComparison.Ordinal);
}
