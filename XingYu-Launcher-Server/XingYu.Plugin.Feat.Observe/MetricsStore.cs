// MetricsStore.cs —— 进程内轻量请求指标（与旧 Metrics.cs 同语义，不落盘）。
// 记录：总量/分状态码计数、耗时、最近 60 秒每秒请求数序列、最近 300 条请求样本、路径热度。
// 线程安全：单个 lock，写入 O(1)，读取做一次快照拷贝。由仪表盘与状态页经 Observe 观察者喂数。
using System;
using System.Collections.Generic;
using System.Linq;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>一条请求样本。</summary>
internal sealed record RequestSample(long At, string Method, string Path, int Status, long Ms, string Ip);

/// <summary>路径热度。</summary>
internal sealed record PathHits(string Path, int Hits);

/// <summary>指标快照（供仪表盘接口手工展开成小写驼峰）。</summary>
internal sealed class MetricsSnapshot
{
    public long Total;
    public long Count2xx;
    public long Count3xx;
    public long Count4xx;
    public long Count5xx;
    public double AvgMs;
    public long MaxMs;
    public int RequestsLast60s;
    public int[] Series = Array.Empty<int>();
    public RequestSample[] Recent = Array.Empty<RequestSample>();
    public PathHits[] TopPaths = Array.Empty<PathHits>();
}

/// <summary>请求指标存储：观察者入口 + 快照。实例由插件创建，随插件卸载一起释放。</summary>
internal sealed class MetricsStore
{
    /// <summary>趋势序列长度（秒）。</summary>
    private const int SeriesSecs = 60;
    /// <summary>环形桶总数（秒）：留 10 分钟余量。</summary>
    private const int BucketCount = 600;
    /// <summary>保留的明细样本上限。</summary>
    private const int RecentMax = 300;

    private readonly object _gate = new();
    private readonly long[] _bucketSecond = new long[BucketCount];
    private readonly int[] _bucketCounts = new int[BucketCount];
    private readonly LinkedList<RequestSample> _recent = new();

    private long _total;
    private long _c2, _c3, _c4, _c5;
    private long _msSum;
    private long _msMax;

    private static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>记一条请求。可从任意线程调用；自身异常不外抛（观察者语义）。</summary>
    public void Record(string method, string path, int status, long ms, string ip)
    {
        try
        {
            var now = NowSec();
            lock (_gate)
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
                if (_bucketSecond[idx] != now)
                {
                    _bucketSecond[idx] = now;
                    _bucketCounts[idx] = 0;
                }
                _bucketCounts[idx]++;

                _recent.AddLast(new RequestSample(now, method ?? "", path ?? "/", status, ms, ip ?? ""));
                while (_recent.Count > RecentMax) _recent.RemoveFirst();
            }
        }
        catch
        {
            // 指标自身故障绝不影响请求处理
        }
    }

    /// <summary>取快照（Series 为最近 60 秒每秒请求数，旧 → 新；Recent/TopPaths 为新 → 旧）。</summary>
    public MetricsSnapshot Snapshot()
    {
        var now = NowSec();
        lock (_gate)
        {
            var series = new int[SeriesSecs];
            var sum = 0;
            for (var i = 0; i < SeriesSecs; i++)
            {
                var sec = now - (SeriesSecs - 1 - i);
                var idx = (int)(sec % BucketCount);
                var c = _bucketSecond[idx] == sec ? _bucketCounts[idx] : 0;
                series[i] = c;
                sum += c;
            }
            var recent = _recent.Reverse().ToArray();
            var top = recent
                .GroupBy(s => s.Path, StringComparer.Ordinal)
                .Select(g => new PathHits(g.Key, g.Count()))
                .OrderByDescending(p => p.Hits)
                .ThenBy(p => p.Path, StringComparer.Ordinal)
                .Take(8)
                .ToArray();
            return new MetricsSnapshot
            {
                Total = _total,
                Count2xx = _c2,
                Count3xx = _c3,
                Count4xx = _c4,
                Count5xx = _c5,
                AvgMs = _total == 0 ? 0 : Math.Round((double)_msSum / _total, 1),
                MaxMs = _msMax,
                RequestsLast60s = sum,
                Series = series,
                Recent = recent,
                TopPaths = top,
            };
        }
    }
}
