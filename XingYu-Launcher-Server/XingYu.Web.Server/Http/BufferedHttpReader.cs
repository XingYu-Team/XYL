// BufferedHttpReader.cs —— 带缓冲的 HTTP 字节读取器：按行读请求行/头/块大小，精确读正文。
using System.Text;

namespace XingYu.Web.Server.Http;

/// <summary>
/// 从连接流上按行/按字节读取。自带 8KB 缓冲，读头时多读的字节会留给后续正文读取。
/// 行尾接受 CRLF 或 LF；裸 CR、超长行一律抛 <see cref="HttpParseException"/>（400）。
/// </summary>
internal sealed class BufferedHttpReader
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private int _pos;
    private int _len;

    public BufferedHttpReader(Stream stream, int bufferSize = 8192)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _buffer = new byte[bufferSize > 0 ? bufferSize : 8192];
    }

    private async ValueTask<bool> EnsureAsync(CancellationToken ct)
    {
        if (_pos < _len) return true;
        _pos = 0;
        _len = 0;
        var n = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
        if (n <= 0) return false;
        _len = n;
        return true;
    }

    /// <summary>读一行（不含行尾）；行内容超过 maxBytes 抛 400；EOF 且未读到任何字节返回 null。</summary>
    public async ValueTask<string> ReadLineAsync(int maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0) maxBytes = 0;
        var bytes = new List<byte>(Math.Min(128, maxBytes + 1));
        while (true)
        {
            if (!await EnsureAsync(ct).ConfigureAwait(false))
            {
                if (bytes.Count == 0) return null;
                throw new HttpParseException(400, "BAD_REQUEST", "请求在行中途结束");
            }
            var b = _buffer[_pos++];
            if (b == (byte)'\n') return Utf8NoBom.GetString(bytes.ToArray());
            if (b == (byte)'\r')
            {
                if (!await EnsureAsync(ct).ConfigureAwait(false)) throw new HttpParseException(400, "BAD_REQUEST", "请求行/请求头含非法回车");
                if (_buffer[_pos] != (byte)'\n') throw new HttpParseException(400, "BAD_REQUEST", "请求行/请求头含非法回车");
                _pos++;
                return Utf8NoBom.GetString(bytes.ToArray());
            }
            if (bytes.Count >= maxBytes) throw new HttpParseException(400, "BAD_REQUEST", "请求行或请求头过长");
            bytes.Add(b);
        }
    }

    /// <summary>精确读满 dst[offset..offset+count]；不足抛 400。</summary>
    public async ValueTask ReadExactlyAsync(byte[] dst, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            if (_pos >= _len)
            {
                var n = await _stream.ReadAsync(dst.AsMemory(offset, count), ct).ConfigureAwait(false);
                if (n <= 0) throw new HttpParseException(400, "BAD_REQUEST", "请求体不完整");
                offset += n;
                count -= n;
                continue;
            }
            var take = Math.Min(count, _len - _pos);
            Buffer.BlockCopy(_buffer, _pos, dst, offset, take);
            _pos += take;
            offset += take;
            count -= take;
        }
    }

    /// <summary>读 1 字节；EOF 返回 -1。</summary>
    public async ValueTask<int> ReadByteAsync(CancellationToken ct)
    {
        if (!await EnsureAsync(ct).ConfigureAwait(false)) return -1;
        return _buffer[_pos++];
    }

    /// <summary>把恰好 count 字节拷入 dst（chunked 正文用）；不足抛 400。</summary>
    public async ValueTask CopyToAsync(Stream dst, long count, CancellationToken ct)
    {
        while (count > 0)
        {
            if (!await EnsureAsync(ct).ConfigureAwait(false)) throw new HttpParseException(400, "BAD_REQUEST", "请求体提前结束");
            var take = (int)Math.Min(count, _len - _pos);
            await dst.WriteAsync(_buffer.AsMemory(_pos, take), ct).ConfigureAwait(false);
            _pos += take;
            count -= take;
        }
    }
}
