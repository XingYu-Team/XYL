// HttpRequestParser.cs —— 自研 HTTP/1.1 请求解析（Content-Length + chunked；畸形/超长头拒 400；无 keep-alive）。
using System.Globalization;
using System.Text;

namespace XingYu.Web.Server.Http;

/// <summary>
/// 站在「连接即请求、一律 Connection: close」的收窄契约下解析 HTTP/1.1：
/// 只接受 GET/POST/OPTIONS 之外的任意 token 方法（路由自行决定）、origin-form 与 OPTIONS *；
/// 请求行/头/正文超限、畸形字符、冲突的 Content-Length/Transfer-Encoding 一律按 <see cref="HttpParseException"/> 拒绝。
/// </summary>
internal sealed class HttpRequestParser
{
    private const int MaxChunkLineBytes = 1024;
    private const int MaxTrailerBytes = 8 * 1024;
    private const int MaxTrailerLines = 100;
    private const long MaxContentLength = int.MaxValue;

    private readonly WebServerOptions _options;

    public HttpRequestParser(WebServerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>读取请求行与请求头。连接在起始前关闭返回 null；畸形/超限抛 <see cref="HttpParseException"/>。</summary>
    public async Task<RequestHead> ReadHeadAsync(BufferedHttpReader reader, CancellationToken ct)
    {
        var budget = Math.Max(_options.MaxHeaderBytes, 1024);
        var maxRequestLine = Math.Max(64, _options.MaxRequestLineBytes);

        // 请求行前允许最多 2 个空行（RFC 容忍；有界）
        string line = null;
        for (var i = 0; i < 3; i++)
        {
            line = await reader.ReadLineAsync(Math.Min(maxRequestLine, budget), ct).ConfigureAwait(false);
            if (line is null) return null;
            budget -= line.Length + 2;
            if (budget < 0) throw new HttpParseException(400, "BAD_REQUEST", "请求头过大");
            if (line.Length > 0) break;
            if (i == 2) throw new HttpParseException(400, "BAD_REQUEST", "请求行缺失");
        }
        if (string.IsNullOrEmpty(line)) throw new HttpParseException(400, "BAD_REQUEST", "请求行缺失");
        if (line.Length > maxRequestLine) throw new HttpParseException(400, "BAD_REQUEST", "请求行过长");

        // 请求行：METHOD SP target SP HTTP/x.y（严格三个以单空格分隔的片段）
        var first = line.IndexOf(' ');
        var last = line.LastIndexOf(' ');
        if (first <= 0 || last <= first || last == line.Length - 1 || line.IndexOf(' ', first + 1) != last)
        {
            throw new HttpParseException(400, "BAD_REQUEST", "请求行格式非法");
        }
        var method = line[..first];
        var rawTarget = line[(first + 1)..last];
        var version = line[(last + 1)..];

        if (method.Length > 16 || !IsToken(method)) throw new HttpParseException(400, "BAD_REQUEST", "请求方法非法");
        if (version != "HTTP/1.1" && version != "HTTP/1.0") throw new HttpParseException(400, "BAD_REQUEST", "不支持的 HTTP 版本");
        for (var i = 0; i < rawTarget.Length; i++)
        {
            var c = rawTarget[i];
            if (c <= 0x20 || c == 0x7f) throw new HttpParseException(400, "BAD_REQUEST", "请求目标含非法字符");
        }
        if (rawTarget.Contains('#')) throw new HttpParseException(400, "BAD_REQUEST", "请求目标不得含片段");

        string path;
        string query;
        if (rawTarget == "*")
        {
            if (!string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)) throw new HttpParseException(400, "BAD_REQUEST", "仅 OPTIONS 允许 * 目标");
            path = "*";
            query = "";
        }
        else
        {
            var origin = rawTarget;
            if (origin.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // absolute-form：剥掉 scheme://authority，只取路径与 query
                var schemeEnd = origin.IndexOf("://", StringComparison.Ordinal) + 3;
                var restStart = -1;
                for (var i = schemeEnd; i < origin.Length; i++)
                {
                    if (origin[i] == '/' || origin[i] == '?') { restStart = i; break; }
                }
                if (restStart < 0) origin = "/";
                else if (origin[restStart] == '?') origin = "/" + origin[restStart..];
                else origin = origin[restStart..];
            }
            if (origin.Length == 0 || origin[0] != '/') throw new HttpParseException(400, "BAD_REQUEST", "请求目标必须以 / 开头");
            var q = origin.IndexOf('?');
            if (q < 0)
            {
                path = DecodePath(origin);
                query = "";
            }
            else
            {
                path = DecodePath(origin[..q]);
                query = origin[(q + 1)..];
            }
            if (path.Length == 0) path = "/";
        }

        // 请求头
        var headers = new HttpHeaderCollection();
        while (true)
        {
            var headerLine = await reader.ReadLineAsync(budget, ct).ConfigureAwait(false);
            if (headerLine is null) throw new HttpParseException(400, "BAD_REQUEST", "请求头不完整");
            budget -= headerLine.Length + 2;
            if (budget < 0) throw new HttpParseException(400, "BAD_REQUEST", "请求头过大");
            if (headerLine.Length == 0) break;
            if (headers.Count >= _options.MaxHeaderCount) throw new HttpParseException(400, "BAD_REQUEST", "请求头过多");

            var colon = headerLine.IndexOf(':');
            if (colon <= 0) throw new HttpParseException(400, "BAD_REQUEST", "请求头格式非法");
            var name = headerLine[..colon];
            if (!IsToken(name)) throw new HttpParseException(400, "BAD_REQUEST", "请求头名称非法");
            var value = headerLine[(colon + 1)..].Trim(' ', '\t');
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c == 0 || (c < 0x20 && c != '\t') || c == 0x7f) throw new HttpParseException(400, "BAD_REQUEST", "请求头值含非法字符");
            }
            headers.Add(name, value);
        }

        // HTTP/1.1 必须有且仅有一个非空 Host
        var hostCount = headers.CountOf("Host");
        if (hostCount > 1) throw new HttpParseException(400, "BAD_REQUEST", "Host 头重复");
        if (version == "HTTP/1.1" && (hostCount != 1 || headers.Get("Host").Length == 0))
            throw new HttpParseException(400, "BAD_REQUEST", "缺少 Host 头");

        // Transfer-Encoding 与 Content-Length 的冲突/取值
        var teValues = headers.GetAll("Transfer-Encoding");
        var clValues = headers.GetAll("Content-Length");
        var isChunked = false;
        if (teValues.Count > 0)
        {
            if (clValues.Count > 0) throw new HttpParseException(400, "BAD_REQUEST", "Transfer-Encoding 与 Content-Length 不能同时出现");
            var tokens = new List<string>();
            foreach (var v in teValues)
            {
                foreach (var part in v.Split(','))
                {
                    var t = part.Trim();
                    if (t.Length > 0) tokens.Add(t.ToLowerInvariant());
                }
            }
            if (tokens.Count != 1 || tokens[0] != "chunked")
                throw new HttpParseException(400, "BAD_REQUEST", "不支持的 Transfer-Encoding");
            isChunked = true;
        }

        long contentLength = 0;
        if (clValues.Count > 0)
        {
            long? parsed = null;
            foreach (var raw in clValues)
            {
                foreach (var part in raw.Split(','))
                {
                    var s = part.Trim();
                    if (s.Length == 0 || s.Length > 19) throw new HttpParseException(400, "BAD_REQUEST", "Content-Length 非法");
                    for (var i = 0; i < s.Length; i++)
                    {
                        if (s[i] < '0' || s[i] > '9') throw new HttpParseException(400, "BAD_REQUEST", "Content-Length 非法");
                    }
                    if (!long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 0 || n > MaxContentLength)
                        throw new HttpParseException(400, "BAD_REQUEST", "Content-Length 非法");
                    if (parsed.HasValue && parsed.Value != n) throw new HttpParseException(400, "BAD_REQUEST", "Content-Length 冲突");
                    parsed = n;
                }
            }
            contentLength = parsed ?? 0;
            if (contentLength > _options.MaxBodyBytes)
                throw new HttpParseException(413, "PAYLOAD_TOO_LARGE", $"请求体超过 {_options.MaxBodyBytes} 字节上限");
        }

        // Expect: 100-continue（HTTP/1.1 且有正文时由 ReadBodyAsync 先回 100）
        var expect = headers.Get("Expect");
        var expectContinue = expect.Length > 0 &&
            expect.Split(';')[0].Trim().Equals("100-continue", StringComparison.OrdinalIgnoreCase);

        return new RequestHead
        {
            Method = method,
            RawTarget = rawTarget,
            Path = path,
            Query = query,
            Version = version,
            Headers = headers,
            ContentLength = contentLength,
            IsChunked = isChunked,
            ExpectContinue = expectContinue,
        };
    }

    /// <summary>读取正文（Content-Length 或 chunked 解码）。超上限抛 413；畸形 chunk 抛 400。</summary>
    public async Task<byte[]> ReadBodyAsync(BufferedHttpReader reader, Stream stream, RequestHead head, CancellationToken ct)
    {
        if (!head.HasBody) return Array.Empty<byte>();

        if (head.ExpectContinue && head.IsHttp11)
        {
            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        if (!head.IsChunked)
        {
            var body = new byte[head.ContentLength];
            if (body.Length > 0) await reader.ReadExactlyAsync(body, 0, body.Length, ct).ConfigureAwait(false);
            return body;
        }

        using var ms = new MemoryStream();
        while (true)
        {
            var sizeLine = await reader.ReadLineAsync(MaxChunkLineBytes, ct).ConfigureAwait(false);
            if (sizeLine is null) throw new HttpParseException(400, "BAD_REQUEST", "chunked 请求体提前结束");
            var semi = sizeLine.IndexOf(';');
            var sizeText = (semi < 0 ? sizeLine : sizeLine[..semi]).Trim();
            if (sizeText.Length == 0 || sizeText.Length > 16) throw new HttpParseException(400, "BAD_REQUEST", "chunk 大小非法");
            for (var i = 0; i < sizeText.Length; i++)
            {
                var c = sizeText[i];
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) throw new HttpParseException(400, "BAD_REQUEST", "chunk 大小非法");
            }
            if (!ulong.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size))
                throw new HttpParseException(400, "BAD_REQUEST", "chunk 大小非法");

            if (size == 0)
            {
                // 读 trailer 直到空行（有界）
                var trailerBudget = MaxTrailerBytes;
                for (var lines = 0; lines < MaxTrailerLines; lines++)
                {
                    var trailer = await reader.ReadLineAsync(trailerBudget, ct).ConfigureAwait(false);
                    if (trailer is null) throw new HttpParseException(400, "BAD_REQUEST", "chunked trailer 不完整");
                    trailerBudget -= trailer.Length + 2;
                    if (trailerBudget < 0) throw new HttpParseException(400, "BAD_REQUEST", "chunked trailer 过大");
                    if (trailer.Length == 0) break;
                    if (lines == MaxTrailerLines - 1) throw new HttpParseException(400, "BAD_REQUEST", "chunked trailer 过多");
                }
                break;
            }

            if (size > (ulong)(_options.MaxBodyBytes - ms.Length))
                throw new HttpParseException(413, "PAYLOAD_TOO_LARGE", $"请求体超过 {_options.MaxBodyBytes} 字节上限");
            await reader.CopyToAsync(ms, (long)size, ct).ConfigureAwait(false);

            // chunk 数据后必须是 CRLF
            var cr = await reader.ReadByteAsync(ct).ConfigureAwait(false);
            var lf = await reader.ReadByteAsync(ct).ConfigureAwait(false);
            if (cr != '\r' || lf != '\n') throw new HttpParseException(400, "BAD_REQUEST", "chunk 结束符非法");
        }
        return ms.ToArray();
    }

    // ------------------------------ 工具 ------------------------------

    private static bool IsToken(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c >= 'a' && c <= 'z') continue;
            if (c >= 'A' && c <= 'Z') continue;
            if (c >= '0' && c <= '9') continue;
            switch (c)
            {
                case '!': case '#': case '$': case '%': case '&': case '\'': case '*': case '+':
                case '-': case '.': case '^': case '_': case '`': case '|': case '~':
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>路径百分号解码（UTF-8）；保留 %2F/%5C/%00 不解析，避免编码斜杠改变路径分段。</summary>
    private static string DecodePath(string path)
    {
        if (path.IndexOf('%') < 0) return path;
        var bytes = new List<byte>(path.Length);
        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '%' && i + 2 < path.Length && TryHex(path[i + 1], out var hi) && TryHex(path[i + 2], out var lo))
            {
                var b = (byte)((hi << 4) | lo);
                if (b == 0x2F || b == 0x5C || b == 0x00)
                {
                    // 保留编码形态
                    bytes.Add((byte)'%');
                    bytes.Add((byte)path[i + 1]);
                    bytes.Add((byte)path[i + 2]);
                }
                else
                {
                    bytes.Add(b);
                }
                i += 2;
            }
            else
            {
                foreach (var b in Encoding.UTF8.GetBytes(c.ToString())) bytes.Add(b);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool TryHex(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }
}
