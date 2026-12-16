// Metrics.cs —— 进程内轻量请求指标（无第三方依赖、无落盘）
// 记录：总量/分状态码计数、耗时、最近 60 秒每秒请求数序列、最近 300 条请求样本、路径热度。
// 用途：仪表盘（趋势、TOP 路径）、状态页、审计（按时间回看）。
// 线程安全：单个 lock，写入是 O(1)，读取做一次快照拷贝（几百个元素，代价可忽略）。
namespace Xyl;

/// <summary>一条请求样本。</summary>
internal sealed record RequestSample(long At, string Method, string Path, int Status, long Ms, string Ip);

/// <summary>路径热度。</summary>
internal sealed record PathHits(string Path, int Hits);

/// <summary>指标快照（供 System.Text.Json 直接序列化）。</summary>
internal sealed record MetricsSnapshot(
    long Total,
    long Count2xx,
    long Count3xx,
    long Count4xx,
    long Count5xx,
    double AvgMs,
    long MaxMs,
    int RequestsLast60s,
    IReadOnlyList<int> Series,
    IReadOnlyList<RequestSample> Recent,
    IReadOnlyList<PathHits> TopPaths);

internal static class Metrics
{
    /// <summary>趋势序列长度（秒）。</summary>
    private const int SeriesSecs = 60;
    /// <summary>环形桶总数（秒）：留 10 分钟余量，便于将来加长窗口。</summary>
    private const int BucketCount = 600;
    /// <summary>保留的明细样本上限。</summary>
    private const int RecentMax = 300;

    private static readonly object Gate = new();
    private static readonly long[] BucketSecond = new long[BucketCount];
    private static readonly int[] BucketCounts = new int[BucketCount];
    private static readonly LinkedList<RequestSample> Recent = new();

    private static long _total;
    private static long _c2, _c3, _c4, _c5;
    private static long _msSum;
    private static long _msMax;

    private static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>记一条请求。可从任意线程调用。</summary>
    internal static void Record(string method, string path, int status, long ms, string ip)
    {
        var now = NowSec();
        lock (Gate)
        {
            _total++;
            switch (status / 100)
            {
                case 2: _c2++; break;
                case 3: _c3++; break;
                case 4: _c4++; break;
                case 5: _c5++; break;
            }
            _msSum += ms < 0 ? 0 : ms;
            if (ms > _msMax) _msMax = ms;

            var idx = (int)(now % BucketCount);
            if (BucketSecond[idx] != now)
            {
                BucketSecond[idx] = now;
                BucketCounts[idx] = 0;
            }
            BucketCounts[idx]++;

            Recent.AddLast(new RequestSample(now, method, path, status, ms, ip));
            while (Recent.Count > RecentMax) Recent.RemoveFirst();
        }
    }

    /// <summary>最近 N 秒的请求数（N 上限 600）。</summary>
    /// <summary>
    /// 最近 N 秒的请求数（N 上限 600）。带 pathContains 时按最近 300 条明细过滤（近似）；
    /// 不带过滤时**走每秒环形桶**——明细表只有 300 条上限，用它在高流量下会严重低估。
    /// </summary>
    internal static int Count(string? pathContains = null, int seconds = SeriesSecs)
    {
        var now = NowSec();
        var span = Math.Clamp(seconds, 1, BucketCount);
        var from = now - span + 1;
        lock (Gate)
        {
            if (pathContains is not null)
            {
                return Recent.Count(s => s.At >= from &&
                                         s.Path.Contains(pathContains, StringComparison.Ordinal));
            }
            var sum = 0;
            for (var sec = from; sec <= now; sec++)
            {
                var idx = (int)(sec % BucketCount);
                if (BucketSecond[idx] == sec) sum += BucketCounts[idx];
            }
            return sum;
        }
    }

    /// <summary>取快照（Series 为最近 60 秒每秒请求数，旧 → 新）。</summary>
    internal static MetricsSnapshot Snapshot()
    {
        var now = NowSec();
        lock (Gate)
        {
            var series = new int[SeriesSecs];
            var sum = 0;
            for (var i = 0; i < SeriesSecs; i++)
            {
                var sec = now - (SeriesSecs - 1 - i);
                var idx = (int)(sec % BucketCount);
                var c = BucketSecond[idx] == sec ? BucketCounts[idx] : 0;
                series[i] = c;
                sum += c;
            }
            // 新 → 旧
            var recent = Recent.Reverse().ToArray();
            var top = recent
                .GroupBy(s => s.Path, StringComparer.Ordinal)
                .Select(g => new PathHits(g.Key, g.Count()))
                .OrderByDescending(p => p.Hits)
                .ThenBy(p => p.Path, StringComparer.Ordinal)
                .Take(8)
                .ToArray();
            return new MetricsSnapshot(
                _total, _c2, _c3, _c4, _c5,
                _total == 0 ? 0 : Math.Round((double)_msSum / _total, 1),
                _msMax,
                sum,
                series,
                recent,
                top);
        }
    }

    /// <summary>最近 N 秒的请求样本（新 → 旧，最多 300 条）。</summary>
    internal static RequestSample[] RecentFrom(long atOrAfterUnix)
    {
        lock (Gate)
        {
            return Recent.Where(s => s.At >= atOrAfterUnix).Reverse().ToArray();
        }
    }
}
