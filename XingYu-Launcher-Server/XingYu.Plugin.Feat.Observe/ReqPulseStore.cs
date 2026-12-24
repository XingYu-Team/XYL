// ReqPulseStore.cs —— 请求画像内存存储（来源 IP / UA / 启动器家族 / 可疑来源）。
// 隐私与内存保护（硬约束，沿用旧 FeatureReqPulse）：只存内存、一个字节都不落盘；
// UA 截断到 200 字符；IP 上限 500、UA 上限 300、可疑来源上限 50（按 LastAt 最旧淘汰）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>一个来源 IP 的累计画像（只存内存）。</summary>
internal sealed class PulseIpEntry
{
    internal const int WindowMinutes = 10;

    internal long Count;
    internal long Failed;
    internal long FirstAt;
    internal long LastAt;

    /// <summary>每个 IP 固定 10 个分钟桶：下标 = 分钟号 % 10，值 = 该分钟号。</summary>
    private readonly long[] _minute = new long[WindowMinutes];
    private readonly long[] _minuteCount = new long[WindowMinutes];

    internal PulseIpEntry(long now)
    {
        FirstAt = now;
        LastAt = now;
        for (var i = 0; i < WindowMinutes; i++) _minute[i] = -1;
    }

    /// <summary>记一次失败，返回该 IP 最近 10 分钟内的失败总数（常数级：固定 10 次比较）。</summary>
    internal long AddFailure(long minute)
    {
        var idx = (int)(((minute % WindowMinutes) + WindowMinutes) % WindowMinutes);
        if (_minute[idx] != minute)
        {
            _minute[idx] = minute;
            _minuteCount[idx] = 0;
        }
        _minuteCount[idx]++;
        return WindowFailed(minute);
    }

    /// <summary>最近 10 分钟（含当前分钟）的失败数。过期桶不清理，靠分钟号比较自然失效。</summary>
    internal long WindowFailed(long minute)
    {
        long sum = 0;
        for (var i = 0; i < WindowMinutes; i++)
        {
            var m = _minute[i];
            if (m < 0) continue;
            var diff = minute - m;
            if (diff < 0 || diff >= WindowMinutes) continue;
            sum += _minuteCount[i];
        }
        return sum;
    }
}

/// <summary>一个 User-Agent 的累计画像（只存内存，已截断到 200 字符）。</summary>
internal sealed class PulseUaEntry
{
    internal long Count;
    internal long LastAt;

    internal PulseUaEntry(long now)
    {
        LastAt = now;
    }
}

/// <summary>一条可疑来源（同一 IP 10 分钟内失败 ≥ 10 次）。</summary>
internal sealed class PulseSuspiciousEntry
{
    internal long Failed;
    internal long LastAt;

    internal PulseSuspiciousEntry(long failed, long now)
    {
        Failed = failed;
        LastAt = now;
    }
}

/// <summary>接口输出：一条来源 IP。</summary>
internal sealed class PulseIpRow
{
    internal string Ip = "";
    internal long Count;
    internal long Failed;
    internal long FirstAt;
    internal long LastAt;
}

/// <summary>接口输出：一条 UA。</summary>
internal sealed class PulseUaRow
{
    internal string Ua = "";
    internal long Count;
    internal long LastAt;
}

/// <summary>接口输出：一个启动器家族。</summary>
internal sealed class PulseFamilyRow
{
    internal string Family = "";
    internal long Count;
}

/// <summary>接口输出：一条可疑来源。</summary>
internal sealed class PulseSuspiciousRow
{
    internal string Ip = "";
    internal long Failed;
    internal long LastAt;
}

/// <summary>一次查询的完整快照（锁内构建，锁外序列化）。</summary>
internal sealed class PulseSnapshot
{
    internal long Now;
    internal List<PulseIpRow> Ips = new();
    internal List<PulseUaRow> Uas = new();
    internal List<PulseFamilyRow> Families = new();
    internal List<PulseSuspiciousRow> Suspicious = new();
    internal int CountIps;
    internal int CountUas;
    internal int CountSuspicious;
    internal long Failed10m;
}

/// <summary>请求画像存储：来源 IP、UA、启动器家族、可疑来源（全部只存内存）。</summary>
internal sealed class ReqPulseStore
{
    private const int IpMax = 500;
    private const int UaMax = 300;
    private const int SuspiciousMax = 50;
    private const int UaLenMax = 200;
    private const long SuspiciousThreshold = 10;
    private const long SuspiciousTtlSec = 600;
    private const int ListMax = 100;

    private const string AssetPrefix = "/assets/";
    private const string PanelAssetPrefix = "/panel/asset/";
    private const string HealthPath = "/api/v1/health";

    private const string FamilyAuthlib = "authlib-injector";
    private const string FamilyHmcl = "HMCL";
    private const string FamilyPcl = "PCL";
    private const string FamilyBakaxl = "BakaXL";
    private const string FamilyMinecraft = "Minecraft";
    private const string FamilyBrowser = "浏览器";
    private const string FamilyOther = "其他";

    private static readonly string[] FamilyOrder =
    {
        FamilyAuthlib, FamilyHmcl, FamilyPcl, FamilyBakaxl, FamilyMinecraft, FamilyBrowser, FamilyOther,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, PulseIpEntry> _ips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PulseUaEntry> _uas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PulseSuspiciousEntry> _suspicious = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _families = new(StringComparer.Ordinal);

    public ReqPulseStore()
    {
        foreach (var f in FamilyOrder) _families[f] = 0;
    }

    private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>观察者入口：记 source IP、User-Agent、家族与可疑来源。任何异常自己吞掉。</summary>
    public void Capture(string ip, string userAgent, int status, string method, string path, long nowUnix)
    {
        try
        {
            if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)) return;   // 预检不算
            path ??= "/";
            if (path.StartsWith(AssetPrefix, StringComparison.Ordinal) ||
                path.StartsWith(PanelAssetPrefix, StringComparison.Ordinal)) return;             // 静态资源噪音
            if (string.Equals(path, HealthPath, StringComparison.Ordinal)) return;               // 探活噪音

            if (string.IsNullOrWhiteSpace(ip)) ip = "-";
            var ua = NormalizeUa(userAgent);
            var failed = status >= 400;

            Record(ip, ua, failed, nowUnix, nowUnix / 60);
        }
        catch
        {
            // 采集自身故障绝不能影响已写完的响应
        }
    }

    /// <summary>UA 归一：控制字符替换为空格、去首尾空白、截断到 200 字符（不留下孤立代理项）。</summary>
    private static string NormalizeUa(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = raw.Trim();

        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            sb.Append(c < 0x20 || c == (char)0x7f ? ' ' : c);
        }
        s = sb.ToString();

        if (s.Length > UaLenMax)
        {
            s = s.Substring(0, UaLenMax);
            if (s.Length > 0 && char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1);
        }
        return s;
    }

    private void Record(string ip, string ua, bool failed, long now, long minute)
    {
        lock (_gate)
        {
            // ---- 来源 IP ----
            if (!_ips.TryGetValue(ip, out var ipEntry))
            {
                if (_ips.Count >= IpMax) EvictOldestIpLocked();
                ipEntry = new PulseIpEntry(now);
                _ips[ip] = ipEntry;
            }
            ipEntry.Count++;
            ipEntry.LastAt = now;
            if (ipEntry.FirstAt <= 0) ipEntry.FirstAt = now;

            if (failed)
            {
                ipEntry.Failed++;
                var windowFailed = ipEntry.AddFailure(minute);
                if (windowFailed >= SuspiciousThreshold) UpsertSuspiciousLocked(ip, windowFailed, now);
            }

            // ---- User-Agent ----
            if (!_uas.TryGetValue(ua, out var uaEntry))
            {
                if (_uas.Count >= UaMax) EvictOldestUaLocked();
                uaEntry = new PulseUaEntry(now);
                _uas[ua] = uaEntry;
            }
            uaEntry.Count++;
            uaEntry.LastAt = now;

            // ---- 启动器家族（每次请求都计一次） ----
            var family = Classify(ua);
            _families.TryGetValue(family, out var famCount);
            _families[family] = famCount + 1;
        }
    }

    private void EvictOldestIpLocked()
    {
        string oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in _ips)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) _ips.Remove(oldestKey);
    }

    private void EvictOldestUaLocked()
    {
        string oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in _uas)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) _uas.Remove(oldestKey);
    }

    private void UpsertSuspiciousLocked(string ip, long failed, long now)
    {
        if (_suspicious.TryGetValue(ip, out var entry))
        {
            entry.Failed = failed;
            entry.LastAt = now;
            return;
        }
        if (_suspicious.Count >= SuspiciousMax) EvictOldestSuspiciousLocked();
        _suspicious[ip] = new PulseSuspiciousEntry(failed, now);
    }

    private void EvictOldestSuspiciousLocked()
    {
        string oldestKey = null;
        var oldestAt = long.MaxValue;
        foreach (var kv in _suspicious)
        {
            if (kv.Value.LastAt < oldestAt)
            {
                oldestAt = kv.Value.LastAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null) _suspicious.Remove(oldestKey);
    }

    /// <summary>UA → 启动器家族（规则优先级从具体到泛化，全部忽略大小写）。</summary>
    private static string Classify(string ua)
    {
        if (string.IsNullOrEmpty(ua)) return FamilyOther;

        if (Has(ua, "authlib-injector")) return FamilyAuthlib;
        if (Has(ua, "HMCL")) return FamilyHmcl;
        if (Has(ua, "PCL")) return FamilyPcl;
        if (Has(ua, "BakaXL")) return FamilyBakaxl;
        if (Has(ua, "Minecraft") || Has(ua, "Java/") || Has(ua, "LWJGL")) return FamilyMinecraft;
        if (Has(ua, "Mozilla") || Has(ua, "AppleWebKit") || Has(ua, "Chrome") ||
            Has(ua, "Safari") || Has(ua, "Firefox") || Has(ua, "Edg/") || Has(ua, "Trident/"))
            return FamilyBrowser;
        return FamilyOther;
    }

    private static bool Has(string s, string token) =>
        s.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>构建一份快照：ips / uas 按 count 降序各取前 100，families 全量，suspicious 只留未过期的。</summary>
    public PulseSnapshot Snapshot()
    {
        var now = NowUnix();
        var minute = now / 60;
        var snap = new PulseSnapshot { Now = now };

        lock (_gate)
        {
            snap.CountIps = _ips.Count;
            snap.CountUas = _uas.Count;

            long failed10m = 0;
            foreach (var kv in _ips) failed10m += kv.Value.WindowFailed(minute);
            snap.Failed10m = failed10m;

            snap.Ips = _ips
                .Select(kv => new PulseIpRow
                {
                    Ip = kv.Key, Count = kv.Value.Count, Failed = kv.Value.Failed,
                    FirstAt = kv.Value.FirstAt, LastAt = kv.Value.LastAt,
                })
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .Take(ListMax)
                .ToList();

            snap.Uas = _uas
                .Select(kv => new PulseUaRow { Ua = kv.Key, Count = kv.Value.Count, LastAt = kv.Value.LastAt })
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ua, StringComparer.Ordinal)
                .Take(ListMax)
                .ToList();

            var famList = new List<PulseFamilyRow>(FamilyOrder.Length);
            foreach (var f in FamilyOrder)
            {
                _families.TryGetValue(f, out var c);
                famList.Add(new PulseFamilyRow { Family = f, Count = c });
            }
            snap.Families = famList;

            snap.Suspicious = _suspicious
                .Where(kv => now - kv.Value.LastAt <= SuspiciousTtlSec)
                .Select(kv => new PulseSuspiciousRow { Ip = kv.Key, Failed = kv.Value.Failed, LastAt = kv.Value.LastAt })
                .OrderByDescending(x => x.Failed)
                .ThenByDescending(x => x.LastAt)
                .ThenBy(x => x.Ip, StringComparer.Ordinal)
                .Take(SuspiciousMax)
                .ToList();
            snap.CountSuspicious = snap.Suspicious.Count;
        }

        return snap;
    }
}
