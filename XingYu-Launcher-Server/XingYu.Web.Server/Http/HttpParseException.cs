// HttpParseException.cs —— HTTP 解析失败（携带应回写的状态码与 v1 信封错误码）。
namespace XingYu.Web.Server.Http;

/// <summary>解析失败：StatusCode 为应回写的 HTTP 状态（400/413），Code 为信封错误码（BAD_REQUEST / PAYLOAD_TOO_LARGE）。</summary>
internal sealed class HttpParseException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public HttpParseException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
