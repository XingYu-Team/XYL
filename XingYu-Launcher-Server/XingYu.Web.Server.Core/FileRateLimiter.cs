// FileRateLimiter.cs —— 登录失败限流默认实现：内存桶 + 原子落盘 ratelimit.json（G5b）。
// R1 恢复旧版语义：4 条受保护 POST 路径 /api/v1/auth/login 与 /api/v1/admin/login 的失败判定为 >=400 且 !=429（共用一个桶，按 IP 分桶）；
// 实现 SDK 的 IRateLimiter（App 注册为宿主服务，feat.security 经 Resolve 配置）。
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XingYu.Web.Server.Core;

/// <summary>
/// 文件落盘版限流器。全部状态由单个锁保护；锁内只做字典/队列 O(1) 操作与小的状态文件写。
/// 状态文件（ratelimit.json）缺失/损坏 = 阈值回退默认 5/60、桶从零开始（回退内存语义），不阻断启动。
/// N4：阈值（MaxFailures/WindowSeconds）与桶状态同文件持久化——运行期 Configure 调整后重启仍生效。
/// </summary>
public sealed class FileRateLimiter : ILoginRateLimiter
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly Action<string> _log;
    private readonly Func<long> _now;

    private int _failLimit;
    private int _windowSec;
    private readonly int _maxTrackedIps;
    private readonly int _maxRecent;
    private readonly string _statePath;

    /// <summary>ip → 窗口内的失败时间戳（升序）；空队列代表该 IP 已无可计失败。</summary>
    private readonly Dictionary<string, Queue<long>> _fails = new(StringComparer.Ordinal);

    /// <summary>ip → 冷却截止时间（unix 秒）。</summary>
    private readonly Dictionary<string, long> _blockedUntil = new(StringComparer.Ordinal);

    /// <summary>最近被拦截的请求（最多 MaxRecent 条，新 → 旧由 Snapshot 反转）。</summary>
    private readonly LinkedList<BlockedHit> _recent = new();

    /// <summary>
    /// 构造并尝试从 <paramref name="statePath"/> 载入桶状态与上次生效的阈值；
    /// 文件缺失/损坏或字段非法时阈值回退构造参数默认（5/60）。
    /// </summary>
    /// <param name="statePath">ratelimit.json 路径（相对路径按当前目录）。</param>
    /// <param name="failLimit">窗口内失败阈值（默认 5）。</param>
    /// <param name="windowSec">窗口/冷却秒数（默认 60）。</param>
    /// <param name="log">日志回调（可空）。</param>
    /// <param name="nowUnixSec">时间源（测试用，默认 UtcNow unix 秒）。</param>
    /// <param name="maxTrackedIps">最多跟踪 IP 数。</param>
    /// <param name="maxRecent">最近拦截记录条数。</param>
    public FileRateLimiter(
        string statePath,
        int failLimit = 5,
        int windowSec = 60,
        Action<string> log = null,
        Func<long> nowUnixSec = null,
        int maxTrackedIps = 2000,
        int maxRecent = 20)
    {
        _statePath = string.IsNullOrWhiteSpace(statePath) ? "ratelimit.json" : statePath;
        // 构造参数非法时回退默认（1-100 / 10-3600，默认 5/60）；持久化阈值随后由 Load() 覆盖。
        _failLimit = failLimit is >= 1 and <= 100 ? failLimit : 5;
        _windowSec = windowSec is >= 10 and <= 3600 ? windowSec : 60;
        _maxTrackedIps = maxTrackedIps;
        _maxRecent = maxRecent;
        _log = log;
        _now = nowUnixSec ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Load();
    }

    // ------------------------------ SDK IRateLimiter ------------------------------

    /// <inheritdoc />
    public int MaxFailures
    {
        get { lock (_gate) return _failLimit; }
    }

    /// <inheritdoc />
    public int WindowSeconds
    {
        get { lock (_gate) return _windowSec; }
    }

    /// <inheritdoc />
    public int ActiveBuckets
    {
        get
        {
            lock (_gate) return CountActiveLocked();
        }
    }

    /// <inheritdoc />
    public void Configure(int maxFailures, int windowSeconds)
    {
        if (maxFailures is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maxFailures), "failLimit 需在 1-100 之间");
        if (windowSeconds is < 10 or > 3600) throw new ArgumentOutOfRangeException(nameof(windowSeconds), "windowSec 需在 10-3600 之间");
        ApplyConfigure(maxFailures, windowSeconds);
    }

    /// <inheritdoc />
    public RateLimitOptions Options
    {
        get
        {
            lock (_gate)
            {
                return new RateLimitOptions
                {
                    FailLimit = _failLimit,
                    WindowSec = _windowSec,
                    MaxTrackedIps = _maxTrackedIps,
                    MaxRecent = _maxRecent,
                    StatePath = _statePath,
                };
            }
        }
    }

    // ------------------------------ 守卫 API ------------------------------

    /// <inheritdoc />
    public int BlockRemaining(string clientIp)
    {
        if (string.IsNullOrEmpty(clientIp)) return 0;
        lock (_gate)
        {
            var now = _now();
            if (!_blockedUntil.TryGetValue(clientIp, out var until)) return 0;
            if (until > now)
            {
                var left = until - now;
                return left > int.MaxValue ? int.MaxValue : (int)left;
            }
            _blockedUntil.Remove(clientIp);
            if (_fails.TryGetValue(clientIp, out var queue)) Prune(queue, now);
            return 0;
        }
    }

    /// <inheritdoc />
    public void RecordBlocked(string clientIp, string path, int waitSec)
    {
        lock (_gate)
        {
            _recent.AddLast(new BlockedHit { At = _now(), Ip = clientIp ?? "-", Path = path ?? "", RetryAfterSec = waitSec });
            while (_recent.Count > _maxRecent) _recent.RemoveFirst();
        }
        Save();
    }

    /// <inheritdoc />
    public void RecordOutcome(string clientIp, string path, int status)
    {
        try
        {
            if (string.IsNullOrEmpty(clientIp)) return;
            var changed = false;
            lock (_gate)
            {
                var now = _now();
                if (status == 429)
                {
                    // 429 由限流器自身产生：不算新失败，也不清桶
                }
                else if (status >= 400)
                {
                    if (!_fails.TryGetValue(clientIp, out var queue))
                    {
                        queue = new Queue<long>(8);
                        _fails[clientIp] = queue;
                    }
                    Prune(queue, now);
                    queue.Enqueue(now);
                    if (queue.Count >= _failLimit)
                    {
                        _blockedUntil[clientIp] = now + _windowSec;
                        Log($"[WARN] 登录失败限流触发: {clientIp} 在 {_windowSec} 秒内失败 {queue.Count} 次，最后路径 {path}，冷却 {_windowSec} 秒");
                    }
                    TrimLocked(now);
                    changed = true;
                }
                else
                {
                    // 成功即视为解除嫌疑：失败计数与冷却一并清空
                    if (_fails.Remove(clientIp) | _blockedUntil.Remove(clientIp)) changed = true;
                }
            }
            if (changed) Save();
        }
        catch (Exception ex)
        {
            Log("[WARN] 限流记账失败（已忽略）: " + ex.Message);
        }
    }

    /// <inheritdoc />
    public bool TryConfigure(int? failLimit, int? windowSec, out string error)
    {
        error = "";
        if (failLimit is null && windowSec is null)
        {
            error = "至少提供 failLimit / windowSec 之一";
            return false;
        }
        if (failLimit is < 1 or > 100)
        {
            error = "failLimit 需在 1-100 之间";
            return false;
        }
        if (windowSec is < 10 or > 3600)
        {
            error = "windowSec 需在 10-3600 之间";
            return false;
        }
        lock (_gate)
        {
            if (failLimit.HasValue) _failLimit = failLimit.Value;
            if (windowSec.HasValue) _windowSec = windowSec.Value;
        }
        ApplyConfigure(_failLimit, _windowSec);
        return true;
    }

    /// <inheritdoc />
    public void Reset()
    {
        lock (_gate)
        {
            _fails.Clear();
            _blockedUntil.Clear();
            _recent.Clear();
        }
        Save();
    }

    /// <inheritdoc />
    public RateLimitSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = _now();
            if (_blockedUntil.Count > 0)
            {
                foreach (var key in _blockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                {
                    _blockedUntil.Remove(key);
                }
            }
            var tracked = 0;
            foreach (var kv in _fails)
            {
                if (kv.Value.Count > 0) tracked++;
            }
            var state = new RateLimitState
            {
                FailLimit = _failLimit,
                WindowSec = _windowSec,
                TrackedIps = tracked,
                BlockedNow = _blockedUntil.Count,
            };
            var recent = new List<BlockedHit>(_recent.Count);
            for (var node = _recent.Last; node is not null; node = node.Previous) recent.Add(node.Value);
            return new RateLimitSnapshot { State = state, Recent = recent };
        }
    }

    /// <inheritdoc />
    public void Save()
    {
        try
        {
            PersistedState snapshot;
            lock (_gate)
            {
                snapshot = new PersistedState
                {
                    Version = 1,
                    MaxFailures = _failLimit,
                    WindowSeconds = _windowSec,
                    Fails = _fails.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
                    BlockedUntil = new Dictionary<string, long>(_blockedUntil, StringComparer.Ordinal),
                    Recent = _recent.ToArray(),
                };
            }
            var json = JsonSerializer.Serialize(snapshot, JsonOpts);
            var tmp = _statePath + ".tmp";
            var dir = Path.GetDirectoryName(Path.GetFullPath(_statePath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, _statePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log("[WARN] 限流状态落盘失败（已忽略）: " + ex.Message);
        }
    }

    // ------------------------------ 内部 ------------------------------

    /// <summary>应用新阈值并清空全部计数（调整后旧桶不能按新阈值立刻拉黑）。</summary>
    private void ApplyConfigure(int failLimit, int windowSec)
    {
        lock (_gate)
        {
            _failLimit = failLimit;
            _windowSec = windowSec;
            _fails.Clear();
            _blockedUntil.Clear();
            _recent.Clear();
        }
        Log($"[INFO] 登录失败限流配置已更新: failLimit={failLimit} windowSec={windowSec}（全部计数已清空）");
        Save();
    }

    /// <summary>活跃桶数：有失败计数的 IP + 冷却中的 IP（去重）。</summary>
    private int CountActiveLocked()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in _fails)
        {
            if (kv.Value.Count > 0) set.Add(kv.Key);
        }
        foreach (var key in _blockedUntil.Keys) set.Add(key);
        return set.Count;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_statePath)) return;
            var json = File.ReadAllText(_statePath, Utf8NoBom);
            var state = JsonSerializer.Deserialize<PersistedState>(json, JsonOpts);
            if (state is null || state.Version != 1) return;
            int effectiveFail;
            int effectiveWindow;
            lock (_gate)
            {
                // N4：先恢复上次生效的阈值；缺省/非法回退构造参数默认（通常 5/60）。
                if (state.MaxFailures.HasValue)
                {
                    if (state.MaxFailures.Value is >= 1 and <= 100) _failLimit = state.MaxFailures.Value;
                    else Log($"[WARN] ratelimit.json 的 MaxFailures={state.MaxFailures.Value} 非法，回退默认 {_failLimit}");
                }
                if (state.WindowSeconds.HasValue)
                {
                    if (state.WindowSeconds.Value is >= 10 and <= 3600) _windowSec = state.WindowSeconds.Value;
                    else Log($"[WARN] ratelimit.json 的 WindowSeconds={state.WindowSeconds.Value} 非法，回退默认 {_windowSec}");
                }
                if (state.Fails is not null)
                {
                    foreach (var kv in state.Fails)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value is null || kv.Value.Length == 0) continue;
                        var queue = new Queue<long>(kv.Value.Length);
                        foreach (var ts in kv.Value) queue.Enqueue(ts);
                        _fails[kv.Key] = queue;
                    }
                }
                if (state.BlockedUntil is not null)
                {
                    foreach (var kv in state.BlockedUntil)
                    {
                        if (!string.IsNullOrEmpty(kv.Key)) _blockedUntil[kv.Key] = kv.Value;
                    }
                }
                if (state.Recent is not null)
                {
                    foreach (var hit in state.Recent)
                    {
                        if (hit is null) continue;
                        _recent.AddLast(hit);
                        while (_recent.Count > _maxRecent) _recent.RemoveFirst();
                    }
                }
                // 载入即清理过期冷却项与窗口外失败，避免陈旧状态延长封禁
                var now = _now();
                foreach (var key in _blockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                {
                    _blockedUntil.Remove(key);
                }
                foreach (var queue in _fails.Values) Prune(queue, now);
                effectiveFail = _failLimit;
                effectiveWindow = _windowSec;
            }
            Log($"[INFO] 已载入限流状态: {_statePath}（failLimit={effectiveFail} windowSec={effectiveWindow}）");
        }
        catch (Exception ex)
        {
            Log("[WARN] 限流状态文件损坏或无法读取，已回退默认阈值(5/60)与内存语义: " + ex.Message);
        }
    }

    private void Log(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }

    /// <summary>清理：先移除已过冷却期的 IP；失败桶超过上限时按最旧一条失败逐个淘汰。</summary>
    private void TrimLocked(long now)
    {
        if (_blockedUntil.Count > 0)
        {
            foreach (var key in _blockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            {
                _blockedUntil.Remove(key);
            }
        }

        while (_fails.Count > _maxTrackedIps)
        {
            string oldestKey = null;
            var oldestTs = long.MaxValue;
            foreach (var kv in _fails)
            {
                if (kv.Value.Count == 0) { oldestKey = kv.Key; break; }
                var ts = kv.Value.Peek();
                if (ts < oldestTs) { oldestTs = ts; oldestKey = kv.Key; }
            }
            if (oldestKey is null) break;
            _fails.Remove(oldestKey);
        }
    }

    /// <summary>丢掉窗口外的失败时间戳。</summary>
    private void Prune(Queue<long> queue, long now)
    {
        var cutoff = now - _windowSec;
        while (queue.Count > 0 && queue.Peek() <= cutoff) queue.Dequeue();
    }

    /// <summary>ratelimit.json 持久化结构（v1；字段 additive 兼容）。</summary>
    private sealed class PersistedState
    {
        public int Version { get; set; } = 1;
        /// <summary>N4：上次生效的阈值（可选；缺省=默认 5/60；非法值回退默认）。</summary>
        public int? MaxFailures { get; set; }
        /// <summary>N4：上次生效的窗口/冷却秒数（可选；缺省=默认 60）。</summary>
        public int? WindowSeconds { get; set; }
        public Dictionary<string, long[]> Fails { get; set; }
        public Dictionary<string, long> BlockedUntil { get; set; }
        public BlockedHit[] Recent { get; set; }
    }
}
