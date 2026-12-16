// FeatureMaintenance.cs —— 面板功能：维护模式（全局闸门 + 管理页）
//
// 存在理由：升级/恢复备份时当前只能停进程，玩家看到的是"连接被拒"（TCP 层就没响应），
//   既不知道发生了什么也没法重试。有了本开关，升级前先在管理台点"开启维护"，
//   玩家侧立刻变成明确的中文提示 + 可重试状态；管理员此时**仍然**能进管理台把开关关掉。
//
// 页面：GET  /admin/maintenance                 管理台：状态卡 + 开关 + 文案 + 统计 + 玩家预览
// 接口：GET  /api/v1/admin/maintenance          当前状态（含拦截计数、放行清单、管理员令牌数）
//       POST /api/v1/admin/maintenance          体 {enabled?,message?}，返回更新后的对象
//       POST /api/v1/admin/maintenance/preview  返回"玩家看到什么"的预览文本（不改线上状态）
//
// 存储：<AppContext.BaseDirectory>/maintenance.json，原子写（先 .tmp 再 File.Move(overwrite)）。
//   格式：{"version":1,"enabled":bool,"message":string,"startedAt":long,"updatedAt":long}
//   时间一律 unix 秒；文件缺失/损坏/非法一律按"维护已关闭"处理（fail-open）。
//
// ============================ 两条铁律（本文件的所有设计都服务于它们）============================
// 铁律一：绝不能把管理员锁在门外。
//   放行规则**硬编码**在 AllowExactPaths / AllowPrefixPaths 两张表里，不读配置、不读 JSON、
//   不可在运行期修改；匹配用 OrdinalIgnoreCase（比框架自身的 ordinal 精确路由更宽松，
//   所以"放行的判定"永远只会比"能被路由到的路径"更多，绝不会更少）。
//   判断顺序也是硬编码的：先判 Enabled（关闭时立刻返回 false，零影响），再判放行表，
//   最后才决定拦不拦 —— 任何重构都不能把放行表放到拦截逻辑之后。
//   另外：maintenance.json 损坏/读不出来 = 按关闭处理（放行），管理台因此永远进得去。
// 铁律二：钩子绝不能抛异常。
//   框架的 Features.PreHandle 会 catch 我们的异常后"继续往下走"（fail-open），
//   也就是抛异常 = 放行；但那时可能已经有半个响应写出去了，所以本钩子自己整段包 try/catch，
//   异常时 Log.Error 并返回 false；若响应已经开始写（HasStarted）则返回 true，
//   避免"半截响应 + 再写一次"造成双写报错。
//
// 拦截形态（维护开启时，除放行表以外的一切路径）：
//   · /api/yggdrasil/*  → 403 + Yggdrasil 原生错误体（**不套 {ok,data} 信封**），
//     Minecraft 客户端据此显示 errorMessage；用 403 而不是 503，因为启动器对 403 的处理更稳。
//   · 浏览器页面请求（GET 且 Accept 含 text/html）→ 503 + 中文维护页（60 秒自动重试）。
//   · 其余一切 → 503 + 统一信封 {ok:false,error:{code:"MAINTENANCE",message:...}}，
//     并带 Retry-After: 120，让客户端/启动器知道"过两分钟再试"。
//   每个被拦截的请求都会累加内存计数（供管理页显示"本次维护已拦截 N 个请求"）。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureMaintenance : IFeature
{
    // ------------------------------ 路由常量 ------------------------------
    private const string AdminPagePath = "/admin/maintenance";
    private const string AdminApiPath = "/api/v1/admin/maintenance";
    private const string AdminPreviewPath = "/api/v1/admin/maintenance/preview";

    // ------------------------------ 硬性上限 ------------------------------
    /// <summary>维护文案字数上限（按 UTF-16 长度计，与前端 maxlength 一致）。</summary>
    private const int MaxMessageLength = 500;

    /// <summary>默认文案：玩家在 503 / 403 里看到的那句话。</summary>
    private const string DefaultMessage = "服务器维护中，请稍后再试";

    /// <summary>503 响应里的 Retry-After（秒）。写死 120，不给配置项，避免被改成 0 让客户端疯狂重试。</summary>
    private const int RetryAfterSeconds = 120;

    /// <summary>浏览器维护页的自动重试间隔（秒）。</summary>
    private const int PageRetrySeconds = 60;

    /// <summary>Yggdrasil 规范里的错误类型：客户端据此区分"被拒绝"与"网络错误"。</summary>
    private const string YggForbidden = "ForbiddenOperationException";

    /// <summary>Yggdrasil 路径前缀（维护模式下返回 403 原生错误体）。</summary>
    private const string YggPrefix = "/api/yggdrasil";

    // ------------------------------ 放行清单（铁律一：硬编码，不读配置）------------------------------
    //
    // 放行 = 维护期间**完全不受影响**地走正常路由。理由逐条写在右面。
    // 注意：这里只放行"路径"，放行不等于"不需要鉴权" —— /api/v1/admin/* 自身仍要过 RequireAdmin，
    // 所以放行它们只是"允许请求到达鉴权那一层"，不会给未登录者任何数据。
    private static readonly string[] AllowExactPaths =
    {
        "/admin",                  // 管理台总览（管理员由此进入再点维护开关，绝不能拦）
        "/api/v1/health",          // 健康检查：监控/启动器靠它区分"维护中"与"进程挂了"
        "/api/v1/status",          // 公开状态页的数据源
        "/status",                 // 公开状态页：玩家看到"维护中"而不是连接被拒
        "/api/v1/notice",          // 公开公告：服主通常在这里发维护公告
        "/notice",                 // 公开公告页
        "/auth/login",             // 登录页：管理员必须能打开它
        "/api/v1/auth/login",      // 登录提交（POST）：不放行的话管理员登录不了管理台
        "/user",                   // 我的账号页：已登录玩家至少能看到自己的账号状态
        // 上面 /user 页依赖这两个接口，不放行的话页面能打开但数据全 503（半坏状态）
        "/api/v1/auth/me",         // 当前身份（/user 页首屏就要它）
        "/api/v1/user/password",   // 用户自助改密（维护期允许已登录玩家改密码，无副作用）
    };

    private static readonly string[] AllowPrefixPaths =
    {
        "/assets/",                // 面板样式（维护页与登录页都靠它，拦了会变成无样式裸页面）
        "/api/v1/admin/",          // 全部管理接口（含 /api/v1/admin/login、本功能的三个接口）
        "/admin/",                 // 全部管理台页面（含 /admin/maintenance 自身）
    };

    /// <summary>给页面/接口展示的放行清单（前缀项补 '*'）。与实际匹配逻辑同源，不会漂移。</summary>
    internal static readonly string[] AllowedPaths = BuildAllowedPaths();

    private static string[] BuildAllowedPaths()
    {
        var list = new List<string>(AllowExactPaths.Length + AllowPrefixPaths.Length);
        list.AddRange(AllowExactPaths);
        foreach (var prefix in AllowPrefixPaths) list.Add(prefix + "*");
        return list.ToArray();
    }

    // ------------------------------ 存储位置 ------------------------------
    /// <summary>数据文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "maintenance.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护 _state / _loaded / 落盘过程。</summary>
    private static readonly object Gate = new();

    /// <summary>当前状态。不可变 record，任何变更都用 with 生成新对象后整体替换（Volatile.Write）。</summary>
    private static State _state = State.Default;

    private static bool _loaded;

    /// <summary>本次维护已拦截的请求数（进程内计数，开启维护时清零）。热路径用 Interlocked，免锁。</summary>
    private static long _blocked;

    /// <summary>一条维护状态。不可变。</summary>
    private sealed record State(bool Enabled, string Message, long StartedAt, long UpdatedAt)
    {
        /// <summary>缺省 = 维护关闭 + 默认文案（fail-open 的兜底值）。</summary>
        internal static State Default => new(false, DefaultMessage, 0, 0);
    }

    public string Id => "maintenance";

    public string Title => "维护模式";

    // ------------------------------ 注册 ------------------------------

    public void Register(FeatureRouter r)
    {
        // 先加载：钩子与页面都依赖内存里的 _state
        EnsureLoaded();

        r.Nav(AdminPagePath, Title);
        r.Page(AdminPagePath, _ => Shell.Admin("维护模式", AdminPagePath, Body, Head, Script));
        r.Get(AdminApiPath, ApiGet);
        r.Post(AdminApiPath, ApiUpdate);
        r.Post(AdminPreviewPath, ApiPreview);

        // 全局闸门：维护关闭时第一个判断就 return false，对正常请求零影响。
        r.Pre(Hook);

        var st = Volatile.Read(ref _state);
        if (st.Enabled)
            Log.Warn($"维护模式在启动时处于**开启**状态：玩家请求将被拒绝（文案「{st.Message}」）；" +
                     $"管理员请到 {AdminPagePath} 关闭");
    }

    // ------------------------------ 前置钩子（核心）------------------------------

    /// <summary>
    /// 全局前置钩子。返回 true = 已写完响应（框架不再分发）；false = 放行。
    /// 铁律二：整段 try/catch，异常按放行处理，绝不把请求打挂。
    /// </summary>
    private static async Task<bool> Hook(HttpContext ctx, AppCtx app)
    {
        try
        {
            // 1) 关闭时零影响：绝大多数请求只会多一次 Volatile 读 + 一个 bool 判断
            var st = Volatile.Read(ref _state);
            if (!st.Enabled) return false;

            // 2) 放行清单（铁律一：硬编码，必须在任何拦截判断之前）
            var path = ctx.Request.Path.Value ?? "";
            if (IsAlwaysAllowed(path)) return false;

            // 3) Yggdrasil：403 + 原生错误体，绝不套 {ok,data} 信封
            if (IsYggdrasilPath(path))
            {
                Interlocked.Increment(ref _blocked);
                await Resp.Json(ctx, 403, YggBody(st.Message));
                return true;
            }

            // 4) 其余一切：503 + 统一信封；浏览器页面请求给可读的中文维护页
            Interlocked.Increment(ref _blocked);
            ctx.Response.Headers["Retry-After"] = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);

            if (IsBrowserPageRequest(ctx))
            {
                await Resp.Text(ctx, 503, "text/html; charset=utf-8", MaintenancePage(st));
                return true;
            }

            await Resp.Json(ctx, 503, Json.Error("MAINTENANCE", st.Message));
            return true;
        }
        catch (Exception ex)
        {
            // 兜底：维护开关自身出问题不能连带影响服务可用性。
            // 若响应已开始写，就不能再返回 false 让框架继续分发（会造成双写），直接当已处理。
            Log.Error($"维护模式钩子异常（已按放行处理）: {ex.Message}");
            return ctx.Response.HasStarted;
        }
    }

    /// <summary>是否在硬编码放行表里。大小写不敏感（只会更宽松，不会更严）。</summary>
    private static bool IsAlwaysAllowed(string path)
    {
        if (path.Length == 0) return false;
        foreach (var exact in AllowExactPaths)
        {
            if (string.Equals(path, exact, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var prefix in AllowPrefixPaths)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 是否 Yggdrasil 路径。前缀写死为 /api/yggdrasil，且要求后面紧跟 '/' 或结束，
    /// 不把 /api/yggdrasilxxx 这种相邻路径误判成 Yggdrasil（那类请求走 503 信封）。
    /// </summary>
    private static bool IsYggdrasilPath(string path)
    {
        if (!path.StartsWith(YggPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == YggPrefix.Length || path[YggPrefix.Length] == '/';
    }

    /// <summary>浏览器页面请求：GET + Accept 里明确含 text/html（curl/启动器一般不带）。</summary>
    private static bool IsBrowserPageRequest(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method)) return false;
        var accept = ctx.Request.Headers.Accept.ToString();
        return accept.Length > 0 && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Yggdrasil 原生错误体（不套信封）。与 Json.Options 同一套转义，中文不转义。</summary>
    private static string YggBody(string message) =>
        Json.Serialize(new { error = YggForbidden, errorMessage = message });

    /// <summary>
    /// 玩家在浏览器里看到的维护页：服务端直出、无 JS、无接口调用，60 秒 meta refresh 自动重试。
    /// 文案走 Shell.Esc；换行靠 white-space:pre-wrap 还原，绝不注入任何标记。
    /// </summary>
    private static string MaintenancePage(State st)
    {
        var sb = new StringBuilder(2048);
        sb.Append("<div class=\"card\">\n");
        sb.Append("  <h1>服务器维护中</h1>\n");
        sb.Append("  <p id=\"mt-msg\" class=\"mtmsg\">").Append(Shell.Esc(st.Message)).Append("</p>\n");
        sb.Append("  <p class=\"muted small\">本页每 ").Append(PageRetrySeconds)
          .Append(" 秒自动重试；维护结束后无需操作，页面会自动恢复。</p>\n");
        sb.Append("</div>\n");

        if (st.StartedAt > 0)
        {
            sb.Append("<div class=\"card\">\n  <div class=\"kv\">\n");
            sb.Append("    <div class=\"k\">维护开始</div><div class=\"mono\">")
              .Append(Shell.Esc(Shell.Time(st.StartedAt))).Append("</div>\n");
            sb.Append("  </div>\n</div>\n");
        }

        return Shell.Custom("服务器维护中", "XYL", "", sb.ToString(), PageHead);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/maintenance —— 当前状态 + 拦截计数 + 放行清单 + 管理员令牌数。</summary>
    private static async Task ApiGet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        EnsureLoaded();
        await Resp.Json(ctx, 200, Json.Ok(Dto(Volatile.Read(ref _state), app)));
    }

    /// <summary>
    /// POST /api/v1/admin/maintenance —— 体 {enabled?,message?}，返回更新后的对象。
    /// 两个字段可分开改（只传 message 就是"改文案"，只传 enabled 就是"开关"），都不传 = 400。
    /// 开启瞬间 startedAt 置为当前时间并清零拦截计数；关闭时 startedAt 归零（计数保留展示）。
    /// </summary>
    private static async Task ApiUpdate(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        bool? enabled = null;
        if (root.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabled = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabled = false;
            else
            {
                await BadRequest(ctx, "enabled 必须是布尔值");
                return;
            }
        }

        string? message = null;
        if (root.TryGetProperty("message", out var messageEl))
        {
            if (messageEl.ValueKind != JsonValueKind.String)
            {
                await BadRequest(ctx, "message 必须是字符串");
                return;
            }
            var cleaned = CleanMessage(messageEl.GetString());
            if (cleaned.Length > MaxMessageLength)
            {
                await BadRequest(ctx, $"维护文案最多 {MaxMessageLength} 字（当前 {cleaned.Length} 字）");
                return;
            }
            // 空文案 = 用默认文案（不存空串，否则玩家会看到一片空白）
            message = cleaned.Length == 0 ? DefaultMessage : cleaned;
        }

        if (enabled is null && message is null)
        {
            await BadRequest(ctx, "至少要提供 enabled 或 message 之一");
            return;
        }

        var saved = State.Default;
        var failCode = "";
        var failMessage = "";
        var turnedOn = false;
        var turnedOff = false;

        lock (Gate)
        {
            EnsureLoadedLocked();
            var current = _state;
            var now = Now();

            var nextEnabled = enabled ?? current.Enabled;
            var nextMessage = message ?? current.Message;

            var startedAt = current.StartedAt;
            if (nextEnabled && !current.Enabled)
            {
                startedAt = now;
                turnedOn = true;
            }
            else if (!nextEnabled)
            {
                startedAt = 0;
                turnedOff = current.Enabled;
            }

            var next = new State(nextEnabled, nextMessage, startedAt, now);
            if (!CommitLocked(next, out var storeError))
            {
                failCode = "STORE_FAILED";
                failMessage = $"维护状态写入失败: {storeError}";
            }
            else
            {
                // 内存状态与文件同步：先落盘成功再切换，避免"看起来开了、重启后没了"
                Volatile.Write(ref _state, next);
                saved = next;
                if (turnedOn) Interlocked.Exchange(ref _blocked, 0); // 新一轮维护从 0 开始计数
            }
        }

        if (failCode.Length > 0)
        {
            Log.Error(failMessage);
            await Resp.Json(ctx, 500, Json.Error(failCode, failMessage));
            return;
        }

        // 审计只记动作与状态，不把玩家可见文案写进日志（防止换行注入日志行）
        if (turnedOn) Log.Warn($"维护模式已开启：玩家请求将被拒绝（管理员不受影响，可在 {AdminPagePath} 关闭）");
        else if (turnedOff) Log.Info("维护模式已关闭：服务恢复对外");
        else Log.Info($"维护模式设置已更新（enabled={saved.Enabled}）");

        await Resp.Json(ctx, 200, Json.Ok(Dto(saved, app)));
    }

    /// <summary>
    /// POST /api/v1/admin/maintenance/preview —— 返回"玩家看到什么"，不改线上任何状态。
    /// 体可带 {message}（预览未保存的文案）；不带就用当前已保存的文案。
    /// 目的是让服主开之前先看清 503 信封与 Yggdrasil 错误体长什么样，避免盲开。
    /// </summary>
    private static async Task ApiPreview(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        EnsureLoaded();

        var message = Volatile.Read(ref _state).Message;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return;
        }
        if (body.Length > 0 && Program.TryParseObject(body, out var root) &&
            Program.TryString(root, "message", out var rawMessage))
        {
            var cleaned = CleanMessage(rawMessage);
            if (cleaned.Length > MaxMessageLength)
            {
                await BadRequest(ctx, $"维护文案最多 {MaxMessageLength} 字（当前 {cleaned.Length} 字）");
                return;
            }
            if (cleaned.Length > 0) message = cleaned;
        }

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            message,
            httpStatus = 503,
            retryAfterSec = RetryAfterSeconds,
            code = "MAINTENANCE",
            jsonBody = Json.Error("MAINTENANCE", message),
            yggdrasilStatus = 403,
            yggdrasilError = YggForbidden,
            yggdrasilBody = YggBody(message),
            pageNote = $"浏览器打开任意面板页面：HTTP 503 + 中文维护页（标题「服务器维护中」，" +
                       $"原文案 + {PageRetrySeconds} 秒自动重试）。",
            allowedPaths = AllowedPaths,
        }));
    }

    // ------------------------------ DTO ------------------------------

    /// <summary>对外状态对象。放行清单与管理员令牌数一并给出，方便页面直接渲染自检信息。</summary>
    private static object Dto(State st, AppCtx app) => new
    {
        enabled = st.Enabled,
        message = st.Message,
        startedAt = st.StartedAt,
        updatedAt = st.UpdatedAt,
        blockedCount = Interlocked.Read(ref _blocked),
        allowedPaths = AllowedPaths,
        adminTokens = app.Admin.ActiveCount,
    };

    // ------------------------------ 存储 ------------------------------

    /// <summary>惰性加载。已加载则直接返回（热路径随机调用也安全）。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate) EnsureLoadedLocked();
    }

    /// <summary>已持锁时的加载实现（Monitor 可重入）。</summary>
    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _state = Load();
        _loaded = true;
    }

    /// <summary>
    /// 从 maintenance.json 读取。文件不存在 / 解析失败 / 结构非法 → 一律按"维护已关闭"处理。
    /// 这条 fail-open 是铁律一的一部分：数据文件坏掉时宁可让玩家进来，也不能把管理员和自己一起锁在外面。
    /// </summary>
    private static State Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return State.Default;

            using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return State.Default;

            var enabled = root.TryGetProperty("enabled", out var enabledEl) &&
                          enabledEl.ValueKind == JsonValueKind.True;

            // 读取侧同样做清洗与截断：手改过的文件也不会把异常字符带进 503/403 正文
            var message = Clip(CleanMessage(ReadString(root, "message")), MaxMessageLength);
            if (message.Length == 0) message = DefaultMessage;

            var startedAt = ReadNumber(root, "startedAt");
            var updatedAt = ReadNumber(root, "updatedAt");
            if (!enabled) startedAt = 0;      // 关闭状态没有"本次维护开始时间"
            if (updatedAt <= 0) updatedAt = startedAt;

            return new State(enabled, message, startedAt, updatedAt);
        }
        catch (Exception ex)
        {
            Log.Error($"maintenance.json 读取失败（按维护已关闭处理）: {ex.Message}");
            return State.Default;
        }
    }

    /// <summary>
    /// 落盘并切换内存状态。必须已持有 Gate。
    /// 先写 .tmp 再 File.Move(overwrite:true)，避免写到一半断电留下半截 JSON。
    /// </summary>
    private static bool CommitLocked(State next, out string error)
    {
        error = "";
        try
        {
            var payload = Json.Serialize(new
            {
                version = 1,
                enabled = next.Enabled,
                message = next.Message,
                startedAt = next.StartedAt,
                updatedAt = next.UpdatedAt,
            });
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, payload, Utf8NoBom);
            File.Move(tmp, StorePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error($"写入 maintenance.json 失败: {ex.Message}");
            return false;
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ------------------------------ 清洗与校验 ------------------------------

    /// <summary>
    /// 文案纯文本化：\r\n 与 \r 统一成 \n（textarea 里的换行保留）；\t 换成空格；
    /// 其余控制字符与 Unicode Format 类字符（零宽空格、反向覆盖等）一律剥离 ——
    /// 它们不能执行脚本，但能在 503 正文里伪造视觉顺序。
    /// </summary>
    private static string CleanMessage(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                sb.Append('\n');
                continue;
            }
            if (ch == '\t')
            {
                sb.Append(' ');
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (char.GetUnicodeCategory(ch) == UnicodeCategory.Format) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>按 UTF-16 长度截断，不会把代理对切成半个字符。</summary>
    private static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    private static string ReadString(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return "";
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return "";
        return v.GetString() ?? "";
    }

    private static long ReadNumber(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return 0;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        return v.TryGetInt64(out var n) ? n : 0;
    }

    // ------------------------------ 请求体小工具 ------------------------------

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

    // ------------------------------ 样式（只放本功能自己用到的，不改共享 panel.css）------------------------------

    /// <summary>玩家侧维护页的头：60 秒自动重试 + 文案排版（保留换行、长串折行）。</summary>
    private static readonly string PageHead =
        "<meta http-equiv=\"refresh\" content=\"" + PageRetrySeconds + "\">\n" +
        "<style>" +
        ".mtmsg{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.8;font-size:16px;margin:12px 0}" +
        "</style>";

    /// <summary>管理页的头。</summary>
    private const string Head =
        "<style>" +
        "#mt-state{transition:none}" +
        "#f-msg{font-family:inherit;font-size:13px;min-height:86px}" +
        ".pv-h{font-size:13px;font-weight:600;margin:12px 0 0;color:var(--fg)}" +
        ".pv-pre{white-space:pre-wrap;overflow-wrap:anywhere;background:#f6f8fa;border:1px solid var(--line);" +
        "border-radius:6px;padding:10px;font-size:12px;font-family:Consolas,\"Courier New\",monospace;" +
        "margin:6px 0 4px;max-height:260px;overflow:auto}" +
        "</style>";

    // ------------------------------ 管理页骨架 ------------------------------
    // 页面里只有占位符 "-"：真实状态与清单全部由脚本带管理员 Bearer 调接口回填，
    // 未登录时页面源码里看不到任何维护状态或文案。

    private const string Body = """
<div class="card">
  <h1>维护模式</h1>
  <p class="muted small">开启后，除下方放行清单以外的所有请求都会被拒绝：普通接口/页面返回
  <span class="mono">503 MAINTENANCE</span>，Minecraft 客户端走 Yggdrasil 时收到
  <span class="mono">403 ForbiddenOperationException</span>。管理员进管理台与登录页不受影响，所以随时能在这里把开关关掉。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">当前状态</div>
      <div class="v" id="mt-state">-</div>
      <div class="sub" id="mt-state-sub">-</div>
    </div>
    <div class="stat">
      <div class="k">本次维护开始</div>
      <div class="v" id="mt-start" style="font-size:16px">-</div>
      <div class="sub">关闭状态下为空</div>
    </div>
    <div class="stat">
      <div class="k">已持续</div>
      <div class="v" id="mt-dur">-</div>
      <div class="sub">页面每秒自动走时</div>
    </div>
  </div>
  <div class="toolbar mt">
    <button id="btnToggle" type="button" class="primary">开启维护模式</button>
    <button id="btnRefresh" type="button">刷新状态</button>
    <span class="grow"></span>
    <span class="small mono" id="mt-updated">-</span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>维护文案</h2>
  <p class="muted small mt">玩家在 503 响应体、维护页正文与 Yggdrasil 错误体里看到的就是这段文本。
  纯文本，最多 500 字，换行会保留；留空保存即恢复默认「服务器维护中，请稍后再试」。</p>
  <textarea id="f-msg" maxlength="500" placeholder="服务器维护中，请稍后再试"></textarea>
  <div class="toolbar mt">
    <button id="btnSaveMsg" type="button" class="primary">保存文案</button>
    <span class="grow"></span>
    <span class="small mono" id="f-count">0 / 500</span>
  </div>
</div>

<div class="card">
  <h2>统计</h2>
  <div class="grid">
    <div class="stat">
      <div class="k">本次维护已拦截</div>
      <div class="v" id="mt-blocked">-</div>
      <div class="sub">自开启维护起累计（进程内计数，开启时清零）</div>
    </div>
    <div class="stat">
      <div class="k">管理员令牌数</div>
      <div class="v" id="mt-tokens">-</div>
      <div class="sub">当前有效的管理员会话</div>
    </div>
    <div class="stat">
      <div class="k">拦截形态</div>
      <div class="v" style="font-size:16px">503 / 403</div>
      <div class="sub">普通请求 503（Retry-After 120），Yggdrasil 403</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>维护期间仍然放行的路径</h2>
  <p class="muted small">这份清单在代码里硬编码，页面与配置都改不了 —— 保证维护时管理员永远进得来、
  玩家也能打开状态页/公告页看到发生了什么。放行只代表"请求能到达"，管理接口自身仍需管理员令牌。</p>
  <div class="table-wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">路径</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
</div>

<div class="card">
  <h2>玩家预览</h2>
  <p class="muted small mt">开之前先看一眼玩家会收到什么。预览只读取，不改变线上状态；文案用上面输入框里的实时内容。</p>
  <div class="toolbar">
    <button id="btnPreview" type="button">生成预览</button>
  </div>
  <div id="pv"></div>
</div>
""";

    // ------------------------------ 管理页脚本（ES5，全部 createElement + textContent）------------------------------
    // 全文件不出现 innerHTML：清单与预览一律 createElement + textContent，
    // 所以维护文案里即使带 <script> 也只是普通文字。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var token = localStorage.getItem(TKEY);

  var msgEl = document.getElementById('msg');
  var fMsg = document.getElementById('f-msg');
  var fCount = document.getElementById('f-count');
  var btnToggle = document.getElementById('btnToggle');
  var btnRefresh = document.getElementById('btnRefresh');
  var btnSaveMsg = document.getElementById('btnSaveMsg');
  var btnPreview = document.getElementById('btnPreview');
  var rows = document.getElementById('rows');
  var pv = document.getElementById('pv');

  var st = null;    // 最近一次接口返回的 data
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + token}; }

  function setMsg(text, cls){
    msgEl.className = 'msg' + (cls ? ' ' + cls : '');
    msgEl.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = (text === null || text === undefined) ? '-' : String(text);
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  /* 与 Shell.Time 同格式（浏览器本地时区）：yyyy-MM-dd HH:mm:ss */
  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(Number(ts) * 1000);
    if (isNaN(d.getTime())) return '-';
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  /* 与 Shell.Duration 同口径：1d02h03m04s / 1h02m03s / 1m02s / 12s */
  function fmtDur(sec){
    if (!(sec >= 0)) sec = 0;
    var d = Math.floor(sec / 86400);
    var h = Math.floor((sec % 86400) / 3600);
    var m = Math.floor((sec % 3600) / 60);
    var s = Math.floor(sec % 60);
    if (d > 0) return d + 'd' + pad(h) + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (h > 0) return h + 'h' + pad(m) + 'm' + pad(s) + 's';
    if (m > 0) return m + 'm' + pad(s) + 's';
    return s + 's';
  }

  function nowSec(){ return Math.floor(new Date().getTime() / 1000); }

  function fail401(){
    token = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求；401 就地提示并清掉本地令牌；解析失败返回 null */
  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  function tickDur(){
    if (!st || st.enabled !== true || !st.startedAt) { setText('mt-dur', '-'); return; }
    setText('mt-dur', fmtDur(nowSec() - Number(st.startedAt)));
  }

  function renderRows(){
    rows.textContent = '';
    var list = (st && st.allowedPaths) ? st.allowedPaths : [];
    for (var i = 0; i < list.length; i++) {
      var tr = document.createElement('tr');
      var td = document.createElement('td');
      td.className = 'mono nowrap';
      td.textContent = String(list[i]);
      tr.appendChild(td);
      rows.appendChild(tr);
    }
  }

  function render(){
    if (!st) return;
    var on = st.enabled === true;

    var stateEl = document.getElementById('mt-state');
    stateEl.textContent = on ? '开启中' : '已关闭';
    stateEl.style.color = on ? 'var(--err)' : 'var(--ok)';
    setText('mt-state-sub', on ? '玩家请求正在被拒绝' : '服务正常对外');

    setText('mt-start', (on && st.startedAt) ? fmtTime(st.startedAt) : '-');
    tickDur();

    setText('mt-blocked', st.blockedCount === undefined ? '-' : st.blockedCount);
    setText('mt-tokens', st.adminTokens === undefined ? '-' : st.adminTokens);
    setText('mt-updated', st.updatedAt ? ('更新于 ' + fmtTime(st.updatedAt)) : '-');

    btnToggle.textContent = on ? '关闭维护模式' : '开启维护模式';
    btnToggle.className = on ? 'danger' : 'primary';

    /* 正在编辑文案时不覆盖用户输入 */
    if (document.activeElement !== fMsg) {
      fMsg.value = st.message || '';
      setText('f-count', String((fMsg.value || '').length) + ' / 500');
    }

    renderRows();
  }

  function load(){
    return api('/api/v1/admin/maintenance').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      st = j.data || null;
      render();
    });
  }

  function toggle(){
    if (!st) { setMsg('状态尚未加载，请先刷新', 'err'); return; }
    if (busy) return;
    if (!token) { setMsg('尚未登录管理台，无法切换维护模式', 'err'); return; }

    var on = st.enabled === true;
    var next = !on;
    if (next && !window.confirm(
        '确认开启维护模式？\n\n' +
        '开启后所有玩家将被拒绝连接（503 / Yggdrasil 403），只有管理员、登录页、状态页与公告页仍可访问。\n' +
        '关闭时同样在本页点一次即可。')) return;

    busy = true;
    btnToggle.disabled = true;
    setMsg(next ? '正在开启维护模式…' : '正在关闭维护模式…');
    api('/api/v1/admin/maintenance', {enabled: next}).then(function(j){
      busy = false;
      btnToggle.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('操作失败：' + errText(j), 'err'); return; }
      st = j.data || null;
      render();
      setMsg(next ? '维护模式已开启：玩家请求现在会被拒绝。' : '维护模式已关闭：服务已恢复对外。', 'ok');
    });
  }

  function saveMessage(){
    if (busy) return;
    if (!token) { setMsg('尚未登录管理台，无法保存文案', 'err'); return; }
    var text = fMsg.value || '';
    if (text.length > 500) { setMsg('维护文案最多 500 字（当前 ' + text.length + ' 字）', 'err'); return; }

    busy = true;
    btnSaveMsg.disabled = true;
    setMsg('正在保存文案…');
    api('/api/v1/admin/maintenance', {message: text}).then(function(j){
      busy = false;
      btnSaveMsg.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('保存失败：' + errText(j), 'err'); return; }
      st = j.data || null;
      render();
      setMsg('维护文案已保存。', 'ok');
    });
  }

  function block(label, text){
    var h = document.createElement('div');
    h.className = 'pv-h';
    h.textContent = label;
    pv.appendChild(h);

    var pre = document.createElement('div');
    pre.className = 'pv-pre';
    pre.textContent = text || '';
    pv.appendChild(pre);
  }

  function paintPreview(d){
    pv.textContent = '';
    block('① 普通请求（HTTP ' + (d.httpStatus || 503) + '，Retry-After: ' +
      (d.retryAfterSec || 120) + ' 秒）', d.jsonBody || '');
    block('② Minecraft 客户端 / 启动器（HTTP ' + (d.yggdrasilStatus || 403) + '，Yggdrasil 原生错误体）',
      d.yggdrasilBody || '');
    block('③ 浏览器直接打开面板（HTTP 503 + 中文维护页）', d.pageNote || '');
  }

  function preview(){
    if (!token) { setMsg('尚未登录管理台，无法生成预览', 'err'); return; }
    setMsg('正在生成预览…');
    api('/api/v1/admin/maintenance/preview', {message: fMsg.value || ''}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('预览失败：' + errText(j), 'err'); return; }
      paintPreview(j.data || {});
      setMsg('预览已生成（线上状态未改变）', 'ok');
    });
  }

  /* ---------------- 事件绑定 ---------------- */

  btnToggle.onclick = toggle;
  btnRefresh.onclick = function(){ setMsg('正在刷新…'); load(); };
  btnSaveMsg.onclick = saveMessage;
  btnPreview.onclick = preview;

  fMsg.oninput = function(){
    setText('f-count', String((fMsg.value || '').length) + ' / 500');
  };

  /* 已持续秒数每秒自己走，不发请求 */
  window.setInterval(function(){ if (st && st.enabled === true) tickDur(); }, 1000);

  if (token) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    btnToggle.disabled = true;
    btnSaveMsg.disabled = true;
    btnPreview.disabled = true;
    setText('mt-state', '未登录');
    setText('mt-state-sub', '无法读取维护状态');
    setText('mt-blocked', '-');
    setText('mt-tokens', '-');
  }
})();
""";
}
