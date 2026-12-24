using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XingYu.Sdk;

/// <summary>响应写出目标：由 Web 层实现，ReqCtx 只负责组装状态/头/正文。</summary>
public interface IResponseSink
{
    Task WriteAsync(int status, string contentType, IReadOnlyDictionary<string, string> headers, byte[] body);
}

/// <summary>单次请求快照 + 响应写出器。由 Web 层创建，插件只读请求成员并调用 Write*Async。</summary>
public sealed class ReqCtx
{
    public const string JsonContentType = "application/json; charset=utf-8";
    public const string HtmlContentType = "text/html; charset=utf-8";
    public const string TextContentType = "text/plain; charset=utf-8";

    private static readonly IReadOnlyDictionary<string, string> EmptyMap = new Dictionary<string, string>();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IResponseSink _sink;
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private bool _started;
    private int _status;

    public ReqCtx(
        string method,
        string path,
        IReadOnlyDictionary<string, string>? query,
        IReadOnlyDictionary<string, string>? headers,
        string? bodyText,
        string? remoteIp,
        string? bearerToken,
        string? host,
        string? scheme,
        IResponseSink sink,
        byte[]? bodyBytes = null,
        string? language = null)
    {
        Method = (method ?? "GET").ToUpperInvariant();
        Path = string.IsNullOrEmpty(path) ? "/" : path;
        Query = query ?? EmptyMap;
        Headers = headers ?? EmptyMap;
        BodyText = bodyText ?? "";
        BodyBytes = bodyBytes ?? Encoding.UTF8.GetBytes(BodyText);
        RemoteIp = remoteIp ?? "";
        BearerToken = bearerToken;
        Host = host ?? "";
        Scheme = string.IsNullOrEmpty(scheme) ? "http" : scheme;
        // N1：请求语言（由 Web 管线协商后传入；未传/空 = 默认 zh-CN）。
        Language = string.IsNullOrWhiteSpace(language) ? LanguageTags.Default : language;
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    }

    public string Method { get; }
    public string Path { get; }
    public IReadOnlyDictionary<string, string> Query { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string BodyText { get; }
    /// <summary>原始请求体字节（不经过文本解码）；B 级 zip 导入等二进制上传使用。未传 bodyBytes 时由 BodyText 的 UTF-8 编码得到。</summary>
    public byte[] BodyBytes { get; }
    public string RemoteIp { get; }
    public string? BearerToken { get; }
    public string Host { get; }
    public string Scheme { get; }
    /// <summary>本次请求协商出的文案语言（zh-CN / en；默认 zh-CN）。插件调用 ILocalizer.T 时传它。</summary>
    public string Language { get; }

    public bool ResponseStarted => _started;
    public int StatusCode => _status;

    /// <summary>追加/覆盖一个响应头（必须在响应开始写出前调用）。</summary>
    public void SetHeader(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_started) return;
        _headers[name] = value ?? "";
    }

    /// <summary>成功信封：{"ok":true,"data":…}。</summary>
    public Task WriteOkAsync(object? data, int status = 200)
        => WriteEnvelopeAsync(new Dictionary<string, object?> { ["ok"] = true, ["data"] = data }, status);

    /// <summary>失败信封：{"ok":false,"error":{"code","message"}}。</summary>
    public Task WriteErrorAsync(string code, string message, int status = 400)
        => WriteEnvelopeAsync(new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["error"] = new Dictionary<string, object?> { ["code"] = code ?? ErrorCodes.Internal, ["message"] = message ?? "" },
        }, status);

    /// <summary>原生 JSON（不套信封）——用于 /api/yggdrasil/* 或自定义响应。</summary>
    public Task WriteJsonAsync(object? payload, int status = 200)
        => WriteRawAsync(status, JsonContentType, JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));

    public Task WriteHtmlAsync(string html, int status = 200)
        => WriteRawAsync(status, HtmlContentType, Encoding.UTF8.GetBytes(html ?? ""));

    public Task WriteTextAsync(string text, int status = 200, string contentType = TextContentType)
        => WriteRawAsync(status, contentType ?? TextContentType, Encoding.UTF8.GetBytes(text ?? ""));

    public Task WriteBytesAsync(byte[] bytes, string contentType, int status = 200)
        => WriteRawAsync(status, contentType ?? "application/octet-stream", bytes ?? Array.Empty<byte>());

    public Task WriteEmptyAsync(int status = 204)
        => WriteRawAsync(status, "", Array.Empty<byte>());

    private Task WriteEnvelopeAsync(object payload, int status)
        => WriteRawAsync(status, JsonContentType, JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));

    private async Task WriteRawAsync(int status, string contentType, byte[] body)
    {
        if (_started) throw new InvalidOperationException("response already started");
        _started = true;
        _status = status;
        if (!string.IsNullOrEmpty(contentType)) _headers["Content-Type"] = contentType;
        await _sink.WriteAsync(status, contentType, _headers, body).ConfigureAwait(false);
    }
}
