// OnlineStore.cs —— 最近进服（近似活跃）内存存储（hasJoined 观察者）。
// 语义沿用旧 FeatureOnline：只记"最近一次成功进服握手的时间"，不是在线人数，不落盘。
using System;
using System.Collections.Generic;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>单个玩家的记录（引用类型，便于锁内就地更新）。</summary>
internal sealed class OnlineSeen
{
    internal long LastSeenAt;
    internal int HitsToday;
    internal long DayKey;
}

/// <summary>接口输出：一个玩家的最近进服记录。</summary>
internal sealed record OnlineItem(string Username, long LastSeenAt, long AgeSec, int HitsToday);

/// <summary>接口输出：一个小时桶。</summary>
internal sealed record OnlineHour(long HourStart, int Hits);

/// <summary>最近进服存储：用户名 → 最近进服时间/今日次数，按小时累加握手次数（168 桶）。</summary>
internal sealed class OnlineStore
{
    /// <summary>最多记录的用户名数量，超出按最早记录淘汰。</summary>
    internal const int MaxTracked = 1000;
    internal const int HourBuckets = 168;
    internal const int ItemsMax = 200;
    private const int NameMaxLen = 64;

    private readonly object _gate = new();
    /// <summary>用户名 → 记录。忽略大小写，避免 Steve/steve 各占一条。</summary>
    private readonly Dictionary<string, OnlineSeen> _tracked = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>首次记录顺序（只用于超限淘汰，重复用户名不会重复入队）。</summary>
    private readonly Queue<string> _arrival = new();
    private readonly long[] _hourHits = new long[HourBuckets];
    private readonly long[] _hourStamp = CreateStamps();

    private static long[] CreateStamps()
    {
        var arr = new long[HourBuckets];
        Array.Fill(arr, -1L);
        return arr;
    }

    /// <summary>记一次成功进服握手（用户名长度 >64 忽略）。</summary>
    public void Record(string username, long nowUnix)
    {
        try
        {
            if (string.IsNullOrEmpty(username) || username.Length > NameMaxLen) return;
            var hour = nowUnix / 3600;
            var idx = (int)(hour % HourBuckets);
            if (idx < 0) idx += HourBuckets;
            var day = LocalDayKey(nowUnix);

            lock (_gate)
            {
                if (_tracked.TryGetValue(username, out var seen))
                {
                    seen.LastSeenAt = nowUnix;
                    if (seen.DayKey != day)
                    {
                        // 跨天：今日次数从 0 重新算
                        seen.DayKey = day;
                        seen.HitsToday = 0;
                    }
                    seen.HitsToday++;
                }
                else
                {
                    if (_tracked.Count >= MaxTracked) EvictOldestLocked();
                    _tracked[username] = new OnlineSeen { LastSeenAt = nowUnix, HitsToday = 1, DayKey = day };
                    _arrival.Enqueue(username);
                }

                if (_hourStamp[idx] != hour)
                {
                    _hourStamp[idx] = hour;
                    _hourHits[idx] = 0;
                }
                _hourHits[idx]++;
            }
        }
        catch
        {
            // 观察者语义：任何异常自己吞掉
        }
    }

    /// <summary>淘汰最早记录的一个用户名（队列里可能残留已被淘汰的名字，跳过即可）。</summary>
    private void EvictOldestLocked()
    {
        while (_arrival.Count > 0)
        {
            var oldest = _arrival.Dequeue();
            if (_tracked.Remove(oldest)) return;
        }
    }

    /// <summary>本地时区的"天序号"，用于"今日握手次数"的跨天重置。</summary>
    private static long LocalDayKey(long unix)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().Date.Ticks / TimeSpan.TicksPerDay;
        }
        catch (ArgumentOutOfRangeException)
        {
            return unix / 86400;
        }
    }

    /// <summary>锁内拷出一份玩家快照（用户名、最近进服时间、今日次数）。</summary>
    public List<(string Name, long LastSeenAt, int HitsToday)> Snapshot(long now)
    {
        var today = LocalDayKey(now);
        lock (_gate)
        {
            var list = new List<(string Name, long LastSeenAt, int HitsToday)>(_tracked.Count);
            foreach (var kv in _tracked)
            {
                var hits = kv.Value.DayKey == today ? kv.Value.HitsToday : 0;
                list.Add((kv.Key, kv.Value.LastSeenAt, hits));
            }
            return list;
        }
    }

    /// <summary>锁内拷出近 hours 小时的每小时握手次数（旧 → 新）。</summary>
    public List<OnlineHour> HourSeries(long now, int hours)
    {
        var currentHour = now / 3600;
        var list = new List<OnlineHour>(hours);
        lock (_gate)
        {
            for (var i = hours - 1; i >= 0; i--)
            {
                var hour = currentHour - i;
                var idx = (int)(hour % HourBuckets);
                if (idx < 0) idx += HourBuckets;
                var hits = _hourStamp[idx] == hour ? (int)_hourHits[idx] : 0;
                list.Add(new OnlineHour(hour * 3600, hits));
            }
        }
        return list;
    }
}
