// ReportStore.cs —— 访问报表存储（小时级聚合，168 桶 = 7 天，落盘 report.json）。
// 与旧 FeatureReport 的 ReportStore 同语义：Observe 观察者喂数、查询/导出、周期与跨小时落盘。
// 线程安全：Gate 只保护内存计数（锁内不做 IO），FileGate 只保护文件读写。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>一个小时桶：一个桶对应一个 unix 小时号。Hour == 0 表示空槽位。</summary>
internal sealed class ReportBucket
{
    internal long Hour;
    internal long Requests;
    internal long C2;
    internal long C3;
    internal long C4;
    internal long C5;
    internal long LoginAttempts;
    internal long LoginFailures;
    internal long YggAuth;
    internal long AdminHits;
    internal long NotFound;
    internal long MsSum;
    internal long MsMax;

    internal void Reset(long hour)
    {
        Hour = hour;
        Requests = 0; C2 = 0; C3 = 0; C4 = 0; C5 = 0;
        LoginAttempts = 0; LoginFailures = 0; YggAuth = 0; AdminHits = 0;
        NotFound = 0; MsSum = 0; MsMax = 0;
    }

    internal void Restore(ReportSaveBucket d)
    {
        Hour = d.Hour; Requests = d.Requests; C2 = d.C2; C3 = d.C3; C4 = d.C4; C5 = d.C5;
        LoginAttempts = d.LoginAttempts; LoginFailures = d.LoginFailures; YggAuth = d.YggAuth;
        AdminHits = d.AdminHits; NotFound = d.NotFound; MsSum = d.MsSum; MsMax = d.MsMax;
    }

    internal ReportSaveBucket ToSave() => new()
    {
        Hour = Hour, Requests = Requests, C2 = C2, C3 = C3, C4 = C4, C5 = C5,
        LoginAttempts = LoginAttempts, LoginFailures = LoginFailures, YggAuth = YggAuth,
        AdminHits = AdminHits, NotFound = NotFound, MsSum = MsSum, MsMax = MsMax,
    };
}

/// <summary>落盘文件的顶层结构（字段名即 JSON 键名，本模块私有格式）。</summary>
internal sealed class ReportSaveFile
{
    public int Version { get; set; } = 1;
    public long SavedAt { get; set; }
    public List<ReportSaveBucket> Buckets { get; set; } = new();
}

/// <summary>落盘时的一个小时桶。</summary>
internal sealed class ReportSaveBucket
{
    public long Hour { get; set; }
    public long Requests { get; set; }
    public long C2 { get; set; }
    public long C3 { get; set; }
    public long C4 { get; set; }
    public long C5 { get; set; }
    public long LoginAttempts { get; set; }
    public long LoginFailures { get; set; }
    public long YggAuth { get; set; }
    public long AdminHits { get; set; }
    public long NotFound { get; set; }
    public long MsSum { get; set; }
    public long MsMax { get; set; }
}

/// <summary>报表区间汇总。</summary>
internal sealed record ReportSummary(
    long Requests, long C2, long C3, long C4, long C5,
    long LoginAttempts, long LoginFailures, long YggAuth, long AdminHits, long NotFound,
    long MsSum, long MsMax)
{
    internal double AvgMs => Requests == 0 ? 0 : Math.Round((double)MsSum / Requests, 1);
}

/// <summary>报表区间里的一行（一个小时）。Hour 为本地时间串，HourStart 为该小时起点 unix 秒。</summary>
internal sealed record ReportRow(
    string Hour, long HourStart, long Requests, long C2, long C3, long C4, long C5,
    long LoginAttempts, long LoginFailures, long YggAuth, long AdminHits, long NotFound,
    long MsSum, long MsMax)
{
    internal double AvgMs => Requests == 0 ? 0 : Math.Round((double)MsSum / Requests, 1);
}

/// <summary>一次查询的完整结果。</summary>
internal sealed record ReportData(ReportSummary Summary, ReportRow[] Series, PathHits[] TopPaths);

/// <summary>24 小时窗口内按路径的计数（LastHour 用于定期清理不再出现的路径）。</summary>
internal sealed class ReportPathEntry
{
    internal long Hits;
    internal long LastHour;
}

/// <summary>report.json 访问抽象：由插件用 SDK IStore 适配；测试可注入内存实现。</summary>
internal sealed class ReportFile
{
    /// <summary>读取 report.json 全文；不存在返回 null。</summary>
    public Func<string> Read { get; init; }
    /// <summary>原子写入 report.json 全文；失败可抛异常，由调用方吞掉。</summary>
    public Action<string> Write { get; init; }
}

/// <summary>小时桶存储：168 个定长槽位（7 天）+ 24 小时路径热度 + 落盘。</summary>
internal sealed class ReportStore
{
    internal const int Capacity = 168;
    private const int PathWindowHours = 24;
    private const int PathEntryMax = 2048;

    private const string LoginPath = "/api/v1/auth/login";
    private const string YggAuthPath = "/api/yggdrasil/authserver/authenticate";
    private const string AdminPrefix = "/api/v1/admin/";

    /// <summary>与旧版 Json.Options 对齐：camelCase 写出、大小写不敏感读入（旧 report.json 是 camelCase）。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly object _fileGate = new();
    private readonly ReportBucket[] _buckets = new ReportBucket[Capacity];
    private readonly Dictionary<string, ReportPathEntry> _paths = new(StringComparer.Ordinal);
    private readonly ReportFile _file;
    private readonly Action<string> _warn;
    private readonly Action<string> _info;

    private long _lastHour;
    private volatile bool _initialized;
    private int _saveBusy;
    private int _warned;

    public ReportStore(ReportFile file, Action<string> warn, Action<string> info = null)
    {
        _file = file ?? throw new ArgumentNullException(nameof(file));
        _warn = warn ?? (_ => { });
        _info = info ?? (_ => { });
        for (var i = 0; i < Capacity; i++) _buckets[i] = new ReportBucket();
    }

    private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static long NowHour() => NowUnix() / 3600;

    // ------------------------------ 生命周期 ------------------------------

    /// <summary>读回上次快照（幂等）。任何异常只告警，从空开始。</summary>
    public void Initialize()
    {
        if (_initialized) return;
        try
        {
            _initialized = true;
            Load();
        }
        catch (Exception ex)
        {
            WarnOnce("访问报表初始化失败（本功能将只统计不落盘）: " + ex.Message);
        }
    }

    private void EnsureReady()
    {
        if (!_initialized) Initialize();
    }

    // ------------------------------ 计数 ------------------------------

    /// <summary>请求后置观察者入口：把一个请求折算进当前小时桶（任何异常都必须自己吞掉）。</summary>
    public void Capture(long at, string method, string path, int status, long ms)
    {
        try
        {
            method = string.IsNullOrEmpty(method) ? "GET" : method.ToUpperInvariant();
            if (method == "OPTIONS") return;   // 预检请求不计入

            path = string.IsNullOrEmpty(path) ? "/" : path;
            var isLogin = method == "POST" && string.Equals(path, LoginPath, StringComparison.Ordinal);
            var isYgg = method == "POST" && string.Equals(path, YggAuthPath, StringComparison.Ordinal);
            var isAdmin = path.StartsWith(AdminPrefix, StringComparison.Ordinal);

            EnsureReady();
            Record(at / 3600, status / 100, isLogin, isLogin && status / 100 == 4,
                isYgg, isAdmin, status == 404, path, ms < 0 ? 0 : ms);
        }
        catch (Exception ex)
        {
            // 统计自身故障绝不能影响已写完的响应
            WarnOnce("访问报表统计失败: " + ex.Message);
        }
    }

    /// <summary>记一次请求。锁内只有 O(1) 计数；跨小时落盘在锁外进行。</summary>
    private void Record(long hour, int statusClass, bool login, bool loginFail,
        bool ygg, bool admin, bool notFound, string path, long ms)
    {
        var rolled = false;
        lock (_gate)
        {
            var idx = (int)(hour % Capacity);
            var b = _buckets[idx];
            if (b.Hour != hour)
            {
                // 槽位被新的小时号覆盖 = 跨小时（或从落盘恢复后进入新的一小时）
                if (b.Hour != 0 || (_lastHour != 0 && _lastHour != hour)) rolled = true;
                b.Reset(hour);
            }
            else if (_lastHour != 0 && _lastHour != hour)
            {
                rolled = true;
            }

            if (rolled) PrunePathsLocked(hour);
            _lastHour = hour;

            b.Requests++;
            switch (statusClass)
            {
                case 2: b.C2++; break;
                case 3: b.C3++; break;
                case 4: b.C4++; break;
                case 5: b.C5++; break;
            }
            if (login)
            {
                b.LoginAttempts++;
                if (loginFail) b.LoginFailures++;
            }
            if (ygg) b.YggAuth++;
            if (admin) b.AdminHits++;
            if (notFound) b.NotFound++;
            b.MsSum += ms;
            if (ms > b.MsMax) b.MsMax = ms;

            // 路径热度只保留近 24 小时出现的键；条目数有上限，防随机路径洪水
            if (_paths.TryGetValue(path, out var entry))
            {
                entry.Hits++;
                entry.LastHour = hour;
            }
            else if (_paths.Count < PathEntryMax)
            {
                _paths[path] = new ReportPathEntry { Hits = 1, LastHour = hour };
            }
        }

        // 跨小时了就把上一小时的成果立刻落盘（文件很小，且每小时最多一次）
        if (rolled)
        {
            try
            {
                Save();
            }
            catch (Exception ex)
            {
                WarnOnce("访问报表落盘失败: " + ex.Message);
            }
        }
    }

    /// <summary>清掉 24 小时窗口外的路径条目。调用方须已持有 Gate；每小时最多跑一次。</summary>
    private void PrunePathsLocked(long hour)
    {
        if (_paths.Count == 0) return;
        List<string> dead = null;
        var limit = hour - PathWindowHours;
        foreach (var kv in _paths)
        {
            if (kv.Value.LastHour < limit) (dead ??= new List<string>()).Add(kv.Key);
        }
        if (dead is null) return;
        for (var i = 0; i < dead.Count; i++) _paths.Remove(dead[i]);
    }

    // ------------------------------ 查询 ------------------------------

    /// <summary>取最近 hours 小时（含当前这个未走完的小时）的序列、汇总与最热路径。</summary>
    public ReportData Query(int hours)
    {
        if (hours < 1) hours = 1;
        if (hours > Capacity) hours = Capacity;
        EnsureReady();

        var nowHour = NowHour();
        var from = nowHour - hours + 1;
        var series = new ReportRow[hours];
        var top = Array.Empty<PathHits>();

        long req = 0, c2 = 0, c3 = 0, c4 = 0, c5 = 0;
        long login = 0, loginFail = 0, ygg = 0, admin = 0, nf = 0;
        long msSum = 0, msMax = 0;

        lock (_gate)
        {
            for (var i = 0; i < hours; i++)
            {
                var h = from + i;
                var idx = (int)(h % Capacity);
                var b = _buckets[idx];
                if (b.Hour != h)
                {
                    // 该小时没有数据（服务没跑、或已过期）→ 补零，保证曲线连续
                    series[i] = new ReportRow(LocalHourString(h), h * 3600, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    continue;
                }
                series[i] = new ReportRow(LocalHourString(h), h * 3600,
                    b.Requests, b.C2, b.C3, b.C4, b.C5,
                    b.LoginAttempts, b.LoginFailures, b.YggAuth, b.AdminHits, b.NotFound,
                    b.MsSum, b.MsMax);

                req += b.Requests;
                c2 += b.C2; c3 += b.C3; c4 += b.C4; c5 += b.C5;
                login += b.LoginAttempts; loginFail += b.LoginFailures;
                ygg += b.YggAuth; admin += b.AdminHits; nf += b.NotFound;
                msSum += b.MsSum;
                if (b.MsMax > msMax) msMax = b.MsMax;
            }

            if (_paths.Count > 0)
            {
                top = _paths
                    .Select(kv => new PathHits(kv.Key, (int)kv.Value.Hits))
                    .OrderByDescending(p => p.Hits)
                    .ThenBy(p => p.Path, StringComparer.Ordinal)
                    .Take(10)
                    .ToArray();
            }
        }

        var summary = new ReportSummary(req, c2, c3, c4, c5, login, loginFail, ygg, admin, nf, msSum, msMax);
        return new ReportData(summary, series, top);
    }

    private static string LocalHourString(long hour) =>
        DateTimeOffset.FromUnixTimeSeconds(hour * 3600).ToLocalTime().ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture);

    // ------------------------------ 落盘 ------------------------------

    /// <summary>把当前 168 个桶快照写到 report.json（写入由 IStore 保证原子替换）。</summary>
    public void Save()
    {
        // 已经有一次落盘在跑就跳过：最多晚 5 分钟，不影响正确性
        if (System.Threading.Interlocked.CompareExchange(ref _saveBusy, 1, 0) != 0) return;
        try
        {
            var file = new ReportSaveFile { Version = 1, SavedAt = NowUnix() };
            lock (_gate)
            {
                for (var i = 0; i < Capacity; i++)
                {
                    var b = _buckets[i];
                    if (b.Hour == 0) continue;
                    file.Buckets.Add(b.ToSave());
                }
            }

            var json = JsonSerializer.Serialize(file, JsonOptions);
            lock (_fileGate)
            {
                _file.Write?.Invoke(json);
            }
        }
        catch (Exception ex)
        {
            WarnOnce("访问报表落盘失败（内存计数不受影响，稍后重试）: " + ex.Message);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _saveBusy, 0);
        }
    }

    /// <summary>启动时读回 report.json。文件不存在/损坏只告警并从空开始，绝不抛。</summary>
    private void Load()
    {
        try
        {
            var text = _file.Read?.Invoke();
            if (string.IsNullOrEmpty(text))
            {
                _warn("未找到 report.json，访问报表从空开始统计（首次运行时正常）");
                return;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                _warn("report.json 内容为空，访问报表从空开始统计");
                return;
            }

            ReportSaveFile file = null;
            try
            {
                file = JsonSerializer.Deserialize<ReportSaveFile>(text, JsonOptions);
            }
            catch (Exception ex)
            {
                _warn("report.json 解析失败（从空开始统计）: " + ex.Message);
                return;
            }
            if (file?.Buckets is not { Count: > 0 } buckets)
            {
                _warn("report.json 中没有可用的桶，从空开始统计");
                return;
            }

            var oldest = NowHour() - Capacity;
            var restored = 0;
            lock (_gate)
            {
                foreach (var d in buckets)
                {
                    if (d.Hour <= 0 || d.Hour <= oldest) continue;   // 已滑出 7 天窗口
                    if (d.Requests < 0 || d.MsSum < 0 || d.MsMax < 0) continue; // 明显的坏数据
                    var idx = (int)(d.Hour % Capacity);
                    var b = _buckets[idx];
                    // 同一槽位理论上只会有一条；真有多条时保留小时号更大的
                    if (b.Hour != 0 && b.Hour >= d.Hour) continue;
                    b.Restore(d);
                    restored++;
                }
            }
            _info("访问报表已从 report.json 恢复 " + restored + " 个小时桶");
        }
        catch (Exception ex)
        {
            _warn("读取 report.json 失败（访问报表从空开始统计）: " + ex.Message);
        }
    }

    /// <summary>同类问题只告警一次，避免每请求刷一条日志。</summary>
    private void WarnOnce(string message)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _warned, 1, 0) != 0) return;
        try
        {
            _warn(message + "（后续同类问题不再重复告警）");
        }
        catch
        {
            // 日志系统自身异常也不允许冒泡
        }
    }
}
