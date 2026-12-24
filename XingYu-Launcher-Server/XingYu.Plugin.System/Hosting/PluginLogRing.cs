// 用途：每插件最近日志环形缓冲（供 /admin/plugins 与 /api/v1/admin/plugins 展示「最近日志」）。
namespace XingYu.PluginSystem;

/// <summary>有界环形日志缓冲（线程安全）。</summary>
public sealed class PluginLogRing
{
    private readonly object _gate = new();
    private readonly string[] _lines;
    private int _next;
    private int _count;

    public PluginLogRing(int capacity = 100)
    {
        if (capacity < 1) capacity = 1;
        _lines = new string[capacity];
    }

    public int Capacity => _lines.Length;

    /// <summary>追加一行（超容量自动覆盖最旧）。行格式由调用方给定，如 "2026-12-24T10:00:00Z INFO 消息"。</summary>
    public void Add(string line)
    {
        if (line is null) return;
        lock (_gate)
        {
            _lines[_next] = line;
            _next = (_next + 1) % _lines.Length;
            if (_count < _lines.Length) _count++;
        }
    }

    /// <summary>最近 n 条，按时间正序（最旧在前）。</summary>
    public IReadOnlyList<string> Recent(int n)
    {
        lock (_gate)
        {
            if (n <= 0) return Array.Empty<string>();
            if (n > _count) n = _count;
            var result = new string[n];
            var start = (_next - n + _lines.Length) % _lines.Length;
            for (var i = 0; i < n; i++) result[i] = _lines[(start + i) % _lines.Length] ?? "";
            return result;
        }
    }

    /// <summary>全部已写入行（时间正序）。</summary>
    public IReadOnlyList<string> Snapshot() => Recent(_count);
}
