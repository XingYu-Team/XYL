// WebResponse.cs —— 管线/插件写出的响应缓冲；由 Web.Server 统一加宿主头并落 socket。
using System.Text;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 一次响应的待写内容（状态码 / Content-Type / 头 / 正文）。
/// 宿主头（CORS、安全头、ALI、Connection: close）不在这里手写，由 Web.Server 写出时统一追加。
/// </summary>
public sealed class WebResponse
{
    private readonly List<KeyValuePair<string, string>> _headers = new();

    /// <summary>HTTP 状态码（默认 200）。</summary>
    public int StatusCode { get; set; } = 200;

    /// <summary>Content-Type（空 = 不写该头；通常 Write* 方法会设置）。</summary>
    public string ContentType { get; set; } = "";

    /// <summary>响应正文原始字节。</summary>
    public byte[] Body { get; set; } = Array.Empty<byte>();

    /// <summary>附加响应头（按写入顺序；同名覆盖，不含宿主头）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers;

    /// <summary>是否已写出响应（管线据此避免重复写/用于异常兜底）。</summary>
    public bool IsStarted { get; private set; }

    /// <summary>设置正文（UTF-8 无 BOM）与 Content-Type，并标记响应已开始。</summary>
    public void SetBody(byte[] body, string contentType, int statusCode = 200)
    {
        Body = body ?? Array.Empty<byte>();
        ContentType = contentType ?? "";
        StatusCode = statusCode;
        IsStarted = true;
    }

    /// <summary>以 UTF-8 文本设置正文并标记响应已开始。</summary>
    public void SetText(string text, string contentType, int statusCode = 200)
    {
        SetBody(Encoding.UTF8.GetBytes(text ?? ""), contentType, statusCode);
    }

    /// <summary>设置/覆盖一个响应头（名字大小写不敏感；值中的 CR/LF 会被剔除，防头注入）。</summary>
    public void SetHeader(string name, string value)
    {
        if (string.IsNullOrEmpty(name)) return;
        var cleanName = name.Trim();
        var cleanValue = (value ?? "").Replace("\r", "").Replace("\n", "");
        for (var i = 0; i < _headers.Count; i++)
        {
            if (string.Equals(_headers[i].Key, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                _headers[i] = new KeyValuePair<string, string>(cleanName, cleanValue);
                return;
            }
        }
        _headers.Add(new KeyValuePair<string, string>(cleanName, cleanValue));
    }

    /// <summary>移除一个响应头（名字大小写不敏感）。</summary>
    public void RemoveHeader(string name)
    {
        for (var i = _headers.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_headers[i].Key, name, StringComparison.OrdinalIgnoreCase)) _headers.RemoveAt(i);
        }
    }

    /// <summary>取响应头（不存在返回空串）。</summary>
    public string GetHeader(string name)
    {
        for (var i = 0; i < _headers.Count; i++)
        {
            if (string.Equals(_headers[i].Key, name, StringComparison.OrdinalIgnoreCase)) return _headers[i].Value;
        }
        return "";
    }

    /// <summary>清空全部内容与头（用于错误兜底重写；IsStarted 复位）。</summary>
    public void Reset()
    {
        StatusCode = 200;
        ContentType = "";
        Body = Array.Empty<byte>();
        _headers.Clear();
        IsStarted = false;
    }
}
