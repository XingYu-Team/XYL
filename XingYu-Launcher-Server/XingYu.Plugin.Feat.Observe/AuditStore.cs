// AuditStore.cs —— 审计留痕存储（G5c：每行追加 sha 链；内存环 1000；落盘 2MB 轮转 ×1）。
// 读端容忍无链旧文件（旧版写出的 audit.jsonl 行没有 prev/sha 字段，跳过校验）。
// 回滚容忍（R2）：v2 链行之后被旧二进制追加的无链行（trailing legacy）只计入 legacy 计数，
//   不重置链尾——旧二进制再回滚到 v2 后继续追加的链行仍以回滚前链尾为 prev，因此不报断链；
//   链条本身的篡改/删行（prev 或内容不匹配）仍计入 broken 并使 chainOk=false。
// 落盘策略：请求线程只把行追加到内存文件缓冲（不阻塞请求），由插件经 ctx.Schedule 注册的
//           1 秒任务调用 Flush() 写 IStore（原子写）；轮转时把旧缓冲写到 audit.jsonl.1。
// 链定义：sha = SHA256(prev + "|" + at + "|" + method + "|" + path + "|" + status + "|" +
//                     ms + "|" + ip + "|" + action + "|" + result) 的小写 hex；
//         prev = 上一行的 sha（文件内首行或旧文件之后首行为空串）。
// 线程安全：Gate 保护内存环，FileGate 保护链尾与文件缓冲（均不做 IO）；IO 只在 Flush 中做。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace XingYu.Plugins.Feat.Observe;

/// <summary>
/// 一条审计记录（不可变）。Result 取值：ok（状态码 &lt;400）、denied（401/403）、error（其余 &gt;=400）。
/// </summary>
internal sealed record AuditEntry(
    long At, string Method, string Path, int Status, long Ms, string Ip, string Action, string Result);

/// <summary>缓冲区内统计（供页面顶部小卡片使用，含链校验结果）。</summary>
internal sealed record AuditStats(
    int Records, int Denied, int AuthFailed, long OldestAt,
    bool ChainOk, int ChainBroken, int ChainLegacy);

/// <summary>审计文件访问抽象：由插件用 SDK IStore 适配；测试可注入内存实现（全部同步返回）。</summary>
internal sealed class AuditFile
{
    /// <summary>读取 audit.jsonl 全文（启动恢复链尾用）；文件不存在返回 null。</summary>
    public Func<string> ReadAll { get; init; }
    /// <summary>整体写入 audit.jsonl 全文（IStore 原子写）。</summary>
    public Action<string> WriteCurrent { get; init; }
    /// <summary>整体写入 audit.jsonl.1 全文（轮转目标）。</summary>
    public Action<string> WriteRotated { get; init; }
}

/// <summary>审计存储：环形缓冲 + 追加式 sha 链落盘。</summary>
internal sealed class AuditStore
{
    internal const int Capacity = 1000;
    private const long MaxFileBytes = 2L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly LinkedList<AuditEntry> _ring = new();
    private readonly object _fileGate = new();
    private readonly AuditFile _file;
    private readonly Action<string> _warn;

    private string _prevSha = "";
    private readonly StringBuilder _fileBuf = new();
    private long _fileBytes;
    private string _rotatedText;
    private bool _dirty;
    private int _flushRunning;
    private int _warned;
    private bool _chainOk = true;
    private int _chainBroken;
    private int _chainLegacy;

    public AuditStore(AuditFile file, Action<string> warn)
    {
        _file = file ?? throw new ArgumentNullException(nameof(file));
        _warn = warn ?? (_ => { });
    }

    /// <summary>认证类路径：无论什么方法都留痕（登录成功与失败都要能回查）。</summary>
    private static readonly HashSet<string> AuthPaths = new(StringComparer.Ordinal)
    {
        "/api/v1/auth/login",
        "/api/v1/admin/login",
        "/api/yggdrasil/authserver/authenticate",
        "/api/v1/user/password",
        "/api/v1/admin/password",
    };

    /// <summary>精确路径 → 中文动作名；未命中时回落到 "METHOD path"。</summary>
    private static readonly Dictionary<string, string> Actions = new(StringComparer.Ordinal)
    {
        ["/api/v1/admin/login"] = "管理员登录",
        ["/api/v1/admin/reset"] = "重置用户密码",
        ["/api/v1/admin/kick"] = "踢用户下线",
        ["/api/v1/admin/password"] = "管理员改密",
        ["/api/v1/admin/users/create"] = "创建用户",
        ["/api/v1/admin/users/delete"] = "删除用户",
        ["/api/v1/admin/users/batch"] = "批量用户操作",
        ["/api/v1/admin/sessions/revoke"] = "吊销会话",
        ["/api/v1/admin/sessions/revoke-all"] = "吊销全部会话",
        ["/api/v1/admin/cache/warm"] = "预热版本缓存",
        ["/api/v1/admin/cache/delete"] = "删除版本缓存",
        ["/api/v1/admin/security/limit"] = "调整限流",
        ["/api/v1/auth/login"] = "用户登录",
        ["/api/v1/auth/logout"] = "用户登出",
        ["/api/v1/user/password"] = "用户改密",
        ["/api/yggdrasil/authserver/authenticate"] = "Yggdrasil 登录",
        ["/api/yggdrasil/refresh"] = "Yggdrasil 刷新",
        ["/api/yggdrasil/authserver/refresh"] = "Yggdrasil 刷新",
        ["/api/yggdrasil/authserver/signout"] = "Yggdrasil 登出",
        ["/api/yggdrasil/authserver/invalidate"] = "Yggdrasil 令牌失效",
    };

    // ------------------------------ 记录策略 ------------------------------

    /// <summary>
    /// 是否需要留痕：POST（及任何非 GET）记一条；认证类路径无论方法都记；
    /// OPTIONS、静态资源、健康/状态、本模块自身接口一律忽略（避免刷屏与自我回环）。
    /// </summary>
    public static bool ShouldRecord(string method, string path)
    {
        if (method == "OPTIONS") return false;
        if (path.StartsWith("/assets/", StringComparison.Ordinal)) return false;
        if (path == "/api/v1/health" || path == "/api/v1/status") return false;
        // 本模块自己的读写接口不记：否则"读审计"本身持续产生新审计，缓冲被自己刷满
        if (path.StartsWith("/api/v1/admin/audit", StringComparison.Ordinal)) return false;
        if (AuthPaths.Contains(path)) return true;
        return method != "GET";
    }

    public static string ActionResultOf(string method, string path) =>
        Actions.TryGetValue(path, out var name) ? name : method + " " + path;

    public static string ResultOf(int status) =>
        status < 400 ? "ok" : status is 401 or 403 ? "denied" : "error";

    // ------------------------------ 启动恢复 ------------------------------

    /// <summary>
    /// 启动时读 audit.jsonl 的链状态：找最后一行带 sha 的记录作为链尾，并校验既有链。
    /// 文件不存在/读取失败只告警，不抛出；无链旧行与链后追加的 legacy 行（回滚残留）计入 legacy，
    /// 不重置链尾、不计断链；只有链行（带 sha 的行）的 prev/顺序不匹配才计入 broken。
    /// </summary>
    public void Load()
    {
        try
        {
            var text = _file.ReadAll?.Invoke() ?? "";
            lock (_fileGate)
            {
                _fileBuf.Clear().Append(text);
                _fileBytes = Encoding.UTF8.GetByteCount(text);
            }
            if (text.Length == 0) return;

            var lines = text.Split('\n');
            var prev = "";
            var broken = 0;
            var legacy = 0;
            var lastSha = "";
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                string sha = null;
                string linePrev = null;
                AuditEntry entry = null;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("sha", out var s) && s.ValueKind == JsonValueKind.String) sha = s.GetString();
                        if (root.TryGetProperty("prev", out var p) && p.ValueKind == JsonValueKind.String) linePrev = p.GetString();
                        // 带 sha 的行按链字段还原（字段缺失/类型不符 → entry 为 null → 视为坏链行）
                        if (!string.IsNullOrEmpty(sha)) entry = TryReadEntry(root);
                    }
                }
                catch
                {
                    // 坏行/无链行：计入 legacy，容忍且不重置链尾（回滚后旧二进制追加的行就是这种形态）
                    legacy++;
                    continue;
                }

                if (string.IsNullOrEmpty(sha))
                {
                    // 无链行（旧格式行，或回滚旧二进制追加的行）：只计 legacy，不重置 prev。
                    // 保留链尾才能让"链行 → 回滚追加 legacy 行 → 切回 v2 继续追加链行"不误报断链；
                    // 纯旧文件（前面全是 legacy 行）时 prev 仍为 ""，首条链行 prev="" 自然匹配。
                    legacy++;
                    continue;
                }

                // 带 sha 的链行必须同时通过两项校验，否则计断链：
                //   ① 链连接：本行 prev 必须等于上一链行的 sha（删行/插行/改 prev 会破坏）；
                //   ② 内容完整性：用本行字段按链定义重算 sha，必须等于行内 sha（改内容不改 sha 会破坏）。
                var linkOk = string.Equals(linePrev ?? "", prev, StringComparison.Ordinal);
                var contentOk = entry != null &&
                                string.Equals(ComputeSha(linePrev ?? "", entry), sha, StringComparison.Ordinal);
                if (!linkOk || !contentOk) broken++;
                prev = sha;
                lastSha = sha;
            }

            _prevSha = lastSha;
            _chainBroken = broken;
            _chainLegacy = legacy;
            _chainOk = broken == 0;
            if (broken > 0)
                WarnOnce("audit.jsonl 校验链存在 " + broken + " 处断链（历史篡改或截断；继续追加新链）");
        }
        catch (Exception ex)
        {
            WarnOnce("读取 audit.jsonl 失败（审计从空链继续）: " + ex.Message);
        }
    }

    /// <summary>从带 sha 的链行还原 AuditEntry；任一字段缺失/类型不符返回 null（按坏链行处理）。</summary>
    private static AuditEntry TryReadEntry(JsonElement root)
    {
        try
        {
            if (!TryStr(root, "method", out var method) || !TryStr(root, "path", out var path) ||
                !TryStr(root, "ip", out var ip) || !TryStr(root, "action", out var action) ||
                !TryStr(root, "result", out var result)) return null;
            if (!root.TryGetProperty("at", out var atEl) || !atEl.TryGetInt64(out var at)) return null;
            if (!root.TryGetProperty("status", out var stEl) || !stEl.TryGetInt32(out var status)) return null;
            if (!root.TryGetProperty("ms", out var msEl) || !msEl.TryGetInt64(out var ms)) return null;
            return new AuditEntry(at, method, path, status, ms, ip, action, result);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryStr(JsonElement root, string name, out string value)
    {
        value = null;
        if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString() ?? "";
            return true;
        }
        return false;
    }

    // ------------------------------ 记录 ------------------------------

    /// <summary>
    /// 请求后置观察者入口：记录一条审计（任何异常都必须自己吞掉）。
    /// 只更新内存环与内存文件缓冲；IO 由 Flush 负责（观察者线程不阻塞）。
    /// </summary>
    public void Capture(long at, string method, string path, int status, long ms, string ip)
    {
        try
        {
            method = string.IsNullOrEmpty(method) ? "GET" : method.ToUpperInvariant();
            path = string.IsNullOrEmpty(path) ? "/" : path;
            if (!ShouldRecord(method, path)) return;

            var entry = new AuditEntry(at, method, path, status, ms < 0 ? 0 : ms, ip ?? "",
                ActionResultOf(method, path), ResultOf(status));

            lock (_gate)
            {
                _ring.AddLast(entry);
                while (_ring.Count > Capacity) _ring.RemoveFirst();
            }

            lock (_fileGate)
            {
                var sha = ComputeSha(_prevSha, entry);
                var line = BuildLine(entry, _prevSha, sha) + "\n";
                var lineBytes = Encoding.UTF8.GetByteCount(line);

                // 超过 2MB 先整体轮转（旧内容进 .1），轮转目标由 Flush 写出
                if (_fileBytes > 0 && _fileBytes + lineBytes > MaxFileBytes)
                {
                    _rotatedText = _fileBuf.ToString();
                    _fileBuf.Clear();
                    _fileBytes = 0;
                }

                _fileBuf.Append(line);
                _fileBytes += lineBytes;
                _prevSha = sha;
                _dirty = true;
            }

            // 后台异步落盘（不阻塞请求线程；同一时刻只有一个 Flush 在跑）
            KickFlush();
        }
        catch (Exception ex)
        {
            // 审计自身故障绝不能影响已写完的响应
            WarnOnce("审计记录失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 把内存文件缓冲写回 IStore（计划任务每 30 秒兜底调用；观察者写入后也会异步 Kick）。
    /// 单飞：同一时刻只有一个 Flush 在跑；失败只告警，由下一次计划任务重试。
    /// </summary>
    public void Flush()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _flushRunning, 1, 0) != 0) return;
        var ok = false;
        try { ok = FlushCore(); }
        finally { System.Threading.Interlocked.Exchange(ref _flushRunning, 0); }
        if (ok && HasPending()) KickFlush();
    }

    /// <summary>观察者写入后调用：若当前没有 Flush 在跑，就在后台线程落盘（不阻塞请求）。</summary>
    private void KickFlush()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _flushRunning, 1, 0) != 0) return;
        Task.Run(() =>
        {
            var ok = false;
            try { ok = FlushCore(); }
            finally { System.Threading.Interlocked.Exchange(ref _flushRunning, 0); }
            if (ok && HasPending()) KickFlush();
        });
    }

    private bool HasPending()
    {
        lock (_fileGate)
        {
            return _dirty || _rotatedText is not null;
        }
    }

    /// <summary>真正写文件：先写轮转目标 audit.jsonl.1，再写 audit.jsonl。成功返回 true。</summary>
    private bool FlushCore()
    {
        try
        {
            lock (_fileGate)
            {
                if (!_dirty && _rotatedText is null) return true;
                if (_rotatedText is not null)
                {
                    var rotated = _rotatedText;
                    _file.WriteRotated?.Invoke(rotated);
                    _rotatedText = null;
                }
                if (_dirty)
                {
                    var current = _fileBuf.ToString();
                    _file.WriteCurrent?.Invoke(current);
                    _dirty = false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            WarnOnce("审计落盘失败（内存缓冲不受影响，会重试）: " + ex.Message);
            return false;
        }
    }

    /// <summary>链计算：见文件头说明。</summary>
    private static string ComputeSha(string prev, AuditEntry e)
    {
        var input = prev + "|" + e.At.ToString(CultureInfo.InvariantCulture) + "|" + e.Method + "|" + e.Path + "|" +
                    e.Status.ToString(CultureInfo.InvariantCulture) + "|" + e.Ms.ToString(CultureInfo.InvariantCulture) + "|" +
                    e.Ip + "|" + e.Action + "|" + e.Result;
        var bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string BuildLine(AuditEntry e, string prev, string sha)
    {
        static string J(string s) => JsonSerializer.Serialize(s ?? "");
        return "{\"at\":" + e.At.ToString(CultureInfo.InvariantCulture) +
               ",\"method\":" + J(e.Method) +
               ",\"path\":" + J(e.Path) +
               ",\"status\":" + e.Status.ToString(CultureInfo.InvariantCulture) +
               ",\"ms\":" + e.Ms.ToString(CultureInfo.InvariantCulture) +
               ",\"ip\":" + J(e.Ip) +
               ",\"action\":" + J(e.Action) +
               ",\"result\":" + J(e.Result) +
               ",\"prev\":" + J(prev) +
               ",\"sha\":" + J(sha) + "}";
    }

    // ------------------------------ 查询 ------------------------------

    /// <summary>
    /// 按过滤条件取记录（新 → 旧）。action/ip 为子串匹配，result 为精确匹配
    /// （"fail" 表示"非 ok"，供"仅看失败"使用），q 匹配动作或路径子串。
    /// total 返回过滤后的总条数（items 只取前 limit 条）。
    /// </summary>
    public AuditEntry[] Query(string action, string ip, string result, string q, int limit, out int total)
    {
        if (limit < 1) limit = 1;
        action ??= ""; ip ??= ""; result ??= ""; q ??= "";
        var list = new List<AuditEntry>(Math.Min(limit, 256));
        var matched = 0;
        lock (_gate)
        {
            // AddLast 追加新记录，故从尾部向前遍历即为"新 → 旧"
            for (var node = _ring.Last; node is not null; node = node.Previous)
            {
                var e = node.Value;
                if (!Matches(e, action, ip, result, q)) continue;
                matched++;
                if (list.Count < limit) list.Add(e);
            }
        }
        total = matched;
        return list.ToArray();
    }

    private static bool Matches(AuditEntry e, string action, string ip, string result, string q)
    {
        if (action.Length > 0 && e.Action.IndexOf(action, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (ip.Length > 0 && e.Ip.IndexOf(ip, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (result.Length > 0)
        {
            if (result == "fail")
            {
                if (e.Result == "ok") return false;
            }
            else if (!string.Equals(e.Result, result, StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (q.Length > 0 &&
            e.Action.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
            e.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    /// <summary>缓冲区内统计：总条数、被拒（401/403）、鉴权失败（401）、最旧一条时间，以及链校验结果。</summary>
    public AuditStats Snapshot()
    {
        lock (_gate)
        {
            var records = _ring.Count;
            var denied = 0;
            var authFailed = 0;
            var oldest = 0L;
            foreach (var e in _ring) // 链表按插入顺序，首个即最旧
            {
                if (e.Status == 401 || e.Status == 403) denied++;
                if (e.Status == 401) authFailed++;
                if (e.At < oldest || oldest == 0) oldest = e.At;
            }
            return new AuditStats(records, denied, authFailed, oldest, _chainOk, _chainBroken, _chainLegacy);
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
