// FeatureBans.cs —— 面板功能：封禁管理（保留账号 · 禁止登录 · 带原因与到期）
//
// 为什么需要这个功能：
//   删号会毁掉存档身份（离线 UUID 由用户名算出，换个名字就是另一个人），太重；
//   踢下线只是当前会话失效，下一秒又能登录，太轻。服主真正需要的是"账号还在、但登不进来"，
//   并且要留一条原因和到期时间，便于申诉与追溯。本功能就干这件事：
//   账号一个字节都不动，只在登录入口按 bans.json 拦下登录请求。
//
// 交付边界（只新增这一个文件，不改任何既有文件）：
//   页面：GET  /admin/bans                  封禁管理页（统计 / 新增表单 / 封禁列表）
//   接口：GET  /api/v1/admin/bans           统计 + 列表（需管理员）
//         POST /api/v1/admin/bans/add      新增或覆盖一条封禁（需管理员）
//         POST /api/v1/admin/bans/lift     解封（需管理员）
//         POST /api/v1/admin/bans/extend   延长到期时间（需管理员）
//   钩子：Features 的前置钩子（r.Pre），只处理 /api/v1/auth/login 与
//         /api/yggdrasil/authserver/authenticate 两条 POST 路径，其余请求零影响。
//
// 存储：<AppContext.BaseDirectory>/bans.json，原子写（先写 .tmp 再 File.Move(overwrite:true)）。
//   形如 {"version":1,"bans":[{"username":"Steve","reason":"使用作弊客户端",
//                              "bannedAt":1734300000,"expiresAt":1734904800,"byIp":"1.2.3.4"}]}
//   expiresAt = 0 表示永久封禁。
//   过期清理是**惰性**的：每次读取（钩子判定、接口取列表）之前顺手清一遍内存里的过期条目，
//   但只有"确实删掉了东西"时才写盘 —— 否则每次登录都会触发一次磁盘写，白白抖动。
//
// 钩子的安全底线（与 FeatureRegistration 同一套纪律，最要紧的一条）：
//   框架的 Features.PreHandle 会 catch 钩子异常并**继续**分发（fail-open），也就是说钩子一旦
//   抛异常就等于放行。因此本文件所有判定逻辑都包在 try/catch 里，异常时**明确选择放行**，
//   并一定写一条 ERROR 日志，让运维知道"这次是异常放行，不是策略允许"。
//
// 请求体不能被破坏：
//   钩子要读 body 拿 username，而后续 handler（Program.Login / Yggdrasil.Authenticate）还要再读
//   同一个 body。所以必须先 EnableBuffering() 再读，读完**无条件** Seek(0) 复原；复原放在
//   finally 里，异常路径也复原。读取量限制在 64KB 之内（ContentLength 可能是空，chunked 也安全）。
//
// 注意：本模块与 FeatureRegistration 都会注册 Pre 钩子，两者完全独立：
//   本模块只管"这个账号是否被封禁"，不判断注册模式、不看白/黑名单。
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>
/// 封禁表的存储与判定中心（独立静态类：钩子与接口共用同一份状态）。
/// 线程安全：全部读写都在 Gate 内完成；对外只交出不可变快照（record 数组 / 副本）。
/// 匹配规则：用户名**区分大小写**（Ordinal）。理由见文件末尾"风险点"第 2 条。
/// </summary>
internal static class BanStore
{
    /// <summary>原因长度上限（字符数，纯文本）。</summary>
    internal const int MaxReasonLength = 200;

    /// <summary>时长下限（分钟）：太短的封禁没有操作价值，还容易被人用来刷日志。</summary>
    internal const int MinDurationMinutes = 5;

    /// <summary>时长上限（分钟）：525600 = 365 天。永久用 0 表示。</summary>
    internal const int MaxDurationMinutes = 525600;

    /// <summary>数据文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "bans.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly object Gate = new();

    /// <summary>当前封禁条目（**不要**在 Gate 之外直接遍历它）。</summary>
    private static List<BanEntry> _items = new();

    private static bool _loaded;

    /// <summary>一条封禁。ExpiresAt = 0 表示永久。</summary>
    internal sealed record BanEntry(string Username, string Reason, long BannedAt, long ExpiresAt, string ByIp);

    /// <summary>数据文件路径（排障用；不要在外部直接写它）。</summary>
    internal static string FilePath => StorePath;

    internal static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>是否已过期（永久封禁的 ExpiresAt 为 0，永不过期）。</summary>
    internal static bool IsExpired(BanEntry entry, long now) => entry.ExpiresAt > 0 && entry.ExpiresAt <= now;

    /// <summary>剩余秒数；永久封禁返回 0（页面据此显示"永久"）。</summary>
    internal static long RemainingSec(BanEntry entry, long now) =>
        entry.ExpiresAt <= 0 ? 0 : Math.Max(0, entry.ExpiresAt - now);

    // ------------------------------ 读取 ------------------------------

    /// <summary>
    /// 查"该用户名当前的生效封禁"。没有、或只剩过期条目时返回 null。
    /// 这正是钩子要的语义：过期封禁等于没封禁。
    /// </summary>
    internal static BanEntry? FindActive(string username)
    {
        lock (Gate)
        {
            EnsureLoadedLocked();
            PruneLocked();
            var now = NowSec();
            foreach (var entry in _items)
            {
                if (string.Equals(entry.Username, username, StringComparison.Ordinal) &&
                    !IsExpired(entry, now))
                {
                    return entry;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 列表快照（按封禁时间新 → 旧）。expiredCount = 内存里仍留着的过期条目数：
    /// 正常情况下惰性清理后恒为 0；只有"清理时写盘失败"才会大于 0（下一次读取会再试）。
    /// </summary>
    internal static List<BanEntry> Snapshot(out int expiredCount)
    {
        lock (Gate)
        {
            EnsureLoadedLocked();
            PruneLocked();
            var now = NowSec();
            var expired = 0;
            foreach (var entry in _items)
            {
                if (IsExpired(entry, now)) expired++;
            }
            expiredCount = expired;
            return _items
                .OrderByDescending(e => e.BannedAt)
                .ThenBy(e => e.Username, StringComparer.Ordinal)
                .ToList();
        }
    }

    // ------------------------------ 写入 ------------------------------

    /// <summary>
    /// 新增或覆盖一条封禁（同名条目直接替换：改原因 / 改到期时间都走这里）。
    /// 调用方必须已完成用户名合法性、账号存在性、原因长度、时长范围的校验。
    /// </summary>
    internal static bool TryAdd(string username, string reason, int durationMinutes, string byIp,
        out BanEntry entry, out string error)
    {
        error = "";
        entry = new BanEntry(username, reason, 0, 0, byIp);
        lock (Gate)
        {
            EnsureLoadedLocked();
            PruneLocked();
            var now = NowSec();
            var expiresAt = durationMinutes <= 0 ? 0L : now + durationMinutes * 60L;
            entry = new BanEntry(username, reason, now, expiresAt, byIp);

            var next = new List<BanEntry>(_items.Count + 1);
            foreach (var old in _items)
            {
                if (!string.Equals(old.Username, username, StringComparison.Ordinal)) next.Add(old);
            }
            next.Add(entry);

            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;                 // 落盘失败回滚，内存与磁盘保持一致
                error = "写入 bans.json 失败";
                return false;
            }
            return true;
        }
    }

    /// <summary>解封。返回 false 表示该用户名当前不在封禁表里（found = false）。</summary>
    internal static bool TryLift(string username, out bool found, out string error)
    {
        error = "";
        found = false;
        lock (Gate)
        {
            EnsureLoadedLocked();
            PruneLocked();

            var next = new List<BanEntry>(_items.Count);
            var hit = false;
            foreach (var old in _items)
            {
                if (string.Equals(old.Username, username, StringComparison.Ordinal)) hit = true;
                else next.Add(old);
            }
            found = hit;
            if (!hit) return false;

            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                error = "写入 bans.json 失败";
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 延长到期时间。永久封禁保持永久（不改 ExpiresAt，也不报错）。
    /// found = 该用户名当前不在封禁表里 → 调用方返回 404。
    /// </summary>
    internal static bool TryExtend(string username, int extraMinutes, out BanEntry? entry,
        out bool found, out string error)
    {
        error = "";
        found = false;
        entry = null;
        lock (Gate)
        {
            EnsureLoadedLocked();
            PruneLocked();

            var index = -1;
            for (var i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Username, username, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0) return false;
            found = true;

            var old = _items[index];
            var updated = old.ExpiresAt <= 0
                ? old                                                    // 永久封禁：延长无意义
                : old with { ExpiresAt = old.ExpiresAt + extraMinutes * 60L };

            var next = new List<BanEntry>(_items) { [index] = updated };
            var backup = _items;
            _items = next;
            if (!SaveLocked())
            {
                _items = backup;
                error = "写入 bans.json 失败";
                return false;
            }
            entry = updated;
            return true;
        }
    }

    // ------------------------------ 惰性清理与落盘 ------------------------------

    /// <summary>
    /// 清掉内存里已过期的条目。只在**确实删掉了东西**时才写盘：
    /// 这是"别每次请求都写盘"的关键 —— 大多数调用一次都不会删任何东西，直接返回。
    /// 落盘失败时把原表放回去（宁可留一条无用的过期记录，也不能丢掉还在生效的封禁）。
    /// 必须已持有 Gate。
    /// </summary>
    private static void PruneLocked()
    {
        if (_items.Count == 0) return;
        var now = NowSec();
        var alive = new List<BanEntry>(_items.Count);
        foreach (var entry in _items)
        {
            if (!IsExpired(entry, now)) alive.Add(entry);
        }
        var removed = _items.Count - alive.Count;
        if (removed <= 0) return;

        var backup = _items;
        _items = alive;
        if (SaveLocked())
        {
            Log.Info($"封禁表已清理 {removed} 条过期记录");
            return;
        }
        _items = backup;
        Log.Warn($"封禁表有 {removed} 条过期记录未能落盘清理（本次保留在内存，下次读取再试）");
    }

    /// <summary>原子写：先写 .tmp 再覆盖改名。失败只记 ERROR 并返回 false，绝不抛。必须已持有 Gate。</summary>
    private static bool SaveLocked()
    {
        try
        {
            var bans = new List<object>(_items.Count);
            foreach (var entry in _items.OrderBy(e => e.BannedAt).ThenBy(e => e.Username, StringComparer.Ordinal))
            {
                bans.Add(new
                {
                    username = entry.Username,
                    reason = entry.Reason,
                    bannedAt = entry.BannedAt,
                    expiresAt = entry.ExpiresAt,
                    byIp = entry.ByIp,
                });
            }
            var json = Json.Serialize(new { version = 1, bans });
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, StorePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"写入 bans.json 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>惰性加载一次。任何异常都降级成"空封禁表"，绝不抛给调用方。必须已持有 Gate。</summary>
    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            _items = LoadFromDisk();
        }
        catch (Exception ex)
        {
            Log.Error($"bans.json 加载失败（按空封禁表处理，所有人都能登录）: {ex.Message}");
            _items = new List<BanEntry>();
        }
    }

    /// <summary>
    /// 读 bans.json。文件缺失 = 首次运行，静默按空表处理。
    /// 单条记录坏掉只丢那一条（WARN），不影响其它封禁 —— 一条坏数据不该让整张表失效。
    /// </summary>
    private static List<BanEntry> LoadFromDisk()
    {
        var items = new List<BanEntry>();
        if (!File.Exists(StorePath))
        {
            Log.Info($"bans.json 不存在，封禁表从空开始: {StorePath}");
            return items;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("bans", out var bans) || bans.ValueKind != JsonValueKind.Array)
        {
            Log.Error($"bans.json 结构不符合预期（缺少 bans 数组），按空封禁表处理: {StorePath}");
            return items;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in bans.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                Log.Warn("bans.json 里跳过一条非对象记录");
                continue;
            }
            var username = el.TryGetProperty("username", out var u) && u.ValueKind == JsonValueKind.String
                ? (u.GetString() ?? "").Trim()
                : "";
            if (username.Length == 0 || username.Length > 64)
            {
                Log.Warn("bans.json 里跳过一条用户名为空或超长的记录");
                continue;
            }
            if (!Accounts.IsValidUsername(username))
            {
                // 保持兼容：账号库只会有 3-16 位合法名，但手改出来的条目仍保留（宁可多拦一条）
                Log.Warn($"bans.json 里的用户名不合法（仍保留该条）: {username}");
            }
            if (!seen.Add(username))
            {
                Log.Warn($"bans.json 里有重复用户名，只保留第一条: {username}");
                continue;
            }

            var reason = el.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? (r.GetString() ?? "").Trim()
                : "";
            if (reason.Length > MaxReasonLength)
            {
                reason = reason[..MaxReasonLength];
                Log.Warn($"bans.json 里 {username} 的原因超长，已截断到 {MaxReasonLength} 字");
            }
            var bannedAt = ReadLong(el, "bannedAt");
            var expiresAt = ReadLong(el, "expiresAt");
            var byIp = el.TryGetProperty("byIp", out var ip) && ip.ValueKind == JsonValueKind.String
                ? (ip.GetString() ?? "").Trim()
                : "";
            items.Add(new BanEntry(username, reason, bannedAt, expiresAt, byIp));
        }

        Log.Info($"已加载封禁 {items.Count} 条: {StorePath}");
        return items;
    }

    private static long ReadLong(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : 0;
}

/// <summary>封禁管理功能模块（反射装配，必须有无参构造）。</summary>
internal sealed class FeatureBans : IFeature
{
    public string Id => "bans";

    public string Title => "封禁管理";

    private const string PagePath = "/admin/bans";

    /// <summary>用户登录接口（信封格式 {ok,data} / {ok,error}）。</summary>
    private const string LoginPath = "/api/v1/auth/login";

    /// <summary>Yggdrasil 认证接口（原生格式，不带 {ok,data} 信封）。</summary>
    private const string YggAuthenticatePath = "/api/yggdrasil/authserver/authenticate";

    /// <summary>钩子愿意解析的请求体上限；超过就按"看不懂"处理（放行，让 handler 自己报 400）。</summary>
    private const int MaxBodyBytes = 64 * 1024;

    public void Register(FeatureRouter r)
    {
        // 先触发一次加载：让钩子与页面在装配完成后立刻读到正确的封禁表（不用等到第一个请求）
        _ = BanStore.Snapshot(out _);

        r.Nav(PagePath, Title);
        r.Page(PagePath, BuildPage);
        r.Get("/api/v1/admin/bans", ApiList);
        r.Post("/api/v1/admin/bans/add", ApiAdd);
        r.Post("/api/v1/admin/bans/lift", ApiLift);
        r.Post("/api/v1/admin/bans/extend", ApiExtend);

        // 核心：登录前置钩子。全局注册，内部自己判路径/方法，其余请求零影响。
        r.Pre(Hook);
    }

    // ------------------------------ 前置钩子 ------------------------------

    /// <summary>
    /// 登录前置钩子。返回 true = 已写完拒绝响应，框架不再分发；返回 false = 放行。
    ///
    /// 安全底线：整个方法包在 try/catch 里。异常一律**放行**并记 ERROR —— 框架 PreHandle 会
    /// 吞掉钩子异常继续分发（fail-open），也就是说"抛异常"和"放行"等价，那我们索性显式放行，
    /// 至少留下一条能被查到的 ERROR 日志。
    /// </summary>
    internal static async Task<bool> Hook(HttpContext ctx, AppCtx app)
    {
        try
        {
            var path = ctx.Request.Path.Value ?? "/";
            var isYgg = string.Equals(path, YggAuthenticatePath, StringComparison.Ordinal);
            var isLogin = string.Equals(path, LoginPath, StringComparison.Ordinal);
            if (!isYgg && !isLogin) return false;
            if (!HttpMethods.IsPost(ctx.Request.Method)) return false;

            // 请求体过大就不解析（后续 handler 自己会因超限返回 400），避免为了判定把内存吃满
            if (ctx.Request.ContentLength is long declared && declared > MaxBodyBytes) return false;

            var body = await ReadBodyAndRewind(ctx);
            if (body is null) return false;                                     // 读不出来 → 放行，交给 handler
            if (!Program.TryParseObject(body, out var root)) return false;       // 非 JSON 对象 → 交给 handler 报 400
            if (!Program.TryString(root, "username", out var username)) return false;  // 没有 username → 交给 handler

            // 与 Accounts.Login 完全一致的取值方式：不 trim、不改大小写，否则会跟实际建号的名字对不上
            if (username.Length == 0 || username.Length > 64) return false;

            var ban = BanStore.FindActive(username);
            if (ban is null) return false;                                      // 没被封禁（或已过期）→ 放行

            var reason = ban.Reason.Length > 0 ? ban.Reason : "未填写原因";
            var until = ban.ExpiresAt <= 0 ? "永久" : Shell.Time(ban.ExpiresAt);

            // 记一行审计：只有用户名与来源 IP，绝不记密码（钩子里也不解析 password 字段）
            SafeLog("warn", $"拒绝登录（账号封禁）: 用户名 {username} 来源 {Features.ClientIp(ctx)} " +
                            $"路径 {path} 到期 {until}");

            try
            {
                // 两种信封：普通 API 是 {ok,error}，Yggdrasil 是原生错误体（外面不能再套一层）
                var payload = isYgg
                    ? Json.Serialize(new
                    {
                        error = "ForbiddenOperationException",
                        errorMessage = "该账号已被封禁",
                    })
                    : Json.Error("ACCOUNT_BANNED", $"该账号已被封禁：{reason}（到期：{until}）");
                await Resp.Json(ctx, 403, payload);
            }
            catch (Exception writeEx)
            {
                // 已决定拦截：即使写响应出错也返回 true，否则 handler 会往同一个响应里再写一遍
                SafeLog("error", "写封禁拒绝响应失败", writeEx);
            }
            return true;
        }
        catch (Exception ex)
        {
            // fail-open：异常时放行，但一定要留下 ERROR，让运维知道"这次是异常放行"
            SafeLog("error", $"封禁钩子异常（已按放行处理，本次未做任何拦截）: {ex.Message}", null);
            return false;
        }
    }

    /// <summary>
    /// 读请求体并复原位置。返回 null 表示"读失败或超长"，调用方按放行处理。
    ///
    /// 必须做两件事，否则会破坏后续 handler：
    ///   1) ctx.Request.EnableBuffering() —— 否则 body 是一次性的流，读掉就没了；
    ///   2) 读完后 ctx.Request.Body.Seek(0) —— Program.Login / Yggdrasil.Authenticate
    ///      还会再读一次同一个 body，位置没复原它们就读到空串。
    /// 复原放在 finally 里，异常路径也保证复原。
    /// 另外把读取量限制在 MaxBodyBytes 之内（ContentLength 可能是空，chunked 请求也一样安全）。
    /// </summary>
    private static async Task<string?> ReadBodyAndRewind(HttpContext ctx)
    {
        ctx.Request.EnableBuffering();
        var sb = new StringBuilder(256);
        try
        {
            var buffer = new char[4096];
            var total = 0;
            using (var sr = new StreamReader(ctx.Request.Body, Encoding.UTF8,
                       detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
            {
                int n;
                while ((n = await sr.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > MaxBodyBytes) return null;   // 超长：交给 handler 自己处理
                    sb.Append(buffer, 0, n);
                }
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            SafeLog("error", "读取登录请求体失败（本次按放行处理）: " + ex.Message, null);
            return null;
        }
        finally
        {
            // 无论成功、失败还是超长，都必须把 body 位置复原到 0
            try
            {
                if (ctx.Request.Body.CanSeek) ctx.Request.Body.Seek(0, SeekOrigin.Begin);
            }
            catch (Exception ex)
            {
                // 复原失败会导致后续 handler 读不到 body（登录整体 400），必须留痕
                SafeLog("error", "复原请求体位置失败（后续 handler 可能读不到 body）: " + ex.Message, null);
            }
        }
    }

    /// <summary>日志本身也可能抛（极端情况），这里再包一层，保证钩子绝不让异常冒出去。</summary>
    private static void SafeLog(string level, string message, Exception? ex = null)
    {
        try
        {
            var text = ex is null ? message : message + " " + ex.Message;
            if (level == "error") Log.Error(text);
            else Log.Warn(text);
        }
        catch
        {
            // 连日志都写不出去时无计可施，只能吞掉
        }
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/bans —— 统计 + 列表（按封禁时间新 → 旧）。
    /// 除契约字段外附带 users / userCount 两个**附加字段**，供页面下拉与"总账号数"直接用，
    /// 页面本身不渲染真实数据（该 HTML 未登录也能拿到），一律由脚本带管理员令牌回填。
    /// </summary>
    private static async Task ApiList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var now = BanStore.NowSec();
        var items = BanStore.Snapshot(out var expired);
        var array = new List<object>(items.Count);
        var active = 0;
        var permanent = 0;
        foreach (var ban in items)
        {
            if (BanStore.IsExpired(ban, now)) continue;      // 极端情况（清理未落盘）不当作生效中
            active++;
            if (ban.ExpiresAt <= 0) permanent++;
            array.Add(new
            {
                username = ban.Username,
                reason = ban.Reason,
                bannedAt = ban.BannedAt,
                expiresAt = ban.ExpiresAt,
                remainingSec = BanStore.RemainingSec(ban, now),
            });
        }

        var users = new List<string>();
        var userCount = 0;
        try
        {
            foreach (var user in app.Accounts.ListUsers()) users.Add(user.Username);
            userCount = app.Accounts.UserCount;
        }
        catch (Exception ex)
        {
            Log.Warn("读取账号列表失败（下拉与总账号数按空处理）: " + ex.Message);
        }

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            active,
            permanent,
            expired,
            items = array,
            users,
            userCount,
        }));
    }

    /// <summary>
    /// POST /api/v1/admin/bans/add —— 新增或覆盖一条封禁，并**同时踢下线**。
    /// 体：{"username":"Steve","reason":"使用作弊客户端","durationMinutes":10080}
    /// durationMinutes = 0 表示永久；否则必须在 5..525600 之间。
    /// 校验全部在写盘之前完成：非法用户名 400、账号不存在 404、原因超 200 字 400、时长越界 400。
    /// </summary>
    private static async Task ApiAdd(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "username", out var rawUsername))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        var username = rawUsername.Trim();
        if (username.Length == 0 || !Accounts.IsValidUsername(username))
        {
            await BadRequest(ctx, "用户名需为 3-16 位，仅允许字母、数字和下划线");
            return;
        }

        var reason = "";
        if (root.TryGetProperty("reason", out var reasonEl))
        {
            if (reasonEl.ValueKind != JsonValueKind.String)
            {
                await BadRequest(ctx, "reason 必须是字符串（纯文本）");
                return;
            }
            reason = (reasonEl.GetString() ?? "").Trim();
        }
        if (reason.Length > BanStore.MaxReasonLength)
        {
            await BadRequest(ctx, $"原因最多 {BanStore.MaxReasonLength} 字（当前 {reason.Length} 字）");
            return;
        }

        if (!root.TryGetProperty("durationMinutes", out var durationEl) ||
            durationEl.ValueKind != JsonValueKind.Number ||
            !durationEl.TryGetInt32(out var durationMinutes))
        {
            await BadRequest(ctx, "durationMinutes 必须是整数（0 表示永久）");
            return;
        }
        if (durationMinutes != 0 &&
            (durationMinutes < BanStore.MinDurationMinutes || durationMinutes > BanStore.MaxDurationMinutes))
        {
            await BadRequest(ctx,
                $"时长必须是 0（永久）或 {BanStore.MinDurationMinutes}..{BanStore.MaxDurationMinutes} 分钟");
            return;
        }

        if (!app.Accounts.UserExists(username))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND",
                $"账号不存在: {username}（封禁只针对已有账号；保留账号是本能功能的前提）"));
            return;
        }

        var byIp = SafeClientIp(ctx);
        if (!BanStore.TryAdd(username, reason, durationMinutes, byIp, out var entry, out var saveError))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "保存 bans.json 失败: " + saveError));
            return;
        }

        // 服务端同时踢下线：这是既有 API，返回吊销的令牌数，直接显示出来
        var revoked = 0;
        try
        {
            revoked = app.Accounts.RevokeAllForUser(username);
        }
        catch (Exception ex)
        {
            Log.Warn($"封禁 {username} 后吊销令牌失败（账号已封禁，登录仍会被拦）: {ex.Message}");
        }

        Log.Info($"封禁管理：封禁 {username}（{(entry.ExpiresAt <= 0 ? "永久" : "到期 " + Shell.Time(entry.ExpiresAt))}），" +
                 $"同时吊销 {revoked} 个令牌，来源 {byIp}");
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            banned = true,
            username,
            expiresAt = entry.ExpiresAt,
            revokedTokens = revoked,
        }));
    }

    /// <summary>POST /api/v1/admin/bans/lift —— 解封。不在表里 404。</summary>
    private static async Task ApiLift(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "username", out var rawUsername))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        var username = rawUsername.Trim();
        if (username.Length == 0)
        {
            await BadRequest(ctx, "username 不能为空");
            return;
        }

        if (!BanStore.TryLift(username, out var found, out var saveError))
        {
            if (!found)
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"该账号当前不在封禁列表中: {username}"));
                return;
            }
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "保存 bans.json 失败: " + saveError));
            return;
        }

        Log.Info($"封禁管理：解封 {username}");
        await Resp.Json(ctx, 200, Json.Ok(new { lifted = true, username }));
    }

    /// <summary>
    /// POST /api/v1/admin/bans/extend —— 延长到期时间。永久封禁保持永久（原样返回）。
    /// 体：{"username":"Steve","extraMinutes":10080}
    /// </summary>
    private static async Task ApiExtend(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var parsed = await ReadJsonObject(ctx);
        if (!parsed.Ok) return;
        var root = parsed.Root;

        if (!Program.TryString(root, "username", out var rawUsername))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }
        var username = rawUsername.Trim();
        if (username.Length == 0)
        {
            await BadRequest(ctx, "username 不能为空");
            return;
        }

        if (!root.TryGetProperty("extraMinutes", out var extraEl) ||
            extraEl.ValueKind != JsonValueKind.Number ||
            !extraEl.TryGetInt32(out var extraMinutes))
        {
            await BadRequest(ctx, "extraMinutes 必须是整数");
            return;
        }
        if (extraMinutes <= 0 || extraMinutes > BanStore.MaxDurationMinutes)
        {
            await BadRequest(ctx, $"extraMinutes 必须在 1..{BanStore.MaxDurationMinutes} 之间");
            return;
        }

        if (!BanStore.TryExtend(username, extraMinutes, out var entry, out var found, out var saveError))
        {
            if (!found)
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"该账号当前不在封禁列表中: {username}"));
                return;
            }
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "保存 bans.json 失败: " + saveError));
            return;
        }

        var updated = entry!;
        var now = BanStore.NowSec();
        Log.Info($"封禁管理：{username} 的封禁延长 {extraMinutes} 分钟" +
                 (updated.ExpiresAt <= 0 ? "（永久封禁，保持不变）" : "，新到期 " + Shell.Time(updated.ExpiresAt)));
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            extended = true,
            username = updated.Username,
            reason = updated.Reason,
            bannedAt = updated.BannedAt,
            expiresAt = updated.ExpiresAt,
            remainingSec = BanStore.RemainingSec(updated, now),
            permanent = updated.ExpiresAt <= 0,
        }));
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面外壳。注意：这里不渲染任何真实封禁数据 —— 该 HTML 在未登录时也能拿到，
    /// 数据一律由浏览器带管理员 Bearer 调接口后再填，避免未授权泄露。
    /// </summary>
    private static string BuildPage(AppCtx app)
    {
        var enabled = app.Admin.Enabled;
        var note = enabled
            ? "封禁只拦登录，不删账号：UUID 与存档身份保持不变，解封后立刻恢复正常。生效中的封禁会在登录前置钩子里拦下两条认证接口，并同时吊销该账号现有令牌（踢下线）。"
            : "管理台未启用（server.json 未配置 adminPassword），本页数据接口一律返回 401，封禁钩子仍按 bans.json 生效。";

        var body = new StringBuilder(8192);
        body.Append("<div class=\"card\"><div class=\"flex small\">");
        body.Append("<span class=\"badge ").Append(enabled ? "info" : "err").Append("\">")
            .Append(Shell.Esc(enabled ? "保留账号 · 禁止登录" : "管理台未启用"))
            .Append("</span>");
        body.Append("<span class=\"grow muted\">").Append(Shell.Esc(note)).Append("</span>");
        body.Append("</div></div>");
        body.Append(Body);
        return Shell.Admin("封禁管理", PagePath, body.ToString(), script: Script);
    }

    /// <summary>页面主体（不含任何统计数字，全部由脚本带管理员令牌回填）。</summary>
    private const string Body = """
  <div class="grid">
    <div class="stat">
      <div class="k">生效中封禁</div>
      <div class="v" id="stActive">-</div>
      <div class="sub">不含已过期</div>
    </div>
    <div class="stat">
      <div class="k">永久封禁</div>
      <div class="v" id="stPerm">-</div>
      <div class="sub">到期时间为"永久"</div>
    </div>
    <div class="stat">
      <div class="k">已过期（未清理）</div>
      <div class="v" id="stExpired">-</div>
      <div class="sub">下次读取时自动清理</div>
    </div>
    <div class="stat">
      <div class="k">总账号数</div>
      <div class="v" id="stUsers">-</div>
      <div class="sub">users.json 内的账号</div>
    </div>
  </div>

  <div class="card">
    <h2>新增封禁</h2>
    <div class="small muted">账号必须已经存在（封禁不会创建账号）。原因只做纯文本保存，最多 200 字；时长可选 0（永久）。</div>
    <div class="grid-2 mt">
      <div>
        <label for="username">用户名</label>
        <input id="username" type="text" maxlength="16" autocomplete="off" placeholder="3-16 位字母、数字或下划线">
      </div>
      <div>
        <label for="pickUser">从已有账号选择</label>
        <select id="pickUser"><option value="">（加载中…）</option></select>
      </div>
    </div>
    <div class="grid-2 mt">
      <div>
        <label for="reason">原因（纯文本，≤200 字）</label>
        <input id="reason" type="text" maxlength="200" autocomplete="off" placeholder="例如：使用作弊客户端">
      </div>
      <div>
        <label for="duration">时长</label>
        <select id="duration">
          <option value="60">1 小时</option>
          <option value="1440">1 天</option>
          <option value="10080" selected>7 天</option>
          <option value="43200">30 天</option>
          <option value="0">永久</option>
        </select>
      </div>
    </div>
    <div class="row mt">
      <button class="primary" id="btnBan" type="button">封禁并踢下线</button>
      <span class="small muted">封禁同时会吊销该账号的全部令牌，返回的吊销数会显示在这里。</span>
    </div>
    <div id="addMsg" class="msg"></div>
  </div>

  <div class="card">
    <h2>封禁列表</h2>
    <div class="toolbar">
      <button id="btnRefresh" type="button">刷新</button>
      <span class="grow"></span>
      <span class="small muted">剩余时长每 30 秒自动刷新（按封禁时间新 → 旧）</span>
    </div>
    <div class="table-wrap">
      <table class="zebra">
        <thead><tr><th>用户名</th><th>原因</th><th>封禁时间</th><th>到期时间</th><th>剩余时长</th><th class="right">操作</th></tr></thead>
        <tbody id="banBody"><tr><td class="empty" colspan="6">加载中…</td></tr></tbody>
      </table>
    </div>
    <div id="msg" class="msg"></div>
  </div>
""";

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 createElement + textContent）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var TKEY = 'xyl_admin';
  var token = localStorage.getItem(TKEY);
  var msg = document.getElementById('msg');
  var addMsg = document.getElementById('addMsg');
  var inpName = document.getElementById('username');
  var inpReason = document.getElementById('reason');
  var selDuration = document.getElementById('duration');
  var selPick = document.getElementById('pickUser');
  var banBody = document.getElementById('banBody');
  var btnBan = document.getElementById('btnBan');
  var btnRefresh = document.getElementById('btnRefresh');
  var data = null;      // 最近一次接口返回的 data
  var timer = null;
  var usersKey = '';    // 下拉列表的内容指纹，避免每次刷新都重建（打断正在选的人）

  function hdr(){ return {'Authorization': 'Bearer ' + token}; }

  function setMsg(el, text, cls){
    if (!el) return;
    el.className = 'msg' + (cls ? ' ' + cls : '');
    el.textContent = text || '';
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  // 与服务端 Shell.Duration 保持一致的秒数格式
  function dur(sec){
    var v = Math.floor(Number(sec) || 0);
    if (v < 0) v = 0;
    var d = Math.floor(v / 86400), h = Math.floor(v % 86400 / 3600);
    var m = Math.floor(v % 3600 / 60), s = v % 60;
    if (d > 0) return d + 'd' + pad(h) + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (h > 0) return h + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (m > 0) return m + 'm' + pad(s) + 's';
    return s + 's';
  }

  function stamp(ts){
    var v = Number(ts) || 0;
    if (v <= 0) return '-';
    return new Date(v * 1000).toLocaleString();
  }

  // 到期时间：0 表示永久
  function time(ts){
    var v = Number(ts) || 0;
    if (v <= 0) return '永久';
    return new Date(v * 1000).toLocaleString();
  }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = text;
    tr.appendChild(td);
    return td;
  }

  function emptyRow(tb, cols, text){
    var tr = document.createElement('tr');
    var td = document.createElement('td');
    td.colSpan = cols;
    td.className = 'empty';
    td.textContent = text;
    tr.appendChild(td);
    tb.appendChild(tr);
  }

  function stopTimer(){ if (timer) { window.clearInterval(timer); timer = null; } }

  function fail401(){
    token = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    stopTimer();
    setMsg(msg, '管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  // 统一请求：401 就地提示并清掉本地令牌；成功返回信封对象，解析失败返回 null
  function api(url, payload){
    var opt = {headers: hdr()};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    });
  }

  function setStat(id, value){
    var el = document.getElementById(id);
    if (el) el.textContent = value;
  }

  function renderStats(){
    if (!data) return;
    setStat('stActive', String(data.active === undefined ? '-' : data.active));
    setStat('stPerm', String(data.permanent === undefined ? '-' : data.permanent));
    setStat('stExpired', String(data.expired === undefined ? '-' : data.expired));
    setStat('stUsers', String(data.userCount === undefined ? '-' : data.userCount));
  }

  // 下拉只放账号名；重建前比对指纹，避免每次 30 秒刷新都清掉用户正在选的项
  function renderPick(){
    var list = (data && data.users) ? data.users : [];
    var key = list.join('\u0001');
    if (key === usersKey) return;
    usersKey = key;
    var keep = selPick.value;
    selPick.textContent = '';
    var first = document.createElement('option');
    first.value = '';
    first.textContent = list.length ? '（选择一个已有账号）' : '（没有可选的账号，请手工输入）';
    selPick.appendChild(first);
    for (var i = 0; i < list.length; i++) {
      var op = document.createElement('option');
      op.value = String(list[i]);
      op.textContent = String(list[i]);
      selPick.appendChild(op);
    }
    if (keep) selPick.value = keep;
  }

  function bindLift(name){
    return function(){ lift(name); };
  }

  function bindExtend(name){
    return function(){ extend(name); };
  }

  function renderList(){
    banBody.textContent = '';
    var list = (data && data.items) ? data.items : [];
    if (!list.length) {
      emptyRow(banBody, 6, '当前没有生效中的封禁');
      return;
    }
    for (var i = 0; i < list.length; i++) {
      var it = list[i];
      var name = String(it.username || '');
      var perm = !(Number(it.expiresAt) > 0);
      var tr = document.createElement('tr');
      cell(tr, name || '-');
      var r = String(it.reason || '');
      cell(tr, r ? r : '（未填写）', 'small');
      cell(tr, stamp(it.bannedAt), 'nowrap');
      cell(tr, perm ? '永久' : time(it.expiresAt), 'nowrap');
      cell(tr, perm ? '永久' : dur(it.remainingSec), 'nowrap mono');
      var actions = cell(tr, '', 'right nowrap');
      var bLift = document.createElement('button');
      bLift.type = 'button';
      bLift.textContent = '解封';
      bLift.onclick = bindLift(name);
      actions.appendChild(bLift);
      actions.appendChild(document.createTextNode(' '));
      var bExt = document.createElement('button');
      bExt.type = 'button';
      bExt.className = 'primary';
      bExt.textContent = '延长 7 天';
      bExt.onclick = bindExtend(name);
      if (perm) bExt.disabled = true;   // 永久封禁延长没有意义
      actions.appendChild(bExt);
      banBody.appendChild(tr);
    }
  }

  function render(){
    renderStats();
    renderPick();
    renderList();
  }

  function load(quiet){
    if (!token) {
      setMsg(msg, '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
      stopTimer();
      return null;
    }
    if (!quiet) setMsg(msg, '加载中…', '');
    return api('/api/v1/admin/bans').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '加载失败：' + errText(j), 'err'); return; }
      data = j.data || {};
      render();
      if (!quiet) setMsg(msg, '', '');
    }).catch(function(err){
      setMsg(msg, '网络错误：' + err, 'err');
    });
  }

  function doBan(){
    var name = inpName.value.replace(/^\s+|\s+$/g, '');
    if (!name) { setMsg(addMsg, '请填写用户名', 'err'); return; }
    if (!/^[A-Za-z0-9_]{3,16}$/.test(name)) {
      setMsg(addMsg, '用户名需为 3-16 位，仅允许字母、数字和下划线', 'err');
      return;
    }
    var reason = inpReason.value.replace(/^\s+|\s+$/g, '');
    if (reason.length > 200) { setMsg(addMsg, '原因最多 200 字', 'err'); return; }
    var minutes = parseInt(selDuration.value, 10);
    if (isNaN(minutes)) minutes = 0;
    setMsg(addMsg, '提交中…', '');
    api('/api/v1/admin/bans/add', {username: name, reason: reason, durationMinutes: minutes}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(addMsg, '封禁失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      setMsg(addMsg, '已封禁「' + (d.username || name) + '」（到期：' + time(d.expiresAt) +
             '），同时踢下线 ' + (d.revokedTokens || 0) + ' 个令牌', 'ok');
      return load(true);
    }).catch(function(err){ setMsg(addMsg, '网络错误：' + err, 'err'); });
  }

  function lift(name){
    if (!name) return;
    if (!window.confirm('确定解除「' + name + '」的封禁？解封后该账号可以立刻重新登录（不会自动踢掉已登录会话）。')) return;
    api('/api/v1/admin/bans/lift', {username: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '解封失败：' + errText(j), 'err'); return; }
      setMsg(msg, '已解除「' + name + '」的封禁', 'ok');
      return load(true);
    }).catch(function(err){ setMsg(msg, '网络错误：' + err, 'err'); });
  }

  function extend(name){
    if (!name) return;
    if (!window.confirm('确定把「' + name + '」的封禁延长 7 天？（永久封禁不受影响）')) return;
    api('/api/v1/admin/bans/extend', {username: name, extraMinutes: 10080}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '延长失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      setMsg(msg, '已延长「' + name + '」的封禁，新到期时间：' + time(d.expiresAt), 'ok');
      return load(true);
    }).catch(function(err){ setMsg(msg, '网络错误：' + err, 'err'); });
  }

  selPick.onchange = function(){
    if (selPick.value) inpName.value = selPick.value;
  };
  btnBan.onclick = doBan;
  btnRefresh.onclick = function(){ load(false); };
  window.addEventListener('beforeunload', stopTimer);

  if (token) {
    load(false);
    timer = window.setInterval(function(){ load(true); }, 30000);   // 剩余时长每 30 秒刷新
  } else {
    setMsg(msg, '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
  }
})();
""";

    // ------------------------------ 小工具 ------------------------------

    /// <summary>读并解析 JSON 对象请求体；失败时已写好 400 响应，调用方直接 return。</summary>
    private static async Task<(bool Ok, JsonElement Root)> ReadJsonObject(HttpContext ctx)
    {
        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return (false, default);
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return (false, default);
        }
        return (true, root);
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    /// <summary>取客户端 IP；极端情况下不因为取 IP 失败而让整个接口 500。</summary>
    private static string SafeClientIp(HttpContext ctx)
    {
        try
        {
            return Features.ClientIp(ctx);
        }
        catch (Exception ex)
        {
            Log.Warn("读取客户端 IP 失败（按 - 记）: " + ex.Message);
            return "-";
        }
    }
}

// ------------------------------ 风险点（写给后续维护者与审查者，非运行期代码）------------------------------
//
// 1) 钩子异常 = 放行：框架 PreHandle 会吞掉钩子异常并继续分发（fail-open）。本文件把判定与写响应
//    都包在 try/catch 里，异常时显式 return false 并记 ERROR。也就是说 bans.json 读坏/内存异常时
//    被封禁的人能登进来 —— 这是**故意**的取舍：宁可漏拦一次，也不能让任何人的登录因为配件损坏
//    而整体 500。要绝对可靠就得在 Accounts.Login 里做，但那需要改核心协议文件，超出本功能边界。
//
// 2) 用户名匹配区分大小写（Ordinal）：Accounts 的账号表也是 Ordinal 的，即 "Steve" 与 "steve"
//    是两个不同账号（不同 UUID、不同存档）。如果按大小写不敏感匹配，封 "Steve" 会连带把一个
//    无辜的 "steve" 挡在门外；所以这里选择与账号表一致的精确匹配。反面：被封的人换个大小写或
//    加个数字就能注册新号 —— 这属于"注册策略"问题，交给 FeatureRegistration（白名单/关闭注册）
//    处理，本模块不越界。两者可以叠加使用。
//
// 3) 与 FeatureRegistration 的钩子互不影响：功能按 Id 排序装配（'bans' 在 'registration' 之前），
//    本钩子只判断"是否封禁"，registration 只判断"是否允许注册/名单"。任一钩子返回 true 即短路，
//    不会重复写响应。被本模块 403 拒绝的登录请求会被 FeatureSecurity 的限流器计一次失败
//    （它看状态码 >= 400），这与"登录失败"语义一致，极端情况下同一 IP 反复尝试会提前 429。
//
// 4) 惰性过期清理 + 落盘：每次读取前清一次内存，只有真的删掉了条目才写盘，因此正常运行时
//    hot path（每次登录）只是一次内存遍历，不产生磁盘写。若那次写盘失败，条目会留在内存里
//    （接口的 expired 字段会显示出来），下一次读取继续重试；这期间它们**不生效**（FindActive
//    会按过期过滤掉），只是还在文件里占一行。
//
// 5) GET /api/v1/admin/bans 在契约字段之外附带 users 与 userCount：页面需要"从用户下拉选"和
//    "总账号数"，而页面 HTML 本身是不鉴权直出的，不能在服务端渲染真实数据。若未来有其他消费者
//    严格校验响应字段，这两个附加字段是纯增量的，不影响既有字段的语义与顺序。
//
// 6) 封禁不等于下线全部会话之外的更强控制：本模块封禁时会吊销该用户在**本进程**的令牌
//    （Accounts.RevokeAllForUser）。令牌表在内存里，进程重启后所有人本来就要重新登录；但若服主
//    手工删掉 bans.json 里一条未过期的记录，该账号会立刻恢复登录能力（无需重启）。
