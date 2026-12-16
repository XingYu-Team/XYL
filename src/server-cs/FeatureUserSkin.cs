// FeatureUserSkin.cs —— 面板功能：玩家自助上传皮肤
//
// 存在理由：docs/API.md 8.2 节写明"玩家自助上传尚未提供"，换一张皮肤必须私聊服主手工传。
// 本模块补上这条自助通道，同时对"把写盘权限交给玩家"这件事做最严格的限制。
//
// 页面：GET /user/skin          玩家侧：当前皮肤预览（/skins/<uuid>.png + 时间戳防缓存）、
//                               模型、更新时间、上传（文件 + 模型选择）、删除自己的皮肤
//       GET /admin/skinupload   管理台：开关、每玩家每日次数上限（1-20）、今日上传次数前 10 名
// 接口（玩家侧，Bearer 用户令牌）：
//       GET  /api/v1/user/skin            {enabled,username,model,updatedAt,url,uploadedToday,maxPerDay}
//       POST /api/v1/user/skin            {model:"classic"|"slim", pngBase64:"..."}
//       POST /api/v1/user/skin/delete     删除自己的皮肤
// 接口（管理侧，Bearer 管理员令牌）：
//       GET  /api/v1/admin/skinupload     {enabled,maxPerDay,today:[{username,count}],totalToday}
//       POST /api/v1/admin/skinupload     {enabled?, maxPerDay?} → 更新后的配置
//
// 配置文件：<AppContext.BaseDirectory>/skinupload.json
//   基础格式按任务书 {"enabled":false,"maxPerDay":3}，本模块在同一文件里追加两个字段：
//     "day"    —— 计数所属的服务器本地日期（yyyy-MM-dd），跨天即清零；缺省/不一致一律清零
//     "counts" —— {"用户名": 当天上传成功次数}
//   **文件不存在 = 功能关闭**（默认关闭是安全底线：新装机器上玩家一律不能写盘）。
//   读取失败/格式异常同样回落到"关闭 + 默认上限"，宁可少一个功能，也不放开一个写盘口子。
//
// 安全边界（本功能是全项目唯一"玩家能触发写盘"的通道，逐条说明）：
//   1) 用户名只从令牌推导：Resp.Bearer → Accounts.Lookup(token, out me) → 只用 me.Username。
//      请求体里**没有、也不会读**任何 username 字段，因此不存在"传别人的用户名覆盖别人的皮肤"。
//   2) 默认关闭：_enabled 缺省 false，只有管理台显式开启并落盘成功后才变为 true。
//   3) 体积闸门：base64 走 JSON，正文由本模块自己流式读到 1MB 上限（Resp.ReadBody 只有 64KB，
//      装不下 350KB 左右的 base64），超限一律 413 PAYLOAD_TOO_LARGE，绝不把大包读进内存。
//   4) PNG 体检全部交给 SkinStore.Set（magic / 64x64 或 64x32 / ≤256KB 都在它内部完成），
//      本模块不重复实现校验，也就不会出现"两套规则不一致"的漏洞；失败原文透传为 400。
//   5) 每日限额：每个玩家每天最多 maxPerDay 次（1-20），内存计数 + 落盘计数，按本地日期跨天清零；
//      超限 429 TOO_MANY_UPLOADS。**只有成功写入皮肤的才计数**，被 SkinStore 拒掉的尝试不消耗次数。
//   6) 删除按钮不要求功能处于开启状态：关闭只是"不许再上传"，玩家仍应能撤掉自己已有的皮肤
//      （否则一旦关闭，玩家想把皮肤删掉的请求也发不出去）。
//   7) 页面 HTML 里没有任何用户名/皮肤数据，全部由前端带令牌调接口回填；动态文本一律 Shell.Esc，
//      前端一律 createElement + textContent，全文件不出现 innerHTML。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureUserSkin : IFeature
{
    // ------------------------------ 路由常量 ------------------------------
    private const string UserPagePath = "/user/skin";
    private const string AdminPagePath = "/admin/skinupload";
    private const string UserApiPath = "/api/v1/user/skin";
    private const string UserDeletePath = "/api/v1/user/skin/delete";
    private const string AdminApiPath = "/api/v1/admin/skinupload";

    // ------------------------------ 硬性上限 ------------------------------
    /// <summary>每日次数上限的缺省值与允许区间（管理台只能在这个区间里调）。</summary>
    private const int DefaultMaxPerDay = 3;
    private const int MinMaxPerDay = 1;
    private const int MaxMaxPerDay = 20;

    /// <summary>
    /// 上传请求体的字节上限（1MB）。256KB 的 PNG 用 base64 表达约 350KB，
    /// 留足 JSON 外壳余量；**不能**用 Resp.ReadBody（64KB 上限装不下）。
    /// </summary>
    private const int MaxBodyBytes = 1024 * 1024;

    /// <summary>与 SkinStore 的内部上限一致：仅用于提示文案与前端提前拦截，真正的判定仍在 SkinStore。</summary>
    private const int MaxSkinBytes = 256 * 1024;

    /// <summary>"今日上传次数前 N 名"里的 N。</summary>
    private const int TopListSize = 10;

    // ------------------------------ 存储位置与状态 ------------------------------
    /// <summary>配置文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "skinupload.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护下面四个字段以及"改状态 → 落盘"这一整段。</summary>
    private static readonly object Gate = new();

    private static bool _loaded;

    /// <summary>功能开关。**缺省 false**：未配置 = 关闭。</summary>
    private static bool _enabled;

    /// <summary>每玩家每天最多上传次数（始终在 MinMaxPerDay..MaxMaxPerDay 之间）。</summary>
    private static int _maxPerDay = DefaultMaxPerDay;

    /// <summary>计数所属的本地日期（yyyy-MM-dd）；与今天不一致就说明该清零了。</summary>
    private static string _day = "";

    /// <summary>当天各玩家上传成功次数（用户名 → 次数）。</summary>
    private static Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    public string Id => "userskin";

    public string Title => "皮肤自助上传";

    // ------------------------------ 注册 ------------------------------

    public void Register(FeatureRouter r)
    {
        // 先加载：保证首次请求前内存状态就绪，也避免并发首读重复解析文件
        EnsureLoaded();

        r.Nav(UserPagePath, "我的皮肤");
        r.Nav(AdminPagePath, Title);

        r.Page(UserPagePath, _ => Shell.User("我的皮肤", UserPagePath, UserBody, UserHead, UserScript));
        r.Page(AdminPagePath, _ => Shell.Admin("皮肤自助上传", AdminPagePath, AdminBody, AdminHead, AdminScript));

        r.Get(UserApiPath, UserStatus);
        r.Post(UserApiPath, UserUpload);
        r.Post(UserDeletePath, UserDelete);

        r.Get(AdminApiPath, AdminGet);
        r.Post(AdminApiPath, AdminSet);
    }

    // ------------------------------ 配置：加载与落盘 ------------------------------

    /// <summary>惰性加载（只成功加载一次）。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate) EnsureLoadedLocked();
    }

    /// <summary>已持锁时的加载实现（Monitor 可重入，内部再 lock 也无害）。</summary>
    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        LoadLocked();
        _loaded = true;
    }

    /// <summary>
    /// 从 skinupload.json 读取配置与计数。文件不存在 / 读取失败 / 字段异常一律回落到
    /// "关闭 + 默认上限 + 空计数" —— 任何不确定都按最安全的一侧处理。
    /// </summary>
    private static void LoadLocked()
    {
        _enabled = false;
        _maxPerDay = DefaultMaxPerDay;
        _day = "";
        _counts = new Dictionary<string, int>(StringComparer.Ordinal);

        if (!File.Exists(StorePath))
        {
            // 没配置 = 关闭，这是设计上的默认值，不是错误
            Log.Info($"皮肤自助上传未配置（{StorePath} 不存在），按关闭处理");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Log.Warn("skinupload.json 根节点不是对象，按关闭处理");
                return;
            }
            var root = doc.RootElement;

            _enabled = root.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
            _maxPerDay = ClampMaxPerDay(ReadInt(root, "maxPerDay", DefaultMaxPerDay));
            _day = ReadString(root, "day");

            if (root.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in counts.EnumerateObject())
                {
                    // 手工编辑过的文件可能带垃圾：非法的用户名/值直接丢，别让它进内存
                    if (!Accounts.IsValidUsername(p.Name)) continue;
                    if (p.Value.ValueKind != JsonValueKind.Number) continue;
                    if (!p.Value.TryGetInt32(out var n)) continue;
                    if (n <= 0) continue;
                    _counts[p.Name] = n;
                }
            }

            // 跨天清零：_day 与今天不一致（含空值）就把计数整体丢掉
            RollDayLocked();

            Log.Info($"皮肤自助上传配置已加载: enabled={_enabled}，maxPerDay={_maxPerDay}，" +
                     $"今日已计 {_counts.Count} 个玩家");
        }
        catch (Exception ex)
        {
            Log.Error($"skinupload.json 读取失败（按关闭处理）: {ex.Message}");
            _enabled = false;
            _maxPerDay = DefaultMaxPerDay;
            _day = "";
            _counts = new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// 落盘配置与计数。必须已持有 Gate。先写 .tmp 再 File.Move(overwrite:true)，
    /// 避免写到一半断电留下半截 JSON。失败时内存状态保持原样，由调用方决定回滚或提示。
    /// </summary>
    private static bool SaveLocked(out string error)
    {
        error = "";
        try
        {
            RollDayLocked();

            var sb = new StringBuilder(256);
            sb.Append("{\"version\":1,\"enabled\":").Append(_enabled ? "true" : "false")
              .Append(",\"maxPerDay\":").Append(_maxPerDay)
              .Append(",\"day\":").Append(Json.Serialize(_day))
              .Append(",\"counts\":{");
            var first = true;
            foreach (var (name, n) in _counts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (n <= 0) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Json.Serialize(name)).Append(':').Append(n);
            }
            sb.Append("}}");

            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
            File.Move(tmp, StorePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error($"写入 skinupload.json 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>配置快照（开关 + 上限）。</summary>
    private static (bool Enabled, int MaxPerDay) Snapshot()
    {
        EnsureLoaded();
        lock (Gate) return (_enabled, _maxPerDay);
    }

    private static int ClampMaxPerDay(int value) =>
        value < MinMaxPerDay ? MinMaxPerDay : (value > MaxMaxPerDay ? MaxMaxPerDay : value);

    // ------------------------------ 每日计数 ------------------------------

    /// <summary>服务器本地日期（计数按本地日期算，与 Shell.Time 展示的口径一致）。</summary>
    private static string LocalDay() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>跨天则清零计数。必须已持有 Gate。</summary>
    private static void RollDayLocked()
    {
        var today = LocalDay();
        if (string.Equals(_day, today, StringComparison.Ordinal)) return;
        _day = today;
        _counts = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>该玩家今天已成功上传几次。必须已持有 Gate（RollDayLocked 会被顺带调用）。</summary>
    private static int UploadedTodayLocked(string username)
    {
        RollDayLocked();
        return _counts.TryGetValue(username, out var n) ? n : 0;
    }

    // ------------------------------ 玩家侧接口 ------------------------------

    /// <summary>
    /// GET /api/v1/user/skin —— 当前玩家自己的皮肤状态。
    /// 无皮肤时 model / updatedAt 为 null、url 为空串；uploadedToday / maxPerDay 供页面展示配额。
    /// </summary>
    private static async Task UserStatus(HttpContext ctx, AppCtx app)
    {
        // 用户名只来自令牌，不来自任何请求字段
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out var me))
        {
            await UserUnauthorized(ctx);
            return;
        }

        var (enabled, maxPerDay) = Snapshot();

        int uploadedToday;
        lock (Gate)
        {
            EnsureLoadedLocked();
            uploadedToday = UploadedTodayLocked(me.Username);
        }

        var url = "";
        object? model = null;
        object? updatedAt = null;
        if (SkinStore.TryGet(me.Username, out var entry))
        {
            // 文件名一律用无横线 UUID（与 SkinStore 写盘、/skins/{uuid}.png 路由完全一致）
            url = "/skins/" + Accounts.StripDashes(me.Uuid) + ".png";
            model = entry.Model;
            updatedAt = entry.UpdatedAt;
        }

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            enabled,
            username = me.Username,   // 就是令牌里的那个名字，仅用于页面显示"当前账号"
            model,
            updatedAt,
            url,
            uploadedToday,
            maxPerDay,
        }));
    }

    /// <summary>
    /// POST /api/v1/user/skin —— 体 {model:"classic"|"slim", pngBase64:"..."}。
    /// 顺序：令牌 → 开关（403）→ 配额（429）→ 读体限长（413）→ 解析 → 模型白名单 →
    ///       base64 解码 → SkinStore.Set（400 原文透传）→ 只有成功才计数并落盘。
    /// 请求体里的 username 一律被忽略：本方法从头到尾只读 model 与 pngBase64。
    /// </summary>
    private static async Task UserUpload(HttpContext ctx, AppCtx app)
    {
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out var me))
        {
            await UserUnauthorized(ctx);
            return;
        }

        var (enabled, maxPerDay) = Snapshot();
        if (!enabled)
        {
            await Resp.Json(ctx, 403, Json.Error("FEATURE_DISABLED",
                "自助上传已关闭，请联系服主"));
            return;
        }

        // 配额在读请求体之前就判定：已经超限的玩家没必要把 350KB 的 base64 读进来
        int uploadedToday;
        lock (Gate)
        {
            EnsureLoadedLocked();
            uploadedToday = UploadedTodayLocked(me.Username);
        }
        if (uploadedToday >= maxPerDay)
        {
            await Resp.Json(ctx, 429, Json.Error("TOO_MANY_UPLOADS",
                $"今天已上传 {uploadedToday} 次，上限 {maxPerDay} 次，请明天再试"));
            return;
        }

        var text = await ReadTextLimited(ctx, MaxBodyBytes);
        if (text is null)
        {
            await Resp.Json(ctx, 413, Json.Error("PAYLOAD_TOO_LARGE",
                $"请求体超过 {MaxBodyBytes} 字节上限（1MB）；皮肤 PNG 本身上限 {MaxSkinBytes} 字节（256KB）"));
            return;
        }
        if (!Program.TryParseObject(text, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }
        if (!TryModel(root, out var model))
        {
            await BadRequest(ctx, "缺少或非法的 model 字段（只能是 classic 或 slim）");
            return;
        }
        if (!Program.TryString(root, "pngBase64", out var b64))
        {
            await BadRequest(ctx, "缺少字符串字段 pngBase64（PNG 的 base64；带 data: 前缀也行，服务端会剥掉）");
            return;
        }

        // 容错：前端若把 data URL 整串发来，顺手剥掉 "data:image/png;base64," 前缀
        var comma = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            b64 = b64[(comma + "base64,".Length)..];
        if (b64.Length == 0)
        {
            await BadRequest(ctx, "pngBase64 不能为空");
            return;
        }

        byte[] png;
        try
        {
            png = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            await BadRequest(ctx, "pngBase64 不是合法的 base64 字符串");
            return;
        }

        // PNG magic / 尺寸 / 256KB 全部由 SkinStore.Set 内部判定，错误原文直接回给玩家
        var (ok, error) = SkinStore.Set(me.Username, png, model);
        if (!ok)
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST",
                string.IsNullOrEmpty(error) ? "皮肤校验未通过" : error));
            return;
        }

        // 只有真正写成功才消耗当日配额
        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = UploadedTodayLocked(me.Username) + 1;
            _counts[me.Username] = next;
            if (!SaveLocked(out var counterError))
            {
                // 皮肤已经写盘成功，计数落盘失败不该让玩家看到失败；内存计数仍然生效
                Log.Warn($"皮肤上传计数落盘失败（{me.Username} 的计数仅存内存）: {counterError}");
            }
        }

        Log.Info($"玩家自助上传皮肤: {me.Username}（{model}，{png.Length} 字节）");
        await Resp.Json(ctx, 200, Json.Ok(new { uploaded = true, model, bytes = png.Length }));
    }

    /// <summary>
    /// POST /api/v1/user/skin/delete —— 删除"令牌对应账号"的皮肤，无皮肤时 deleted=false。
    /// 不校验开关：关闭只是禁止再上传，撤销自己的皮肤仍然应该可用。
    /// 也不接受任何 username 字段，删的永远是自己的。
    /// </summary>
    private static async Task UserDelete(HttpContext ctx, AppCtx app)
    {
        var token = Resp.Bearer(ctx);
        if (token is null || !app.Accounts.Lookup(token, out var me))
        {
            await UserUnauthorized(ctx);
            return;
        }

        var deleted = SkinStore.Delete(me.Username);
        if (deleted) Log.Info($"玩家删除了自己的皮肤: {me.Username}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted }));
    }

    // ------------------------------ 管理侧接口 ------------------------------

    /// <summary>GET /api/v1/admin/skinupload —— 开关、上限、今日上传次数前 10 名与总数。</summary>
    private static async Task AdminGet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;
        await Resp.Json(ctx, 200, Json.Ok(AdminData()));
    }

    /// <summary>
    /// POST /api/v1/admin/skinupload —— 体 {enabled?, maxPerDay?}，两项都可单独改；
    /// 一个都不给按 400 处理（不猜意图）。落盘失败会把内存状态回滚到改之前，避免"界面说开了、
    /// 实际没落盘"的不一致。返回更新后的完整配置（与 GET 同形）。
    /// </summary>
    private static async Task AdminSet(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);   // 配置体很小，64KB 足够
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }

        bool? enabledChange = null;
        int? maxChange = null;

        if (root.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabledChange = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabledChange = false;
            else
            {
                await BadRequest(ctx, "enabled 必须是布尔值");
                return;
            }
        }

        if (root.TryGetProperty("maxPerDay", out var maxEl))
        {
            if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetInt32(out var parsed))
            {
                await BadRequest(ctx, "maxPerDay 必须是整数");
                return;
            }
            if (parsed < MinMaxPerDay || parsed > MaxMaxPerDay)
            {
                await BadRequest(ctx, $"maxPerDay 必须在 {MinMaxPerDay}-{MaxMaxPerDay} 之间（当前 {parsed}）");
                return;
            }
            maxChange = parsed;
        }

        if (enabledChange is null && maxChange is null)
        {
            await BadRequest(ctx, "至少要提供 enabled 或 maxPerDay 之一");
            return;
        }

        var changed = "";
        var failMessage = "";
        lock (Gate)
        {
            EnsureLoadedLocked();
            var oldEnabled = _enabled;
            var oldMax = _maxPerDay;

            if (enabledChange.HasValue) _enabled = enabledChange.Value;
            if (maxChange.HasValue) _maxPerDay = ClampMaxPerDay(maxChange.Value);

            if (!SaveLocked(out var storeError))
            {
                // 回滚，保证内存与磁盘一致
                _enabled = oldEnabled;
                _maxPerDay = oldMax;
                failMessage = $"配置写入失败: {storeError}";
            }
            else
            {
                changed = $"enabled={_enabled}，maxPerDay={_maxPerDay}";
            }
        }

        if (failMessage.Length > 0)
        {
            await Resp.Json(ctx, 500, Json.Error("STORE_FAILED", failMessage));
            return;
        }

        Log.Info($"管理台更新皮肤自助上传配置: {changed}");
        await Resp.Json(ctx, 200, Json.Ok(AdminData()));
    }

    /// <summary>
    /// 管理端数据快照（GET / POST 共用，保证两处字段完全一致）。
    /// today 只给今天上传次数最多的前 TopListSize 个玩家；totalToday 是全量合计（不受 Top 截断影响）。
    /// </summary>
    private static object AdminData()
    {
        lock (Gate)
        {
            EnsureLoadedLocked();
            RollDayLocked();

            var today = _counts
                .Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopListSize)
                .Select(kv => new { username = kv.Key, count = kv.Value })
                .ToArray();

            var totalToday = 0;
            foreach (var n in _counts.Values)
            {
                if (n > 0) totalToday += n;
            }

            return new
            {
                enabled = _enabled,
                maxPerDay = _maxPerDay,
                today,
                totalToday,
            };
        }
    }

    // ------------------------------ 请求体小工具 ------------------------------

    /// <summary>
    /// 读原始字节正文（指定上限）。返回 null 表示超限（调用方回 413）。
    /// 先看 ContentLength 快速拒绝，再流式累计计数 —— 声明长度作假也越不过上限。
    /// 上传接口必须走这里：Resp.ReadBody 的 64KB 上限装不下 base64 后的 PNG。
    /// </summary>
    private static async Task<byte[]?> ReadBytesLimited(HttpContext ctx, int max)
    {
        if (ctx.Request.ContentLength is long len && len > max) return null;
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        var total = 0;
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            total += n;
            if (total > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>读文本正文（指定上限）。返回 null 表示超限。</summary>
    private static async Task<string?> ReadTextLimited(HttpContext ctx, int max)
    {
        var bytes = await ReadBytesLimited(ctx, max);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>严格取 model 字段：只接受 classic / slim 两个字面量（不做"猜一个"的容错）。</summary>
    private static bool TryModel(JsonElement root, out string model)
    {
        model = "classic";
        if (!Program.TryString(root, "model", out var raw)) return false;
        raw = raw.Trim();
        if (raw == "classic" || raw == "slim")
        {
            model = raw;
            return true;
        }
        return false;
    }

    private static string ReadString(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return "";
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return "";
        return v.GetString() ?? "";
    }

    private static int ReadInt(JsonElement obj, string key, int fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) return fallback;
        return v.TryGetInt32(out var n) ? n : fallback;
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    /// <summary>玩家侧 401：只说明令牌不可用，不透露任何账号是否存在。</summary>
    private static Task UserUnauthorized(HttpContext ctx) =>
        Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录"));

    // ------------------------------ 玩家页骨架 ------------------------------
    // 页面 HTML 里没有任何皮肤数据与用户名：未登录时源码里只有占位符 "-"，
    // 真实内容全部由脚本带用户令牌调接口回填。

    private const string UserHead =
        "<style>" +
        "img.skin-preview{width:128px;height:128px;image-rendering:pixelated;" +
        "border:1px solid #d0d7de;border-radius:4px;background:#f6f8fa;display:block;margin-top:10px}" +
        "</style>";

    private const string UserBody = """
<div class="card">
  <h1>我的皮肤</h1>
  <p class="muted small">皮肤存在服务端，换一张不需要再私聊服主。要求：PNG 格式、64x64 或 64x32 像素、不超过 256KB。
  当前账号由登录令牌决定——本页不需要、也不会提交任何用户名。</p>
  <div id="notice" class="msg hidden"></div>
  <div class="grid">
    <div class="stat">
      <div class="k">当前皮肤</div>
      <div class="v" id="s-state">-</div>
      <div class="sub" id="s-sub">-</div>
    </div>
    <div class="stat">
      <div class="k">模型</div>
      <div class="v" id="s-model">-</div>
      <div class="sub">classic（经典）/ slim（纤细）</div>
    </div>
    <div class="stat">
      <div class="k">更新时间</div>
      <div class="v" id="s-time" style="font-size:16px">-</div>
      <div class="sub">服务器本地时间</div>
    </div>
    <div class="stat">
      <div class="k">今日已上传</div>
      <div class="v" id="s-quota">-</div>
      <div class="sub" id="s-quota-sub">每日上限由服主设定</div>
    </div>
  </div>
  <img id="s-preview" class="skin-preview hidden" alt="当前皮肤预览">
</div>

<div class="card">
  <h2>上传新皮肤</h2>
  <p class="muted small">选择一张 PNG 后点上传：会立刻替换当前皮肤，旧皮肤无法恢复。上传次数用完需要等明天。</p>
  <div class="toolbar">
    <input id="f-file" type="file" accept="image/png">
    <select id="f-model">
      <option value="classic">classic（经典，4 格手臂）</option>
      <option value="slim">slim（纤细，3 格手臂）</option>
    </select>
    <button id="btnUpload" type="button" class="primary">上传</button>
    <span class="grow"></span>
    <span class="small muted" id="f-note">-</span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>删除我的皮肤</h2>
  <p class="muted small">删除后你在游戏里会恢复默认外观，且无法恢复文件；删掉之后可以重新上传（受每日次数限制）。</p>
  <div class="toolbar">
    <button id="btnDelete" type="button" class="danger">删除我的皮肤</button>
    <button id="btnReload" type="button">刷新</button>
  </div>
  <div id="delMsg" class="msg"></div>
</div>
""";

    // ------------------------------ 玩家页脚本（ES5，全部 createElement + textContent）------------------------------

    private const string UserScript = """
(function(){
  'use strict';

  var TKEY = 'xyl_token';
  var token = localStorage.getItem(TKEY);
  if (!token) { location.href = '/auth/login'; return; }

  var MAX_SKIN = 262144;   // 256KB，与服务端 SkinStore 的上限一致

  var notice = document.getElementById('notice');
  var msg = document.getElementById('msg');
  var delMsg = document.getElementById('delMsg');
  var preview = document.getElementById('s-preview');
  var fFile = document.getElementById('f-file');
  var fModel = document.getElementById('f-model');
  var fNote = document.getElementById('f-note');
  var btnUpload = document.getElementById('btnUpload');
  var btnDelete = document.getElementById('btnDelete');
  var btnReload = document.getElementById('btnReload');

  var state = {
    enabled: false,
    username: '',
    model: '',
    updatedAt: 0,
    url: '',
    uploadedToday: 0,
    maxPerDay: 0
  };
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + token}; }

  function gotoLogin(){
    try { localStorage.removeItem(TKEY); } catch (e) { }
    location.href = '/auth/login';
  }

  function setMsg(el, text, cls){
    el.className = 'msg' + (cls ? ' ' + cls : '');
    el.textContent = text || '';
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

  function fmtBytes(b){
    var v = Number(b);
    if (!isFinite(v) || v < 0) v = 0;
    if (v < 1024) return v + ' B';
    if (v < 1048576) return String(Math.round(v / 1024 * 10) / 10) + ' KB';
    return String(Math.round(v / 1048576 * 100) / 100) + ' MB';
  }

  function clip(text, max){
    var s = String(text || '');
    return s.length > max ? s.slice(0, max) + '…' : s;
  }

  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { gotoLogin(); return null; }
      return r.json().then(function(j){ return {status: r.status, body: j}; },
        function(){ return {status: r.status, body: null}; });
    }, function(){
      setMsg(msg, '网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  /* 关闭状态下：明确文案 + 提示联系服主，同时把上传控件锁掉 */
  function applyEnabled(){
    if (state.enabled) {
      notice.className = 'msg hidden';
      notice.textContent = '';
      btnUpload.disabled = false;
      fFile.disabled = false;
      fModel.disabled = false;
      fNote.textContent = '上传请求体上限 1MB，PNG 本身上限 256KB';
    } else {
      notice.className = 'msg err';
      notice.textContent = '自助上传已关闭：服主还没有开启这个功能。想换皮肤请私聊服主帮你处理。';
      btnUpload.disabled = true;
      fFile.disabled = true;
      fModel.disabled = true;
      fNote.textContent = '自助上传已关闭';
    }
  }

  function render(){
    var hasSkin = !!(state.url && state.url.length);
    setText('s-state', hasSkin ? '已设置' : '未设置');
    setText('s-sub', hasSkin ? '游戏内即刻可见（重新进入存档或刷新皮肤即可）' : '还没有皮肤，用下面的表单上传一张');
    setText('s-model', hasSkin && state.model ? state.model : '-');
    setText('s-time', hasSkin ? fmtTime(state.updatedAt) : '-');
    setText('s-quota', String(state.uploadedToday) + ' / ' + String(state.maxPerDay));
    setText('s-quota-sub', state.maxPerDay > 0
      ? ('每个玩家每天最多 ' + state.maxPerDay + ' 次，按服务器本地日期重置')
      : '每日上限由服主设定');

    if (hasSkin) {
      /* 时间戳参数防缓存：换皮肤后立刻看到新图 */
      preview.src = state.url + '?t=' + String(state.updatedAt || 0);
      preview.classList.remove('hidden');
    } else {
      preview.removeAttribute('src');
      preview.classList.add('hidden');
    }
    applyEnabled();
  }

  function load(){
    return api('/api/v1/user/skin').then(function(x){
      if (!x) return;
      var j = x.body;
      if (!j) { setMsg(msg, '响应不可解析（HTTP ' + x.status + '）', 'err'); return; }
      if (!j.ok) { setMsg(msg, '加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      state.enabled = d.enabled === true;
      state.username = String(d.username || '');
      state.model = (d.model === null || d.model === undefined) ? '' : String(d.model);
      state.updatedAt = Number(d.updatedAt) || 0;
      state.url = String(d.url || '');
      state.uploadedToday = Number(d.uploadedToday) || 0;
      state.maxPerDay = Number(d.maxPerDay) || 0;

      /* 模型下拉默认对齐已有皮肤，避免玩家顺手把 classic 传成 slim */
      if (state.model === 'slim') fModel.value = 'slim';
      else if (state.model === 'classic') fModel.value = 'classic';

      render();
    });
  }

  function looksPng(file){
    return /\.png$/i.test(String(file.name || ''));
  }

  function upload(){
    if (busy) return;
    if (!state.enabled) { setMsg(msg, '自助上传已关闭，请联系服主', 'err'); return; }

    var files = fFile.files;
    var f = (files && files.length) ? files[0] : null;
    if (!f) { setMsg(msg, '请先选择一张 PNG 文件', 'err'); return; }
    if (!looksPng(f)) { setMsg(msg, '只接受 .png 文件（当前：' + clip(f.name, 60) + '）', 'err'); return; }
    if (!f.size) { setMsg(msg, '文件为空，请重新选择', 'err'); return; }
    if (f.size > MAX_SKIN) {
      setMsg(msg, '文件过大：' + fmtBytes(f.size) + '，上限 ' + fmtBytes(MAX_SKIN), 'err');
      return;
    }
    if (state.uploadedToday >= state.maxPerDay) {
      setMsg(msg, '今天的上传次数已用完（' + state.uploadedToday + ' / ' + state.maxPerDay + '），请明天再试', 'err');
      return;
    }

    var model = fModel.value === 'slim' ? 'slim' : 'classic';

    busy = true;
    btnUpload.disabled = true;
    setMsg(msg, '正在上传（' + fmtBytes(f.size) + '）…');

    var reader = new FileReader();
    reader.onerror = function(){
      busy = false;
      btnUpload.disabled = false;
      setMsg(msg, '读取本地文件失败，请重新选择文件', 'err');
    };
    reader.onload = function(){
      var raw = String(reader.result || '');
      var comma = raw.indexOf('base64,');
      var b64 = comma >= 0 ? raw.slice(comma + 7) : '';
      if (!b64) {
        busy = false;
        btnUpload.disabled = false;
        setMsg(msg, '读取结果不是 data URL，无法提取 base64', 'err');
        return;
      }
      api('/api/v1/user/skin', {model: model, pngBase64: b64}).then(function(x){
        busy = false;
        btnUpload.disabled = !state.enabled;
        if (!x) { setMsg(msg, '上传失败：网络错误或响应不可解析', 'err'); return; }
        var j = x.body;
        if (!j) { setMsg(msg, '上传失败：响应不可解析（HTTP ' + x.status + '）', 'err'); return; }
        if (!j.ok) {
          var code = (j.error && j.error.code) || '';
          if (code === 'FEATURE_DISABLED') {
            state.enabled = false;
            applyEnabled();
          }
          setMsg(msg, '上传失败：' + errText(j), 'err');
          return;
        }
        fFile.value = '';
        setMsg(msg, '上传成功（' + String((j.data && j.data.bytes) || f.size) + ' 字节，模型 ' +
          String((j.data && j.data.model) || model) + '）', 'ok');
        load();
      });
    };
    reader.readAsDataURL(f);
  }

  function removeSkin(){
    if (busy) return;
    if (!window.confirm('确认删除你的皮肤？\n删除后游戏内恢复默认外观，文件无法恢复。')) return;
    busy = true;
    btnDelete.disabled = true;
    setMsg(delMsg, '正在删除…');
    api('/api/v1/user/skin/delete', {}).then(function(x){
      busy = false;
      btnDelete.disabled = false;
      if (!x) { setMsg(delMsg, '删除失败：网络错误或响应不可解析', 'err'); return; }
      var j = x.body;
      if (!j) { setMsg(delMsg, '删除失败：响应不可解析（HTTP ' + x.status + '）', 'err'); return; }
      if (!j.ok) { setMsg(delMsg, '删除失败：' + errText(j), 'err'); return; }
      var deleted = j.data && j.data.deleted === true;
      setMsg(delMsg, deleted ? '已删除你的皮肤' : '你当前没有皮肤，无需删除', deleted ? 'ok' : 'info');
      load();
    });
  }

  btnUpload.onclick = upload;
  btnDelete.onclick = removeSkin;
  btnReload.onclick = function(){ setMsg(msg, '正在刷新…'); load(); };

  setMsg(msg, '正在加载…');
  load();
})();
""";

    // ------------------------------ 管理页骨架 ------------------------------
    // 页面里同样只有占位符：状态与统计全部由脚本带管理员 Bearer 调接口回填。

    private const string AdminHead =
        "<style>" +
        "#f-max{max-width:140px}" +
        /* panel.css 只有 .msg.err / .msg.ok，这里补一个 .msg.warn 让风险提示显眼 */
        ".msg.warn{color:#9a6700}" +
        "label.chk{display:inline-flex;align-items:center;gap:6px;margin:0;color:#656d76;font-size:13px}" +
        "label.chk input{width:auto;min-width:0}" +
        "</style>";

    private const string AdminBody = """
<div class="card">
  <h1>皮肤自助上传</h1>
  <p class="muted small">给自己上传皮肤这件事默认是<b>关闭</b>的：没有 <span class="mono">skinupload.json</span> 就等于关闭。
  开启后，持有用户令牌的玩家都能通过 <span class="mono">/user/skin</span> 把自己的 PNG 写进服务端皮肤库，因此这里要格外小心。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">当前状态</div>
      <div class="v" id="a-state">-</div>
      <div class="sub" id="a-state-sub">-</div>
    </div>
    <div class="stat">
      <div class="k">每日上限</div>
      <div class="v" id="a-max">-</div>
      <div class="sub">每个玩家每天最多上传几次（1-20）</div>
    </div>
    <div class="stat">
      <div class="k">今日上传总数</div>
      <div class="v" id="a-total">-</div>
      <div class="sub">按服务器本地日期统计，跨天清零</div>
    </div>
  </div>
  <div class="msg warn">风险提示：开启后<b>全体玩家都能往服务端写文件</b>。服务端仍然强制 PNG magic、64x64 或 64x32、
  单张 ≤256KB 与每日次数上限，但玩家上传的是任意像素内容（例如不适宜的图像），且会立刻对所有游戏客户端生效。
  建议只在信任玩家的情况下开启，并保持较小的每日上限。</div>
</div>

<div class="card">
  <h2>配置</h2>
  <div class="toolbar">
    <label class="chk"><input id="f-enabled" type="checkbox">启用玩家自助上传</label>
    <input id="f-max" type="number" min="1" max="20" step="1" placeholder="每日上限">
    <button id="btnSave" type="button" class="primary">保存</button>
    <button id="btnReload" type="button">刷新</button>
    <span class="grow"></span>
    <span class="small muted">改动立即写入 <span class="mono">skinupload.json</span></span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="small mt muted">关闭后玩家不能再上传，但仍可以删除自己已有的皮肤；已上传的皮肤不会被删除，游戏内继续生效。</div>
</div>

<div class="card">
  <h2>今日上传次数（前 10 名）</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>玩家</th><th class="right nowrap">今日次数</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">今天还没有人上传皮肤</div>
  <div class="small mt muted">计数只统计"写入成功"的上传；被 PNG 校验或次数上限拒掉的尝试不计数。文件被手工删除或日期变更后计数清零。</div>
</div>
""";

    // ------------------------------ 管理页脚本（ES5，全部 createElement + textContent）------------------------------

    private const string AdminScript = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var wrap = document.getElementById('wrap');
  var rows = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var fEnabled = document.getElementById('f-enabled');
  var fMax = document.getElementById('f-max');
  var btnSave = document.getElementById('btnSave');
  var btnReload = document.getElementById('btnReload');

  var state = {enabled: false, maxPerDay: 3, totalToday: 0, today: []};
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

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

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  function render(){
    rows.textContent = '';
    for (var i = 0; i < state.today.length; i++) {
      var it = state.today[i] || {};
      var tr = document.createElement('tr');
      cell(tr, String(it.username || ''), 'mono');
      cell(tr, String(Number(it.count) || 0), 'right nowrap');
      rows.appendChild(tr);
    }
    if (state.today.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
    }

    var stateEl = document.getElementById('a-state');
    stateEl.textContent = state.enabled ? '已开启' : '已关闭';
    stateEl.className = 'v';
    document.getElementById('a-state-sub').textContent = state.enabled
      ? '玩家可通过 /user/skin 自助上传'
      : '玩家无法自助上传，需服主手工处理';
    document.getElementById('a-max').textContent = String(state.maxPerDay);
    document.getElementById('a-total').textContent = String(state.totalToday);

    fEnabled.checked = state.enabled === true;
    fMax.value = String(state.maxPerDay);
  }

  function apply(j){
    var d = j.data || {};
    state.enabled = d.enabled === true;
    state.maxPerDay = Number(d.maxPerDay) || 0;
    state.totalToday = Number(d.totalToday) || 0;
    state.today = [];
    var arr = d.today ? d.today : [];
    for (var i = 0; i < arr.length; i++) {
      state.today.push({
        username: String(arr[i].username || ''),
        count: Number(arr[i].count) || 0
      });
    }
    render();
  }

  function load(){
    return api('/api/v1/admin/skinupload').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }
      apply(j);
    });
  }

  function save(){
    if (busy) return;
    if (!atoken) { setMsg('尚未登录管理台，无法保存', 'err'); return; }

    var want = fEnabled.checked === true;
    var raw = (fMax.value || '').replace(/^\s+|\s+$/g, '');
    var max = parseInt(raw, 10);
    if (raw === '' || isNaN(max)) { setMsg('请填写每日上限（1-20 的整数）', 'err'); fMax.focus(); return; }
    if (max < 1 || max > 20) { setMsg('每日上限必须在 1-20 之间（当前 ' + max + '）', 'err'); fMax.focus(); return; }

    if (want === true && state.enabled !== true) {
      if (!window.confirm('把自助上传打开后，全体玩家都能往服务端写皮肤文件（单张 ≤256KB）。\n确认开启？')) return;
    }

    busy = true;
    btnSave.disabled = true;
    setMsg('正在保存…');
    api('/api/v1/admin/skinupload', {enabled: want, maxPerDay: max}).then(function(j){
      busy = false;
      btnSave.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('保存失败：' + errText(j), 'err'); return; }
      apply(j);
      setMsg('已保存：' + (state.enabled ? '已开启' : '已关闭') + '，每日上限 ' + state.maxPerDay + ' 次', 'ok');
    });
  }

  btnSave.onclick = save;
  btnReload.onclick = function(){ setMsg('正在刷新…'); load(); };

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    render();
    empty.textContent = '未登录管理台，无法读取统计';
  }
})();
""";
}
