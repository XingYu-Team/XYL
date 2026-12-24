// LogRing.cs —— 实时日志环形缓冲（与旧 FeatureLogs.LogRing 同语义）。
// 订阅宿主 LogTee 的整行回调，按 "[yyyy-MM-dd HH:mm:ss] LEVEL 正文" 解析后入队；
// 上限 2000 行，超出丢最旧。线程安全：单个 Gate 保护全部状态，锁内不做 IO。
using System;
using System.Collections.Generic;
using System.Globalization;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>一条缓冲日志行（不可变）。Ts 为空表示未解析成功，此时 Level = "RAW"、Text = 原始整行。</summary>
internal sealed record LogLine(long Seq, string Ts, string Level, string Text);

/// <summary>一次查询结果：MaxSeq 是缓冲当前最大 seq（用于 after 游标），Total/Dropped 是累计统计。</summary>
internal sealed record LogPage(long MaxSeq, long Total, long Dropped, IReadOnlyList<LogLine> Lines);

/// <summary>日志环形缓冲：LogTee 回调入口 + 增量查询。实例由插件创建。</summary>
internal sealed class LogRing
{
    internal const int Capacity = 2000;

    private readonly object _gate = new();
    private readonly LinkedList<LogLine> _ring = new();

    /// <summary>已分配的最大序号（也是缓冲内最大 seq；空缓冲时为 0）。</summary>
    private long _seq;

    /// <summary>累计收到的行数（含已被丢弃的）。</summary>
    private long _total;

    /// <summary>因容量上限被丢弃的行数。</summary>
    private long _dropped;

    /// <summary>
    /// tee 回调入口：必须足够快、绝不抛异常、绝不写日志（否则污染日志流）。
    /// 任何解析/入队异常都静默吞掉，不能让订阅者影响日志主流程。
    /// </summary>
    public void Capture(string line)
    {
        if (line is null) return;
        string ts;
        string level;
        string text;
        try
        {
            Parse(line, out ts, out level, out text);
        }
        catch
        {
            ts = "";
            level = "RAW";
            text = line;
        }

        try
        {
            lock (_gate)
            {
                _seq++;
                _total++;
                _ring.AddLast(new LogLine(_seq, ts, level, text));
                while (_ring.Count > Capacity)
                {
                    _ring.RemoveFirst();
                    _dropped++;
                }
            }
        }
        catch
        {
            // 入队失败（理论上只有 OOM）也不能冒泡到日志总线
        }
    }

    /// <summary>
    /// 按 after / level / q 过滤，按 seq 升序返回最多 limit 行。
    /// level 为空或 "ALL"/"全部" 表示不过滤；q 为正文子串（大小写不敏感）。
    /// </summary>
    public LogPage Query(long after, string level, string keyword, int limit)
    {
        if (limit < 1) limit = 1;
        if (limit > Capacity) limit = Capacity;

        var lv = (level ?? "").Trim().ToUpperInvariant();
        if (lv is "ALL" or "全部") lv = "";
        var kw = keyword ?? "";

        var list = new List<LogLine>(Math.Min(limit, 256));
        long maxSeq;
        long total;
        long dropped;
        lock (_gate)
        {
            maxSeq = _seq;
            total = _total;
            dropped = _dropped;
            for (var node = _ring.First; node is not null; node = node.Next)
            {
                var line = node.Value;
                if (line.Seq <= after) continue;
                if (lv.Length > 0 && !string.Equals(line.Level, lv, StringComparison.OrdinalIgnoreCase)) continue;
                if (kw.Length > 0 && line.Text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(line);
                if (list.Count >= limit) break;
            }
        }
        return new LogPage(maxSeq, total, dropped, list);
    }

    /// <summary>
    /// 解析一行日志。成功时 ts/level/text 分别为时间戳、级别、正文；
    /// 失败时 ts 为空、level 为 "RAW"、text 为整行原文（保证任何内容都能被看到）。
    /// </summary>
    private static void Parse(string raw, out string ts, out string level, out string text)
    {
        ts = "";
        level = "RAW";
        text = raw;

        // 最短形态："[ts]" + " " + 至少一个级别字符
        if (raw.Length < 23 || raw[0] != '[' || raw[20] != ']' || raw[21] != ' ') return;

        var stamp = raw.Substring(1, 19);
        if (!DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) return;

        var rest = raw.Substring(22);
        var i = 0;
        while (i < rest.Length && rest[i] != ' ') i++;
        if (i == 0) return;

        var lv = rest.Substring(0, i).ToUpperInvariant();
        var j = i;
        while (j < rest.Length && rest[j] == ' ') j++;

        ts = stamp;
        level = lv;
        text = j < rest.Length ? rest.Substring(j) : "";
    }
}
