// FeatureRegistration.cs —— 面板功能：注册开关与白/黑名单
//
// 为什么需要这个功能：
//   Accounts.Login(username, password) 在用户名不存在时**自动建号**，而且没有任何开关，
//   于是任何人都能刷出一堆账号。本功能不改 Accounts.cs（那是核心协议文件），而是在
//   Features 的前置钩子（r.Pre）里拦住"新账号注册 / 名单外登录"这两类请求：
//   钩子在 CORS/OPTIONS 之后、路由分发之前执行，返回 true = "我已写完响应"，框架不再分发。
//
// 页面：GET  /admin/access                访问控制页（模式选择 + 名单编辑）
// 接口：GET  /api/v1/admin/access         当前配置（需管理员）
//       POST /api/v1/admin/access        只改 mode 或只改 list（需管理员）
//
// 存储：<AppContext.BaseDirectory>/access.json，原子写（先 access.json.tmp 再 File.Move(overwrite:true)）。
//   形如 {"version":1,"mode":"open","list":["Steve"]}
//
// 四种模式的确切语义（页面文案与这里必须一致，不要含糊）：
//   open      新老用户都能登录；不存在的用户名在登录时自动建号（= 原有默认行为）。
//   closed    只有已存在的账号能登录；新用户名一律拒绝（不再自动建号）。
//   whitelist 只有"已存在且名字在 list 里"的账号能登录；不在名单里的账号即使已经存在也拒绝。
//             注意：白名单**不会**让新名字自动建号 —— 新名字不满足"已存在"，必然被拒。
//   blacklist list 里的账号禁止登录；其他账号按 open 规则处理（新用户名仍会自动建号）。
//
// 钩子的安全底线（最要紧的一条）：
//   框架的 Features.PreHandle 会 catch 钩子异常并**继续**分发（fail-open）。也就是说钩子里
//   一旦抛异常，等于直接放行。因此本文件所有判定逻辑都包在 try/catch 里，异常时**明确选择放行**
//   （宁可少拦一次，也不能把所有人挡在门外 —— 也包括管理员自己），并且一定写一条 ERROR 日志，
//   让运维知道"这次是异常放行，不是策略允许"。
//
// 请求体不能被破坏：
//   钩子需要读 body 拿 username（否则分不清"新注册"还是"老用户登录"），但后面的 handler
//   （Program.Login / Yggdrasil.Authenticate）还要再读一次同一个 body。因此必须先
//   ctx.Request.EnableBuffering() 再读，读完**无条件** Seek(0) 复原；否则 handler 读到空串，
//   所有登录都会 400。复原放在 finally 里，连异常路径也复原。
//
// 注意：本模块的 Pre 钩子登记为 "registration"，按功能 Id 排序（FullName 序）它排在
//   FeatureSecurity 的限流钩子之前 —— 被本模块以 403 拒绝的登录请求，会被限流器当成
//   "一次登录失败"计数（见文件末尾"风险点"说明）。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>访问模式的字符串常量：与 access.json 里的 mode 字段一一对应。</summary>
internal static class AccessModes
{
    internal const string Open = "open";
    internal const string Closed = "closed";
    internal const string Whitelist = "whitelist";
    internal const string Blacklist = "blacklist";

    /// <summary>全部合法模式（顺序即页面展示顺序，也是接口 allowedModes 的顺序）。</summary>
    internal static readonly string[] All = { Open, Closed, Whitelist, Blacklist };

    internal static bool IsKnown(string? mode) =>
        mode is Open or Closed or Whitelist or Blacklist;

    /// <summary>模式的中文短名（页面标题、日志用）。</summary>
    internal static string Zh(string? mode) => mode switch
    {
        Closed => "关闭注册",
        Whitelist => "白名单",
        Blacklist => "黑名单",
        _ => "开放注册",
    };
}

/// <summary>一次登录判定的结论。</summary>
internal enum AccessDecision
{
    /// <summary>放行（交给后续 handler 正常处理）。</summary>
    Allow,

    /// <summary>拒绝：不允许新账号注册（closed 模式，或 whitelist 模式下账号还不存在）。</summary>
    RegistrationClosed,

    /// <summary>拒绝：账号存在但不在白名单里。</summary>
    NotInWhitelist,

    /// <summary>拒绝：账号在黑名单里。</summary>
    Blocked,
}

/// <summary>
/// 注册开关的配置与判定中心（独立静态类，钩子与接口共用同一份状态）。
/// 线程安全：模式与名单由一个不可变 record 承载，读写都在 Gate 内整体替换，
/// 因此钩子读到的永远是"某一版完整配置"，不会看到半成品。
/// </summary>
internal static class AccessControl
{
    /// <summary>名单条目上限（白名单/黑名单共用一份）。</summary>
    internal const int MaxListEntries = 200;

    /// <summary>钩子愿意解析的请求体上限（再大就按"看不懂"处理，直接放行）。</summary>
    internal const int MaxBodyBytes = 64 * 1024;

    /// <summary>配置文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "access.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly object Gate = new();

    /// <summary>当前配置（不可变；任何修改都整体替换这个引用）。</summary>
    private static AccessState _state = new(AccessModes.Open, Array.Empty<string>());

    private static bool _loaded;

    /// <summary>配置快照：mode 恒为四者之一，list 已去重且已按原顺序冻结。</summary>
    internal sealed record AccessState(string Mode, string[] List);

    // ------------------------------ 对外读取 ------------------------------

    /// <summary>当前配置快照。首次访问时惰性加载 access.json（只读一次）。</summary>
    internal static AccessState Current
    {
        get
        {
            EnsureLoaded();
            lock (Gate) return _state;
        }
    }

    /// <summary>名单里是否包含该用户名（大小写不敏感，两侧都已 trim）。</summary>
    internal static bool InList(AccessState state, string username)
    {
        var list = state.List;
        for (var i = 0; i < list.Length; i++)
        {
            if (string.Equals(list[i], username, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // ------------------------------ 判定 ------------------------------

    /// <summary>
    /// 纯函数判定：给定模式、名单、"账号是否已存在"，返回该不该放行。
    /// 不含 IO、不加锁、不抛异常 —— 钩子里只调用它，出问题的可能性降到最低。
    /// </summary>
    internal static AccessDecision Decide(AccessState state, bool userExists, string username)
    {
        switch (state.Mode)
        {
            case AccessModes.Closed:
                // 只有已存在的账号能继续登录；新用户名一律拒绝
                return userExists ? AccessDecision.Allow : AccessDecision.RegistrationClosed;

            case AccessModes.Whitelist:
                // 先要求账号已存在（白名单不会因为名单里有名字就建号），再要求名字在名单里
                if (!userExists) return AccessDecision.RegistrationClosed;
                return InList(state, username) ? AccessDecision.Allow : AccessDecision.NotInWhitelist;

            case AccessModes.Blacklist:
                // 名单里的账号禁止登录；其余按 open 规则
                return InList(state, username) ? AccessDecision.Blocked : AccessDecision.Allow;

            default:
                // open（以及任何未知值，LoadFromDisk 会把未知值归一成 open）
                return AccessDecision.Allow;
        }
    }

    // ------------------------------ 校验与保存 ------------------------------

    /// <summary>
    /// 规范化名单：逐行 trim、跳过空行、忽略大小写去重（保留第一次出现）、
    /// 逐个用 Accounts.IsValidUsername 校验（非法时指出第几行）、总数不超过 200。
    /// 行号按传入序列的 1 基序号计（页面的 textarea 与接口的数组下标同一套语义）。
    /// </summary>
    internal static bool TryNormalizeList(IEnumerable<string>? raw, out string[] list, out string error)
    {
        list = Array.Empty<string>();
        error = "";
        if (raw is null)
        {
            error = "缺少名单内容";
            return false;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var item in raw)
        {
            index++;
            var name = (item ?? "").Trim();
            if (name.Length == 0) continue;                 // 空行直接跳过，不算错
            if (!Accounts.IsValidUsername(name))
            {
                error = $"第 {index} 行不是合法用户名（需 3-16 位，仅允许字母、数字和下划线）: {name}";
                return false;
            }
            if (!seen.Add(name)) continue;                   // 重复项只保留第一次出现
            result.Add(name);
            if (result.Count > MaxListEntries)
            {
                error = $"名单最多 {MaxListEntries} 个用户名（当前已超过）";
                return false;
            }
        }
        list = result.ToArray();
        return true;
    }

    /// <summary>
    /// 保存：mode 与 list 各自可以为 null 表示"这一项不改"（两者都为 null 时接口层已拒绝）。
    /// 调用方必须已完成校验；这里只做"生成新版 → 落盘 → 整体替换"。
    /// </summary>
    internal static bool TryUpdate(string? mode, string[]? list, out string error)
    {
        error = "";
        EnsureLoaded();
        AccessState next;
        lock (Gate)
        {
            next = new AccessState(mode ?? _state.Mode, list ?? _state.List);
            if (!CommitLocked(next, out error)) return false;
        }
        Log.Info($"访问控制已更新: mode={next.Mode} 名单 {next.List.Length} 个" +
                 (next.List.Length == 0 ? "" : "（" + string.Join(", ", next.List) + "）"));
        return true;
    }

    /// <summary>落盘并替换内存状态。必须已持有 Gate。失败时内存保持原样。</summary>
    private static bool CommitLocked(AccessState next, out string error)
    {
        error = "";
        try
        {
            var json = Json.Serialize(new
            {
                version = 1,
                mode = next.Mode,
                list = next.List,
            });
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error($"写入 access.json 失败: {ex.Message}");
            return false;
        }
        _state = next;
        return true;
    }

    // ------------------------------ 加载 ------------------------------

    /// <summary>惰性加载一次。任何异常都降级为默认配置（open + 空名单），绝不抛给调用方。</summary>
    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                _state = LoadFromDisk();
            }
            catch (Exception ex)
            {
                Log.Error($"access.json 加载失败（按 open + 空名单处理）: {ex.Message}");
                _state = new AccessState(AccessModes.Open, Array.Empty<string>());
            }
        }
    }

    /// <summary>
    /// 读 access.json。文件缺失 = 首次运行，静默按 open 处理；
    /// 文件存在但读不懂 = 明显的运维事故，记 ERROR 后仍按 open（与"默认值"一致，避免把人全挡在门外）。
    /// 名单里手工塞进去的非法项一律丢弃并 WARN，不会让坏数据进内存。
    /// </summary>
    private static AccessState LoadFromDisk()
    {
        if (!File.Exists(StorePath))
        {
            Log.Info($"access.json 不存在，访问控制按 open（允许自动注册）运行: {StorePath}");
            return new AccessState(AccessModes.Open, Array.Empty<string>());
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            Log.Error($"access.json 根节点不是 JSON 对象，按 open 处理: {StorePath}");
            return new AccessState(AccessModes.Open, Array.Empty<string>());
        }

        var mode = AccessModes.Open;
        if (root.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String)
        {
            var raw = (modeEl.GetString() ?? "").Trim().ToLowerInvariant();
            if (AccessModes.IsKnown(raw)) mode = raw;
            else Log.Warn($"access.json 的 mode 取值非法（{raw}），已按 open 处理");
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("list", out var listEl) && listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in listEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String) continue;
                var name = (el.GetString() ?? "").Trim();
                if (name.Length == 0) continue;
                if (!Accounts.IsValidUsername(name))
                {
                    Log.Warn($"access.json 名单里丢弃非法用户名: {name}");
                    continue;
                }
                if (!seen.Add(name)) continue;
                list.Add(name);
                if (list.Count >= MaxListEntries) break;   // 手工改出来的超额部分直接忽略
            }
        }

        Log.Info($"已加载访问控制: mode={mode} 名单 {list.Count} 个");
        return new AccessState(mode, list.ToArray());
    }
}

/// <summary>注册开关模块：登录前置钩子 + 访问控制页 + 两个管理接口。</summary>
internal sealed class FeatureRegistration : IFeature
{
    public string Id => "registration";

    public string Title => "注册开关";

    private const string PagePath = "/admin/access";
    private const string ApiPath = "/api/v1/admin/access";

    /// <summary>用户登录接口（信封格式 {ok,data} / {ok,error}）。</summary>
    private const string LoginPath = "/api/v1/auth/login";

    /// <summary>Yggdrasil 认证接口（原生格式，不带 {ok,data} 信封）。</summary>
    private const string YggAuthenticatePath = "/api/yggdrasil/authserver/authenticate";

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        ".mrow{display:flex;align-items:flex-start;gap:8px;margin:9px 0;cursor:pointer}" +
        ".mrow input[type=radio]{width:auto;min-width:0;flex:0 0 auto;margin:3px 0 0 0}" +
        ".mrow .mtitle{font-weight:600}" +
        ".mrow .mdesc{font-size:12px;color:var(--muted)}" +
        ".ta{width:100%;min-height:200px;font-family:Consolas,\"Courier New\",monospace;font-size:13px;line-height:1.5}" +
        ".sem th{text-align:left;white-space:nowrap}" +
        "</style>";

    public void Register(FeatureRouter r)
    {
        // 先加载配置：让钩子与页面在装配完成后立刻读到正确状态（不用等到第一个请求）
        _ = AccessControl.Current;

        r.Nav(PagePath, Title);
        r.Page(PagePath, app => Shell.Admin("访问控制", PagePath, BuildBody(app), Head, Script));
        r.Get(ApiPath, ApiGet);
        r.Post(ApiPath, ApiPost);

        // 核心：登录前置钩子。全局注册，内部自己判路径/方法/模式，其余请求零影响。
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
            if (!isYgg && !string.Equals(path, LoginPath, StringComparison.Ordinal)) return false;
            if (!HttpMethods.IsPost(ctx.Request.Method)) return false;

            // 读一次配置快照；open 模式下根本不用读 body，直接放行（最常见路径零开销）
            var state = AccessControl.Current;
            if (string.Equals(state.Mode, AccessModes.Open, StringComparison.Ordinal)) return false;

            // 请求体过大就不解析（后续 handler 自己会因超限返回 400），避免为了判定把内存吃满
            if (ctx.Request.ContentLength is long declared && declared > AccessControl.MaxBodyBytes) return false;

            var body = await ReadBodyAndRewind(ctx);
            if (body is null) return false;                                    // 读不出来 → 放行，交给 handler
            if (!Program.TryParseObject(body, out var root)) return false;      // 非 JSON 对象 → 交给 handler 报 400
            if (!Program.TryString(root, "username", out var username)) return false;   // 没有 username → 交给 handler

            // 与 Accounts.Login 完全一致的取值方式：不 trim、不改大小写，否则会与实际建号的名字对不上
            if (username.Length == 0 || username.Length > 64) return false;

            var exists = app.Accounts.UserExists(username);
            var decision = AccessControl.Decide(state, exists, username);
            if (decision == AccessDecision.Allow) return false;

            var (code, message) = Describe(decision);

            // 记一行审计：只有用户名与来源 IP，绝不记密码（钩子里也不解析 password 字段）
            Log.Warn($"拒绝登录（{AccessModes.Zh(state.Mode)}）: 用户名 {username} 来源 {Features.ClientIp(ctx)} " +
                     $"路径 {path} 原因 {code}");

            try
            {
                // 拒绝响应分两种格式：普通 API 走 {ok,error} 信封，Yggdrasil 走原生错误体
                var payload = isYgg
                    ? Json.Serialize(new { error = "ForbiddenOperationException", errorMessage = message })
                    : Json.Error(code, message);
                await Resp.Json(ctx, 403, payload);
            }
            catch (Exception writeEx)
            {
                // 已决定拦截：即使写响应出错也返回 true，否则 handler 会往同一个响应里再写一遍
                SafeLog("error", "写拒绝响应失败", writeEx);
            }
            return true;
        }
        catch (Exception ex)
        {
            // fail-open：异常时放行，但一定要留下 ERROR，让运维知道"这次是异常放行"
            SafeLog("error", $"注册开关钩子异常（已按放行处理，本次未做任何拦截）: {ex.Message}", null);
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
            var oversize = false;
            using (var sr = new StreamReader(ctx.Request.Body, Encoding.UTF8,
                       detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
            {
                int n;
                while ((n = await sr.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > AccessControl.MaxBodyBytes)
                    {
                        oversize = true;
                        break;
                    }
                    sb.Append(buffer, 0, n);
                }
            }
            return oversize ? null : sb.ToString();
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

    /// <summary>拒绝原因映射成 (错误码, 面向用户的说明)。文案与页面上的模式说明必须一致。</summary>
    private static (string Code, string Message) Describe(AccessDecision decision) => decision switch
    {
        AccessDecision.RegistrationClosed =>
            ("REGISTRATION_CLOSED", "该用户名不可用：服务器当前不允许新用户注册"),
        AccessDecision.NotInWhitelist =>
            ("ACCOUNT_BLOCKED", "该账号不在白名单内，禁止登录"),
        AccessDecision.Blocked =>
            ("ACCOUNT_BLOCKED", "该账号已被列入黑名单，禁止登录"),
        _ => ("ACCOUNT_BLOCKED", "该账号当前禁止登录"),
    };

    /// <summary>日志本身也可能抛（极端情况），这里再包一层，保证钩子绝不让异常冒出去。</summary>
    private static void SafeLog(string level, string message, Exception? ex)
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

    /// <summary>GET /api/v1/admin/access —— 当前模式、名单、账号数、可选模式列表。</summary>
    private static async Task ApiGet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        await Resp.Json(ctx, 200, Json.Ok(Overview(app)));
    }

    /// <summary>
    /// POST /api/v1/admin/access —— 只给 mode 就只改模式；只给 list 就只改名单；两者都给就一起改。
    /// 校验全部在写盘之前完成：非法 mode / 名单超 200 / 含非法用户名 一律 400，磁盘不动。
    /// 成功返回保存后的完整对象（与 GET 同一形状）。
    /// </summary>
    private static async Task ApiPost(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体超过 64KB 上限"));
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "请求体不是合法 JSON 对象"));
            return;
        }

        var hasMode = root.TryGetProperty("mode", out var modeEl);
        var hasList = root.TryGetProperty("list", out var listEl);
        if (!hasMode && !hasList)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "至少提供 mode 或 list 之一"));
            return;
        }

        string? mode = null;
        if (hasMode)
        {
            var raw = modeEl.ValueKind == JsonValueKind.String ? (modeEl.GetString() ?? "").Trim() : "";
            if (!AccessModes.IsKnown(raw))
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                    "mode 必须是 open / closed / whitelist / blacklist 之一"));
                return;
            }
            mode = raw;
        }

        string[]? list = null;
        if (hasList)
        {
            if (listEl.ValueKind != JsonValueKind.Array)
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "list 必须是字符串数组（一行一个用户名）"));
                return;
            }
            var raw = new List<string>();
            foreach (var el in listEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String)
                {
                    await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "list 里只能出现字符串（用户名）"));
                    return;
                }
                raw.Add(el.GetString() ?? "");
            }
            if (!AccessControl.TryNormalizeList(raw, out var normalized, out var error))
            {
                await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", error));
                return;
            }
            list = normalized;
        }

        if (!AccessControl.TryUpdate(mode, list, out var saveError))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "保存 access.json 失败: " + saveError));
            return;
        }

        await Resp.Json(ctx, 200, Json.Ok(Overview(app)));
    }

    /// <summary>接口与页面共用的配置视图。</summary>
    private static object Overview(AppCtx app)
    {
        var state = AccessControl.Current;
        return new
        {
            mode = state.Mode,
            list = state.List,
            userCount = SafeUserCount(app),
            allowedModes = AccessModes.All,
            // 页面顶部"今天新增"用；接口一并返回，方便保存后不重新计算页面
            createdToday = CountCreatedToday(app),
        };
    }

    private static int SafeUserCount(AppCtx app)
    {
        try
        {
            return app.Accounts.UserCount;
        }
        catch (Exception ex)
        {
            Log.Warn("读取账号总数失败（按 0 处理）: " + ex.Message);
            return 0;
        }
    }

    /// <summary>
    /// "今天新增"：按服务器本地时区的今天 0 点起算（CreatedAt 是 unix 秒）。
    /// 任何异常（例如时间戳异常）都降级为 0，绝不让页面渲染失败。
    /// </summary>
    private static int CountCreatedToday(AppCtx app)
    {
        try
        {
            var now = DateTimeOffset.Now;
            var startOfDay = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
            var since = startOfDay.ToUnixTimeSeconds();
            var count = 0;
            foreach (var user in app.Accounts.ListUsers())
            {
                if (user.CreatedAt >= since) count++;
            }
            return count;
        }
        catch (Exception ex)
        {
            Log.Warn("统计今日新增账号失败（按 0 处理）: " + ex.Message);
            return 0;
        }
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 页面主体模板。占位符只用于服务端已知的配置值（一律先过 Shell.Esc）；
    /// 之后的刷新与保存结果由脚本带管理员令牌回填。
    /// </summary>
    private const string BodyTemplate = """
<div class="card">
  <h1>访问控制（注册开关与白/黑名单）</h1>
  <div class="small muted">open 模式下任何人都可以注册：不存在的用户名会在登录时自动建号。切到 closed 后已存在的账号不受影响，只有新用户名被拒绝。这四种模式只决定"登录请求是否放行"，不会删除或修改任何已有账号，也不会吊销任何令牌。配置保存在服务端程序目录下的 access.json。</div>
</div>

<div class="grid">
  <div class="stat"><div class="k">当前模式</div><div class="v" id="stMode">__MODEZH__</div><div class="sub mono" id="stModeCode">__MODE__</div></div>
  <div class="stat"><div class="k">名单人数</div><div class="v" id="stList">__LISTCOUNT__</div><div class="sub">白名单/黑名单共用一份</div></div>
  <div class="stat"><div class="k">总账号数</div><div class="v" id="stUsers">__USERCOUNT__</div><div class="sub">users.json 内的账号</div></div>
  <div class="stat"><div class="k">今天新增</div><div class="v" id="stToday">__TODAY__</div><div class="sub">按服务器本地时区</div></div>
</div>

<div class="card">
  <h2>模式</h2>
  <div id="modeChoices">__RADIOS__</div>
  <div class="row mt">
    <button class="primary" id="btnMode" type="button">保存模式</button>
    <button id="btnReload" type="button">重新读取</button>
  </div>
  <div id="modeMsg" class="msg"></div>
</div>

<div class="card">
  <h2>名单（白名单 / 黑名单共用）</h2>
  <div class="small muted">一行一个用户名。保存时自动去掉空行与首尾空格、忽略大小写去重，最多 200 个。注意：白名单要求账号已经存在，所以把新名字写进白名单并不会让它自动建号。</div>
  <textarea id="listText" class="mono ta" spellcheck="false" wrap="off">__LISTTEXT__</textarea>
  <div class="row mt">
    <button class="primary" id="btnList" type="button">保存名单</button>
    <span class="small muted" id="listCountHint">当前 __LISTCOUNT__ 个</span>
  </div>
  <div id="listMsg" class="msg"></div>
</div>

<div class="card">
  <h2>四种模式的确切语义</h2>
  <div class="table-wrap">
    <table class="zebra sem">
      <thead><tr><th>mode</th><th>谁能登录</th><th>不存在的用户名</th></tr></thead>
      <tbody>
        <tr><td class="mono">open</td><td>所有人（默认）</td><td>自动建号，然后放行</td></tr>
        <tr><td class="mono">closed</td><td>只有已存在的账号</td><td>拒绝（不再建号）</td></tr>
        <tr><td class="mono">whitelist</td><td>只有已存在、且名字在名单里的账号</td><td>拒绝（名单里的新名字也不会建号）</td></tr>
        <tr><td class="mono">blacklist</td><td>名单之外的账号（名单里的禁止登录）</td><td>自动建号，然后放行</td></tr>
      </tbody>
    </table>
  </div>
  <div class="small mt muted">被拒绝时：/api/v1/auth/login 返回 403 + REGISTRATION_CLOSED 或 ACCOUNT_BLOCKED；/api/yggdrasil/authserver/authenticate 返回 403 + 原生 ForbiddenOperationException 错误体。</div>
</div>
""";

    /// <summary>拼页面主体：服务端已知的动态文本一律 Shell.Esc 后填入。</summary>
    private static string BuildBody(AppCtx app)
    {
        var state = AccessControl.Current;
        return BodyTemplate
            .Replace("__MODEZH__", Shell.Esc(AccessModes.Zh(state.Mode)))
            .Replace("__MODE__", Shell.Esc(state.Mode))
            .Replace("__LISTCOUNT__", state.List.Length.ToString(CultureInfo.InvariantCulture))
            .Replace("__USERCOUNT__", SafeUserCount(app).ToString(CultureInfo.InvariantCulture))
            .Replace("__TODAY__", CountCreatedToday(app).ToString(CultureInfo.InvariantCulture))
            .Replace("__RADIOS__", BuildModeChoices(state.Mode))
            .Replace("__LISTTEXT__", Shell.Esc(string.Join("\n", state.List)));
    }

    /// <summary>
    /// 四个单选项。服务端直出（无 JS 也能看到当前值），说明文字是固定中文，模式值与当前模式都过 Shell.Esc。
    /// </summary>
    private static string BuildModeChoices(string current)
    {
        var sb = new StringBuilder(1024);

        void Add(string mode, string title, string desc)
        {
            sb.Append("<label class=\"mrow\"><input type=\"radio\" name=\"mode\" value=\"")
              .Append(Shell.Esc(mode)).Append('"');
            if (string.Equals(mode, current, StringComparison.Ordinal)) sb.Append(" checked");
            sb.Append("><span><span class=\"mtitle\">").Append(Shell.Esc(title)).Append("</span><br>")
              .Append("<span class=\"mdesc\">").Append(Shell.Esc(desc)).Append("</span></span></label>");
        }

        Add(AccessModes.Open, "open · 开放注册",
            "新老用户都能登录；不存在的用户名会在登录时自动建号（这是原有默认行为，任何人都能刷账号）。");
        Add(AccessModes.Closed, "closed · 关闭注册",
            "只有已存在的账号能登录；新用户名一律拒绝。已存在的账号完全不受影响，照常登录。");
        Add(AccessModes.Whitelist, "whitelist · 白名单",
            "只有已经存在、并且名字在名单里的账号能登录；名单之外的账号即使已经存在也拒绝。名单里的新名字不会自动建号。");
        Add(AccessModes.Blacklist, "blacklist · 黑名单",
            "名单里的账号禁止登录；其他账号按 open 规则处理，即新用户名仍会在登录时自动建号。");
        return sb.ToString();
    }

    /// <summary>页面脚本（ES5，无外部依赖；所有动态文本走 createElement + textContent / value）。</summary>
    private const string Script = """
(function(){
  'use strict';
  var TKEY='xyl_admin';
  var token=localStorage.getItem(TKEY);
  if(!token){location.href='/admin';return;}

  var listText=document.getElementById('listText');
  var modeMsg=document.getElementById('modeMsg');
  var listMsg=document.getElementById('listMsg');
  var listCountHint=document.getElementById('listCountHint');
  var btnMode=document.getElementById('btnMode');
  var btnList=document.getElementById('btnList');
  var btnReload=document.getElementById('btnReload');

  function hdr(){return {'Authorization':'Bearer '+token};}
  function hdrJson(){
    var h=hdr();
    h['Content-Type']='application/json';
    return h;
  }
  function setMsg(el,text,cls){
    if(!el)return;
    el.className='msg'+(cls?' '+cls:'');
    el.textContent=text||'';
  }
  function setText(id,v){
    var e=document.getElementById(id);
    if(e)e.textContent=(v===null||v===undefined)?'-':String(v);
  }
  function errText(j){return (j&&j.error&&j.error.message)||'未知错误';}
  function modeZh(m){
    if(m==='closed')return '关闭注册';
    if(m==='whitelist')return '白名单';
    if(m==='blacklist')return '黑名单';
    return '开放注册';
  }
  function fail401(){
    token=null;
    try{localStorage.removeItem(TKEY);}catch(e){}
    setMsg(modeMsg,'管理员令牌无效或已过期，正在跳转登录…','err');
    setTimeout(function(){location.href='/admin';},900);
  }
  function radios(){
    return document.getElementsByName('mode');
  }
  function currentMode(){
    var els=radios();
    for(var i=0;i<els.length;i++){if(els[i].checked)return els[i].value;}
    return '';
  }

  function render(d){
    d=d||{};
    setText('stMode',modeZh(d.mode));
    setText('stModeCode',d.mode||'-');
    var n=(d.list&&d.list.length)?d.list.length:0;
    setText('stList',n);
    setText('stUsers',d.userCount);
    setText('stToday',d.createdToday);
    setText('listCountHint','当前 '+n+' 个');

    var els=radios();
    for(var i=0;i<els.length;i++){
      els[i].checked=(els[i].value===d.mode);
    }
    // 不要打断正在编辑名单的人
    if(document.activeElement!==listText && d.list){
      listText.value=d.list.join('\n');
    }
  }

  function load(quiet){
    if(!quiet)setMsg(modeMsg,'加载中…','');
    fetch('/api/v1/admin/access',{headers:hdr()}).then(function(r){
      if(r.status===401){fail401();return null;}
      if(!r.ok)throw new Error('HTTP '+r.status);
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(modeMsg,'加载失败：'+errText(j),'err');return;}
      render(j.data||{});
      if(!quiet)setMsg(modeMsg,'','');
    }).catch(function(err){
      setMsg(modeMsg,'网络错误：'+err,'err');
    });
  }

  function post(payload,msgEl,okText){
    setMsg(msgEl,'保存中…','');
    fetch('/api/v1/admin/access',{
      method:'POST',
      headers:hdrJson(),
      body:JSON.stringify(payload)
    }).then(function(r){
      if(r.status===401){fail401();return null;}
      return r.json();
    }).then(function(j){
      if(!j)return;
      if(!j.ok){setMsg(msgEl,'保存失败：'+errText(j),'err');return;}
      render(j.data||{});
      setMsg(msgEl,okText,'ok');
    }).catch(function(err){
      setMsg(msgEl,'网络错误：'+err,'err');
    });
  }

  function saveMode(){
    var m=currentMode();
    if(!m){setMsg(modeMsg,'请先选择一个模式','err');return;}
    post({mode:m},modeMsg,'模式已保存为 '+modeZh(m)+'（立刻生效）');
  }

  // 名单前端先校验一遍，给出"第几行"这种能直接改的提示；服务端还会再校验一次
  function saveList(){
    var lines=listText.value.split(/\r?\n/);
    var out=[],seen={},bad=[];
    for(var i=0;i<lines.length;i++){
      var t=lines[i].replace(/^\s+|\s+$/g,'');
      if(!t)continue;
      if(!/^[A-Za-z0-9_]{3,16}$/.test(t)){bad.push(String(i+1));continue;}
      var k=t.toLowerCase();
      if(seen[k])continue;
      seen[k]=1;
      out.push(t);
    }
    if(bad.length){
      setMsg(listMsg,'第 '+bad.join('、')+' 行不是合法用户名（需 3-16 位，仅允许字母、数字和下划线）','err');
      return;
    }
    if(out.length>200){setMsg(listMsg,'名单最多 200 个用户名，当前 '+out.length+' 个','err');return;}
    post({list:out},listMsg,'名单已保存（共 '+out.length+' 个）');
  }

  btnMode.addEventListener('click',saveMode);
  btnList.addEventListener('click',saveList);
  btnReload.addEventListener('click',function(){load(false);});

  load(false);
})();
""";
}

// ------------------------------ 风险点（写给后续维护者与审查者，非运行期代码）------------------------------
//
// 1) 钩子排在限流钩子之前：功能按 Id 排序装配，'registration' 的 FullName 序在 'security' 之前，
//    所以被本模块 403 拒绝的登录请求会被 FeatureSecurity 的限流器当成一次失败计数
//    （它只看响应状态码 >= 400）。这在多数场景下是好事（拒绝本身就该计入失败），
//    但极端情况下同一个 IP 反复被拒绝会提前触发 429。二者互不干扰、可单独调整阈值。
//
// 2) 名单匹配是大小写不敏感（OrdinalIgnoreCase）：类型为"名单里有 Steve，玩家用 steve 登录"。
//    - blacklist：更安全的方向（大小写变体也一并拦下）；
//    - whitelist：因为还要求 UserExists，只有 Steve 和 steve 都已存在时两者才会都放行，
//      不会因此凭空建出新号。
//
// 3) 拒绝只拦"登录"入口：/api/yggdrasil/authserver/signout 走 VerifyCredentials（不会建号），
//    不在此列；其它任何会间接建号的路径若以后新增，需要同步加进 Hook 的路径判断。
//
// 4) access.json 读不懂时按 open 处理（与"文件不存在"同一条降级路径），并记 ERROR/WARN。
//    这样不会因为配置文件坏掉把所有人挡在门外，但也意味着"坏配置 = 允许注册"，
//    因此页面把当前模式放在最显眼的位置，便于人工核对。
