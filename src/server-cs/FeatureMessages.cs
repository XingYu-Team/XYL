// FeatureMessages.cs —— 面板功能：站内信（管理员定向通知玩家）
//
// 页面：GET /admin/messages   管理台：发送表单（单个 / 群发）+ 统计 + 最近发送列表
//       GET /user/messages    玩家侧：只读自己的信（用登录后的用户令牌）
// 接口（管理员，第一行一律 Program.RequireAdmin）：
//       GET  /api/v1/admin/messages?limit=100
//       POST /api/v1/admin/messages/send     {to,title,body} 或 {all:true,title,body}
//       POST /api/v1/admin/messages/delete   {id}
// 接口（玩家，Bearer 用户令牌）：
//       GET  /api/v1/messages
//       POST /api/v1/messages/read           {id} 或 {all:true}
//
// 存储：<AppContext.BaseDirectory>/messages.json，原子写（先写 .tmp 再 File.Move(overwrite)）。
//   格式：{"version":1,"items":[{id,to,title,body,createdAt,readAt,from}]}
//   readAt = 0 表示未读；时间一律 unix 秒；读入后统一按 createdAt 新 → 旧排序。
//
// 安全边界（本功能第一次出现"玩家侧可写接口"，关键是不能越权）：
//   1) 玩家侧只认 Authorization: Bearer 里的**用户令牌**，用户名只从令牌推导
//      （Resp.Bearer → Accounts.Lookup → TokenInfo.Username）。请求体里**没有任何
//      username 字段**，因此不存在"传别人的用户名就能读别人的信"的通道；
//   2) 读列表按 to == me.Username 过滤；标记已读时把"id 命中"与"to == me.Username"
//      写在同一个条件里，命中不了统一回 404 —— 不区分"这封信不存在"与"这封信不是你的"，
//      避免用 403/404 的差异去探测别人的消息 id；
//   3) 管理员接口一律 Program.RequireAdmin（401 由内核写出）；两个页面 HTML 里不含任何
//      消息数据，内容全部由前端带令牌调接口取回，未授权时页面源码里看不到任何信；
//   4) 标题/正文入库前剥控制字符（正文保留 \n）；出页面一律 Shell.Esc；
//      前端一律 createElement + textContent，全文件不出现 innerHTML；
//   5) 限额：标题 ≤100 字、正文 ≤1000 字、每账号 ≤50 条、单次群发 ≤500 个账号。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureMessages : IFeature
{
    // ------------------------------ 路由常量 ------------------------------
    private const string AdminPagePath = "/admin/messages";
    private const string UserPagePath = "/user/messages";
    private const string AdminListPath = "/api/v1/admin/messages";
    private const string AdminSendPath = "/api/v1/admin/messages/send";
    private const string AdminDeletePath = "/api/v1/admin/messages/delete";
    private const string UserListPath = "/api/v1/messages";
    private const string UserReadPath = "/api/v1/messages/read";

    // ------------------------------ 硬性上限 ------------------------------
    /// <summary>标题字数上限（按 UTF-16 长度计，与前端 maxlength 一致）。</summary>
    private const int MaxTitleLength = 100;

    /// <summary>正文字数上限（同上）。</summary>
    private const int MaxBodyLength = 1000;

    /// <summary>每个账号最多保留的站内信条数（未读已读都算）。</summary>
    private const int MaxPerUser = 50;

    /// <summary>单次群发的账号数上限：超过就拒绝，避免一次请求把文件写爆。</summary>
    private const int MaxBroadcast = 500;

    /// <summary>全局条数上限（防手改/异常数据把文件撑到无法处理）。</summary>
    private const int MaxTotal = 20000;

    /// <summary>管理端列表默认条数（正文不下发，只给 hasBody，故可以放宽些）。</summary>
    private const int DefaultListLimit = 100;

    private const int MaxListLimit = 200;

    /// <summary>发信人固定为 admin（本期只有管理员能写，不做玩家互发）。</summary>
    private const string FromAdmin = "admin";

    // ------------------------------ 存储位置 ------------------------------
    /// <summary>数据文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "messages.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护 _items / _loaded / 落盘过程。所有写操作都在锁内完成"生成新列表 → 落盘 → 整体替换"。</summary>
    private static readonly object Gate = new();

    private static List<Message> _items = new();

    private static bool _loaded;

    /// <summary>一条站内信。不可变：任何修改都用 with 表达式生成新对象，再整体替换列表。</summary>
    private sealed record Message(
        string Id,
        string To,
        string Title,
        string Body,
        long CreatedAt,
        long ReadAt,
        string From)
    {
        /// <summary>未读 = readAt 为 0（或异常负值按未读处理）。</summary>
        internal bool Unread => ReadAt <= 0;
    }

    public string Id => "messages";

    public string Title => "站内信";

    // ------------------------------ 注册 ------------------------------

    public void Register(FeatureRouter r)
    {
        // 先加载：保证首次请求前内存状态已就绪（也避免并发首读重复解析文件）
        EnsureLoaded();

        r.Nav(AdminPagePath, Title);
        r.Nav(UserPagePath, "我的消息");

        r.Page(AdminPagePath, _ => Shell.Admin("站内信", AdminPagePath, AdminBody, AdminHead, AdminScript));
        r.Page(UserPagePath, _ => Shell.User("我的消息", UserPagePath, UserBody, UserHead, UserScript));

        r.Get(AdminListPath, AdminList);
        r.Post(AdminSendPath, AdminSend);
        r.Post(AdminDeletePath, AdminDelete);

        r.Get(UserListPath, UserList);
        r.Post(UserReadPath, UserRead);
    }

    // ------------------------------ 管理接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/messages?limit=100 —— 最近 N 条（默认 100，夹在 1..200）。
    /// 正文不下发（体积考虑），只给 hasBody，让管理页知道"这条有正文"。
    /// total / unread / today 都是全量统计，不受 limit 影响。
    /// </summary>
    private static async Task AdminList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var limit = DefaultListLimit;
        var rawLimit = ctx.Request.Query["limit"].ToString();
        if (rawLimit.Length > 0 &&
            int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            limit = Math.Clamp(parsed, 1, MaxListLimit);
        }

        var todayStart = TodayStart();
        var all = Snapshot();
        var total = all.Count;
        var unread = all.Count(m => m.Unread);
        var today = all.Count(m => m.CreatedAt >= todayStart);
        var items = all.Take(limit).Select(m => new
        {
            id = m.Id,
            to = m.To,
            title = m.Title,
            createdAt = m.CreatedAt,
            readAt = m.ReadAt,
            hasBody = m.Body.Length > 0,
        }).ToArray();

        var body = Json.Ok(new
        {
            total,
            unread,
            today,
            limit,
            // 群发确认框要用："将发给 N 个账号"里的 N（当前账号总数）
            accounts = app.Accounts.ListUsers().Count,
            items,
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/admin/messages/send —— 体 {to,title,body} 或 {all:true,title,body}。
    /// 校验顺序：字段 → 清洗 → 长度 → 收件人（单个 404 / 群发上限 400）→ 每账号限额 → 落盘。
    /// 单个收件人已满 50 条 → 400 LIMIT_REACHED（不静默丢旧信）；
    /// 群发时对已满的账号直接跳过，返回 sent 与 skipped 两个数。
    /// </summary>
    private static async Task AdminSend(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "title", out var rawTitle))
        {
            await BadRequest(ctx, "缺少字符串字段 title");
            return;
        }
        if (!Program.TryString(root, "body", out var rawBody))
        {
            await BadRequest(ctx, "缺少字符串字段 body（无正文时传空串）");
            return;
        }

        // 标题：剥控制字符 + 去首尾空白；不允许空标题（列表与玩家侧都靠它辨识）
        var title = Clean(rawTitle, keepNewlines: false).Trim();
        if (title.Length == 0)
        {
            await BadRequest(ctx, "标题不能为空");
            return;
        }
        if (title.Length > MaxTitleLength)
        {
            await BadRequest(ctx, $"标题最多 {MaxTitleLength} 字（当前 {title.Length} 字）");
            return;
        }

        // 正文：只保留 \n 换行，其余控制字符一律剥离，不做任何 Markdown/HTML 解析
        var body = Clean(rawBody, keepNewlines: true).Trim();
        if (body.Length > MaxBodyLength)
        {
            await BadRequest(ctx, $"正文最多 {MaxBodyLength} 字（当前 {body.Length} 字）");
            return;
        }

        // 群发标记：缺省按 false；给了就必须是布尔（不猜 "true"/1 这种写法）
        var broadcast = false;
        if (root.TryGetProperty("all", out var allEl))
        {
            if (allEl.ValueKind == JsonValueKind.True) broadcast = true;
            else if (allEl.ValueKind == JsonValueKind.False) broadcast = false;
            else
            {
                await BadRequest(ctx, "all 必须是布尔值");
                return;
            }
        }

        string[] targets;
        if (broadcast)
        {
            var users = app.Accounts.ListUsers().Select(u => u.Username).ToArray();
            if (users.Length == 0)
            {
                await BadRequest(ctx, "当前没有任何账号，无法群发");
                return;
            }
            if (users.Length > MaxBroadcast)
            {
                await Resp.Json(ctx, 400, Json.Error("TOO_MANY",
                    $"群发账号过多（{users.Length} 个，上限 {MaxBroadcast} 个），请改为定向发送"));
                return;
            }
            targets = users;
        }
        else
        {
            if (!Program.TryString(root, "to", out var rawTo))
            {
                await BadRequest(ctx, "缺少字符串字段 to（群发请传 all:true）");
                return;
            }
            var to = rawTo.Trim();
            if (to.Length == 0)
            {
                await BadRequest(ctx, "收件人用户名不能为空");
                return;
            }
            if (to.Length > 64)
            {
                await BadRequest(ctx, "收件人用户名过长");
                return;
            }
            // 精确匹配（账号库按用户名精确索引）：大小写不同视为另一个账号，不做模糊匹配
            if (!app.Accounts.UserExists(to))
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"账号不存在: {to}"));
                return;
            }
            targets = new[] { to };
        }

        var now = Now();
        var sent = 0;
        var skipped = 0;
        var failCode = "";
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = new List<Message>(_items);

            // 先统计每个账号现有条数（_items 已按时间新 → 旧，限额判定与删除无关）
            var perUser = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var m in next)
            {
                perUser[m.To] = perUser.TryGetValue(m.To, out var counted) ? counted + 1 : 1;
            }

            foreach (var to in targets)
            {
                var count = perUser.TryGetValue(to, out var existing) ? existing : 0;
                if (count >= MaxPerUser)
                {
                    skipped++;
                    continue;
                }
                if (next.Count >= MaxTotal) break;   // 全局上限兜底
                next.Add(new Message(NewId(), to, title, body, now, 0, FromAdmin));
                perUser[to] = count + 1;
                sent++;
            }

            if (sent == 0)
            {
                failCode = "LIMIT_REACHED";
                failMessage = targets.Length == 1
                    ? $"该账号站内信已达上限 {MaxPerUser} 条，请先删除旧消息"
                    : "所有收件人的站内信都已达上限，未发送任何一条";
            }
            else if (!CommitLocked(next, out var storeError))
            {
                failCode = "STORE_FAILED";
                failMessage = $"站内信写入失败: {storeError}";
            }
        }

        if (failCode.Length > 0)
        {
            var status = failCode == "LIMIT_REACHED" ? 400 : 500;
            await Resp.Json(ctx, status, Json.Error(failCode, failMessage));
            return;
        }

        // 审计只记收件人与条数，绝不把标题/正文写进日志（防止换行注入日志）
        var targetText = targets.Length == 1 ? targets[0] : $"群发（{targets.Length} 个账号）";
        Log.Info($"管理台发送站内信: {targetText}，sent={sent}，skipped={skipped}");
        await Resp.Json(ctx, 200, Json.Ok(new { sent, skipped }));
    }

    /// <summary>POST /api/v1/admin/messages/delete —— 体 {id}。不存在 404，成功 {deleted:true}。</summary>
    private static async Task AdminDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "id", out var rawId) || rawId.Trim().Length == 0)
        {
            await BadRequest(ctx, "缺少字符串字段 id");
            return;
        }
        var id = rawId.Trim();

        var failCode = "";
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = _items.Where(m => !string.Equals(m.Id, id, StringComparison.Ordinal)).ToList();
            if (next.Count == _items.Count)
            {
                failCode = "NOT_FOUND";
                failMessage = $"站内信不存在: {id}";
            }
            else if (!CommitLocked(next, out var storeError))
            {
                failCode = "STORE_FAILED";
                failMessage = $"站内信写入失败: {storeError}";
            }
        }

        if (failCode.Length > 0)
        {
            await Resp.Json(ctx, failCode == "NOT_FOUND" ? 404 : 500, Json.Error(failCode, failMessage));
            return;
        }

        Log.Info($"管理台删除站内信: {id}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = true }));
    }

    // ------------------------------ 玩家侧接口 ------------------------------

    /// <summary>
    /// GET /api/v1/messages —— 只返回"令牌对应的那个账号"收到的信（新 → 旧）。
    /// 用户名只来自 Accounts.Lookup 的 TokenInfo，绝不从请求里取：这是本功能最要紧的一条。
    /// </summary>
    private static async Task UserList(HttpContext ctx, AppCtx app)
    {
        var t = Resp.Bearer(ctx);
        if (t is null || !app.Accounts.Lookup(t, out var me))
        {
            await UserUnauthorized(ctx);
            return;
        }

        var mine = Snapshot()
            .Where(m => string.Equals(m.To, me.Username, StringComparison.Ordinal))
            .ToList();

        var items = mine.Select(m => new
        {
            id = m.Id,
            title = m.Title,
            body = m.Body,
            createdAt = m.CreatedAt,
            readAt = m.ReadAt,
        }).ToArray();

        var body = Json.Ok(new
        {
            username = me.Username,   // 只是让页面能显示"当前账号"，就是令牌里的那个名字
            unread = mine.Count(m => m.Unread),
            total = mine.Count,
            items,
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/messages/read —— 体 {id} 或 {all:true}，返回本次真正从未读转成已读的条数。
    /// 越权防护：{id} 分支的匹配条件是 "id 相同 且 to == me.Username"，两者同时成立才算命中；
    /// 命中不了（不存在 / 不是你的）一律 404 NOT_FOUND —— 不给探测别人消息 id 的信号。
    /// </summary>
    private static async Task UserRead(HttpContext ctx, AppCtx app)
    {
        var t = Resp.Bearer(ctx);
        if (t is null || !app.Accounts.Lookup(t, out var me))
        {
            await UserUnauthorized(ctx);
            return;
        }

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        var markAll = false;
        if (root.TryGetProperty("all", out var allEl))
        {
            if (allEl.ValueKind == JsonValueKind.True) markAll = true;
            else if (allEl.ValueKind == JsonValueKind.False) markAll = false;
            else
            {
                await BadRequest(ctx, "all 必须是布尔值");
                return;
            }
        }

        // 显式 if 而不是三元：避免 out 变量在条件表达式里的确定赋值歧义
        var id = "";
        if (Program.TryString(root, "id", out var rawId)) id = rawId.Trim();
        if (!markAll && id.Length == 0)
        {
            await BadRequest(ctx, "缺少字符串字段 id（全部标记已读请传 all:true）");
            return;
        }

        var now = Now();
        var marked = 0;
        var notFound = false;
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = new List<Message>(_items);

            if (markAll)
            {
                for (var i = 0; i < next.Count; i++)
                {
                    var m = next[i];
                    if (!m.Unread) continue;
                    if (!string.Equals(m.To, me.Username, StringComparison.Ordinal)) continue;
                    next[i] = m with { ReadAt = now };
                    marked++;
                }
            }
            else
            {
                // 关键：id 与收件人必须在同一个断言里，单独 id 命中不算命中
                var index = next.FindIndex(m =>
                    string.Equals(m.Id, id, StringComparison.Ordinal) &&
                    string.Equals(m.To, me.Username, StringComparison.Ordinal));
                if (index < 0)
                {
                    notFound = true;
                }
                else if (next[index].Unread)
                {
                    next[index] = next[index] with { ReadAt = now };
                    marked = 1;
                }
            }

            if (marked > 0 && !CommitLocked(next, out var storeError))
            {
                failMessage = $"站内信写入失败: {storeError}";
            }
        }

        if (notFound)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "消息不存在"));
            return;
        }
        if (failMessage.Length > 0)
        {
            await Resp.Json(ctx, 500, Json.Error("STORE_FAILED", failMessage));
            return;
        }

        await Resp.Json(ctx, 200, Json.Ok(new { marked }));
    }

    // ------------------------------ 存储 ------------------------------

    /// <summary>惰性加载。已加载则直接返回。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate) EnsureLoadedLocked();
    }

    /// <summary>已持锁时的加载实现（Monitor 可重入，内部再 lock 也无害）。</summary>
    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _items = Load();
        _loaded = true;
    }

    /// <summary>
    /// 从 messages.json 读取。文件不存在 = 空列表（不报错）。
    /// 读取侧同样做清洗与截断：即便有人手工编辑该文件，异常数据也进不了页面；
    /// 超出限额的部分（每账号 50 条 / 全局 20000 条）按"保留最新的"截掉。
    /// </summary>
    private static List<Message> Load()
    {
        var list = new List<Message>();
        try
        {
            if (!File.Exists(StorePath)) return list;

            using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;

                var id = ReadString(el, "id").Trim();
                if (id.Length == 0 || id.Length > 64) continue;
                if (!seen.Add(id)) continue;

                var to = ReadString(el, "to").Trim();
                if (to.Length == 0 || to.Length > 64) continue;   // 没有收件人的信无法投递，直接丢弃

                var title = Clip(Clean(ReadString(el, "title"), keepNewlines: false).Trim(), MaxTitleLength);
                if (title.Length == 0) continue;                  // 没有标题的条目无法展示，直接丢弃

                var body = Clip(Clean(ReadString(el, "body"), keepNewlines: true).Trim(), MaxBodyLength);
                var createdAt = ReadNumber(el, "createdAt");
                var readAt = ReadNumber(el, "readAt");
                if (readAt < 0) readAt = 0;

                list.Add(new Message(id, to, title, body, createdAt, readAt, FromAdmin));
            }
        }
        catch (Exception ex)
        {
            Log.Error($"messages.json 读取失败（按空列表处理）: {ex.Message}");
            list.Clear();
        }

        SortDescending(list);

        // 限额裁剪：按新 → 旧保留，每账号最多 MaxPerUser 条，全局最多 MaxTotal 条
        var kept = new List<Message>(Math.Min(list.Count, MaxTotal));
        var perUser = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in list)
        {
            if (kept.Count >= MaxTotal) break;
            var count = perUser.TryGetValue(m.To, out var existing) ? existing : 0;
            if (count >= MaxPerUser) continue;
            perUser[m.To] = count + 1;
            kept.Add(m);
        }
        return kept;
    }

    /// <summary>
    /// 落盘并替换内存状态。必须已持有 Gate。
    /// 先写 .tmp 再 File.Move(overwrite:true)，避免写到一半断电留下半截 JSON。
    /// 落盘失败时内存状态保持原样（返回 false 由调用方回 500）。
    /// </summary>
    private static bool CommitLocked(List<Message> next, out string error)
    {
        error = "";
        SortDescending(next);
        try
        {
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, SerializeAll(next), Utf8NoBom);
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error($"写入 messages.json 失败: {ex.Message}");
            return false;
        }
        _items = next;
        return true;
    }

    private static string SerializeAll(List<Message> items)
    {
        var arr = items.Select(m => new
        {
            id = m.Id,
            to = m.To,
            title = m.Title,
            body = m.Body,
            createdAt = m.CreatedAt,
            readAt = m.ReadAt,
            @from = m.From,
        }).ToArray();
        return Json.Serialize(new { version = 1, items = arr });
    }

    /// <summary>当前全量快照（副本、已按新 → 旧排序，调用方随便改都不会影响内部状态）。</summary>
    private static List<Message> Snapshot()
    {
        EnsureLoaded();
        lock (Gate) return new List<Message>(_items);
    }

    /// <summary>统一排序：发送时间新 → 旧；同一秒内用 id 兜底保证稳定。</summary>
    private static void SortDescending(List<Message> list) =>
        list.Sort((a, b) =>
        {
            var byTime = b.CreatedAt.CompareTo(a.CreatedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });

    private static string NewId() => "m" + Guid.NewGuid().ToString("N")[..12];

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>服务器本地时区"今天 00:00:00"的 unix 秒，用于"今天发送"统计。</summary>
    private static long TodayStart()
    {
        var now = DateTimeOffset.Now;
        var midnight = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
        return midnight.ToUnixTimeSeconds();
    }

    // ------------------------------ 清洗与校验 ------------------------------

    /// <summary>
    /// 纯文本化：\r 直接丢掉；\n 保留（正文）或换成空格（标题）；\t 换成空格；
    /// 其余控制字符与 Unicode Format 类字符（U+200B 零宽空格、U+202E 反向覆盖等）一律剥离
    /// —— 后者不能执行脚本，但能伪造视觉顺序，信里不该接受。
    /// </summary>
    private static string Clean(string raw, bool keepNewlines)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                sb.Append(keepNewlines ? '\n' : ' ');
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

    /// <summary>按 UTF-16 长度截断（与前端 maxlength 口径一致），不会把代理对切成半个字符。</summary>
    private static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text.Substring(0, cut);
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

    /// <summary>玩家侧 401：只说明令牌不可用，不透露任何账号是否存在。</summary>
    private static Task UserUnauthorized(HttpContext ctx) =>
        Resp.Json(ctx, 401, Json.Error("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录"));

    // ------------------------------ 管理页骨架 ------------------------------
    // 页面里只有占位符 "-"，真实数字与条目全部由脚本带管理员 Bearer 调接口回填：
    // 未登录时页面源码里看不到任何一条站内信。

    private const string AdminHead =
        "<style>" +
        "#f-body{font-family:Consolas,\"Courier New\",monospace;font-size:13px;min-height:110px}" +
        "#rows td.ms-title{overflow-wrap:anywhere}" +
        "</style>";

    private const string AdminBody = """
<div class="card">
  <h1>站内信</h1>
  <p class="muted small">给单个玩家留一条只有他自己能看到的通知（例如"账号疑似被撞库，请尽快改密码"）。
  玩家在 <span class="mono">/user/messages</span> 用自己登录后的用户令牌读取：服务端只按令牌里的用户名过滤，
  并且在标记已读时校验"这封信确实属于你"——不存在"传别人的用户名就能读别人信"的接口。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">未读总数</div>
      <div class="v" id="ms-unread">-</div>
      <div class="sub">玩家还没读的条数</div>
    </div>
    <div class="stat">
      <div class="k">已发送总数</div>
      <div class="v" id="ms-total">-</div>
      <div class="sub">历史上发出的全部站内信</div>
    </div>
    <div class="stat">
      <div class="k">今天发送</div>
      <div class="v" id="ms-today">-</div>
      <div class="sub">按服务器本地时区计算</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>发送站内信</h2>
  <div class="toolbar">
    <input id="f-to" type="text" maxlength="64" placeholder="收件人用户名（精确匹配）" autocomplete="off" style="min-width:220px">
    <label class="small" style="margin:0;display:inline-flex;align-items:center;gap:6px;color:#656d76">
      <input id="f-all" type="checkbox" style="width:auto;min-width:0">所有账号（群发）
    </label>
    <input id="f-title" type="text" maxlength="100" placeholder="标题（≤100 字）" autocomplete="off" style="min-width:260px">
  </div>
  <textarea id="f-body" maxlength="1000" placeholder="正文（纯文本，≤1000 字，保留换行）"></textarea>
  <div class="toolbar mt">
    <button id="btnSend" type="button" class="primary">发送</button>
    <button id="btnReset" type="button">清空</button>
    <span class="grow"></span>
    <span class="small mono" id="f-count">0 / 1000</span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="small" style="color:var(--muted)">正文按字面文本保存与展示（不会渲染 HTML 或 Markdown）；
  每个账号最多保留 50 条，单次群发最多 500 个账号；勾选"所有账号"后点发送会先弹确认框。</div>
</div>

<div class="card">
  <h2>最近发送</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">收件人</th><th>标题</th><th class="nowrap">发送时间</th><th class="nowrap">状态</th><th class="right nowrap">操作</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无站内信</div>
  <div class="small mt" style="color:var(--muted)">列表只显示最近 100 条（正文不下发，点开玩家侧才能看到）；
  "删除"不可恢复，玩家侧同时消失。</div>
</div>
""";

    // ------------------------------ 管理页脚本（ES5，全部 createElement + textContent）------------------------------
    // 全文件不出现 innerHTML：清空表格用 textContent=''，单元格用 createElement+textContent，
    // 所以标题/正文里即使带 <script> 也只是普通文字。

    private const string AdminScript = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var token = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var wrap = document.getElementById('wrap');
  var rows = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var fTo = document.getElementById('f-to');
  var fAll = document.getElementById('f-all');
  var fTitle = document.getElementById('f-title');
  var fBody = document.getElementById('f-body');
  var fCount = document.getElementById('f-count');
  var btnSend = document.getElementById('btnSend');
  var btnReset = document.getElementById('btnReset');

  var items = [];     // 最近一次接口返回：{id,to,title,createdAt,readAt,hasBody}
  var accounts = 0;   // 当前账号总数（群发确认框用）
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + token}; }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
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

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  function badge(cls, text){
    var s = document.createElement('span');
    s.className = 'badge' + (cls ? ' ' + cls : '');
    s.textContent = text;
    return s;
  }

  function delBtn(id){
    var b = document.createElement('button');
    b.type = 'button';
    b.className = 'danger';
    b.textContent = '删除';
    b.setAttribute('data-act', 'del');
    b.setAttribute('data-id', id);
    return b;
  }

  /* 一行：收件人 / 标题 / 发送时间 / 状态 / 删除 */
  function rowOf(it){
    var tr = document.createElement('tr');
    cell(tr, it.to, 'mono nowrap');
    cell(tr, it.title, 'ms-title');
    cell(tr, fmtTime(it.createdAt), 'nowrap mono');

    var tdState = cell(tr, '', 'nowrap');
    tdState.appendChild(it.readAt > 0 ? badge('ok', '已读') : badge('info', '未读'));

    var tdAct = cell(tr, '', 'right nowrap');
    tdAct.appendChild(delBtn(it.id));
    return tr;
  }

  function render(){
    rows.textContent = '';
    for (var i = 0; i < items.length; i++) rows.appendChild(rowOf(items[i]));
    if (items.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
    }
  }

  function setBodyCount(){ setText('f-count', String((fBody.value || '').length) + ' / 1000'); }

  function syncAllToggle(){ fTo.disabled = (fAll.checked === true); }

  function load(){
    return api('/api/v1/admin/messages?limit=100').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var list = d.items ? d.items : [];
      items = [];
      for (var i = 0; i < list.length; i++) {
        var it = list[i] || {};
        items.push({
          id: String(it.id || ''),
          to: String(it.to || ''),
          title: String(it.title || ''),
          createdAt: Number(it.createdAt) || 0,
          readAt: Number(it.readAt) || 0,
          hasBody: it.hasBody === true
        });
      }
      accounts = Number(d.accounts) || 0;

      setText('ms-unread', Number(d.unread) || 0);
      setText('ms-total', Number(d.total) || 0);
      setText('ms-today', Number(d.today) || 0);
      render();
    });
  }

  function resetForm(){
    fTo.value = '';
    fAll.checked = false;
    fTitle.value = '';
    fBody.value = '';
    syncAllToggle();
    setBodyCount();
  }

  function send(){
    if (busy) return;
    if (!token) { setMsg('尚未登录管理台，无法发送', 'err'); return; }

    var title = (fTitle.value || '').replace(/^\s+|\s+$/g, '');
    var body = fBody.value || '';
    if (!title) { setMsg('标题不能为空', 'err'); fTitle.focus(); return; }
    if (title.length > 100) { setMsg('标题最多 100 字（当前 ' + title.length + ' 字）', 'err'); return; }
    if (body.length > 1000) { setMsg('正文最多 1000 字（当前 ' + body.length + ' 字）', 'err'); return; }

    var payload = {title: title, body: body};
    if (fAll.checked === true) {
      if (accounts <= 0) { setMsg('当前没有任何账号，无法群发', 'err'); return; }
      if (!window.confirm('将发给 ' + accounts + ' 个账号（全部账号），确认群发？')) return;
      payload.all = true;
    } else {
      var to = (fTo.value || '').replace(/^\s+|\s+$/g, '');
      if (!to) { setMsg('请填写收件人用户名（或勾选"所有账号"）', 'err'); fTo.focus(); return; }
      payload.to = to;
    }

    busy = true;
    btnSend.disabled = true;
    setMsg('正在发送…');
    api('/api/v1/admin/messages/send', payload).then(function(j){
      busy = false;
      btnSend.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('发送失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var sent = Number(d.sent) || 0;
      var skipped = Number(d.skipped) || 0;
      var text = '已发送 ' + sent + ' 条';
      if (skipped > 0) text += '，' + skipped + ' 个账号已达 50 条上限被跳过';
      setMsg(text, 'ok');
      fBody.value = '';
      setBodyCount();
      load();
    });
  }

  function delOne(it){
    if (!it) return;
    if (!token) { setMsg('尚未登录管理台，无法删除', 'err'); return; }
    if (!window.confirm('确认删除发给「' + it.to + '」的站内信「' + it.title + '」？\n删除后不可恢复，玩家侧同时消失。')) return;
    setMsg('正在删除…');
    api('/api/v1/admin/messages/delete', {id: it.id}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除站内信 ' + it.id, 'ok');
      load();
    });
  }

  function findItem(id){
    for (var i = 0; i < items.length; i++) {
      if (items[i].id === id) return items[i];
    }
    return null;
  }

  /* ---------------- 事件绑定 ---------------- */

  fAll.onchange = syncAllToggle;
  fBody.oninput = setBodyCount;
  btnSend.onclick = send;
  btnReset.onclick = function(){
    resetForm();
    setMsg('已清空表单');
    fTitle.focus();
  };

  /* 行内按钮走事件委托：重绘后无需重新绑定 */
  rows.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== rows) {
      if (t.getAttribute && t.getAttribute('data-act')) {
        if (t.getAttribute('data-act') === 'del') delOne(findItem(t.getAttribute('data-id')));
        return;
      }
      t = t.parentNode;
    }
  };

  syncAllToggle();
  setBodyCount();

  if (token) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    setText('ms-unread', 0);
    setText('ms-total', 0);
    setText('ms-today', 0);
    items = [];
    render();
    empty.textContent = '未登录管理台，无法读取站内信列表';
  }
})();
""";

    // ------------------------------ 玩家页骨架 ------------------------------
    // 页面 HTML 没有服务端注入的任何消息内容：未登录时源码里就是一个空列表。

    private const string UserHead =
        "<style>" +
        ".ms-item{border-top:1px solid #eaeef2}" +
        ".ms-item:first-child{border-top:0}" +
        ".ms-head{display:flex;gap:8px;align-items:center;cursor:pointer;padding:10px 2px}" +
        ".ms-head strong{overflow-wrap:anywhere}" +
        ".ms-body{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.7;" +
        "padding:0 2px 12px;color:#24292f}" +
        "</style>";

    private const string UserBody = """
<div class="card">
  <h1>我的消息</h1>
  <p class="muted small">这里是管理员发给你的定向通知。本页只使用你当前的登录令牌读取，
  服务端只返回该令牌对应账号的消息，不会显示其他人的信。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">未读</div>
      <div class="v" id="ms-unread">-</div>
      <div class="sub">点击条目展开正文即标记已读</div>
    </div>
    <div class="stat">
      <div class="k">全部</div>
      <div class="v" id="ms-total">-</div>
      <div class="sub">每个账号最多保留 50 条</div>
    </div>
    <div class="stat">
      <div class="k">当前账号</div>
      <div class="v" id="ms-me" style="font-size:16px">-</div>
      <div class="sub">由登录令牌决定，不可修改</div>
    </div>
  </div>
  <div class="toolbar mt">
    <button id="btnReadAll" type="button">全部标记已读</button>
    <button id="btnReload" type="button">刷新</button>
    <span class="grow"></span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>消息列表</h2>
  <div id="list"></div>
  <div class="empty hidden" id="empty">还没有收到任何消息</div>
  <div class="small mt" style="color:var(--muted)">正文为纯文本，保留原有换行；不会渲染任何 HTML 或 Markdown。</div>
</div>
""";

    // ------------------------------ 玩家页脚本（ES5，全部 createElement + textContent）------------------------------

    private const string UserScript = """
(function(){
  'use strict';

  var TKEY = 'xyl_token';
  var token = localStorage.getItem(TKEY);
  if (!token) { location.href = '/auth/login'; return; }

  var msg = document.getElementById('msg');
  var list = document.getElementById('list');
  var empty = document.getElementById('empty');
  var btnReadAll = document.getElementById('btnReadAll');
  var btnReload = document.getElementById('btnReload');

  var items = [];    // {id,title,body,createdAt,readAt}
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + token}; }

  function gotoLogin(){
    try { localStorage.removeItem(TKEY); } catch (e) { }
    location.href = '/auth/login';
  }

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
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

  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(Number(ts) * 1000);
    if (isNaN(d.getTime())) return '-';
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  /* 统一请求；401（令牌失效）就清掉本地令牌并回登录页 */
  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { gotoLogin(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  function badge(cls, text){
    var s = document.createElement('span');
    s.className = 'badge' + (cls ? ' ' + cls : '');
    s.textContent = text;
    return s;
  }

  function refreshStats(){
    var unread = 0;
    for (var i = 0; i < items.length; i++) {
      if (!(items[i].readAt > 0)) unread++;
    }
    setText('ms-unread', unread);
    setText('ms-total', items.length);
  }

  function setReadBadge(el, read){
    el.className = 'badge' + (read ? ' ok' : ' info');
    el.textContent = read ? '已读' : '未读';
  }

  /* 单条标记已读（只带 id，服务端自己判断这封信是不是当前令牌的） */
  function markRead(it, badgeEl){
    api('/api/v1/messages/read', {id: it.id}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('标记已读失败：' + errText(j), 'err'); return; }
      // 成功即视为已读：marked=0 只可能是"另开一个标签页刚读过"，不需要区分
      it.readAt = 1;
      setReadBadge(badgeEl, true);
      refreshStats();
    });
  }

  /* 一条消息：头部（徽章 + 标题 + 时间）可点，正文同页展开 */
  function rowOf(it){
    var box = document.createElement('div');
    box.className = 'ms-item';

    var head = document.createElement('div');
    head.className = 'ms-head';

    var badgeEl = badge(it.readAt > 0 ? 'ok' : 'info', it.readAt > 0 ? '已读' : '未读');
    head.appendChild(badgeEl);

    var titleEl = document.createElement('strong');
    titleEl.textContent = it.title;
    head.appendChild(titleEl);

    var grow = document.createElement('span');
    grow.className = 'grow';
    head.appendChild(grow);

    var timeEl = document.createElement('span');
    timeEl.className = 'muted small nowrap';
    timeEl.textContent = fmtTime(it.createdAt);
    head.appendChild(timeEl);

    var bodyEl = document.createElement('div');
    bodyEl.className = 'ms-body hidden';
    bodyEl.textContent = (it.body && it.body.length) ? it.body : '（无正文）';

    head.onclick = function(){
      if (bodyEl.classList.contains('hidden')) {
        bodyEl.classList.remove('hidden');
        if (!(it.readAt > 0)) markRead(it, badgeEl);
      } else {
        bodyEl.classList.add('hidden');
      }
    };

    box.appendChild(head);
    box.appendChild(bodyEl);
    return box;
  }

  function render(){
    list.textContent = '';
    for (var i = 0; i < items.length; i++) list.appendChild(rowOf(items[i]));

    if (items.length) {
      list.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      list.classList.add('hidden');
      empty.classList.remove('hidden');
    }
    refreshStats();
  }

  function load(){
    return api('/api/v1/messages').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var arr = d.items ? d.items : [];
      items = [];
      for (var i = 0; i < arr.length; i++) {
        var it = arr[i] || {};
        items.push({
          id: String(it.id || ''),
          title: String(it.title || ''),
          body: String(it.body || ''),
          createdAt: Number(it.createdAt) || 0,
          readAt: Number(it.readAt) || 0
        });
      }
      setText('ms-me', String(d.username || '-'));
      render();
    });
  }

  btnReload.onclick = function(){ setMsg('正在刷新…'); load(); };

  btnReadAll.onclick = function(){
    if (busy) return;
    busy = true;
    btnReadAll.disabled = true;
    setMsg('正在标记…');
    api('/api/v1/messages/read', {all: true}).then(function(j){
      busy = false;
      btnReadAll.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('标记失败：' + errText(j), 'err'); return; }
      var marked = Number(j.data && j.data.marked) || 0;
      setMsg(marked > 0 ? ('已把 ' + marked + ' 条标记为已读') : '没有未读消息', 'ok');
      load();
    });
  };

  load();
})();
""";
}
