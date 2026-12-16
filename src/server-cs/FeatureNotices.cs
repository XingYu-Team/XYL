// FeatureNotices.cs —— 面板功能：公告栏（公开公告页 + 管理台增删改）
//
// 页面：GET  /notice                  公开公告页（服务端直出，无 JS 也能看）
//       GET  /admin/notices           管理台：列表 + 新建/编辑表单
// 接口：GET  /api/v1/notice           公开只读，只返回启用中的公告
//       GET  /api/v1/admin/notices    管理端全量（含停用）
//       POST /api/v1/admin/notices/save    新建或更新
//       POST /api/v1/admin/notices/delete  删除
//       POST /api/v1/admin/notices/toggle  启用/停用
//
// 存储：<AppContext.BaseDirectory>/notices.json，原子写（先 notices.json.tmp 再 File.Move(overwrite)）。
//   格式：{"version":1,"items":[{"id","title","body","level","enabled","createdAt","updatedAt"}]}
//   时间一律 unix 秒；items 顺序不保证，读入后统一按 createdAt 新 → 旧排序。
//
// 安全边界（这是本功能最要紧的部分：公告是唯一对所有玩家公开的内容面）：
//   1) 公告正文只允许纯文本。服务端在入库时剥离控制字符（\n 保留，\r 统一成 \n，\t 换成空格），
//      不解析也不渲染任何 HTML/Markdown —— 库里存的永远是"字面文本"，不存在"渲染开关"被误开的风险；
//   2) 出页面时所有动态文本一律 Shell.Esc（标题、正文、时间），正文放在 white-space:pre-wrap 的
//      容器里以保留换行；转义 + 纯文本双保险，即使有人手工改 notices.json 塞 <script> 也只会显示成字面文字；
//   3) 前端一律 createElement + textContent，全文件不出现 innerHTML，表格里只 append 文本节点；
//   4) 长度硬校验（标题 ≤ 100 字、正文 ≤ 2000 字、总条数 ≤ 20），下载/写入两侧都过一遍同样的清洗，
//      手工编辑过的 notices.json 也会被截断而不是把异常数据带进页面；
//   5) 管理接口全部先过 Program.RequireAdmin（401 由它写），页面本身不含任何公告内容，
//      数据一律由脚本带管理员 Bearer 调接口取 —— 未登录时页面源码里看不到草稿或停用的公告。
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureNotices : IFeature
{
    // ------------------------------ 路由常量 ------------------------------
    private const string PublicPagePath = "/notice";
    private const string PublicApiPath = "/api/v1/notice";
    private const string AdminPagePath = "/admin/notices";
    private const string AdminListPath = "/api/v1/admin/notices";
    private const string AdminSavePath = "/api/v1/admin/notices/save";
    private const string AdminDeletePath = "/api/v1/admin/notices/delete";
    private const string AdminTogglePath = "/api/v1/admin/notices/toggle";

    // ------------------------------ 硬性上限 ------------------------------
    /// <summary>标题字数上限（按 UTF-16 长度计，与前端 maxlength 一致）。</summary>
    private const int MaxTitleLength = 100;

    /// <summary>正文字数上限（同上）。</summary>
    private const int MaxBodyLength = 2000;

    /// <summary>公告总条数上限（含停用），超出直接拒绝新建。</summary>
    private const int MaxNotices = 20;

    // ------------------------------ 级别 ------------------------------
    private const string LevelInfo = "info";
    private const string LevelWarn = "warn";
    private const string LevelMaintenance = "maintenance";

    // ------------------------------ 存储位置 ------------------------------
    /// <summary>数据文件：始终跟着 exe 走，不依赖当前工作目录。</summary>
    private static readonly string StorePath = Path.Combine(AppContext.BaseDirectory, "notices.json");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>保护 _items / _loaded / 落盘过程。所有写操作都在锁内完成"生成新列表 → 落盘 → 整体替换"。</summary>
    private static readonly object Gate = new();

    private static List<Notice> _items = new();

    private static bool _loaded;

    /// <summary>一条公告。不可变：任何修改都用 with 表达式生成新对象，再整体替换列表。</summary>
    private sealed record Notice(
        string Id,
        string Title,
        string Body,
        string Level,
        bool Enabled,
        long CreatedAt,
        long UpdatedAt);

    public string Id => "notices";

    public string Title => "公告栏";

    // ------------------------------ 静态入口（给 /status 等其它模块用）------------------------------

    /// <summary>
    /// 公开给其他模块（/status 页）使用：启用中的公告条数。永不为 null。
    /// 首次读取会自动加载 notices.json（惰性加载带锁），因此任何时候调用都安全，
    /// 也不依赖本模块是否已 Register。
    /// </summary>
    internal static int ActiveCount
    {
        get
        {
            try
            {
                EnsureLoaded();
                lock (Gate) return _items.Count(n => n.Enabled);
            }
            catch (Exception ex)
            {
                // 这条通道是"其他页面顺手读一下"，绝不能因为它把别人的页面打挂
                Log.Warn($"读取公告条数失败（按 0 处理）: {ex.Message}");
                return 0;
            }
        }
    }

    // ------------------------------ 注册 ------------------------------

    public void Register(FeatureRouter r)
    {
        // 先加载：保证 /status 等页面在装配完成后立刻能读到正确条数
        EnsureLoaded();

        r.Nav(AdminPagePath, Title);

        r.Page(PublicPagePath, PublicPage);
        r.Get(PublicApiPath, PublicApi);

        r.Page(AdminPagePath, _ => Shell.Admin("公告栏", AdminPagePath, Body, Head, Script));
        r.Get(AdminListPath, AdminList);
        r.Post(AdminSavePath, AdminSave);
        r.Post(AdminDeletePath, AdminDelete);
        r.Post(AdminTogglePath, AdminToggle);
    }

    // ------------------------------ 公开接口 ------------------------------

    /// <summary>
    /// GET /api/v1/notice —— 公开只读，无鉴权。
    /// 只返回 enabled=true 的公告（按 createdAt 新 → 旧），字段刻意不含 enabled/内部路径。
    /// </summary>
    private static Task PublicApi(HttpContext ctx, AppCtx app)
    {
        var items = Snapshot(enabledOnly: true);
        var body = Json.Ok(new
        {
            count = items.Count,
            items = items.Select(n => PublicDto(n)).ToArray(),
        });
        return Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 管理接口 ------------------------------

    /// <summary>GET /api/v1/admin/notices —— 全量（含停用），按创建时间新 → 旧。</summary>
    private static async Task AdminList(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var items = Snapshot(enabledOnly: false);
        var body = Json.Ok(new
        {
            count = items.Count,
            limit = MaxNotices,
            active = items.Count(n => n.Enabled),
            items = items.Select(n => AdminDto(n)).ToArray(),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// POST /api/v1/admin/notices/save —— 体 {id?,title,body,level,enabled}。
    /// id 为空/缺省 = 新建；给了 id 但不存在 = 404（不静默新建，避免前端笔误造重复公告）。
    /// 校验顺序：必填字段 → 清洗 → 长度 → 级别 → 条数上限 → 落盘。
    /// </summary>
    private static async Task AdminSave(HttpContext ctx, AppCtx app)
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

        // 标题：剥控制字符 + 去首尾空白；不允许空标题（列表与公开页都靠它辨识）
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

        // 级别：缺省 info；给了就必须是三选一（不猜、不做同义词映射）
        string level;
        if (Program.TryString(root, "level", out var rawLevel))
        {
            level = (rawLevel ?? "").Trim().ToLowerInvariant();
            if (level != LevelInfo && level != LevelWarn && level != LevelMaintenance)
            {
                await BadRequest(ctx, "level 只能是 info / warn / maintenance");
                return;
            }
        }
        else
        {
            level = LevelInfo;
        }

        // 启用标记：缺省 true（新建默认就对玩家可见）；给了就必须是布尔
        var enabled = true;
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

        var id = Program.TryString(root, "id", out var rawId) ? (rawId ?? "").Trim() : "";
        if (id.Length > 64)
        {
            await BadRequest(ctx, "id 过长");
            return;
        }

        var now = Now();
        Notice? saved = null;
        var failCode = "";
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = new List<Notice>(_items);

            if (id.Length == 0)
            {
                if (next.Count >= MaxNotices)
                {
                    failCode = "LIMIT_REACHED";
                    failMessage = $"公告条数已达上限 {MaxNotices} 条，请先删除旧公告";
                }
                else
                {
                    var created = new Notice(NewId(), title, body, level, enabled, now, now);
                    next.Add(created);
                    saved = created;
                }
            }
            else
            {
                var index = next.FindIndex(n => string.Equals(n.Id, id, StringComparison.Ordinal));
                if (index < 0)
                {
                    failCode = "NOT_FOUND";
                    failMessage = $"公告不存在: {id}";
                }
                else
                {
                    // 创建时间保持不变，只改内容与更新时间
                    var updated = next[index] with
                    {
                        Title = title,
                        Body = body,
                        Level = level,
                        Enabled = enabled,
                        UpdatedAt = now,
                    };
                    next[index] = updated;
                    saved = updated;
                }
            }

            if (failCode.Length == 0 && !CommitLocked(next, out var storeError))
            {
                failCode = "STORE_FAILED";
                failMessage = $"公告写入失败: {storeError}";
                saved = null;
            }
        }

        if (failCode.Length > 0)
        {
            var status = failCode == "NOT_FOUND" ? 404 : (failCode == "LIMIT_REACHED" ? 400 : 500);
            await Resp.Json(ctx, status, Json.Error(failCode, failMessage));
            return;
        }

        // 审计只记 id 与动作，绝不把标题/正文写进日志（防止换行注入日志）
        Log.Info($"管理台保存公告: {saved!.Id}（{(id.Length == 0 ? "新建" : "更新")}，enabled={saved.Enabled}）");
        await Resp.Json(ctx, 200, Json.Ok(AdminDto(saved)));
    }

    /// <summary>POST /api/v1/admin/notices/delete —— 体 {id}。不存在 404，成功 {deleted:true}。</summary>
    private static async Task AdminDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "id", out var rawId) || (rawId ?? "").Trim().Length == 0)
        {
            await BadRequest(ctx, "缺少字符串字段 id");
            return;
        }
        var id = (rawId ?? string.Empty).Trim();

        var failCode = "";
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = _items.Where(n => !string.Equals(n.Id, id, StringComparison.Ordinal)).ToList();
            if (next.Count == _items.Count)
            {
                failCode = "NOT_FOUND";
                failMessage = $"公告不存在: {id}";
            }
            else if (!CommitLocked(next, out var storeError))
            {
                failCode = "STORE_FAILED";
                failMessage = $"公告写入失败: {storeError}";
            }
        }

        if (failCode.Length > 0)
        {
            await Resp.Json(ctx, failCode == "NOT_FOUND" ? 404 : 500, Json.Error(failCode, failMessage));
            return;
        }

        Log.Info($"管理台删除公告: {id}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = true }));
    }

    /// <summary>POST /api/v1/admin/notices/toggle —— 体 {id,enabled}，返回更新后的对象。</summary>
    private static async Task AdminToggle(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "id", out var rawId) || (rawId ?? "").Trim().Length == 0)
        {
            await BadRequest(ctx, "缺少字符串字段 id");
            return;
        }
        var id = (rawId ?? string.Empty).Trim();

        if (!root.TryGetProperty("enabled", out var enabledEl) ||
            (enabledEl.ValueKind != JsonValueKind.True && enabledEl.ValueKind != JsonValueKind.False))
        {
            await BadRequest(ctx, "缺少布尔字段 enabled");
            return;
        }
        var enabled = enabledEl.ValueKind == JsonValueKind.True;
        var now = Now();

        Notice? saved = null;
        var failCode = "";
        var failMessage = "";

        lock (Gate)
        {
            EnsureLoadedLocked();
            var next = new List<Notice>(_items);
            var index = next.FindIndex(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                failCode = "NOT_FOUND";
                failMessage = $"公告不存在: {id}";
            }
            else
            {
                var updated = next[index] with { Enabled = enabled, UpdatedAt = now };
                next[index] = updated;
                if (CommitLocked(next, out var storeError)) saved = updated;
                else
                {
                    failCode = "STORE_FAILED";
                    failMessage = $"公告写入失败: {storeError}";
                }
            }
        }

        if (failCode.Length > 0)
        {
            await Resp.Json(ctx, failCode == "NOT_FOUND" ? 404 : 500, Json.Error(failCode, failMessage));
            return;
        }

        Log.Info($"管理台切换公告状态: {id} → enabled={enabled}");
        await Resp.Json(ctx, 200, Json.Ok(AdminDto(saved!)));
    }

    // ------------------------------ 公开页面 ------------------------------

    /// <summary>公开页导航：只给"公告"与"服务状态"两项（品牌 XYL）。</summary>
    private const string PublicNav =
        "<a href=\"/notice\" class=\"active\">公告</a><a href=\"/status\">服务状态</a>";

    /// <summary>公开页只放这两条与公告排版有关的样式，不引用任何外部资源。</summary>
    private const string PublicHead =
        "<style>" +
        ".nt-head{display:flex;gap:8px;align-items:center;flex-wrap:wrap}" +
        ".nt-body{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.7;margin-top:10px;" +
        "padding-top:10px;border-top:1px solid #eaeef2}" +
        "</style>";

    /// <summary>
    /// GET /notice —— 服务端直出的公开公告页（不依赖 JS，也没有任何接口调用）。
    /// 只显示 enabled=true 的公告；标题/正文/时间全部 Shell.Esc 后拼接。
    /// </summary>
    private static string PublicPage(AppCtx app)
    {
        var items = Snapshot(enabledOnly: true);
        var sb = new StringBuilder(8192);

        sb.Append("<div class=\"card\">\n");
        sb.Append("  <h1>公告</h1>\n");
        sb.Append("  <p class=\"muted small\">本页公开访问、无需登录，只展示已启用的公告。"
                + "公告内容为纯文本，保留原有换行，不包含任何脚本、链接或样式。</p>\n");
        sb.Append("</div>\n");

        if (items.Count == 0)
        {
            sb.Append("<div class=\"card\">\n  <div class=\"empty\">暂无公告</div>\n</div>\n");
            return Shell.Custom("公告", "XYL", PublicNav, sb.ToString(), PublicHead);
        }

        foreach (var notice in items)
        {
            sb.Append("<div class=\"card\">\n");
            sb.Append("  <div class=\"nt-head\">");
            sb.Append("<span class=\"badge ").Append(LevelClass(notice.Level)).Append("\">")
              .Append(Shell.Esc(LevelLabel(notice.Level))).Append("</span>");
            sb.Append("<strong>").Append(Shell.Esc(notice.Title)).Append("</strong>");
            sb.Append("<span class=\"grow\"></span>");
            sb.Append("<span class=\"muted small nowrap\">").Append(Shell.Esc(Shell.Time(notice.CreatedAt)))
              .Append("</span>");
            sb.Append("</div>\n");
            if (notice.Body.Length > 0)
            {
                // 正文是纯文本：Esc 后放进 pre-wrap 容器，换行靠 CSS 还原，绝不注入标记
                sb.Append("  <div class=\"nt-body\">").Append(Shell.Esc(notice.Body)).Append("</div>\n");
            }
            sb.Append("</div>\n");
        }

        return Shell.Custom("公告", "XYL", PublicNav, sb.ToString(), PublicHead);
    }

    // ------------------------------ 存储 ------------------------------

    /// <summary>惰性加载（公开入口用）。已加载则直接返回。</summary>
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
    /// 从 notices.json 读取。文件不存在 = 空公告（不报错）。
    /// 读取侧同样做清洗与截断：即便有人手工编辑该文件，异常数据也进不了页面。
    /// </summary>
    private static List<Notice> Load()
    {
        var list = new List<Notice>();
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

                var title = Clip(Clean(ReadString(el, "title"), keepNewlines: false).Trim(), MaxTitleLength);
                if (title.Length == 0) continue; // 没有标题的条目无法展示，直接丢弃

                var body = Clip(Clean(ReadString(el, "body"), keepNewlines: true).Trim(), MaxBodyLength);
                var level = NormalizeLevel(ReadString(el, "level"));
                var enabled = el.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                var createdAt = ReadNumber(el, "createdAt");
                var updatedAt = ReadNumber(el, "updatedAt");
                if (updatedAt <= 0) updatedAt = createdAt;

                list.Add(new Notice(id, title, body, level, enabled, createdAt, updatedAt));
                if (list.Count >= MaxNotices) break; // 手改出来的超额条目，超限部分直接忽略
            }
        }
        catch (Exception ex)
        {
            Log.Error($"notices.json 读取失败（按空公告处理）: {ex.Message}");
            list.Clear();
        }
        SortDescending(list);
        return list;
    }

    /// <summary>
    /// 落盘并替换内存状态。必须已持有 Gate。
    /// 先写 .tmp 再 File.Move(overwrite:true)，避免写到一半断电留下半截 JSON。
    /// 落盘失败时内存状态保持原样（返回 false 由调用方回 500）。
    /// </summary>
    private static bool CommitLocked(List<Notice> next, out string error)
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
            Log.Error($"写入 notices.json 失败: {ex.Message}");
            return false;
        }
        _items = next;
        return true;
    }

    private static string SerializeAll(List<Notice> items)
    {
        var arr = items.Select(n => new
        {
            id = n.Id,
            title = n.Title,
            body = n.Body,
            level = n.Level,
            enabled = n.Enabled,
            createdAt = n.CreatedAt,
            updatedAt = n.UpdatedAt,
        }).ToArray();
        return Json.Serialize(new { version = 1, items = arr });
    }

    /// <summary>当前公告快照（副本，调用方随便改都不会影响内部状态）。</summary>
    private static List<Notice> Snapshot(bool enabledOnly)
    {
        EnsureLoaded();
        lock (Gate)
        {
            return enabledOnly
                ? _items.Where(n => n.Enabled).ToList()
                : new List<Notice>(_items);
        }
    }

    /// <summary>统一排序：创建时间新 → 旧；同一秒内用 id 兜底保证稳定。</summary>
    private static void SortDescending(List<Notice> list) =>
        list.Sort((a, b) =>
        {
            var byTime = b.CreatedAt.CompareTo(a.CreatedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });

    private static string NewId() => "n" + Guid.NewGuid().ToString("N")[..12];

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ------------------------------ 清洗与校验 ------------------------------

    /// <summary>
    /// 纯文本化：\r\n 与 \r 统一成 \n（正文）；\t 换成空格；其余控制字符（含 C1 段）
    /// 与 Unicode Format 类字符（U+200B 零宽空格、U+202E 反向覆盖等）一律剥离 ——
    /// 后者不能执行脚本，但能伪造视觉顺序，公开内容面不该接受。
    /// </summary>
    private static string Clean(string? raw, bool keepNewlines)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r') continue;                       // \r\n 里的 \r 直接丢掉，\n 保留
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
            if (char.IsControl(ch)) continue;               // 其余控制字符一律剥离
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

    /// <summary>级别归一：只认三个值，其余一律按 info（不猜、不做同义词映射）。</summary>
    private static string NormalizeLevel(string? raw)
    {
        var value = (raw ?? "").Trim().ToLowerInvariant();
        return value == LevelWarn || value == LevelMaintenance ? value : LevelInfo;
    }

    /// <summary>级别 → badge 配色：maintenance 用红色（最高优先级的视觉提示）。</summary>
    private static string LevelClass(string level) => level switch
    {
        LevelWarn => "warn",
        LevelMaintenance => "err",
        _ => "info",
    };

    /// <summary>级别 → 中文标签。</summary>
    private static string LevelLabel(string level) => level switch
    {
        LevelWarn => "注意",
        LevelMaintenance => "维护",
        _ => "公告",
    };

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

    // ------------------------------ DTO ------------------------------

    /// <summary>公开 DTO：只含对外可见字段（没有 enabled —— 这里出去的必然都是启用中的）。</summary>
    private static object PublicDto(Notice n) => new
    {
        id = n.Id,
        title = n.Title,
        body = n.Body,
        level = n.Level,
        createdAt = n.CreatedAt,
        updatedAt = n.UpdatedAt,
    };

    /// <summary>管理 DTO：多一个 enabled，便于管理页直接渲染状态列。</summary>
    private static object AdminDto(Notice n) => new
    {
        id = n.Id,
        title = n.Title,
        body = n.Body,
        level = n.Level,
        enabled = n.Enabled,
        createdAt = n.CreatedAt,
        updatedAt = n.UpdatedAt,
    };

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

    // ------------------------------ 管理页骨架 ------------------------------
    // 页面里只有占位符 "-"，真实数字与条目全部由脚本带管理员 Bearer 调接口回填：
    // 未登录时页面源码里看不到任何公告内容。

    private const string Head =
        "<style>" +
        "#f-body{font-family:Consolas,\"Courier New\",monospace;font-size:13px;min-height:130px}" +
        "#rows td.nt-title{overflow-wrap:anywhere}" +
        "#rows td button+button{margin-left:6px}" +
        "</style>";

    private const string Body = """
<div class="card">
  <h1>公告栏</h1>
  <p class="muted small">公告是唯一对所有玩家公开的内容面：正文只接受纯文本（保留换行），服务端转义后直出到
  <span class="mono">/notice</span>；管理页一律 <span class="mono">textContent</span> 渲染，任何 HTML 都按字面文字显示。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">公告总数</div>
      <div class="v" id="nt-total">-</div>
      <div class="sub">含已停用（上限 20 条）</div>
    </div>
    <div class="stat">
      <div class="k">启用中</div>
      <div class="v" id="nt-active">-</div>
      <div class="sub">玩家在 /notice 可见</div>
    </div>
    <div class="stat">
      <div class="k">最近更新</div>
      <div class="v" id="nt-latest" style="font-size:16px">-</div>
      <div class="sub">全部公告里最新的更新时间</div>
    </div>
  </div>
  <p class="muted small mt">标题 ≤ 100 字，正文 ≤ 2000 字，总条数上限 20 条；超出由服务端直接拒绝。</p>
</div>

<div class="card">
  <h2 id="formTitle">新建公告</h2>
  <div class="toolbar">
    <select id="f-level">
      <option value="info" selected>公告（info）</option>
      <option value="warn">注意（warn）</option>
      <option value="maintenance">维护（maintenance）</option>
    </select>
    <input id="f-title" type="text" maxlength="100" placeholder="标题（≤100 字）" autocomplete="off" style="min-width:260px">
    <label class="small" style="margin:0;display:inline-flex;align-items:center;gap:6px;color:#656d76">
      <input id="f-enabled" type="checkbox" checked style="width:auto;min-width:0">启用（玩家可见）
    </label>
  </div>
  <textarea id="f-body" maxlength="2000" placeholder="正文（纯文本，≤2000 字，保留换行）"></textarea>
  <div class="toolbar mt">
    <button id="btnSave" type="button" class="primary">保存</button>
    <button id="btnReset" type="button">清空 / 取消编辑</button>
    <span class="grow"></span>
    <span class="small mono" id="f-count">0 / 2000</span>
  </div>
  <div id="msg" class="msg"></div>
  <div class="small" style="color:var(--muted)">正文按字面文本保存与展示：换行会保留，<b>不会</b>渲染 HTML 或 Markdown。</div>
</div>

<div class="card">
  <h2>全部公告</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th class="nowrap">级别</th><th>标题</th><th class="nowrap">状态</th><th class="nowrap">创建时间</th><th class="right nowrap">操作</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无公告</div>
  <div class="small mt" style="color:var(--muted)">"删除"不可恢复；"停用"后玩家在 /notice 立刻看不到该公告，但记录仍保留在管理页。</div>
</div>
""";

    // ------------------------------ 管理页脚本（ES5，全部 createElement + textContent）------------------------------
    // 全文件不出现 innerHTML：清空表格用 textContent=''，单元格用 createElement+textContent，
    // 所以标题/正文里即使带 <script> 也只是普通文字。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var token = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var wrap = document.getElementById('wrap');
  var rows = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var formTitle = document.getElementById('formTitle');
  var fLevel = document.getElementById('f-level');
  var fTitle = document.getElementById('f-title');
  var fBody = document.getElementById('f-body');
  var fEnabled = document.getElementById('f-enabled');
  var fCount = document.getElementById('f-count');
  var btnSave = document.getElementById('btnSave');
  var btnReset = document.getElementById('btnReset');

  var LEVEL_CLS = {info: 'info', warn: 'warn', maintenance: 'err'};
  var LEVEL_LABEL = {info: '公告', warn: '注意', maintenance: '维护'};

  var items = [];      // 最近一次接口返回：{id,title,body,level,enabled,createdAt,updatedAt}
  var editingId = '';  // 空串 = 新建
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

  function levelCls(lv){ return LEVEL_CLS[lv] || 'info'; }
  function levelLabel(lv){ return LEVEL_LABEL[lv] || String(lv || 'info'); }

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

  function actionBtn(text, act, id, cls){
    var b = document.createElement('button');
    b.type = 'button';
    if (cls) b.className = cls;
    b.textContent = text;
    b.setAttribute('data-act', act);
    b.setAttribute('data-id', id);
    return b;
  }

  /* 一行：级别徽章 / 标题 / 状态 / 创建时间 / 操作（编辑、启用停用、删除） */
  function rowOf(it){
    var tr = document.createElement('tr');

    var tdLevel = cell(tr, '', 'nowrap');
    tdLevel.appendChild(badge(levelCls(it.level), levelLabel(it.level)));

    cell(tr, it.title, 'nt-title');

    var tdState = cell(tr, '', 'nowrap');
    tdState.appendChild(badge(it.enabled ? 'ok' : '', it.enabled ? '启用' : '停用'));

    cell(tr, fmtTime(it.createdAt), 'nowrap mono');

    var tdAct = cell(tr, '', 'right nowrap');
    tdAct.appendChild(actionBtn('编辑', 'edit', it.id, ''));
    tdAct.appendChild(actionBtn(it.enabled ? '停用' : '启用', 'toggle', it.id, ''));
    tdAct.appendChild(actionBtn('删除', 'del', it.id, 'danger'));
    return tr;
  }

  function render(){
    rows.textContent = '';

    var active = 0, latest = 0;
    for (var i = 0; i < items.length; i++) {
      if (items[i].enabled) active++;
      var u = Number(items[i].updatedAt) || 0;
      if (u > latest) latest = u;
    }

    for (var k = 0; k < items.length; k++) rows.appendChild(rowOf(items[k]));

    setText('nt-total', items.length);
    setText('nt-active', active);
    setText('nt-latest', latest ? fmtTime(latest) : '-');

    if (items.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
    }
  }

  function resetForm(){
    editingId = '';
    formTitle.textContent = '新建公告';
    fLevel.value = 'info';
    fTitle.value = '';
    fBody.value = '';
    fEnabled.checked = true;
    setText('f-count', '0 / 2000');
    btnSave.textContent = '保存';
  }

  function fillForm(it){
    editingId = it.id;
    formTitle.textContent = '编辑公告：' + it.id;
    fLevel.value = LEVEL_CLS[it.level] ? it.level : 'info';
    fTitle.value = it.title;
    fBody.value = it.body;
    fEnabled.checked = it.enabled === true;
    setText('f-count', String((it.body || '').length) + ' / 2000');
    btnSave.textContent = '保存修改';
    setMsg('正在编辑 ' + it.id + '（创建于 ' + fmtTime(it.createdAt) + '）');
    fTitle.focus();
  }

  function findItem(id){
    for (var i = 0; i < items.length; i++) {
      if (items[i].id === id) return items[i];
    }
    return null;
  }

  function load(){
    return api('/api/v1/admin/notices').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('加载失败：' + errText(j), 'err'); return; }

      var list = (j.data && j.data.items) ? j.data.items : [];
      items = [];
      for (var i = 0; i < list.length; i++) {
        var it = list[i] || {};
        items.push({
          id: String(it.id || ''),
          title: String(it.title || ''),
          body: String(it.body || ''),
          level: String(it.level || 'info'),
          enabled: it.enabled === true,
          createdAt: Number(it.createdAt) || 0,
          updatedAt: Number(it.updatedAt) || 0
        });
      }
      render();
    });
  }

  function save(){
    if (busy) return;
    if (!token) { setMsg('尚未登录管理台，无法保存', 'err'); return; }

    var title = (fTitle.value || '').replace(/^\s+|\s+$/g, '');
    var body = fBody.value || '';
    if (!title) { setMsg('标题不能为空', 'err'); fTitle.focus(); return; }
    if (title.length > 100) { setMsg('标题最多 100 字（当前 ' + title.length + ' 字）', 'err'); return; }
    if (body.length > 2000) { setMsg('正文最多 2000 字（当前 ' + body.length + ' 字）', 'err'); return; }

    var payload = {title: title, body: body, level: fLevel.value, enabled: fEnabled.checked === true};
    if (editingId) payload.id = editingId;

    var wasEdit = !!editingId;
    busy = true;
    btnSave.disabled = true;
    setMsg('正在保存…');
    api('/api/v1/admin/notices/save', payload).then(function(j){
      busy = false;
      btnSave.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('保存失败：' + errText(j), 'err'); return; }
      var id = (j.data && j.data.id) ? String(j.data.id) : '';
      setMsg((wasEdit ? '已更新公告 ' : '已新建公告 ') + id, 'ok');
      resetForm();
      load();
    });
  }

  function delOne(it){
    if (!it) return;
    if (!token) { setMsg('尚未登录管理台，无法删除', 'err'); return; }
    if (!window.confirm('确认删除公告「' + it.title + '」？\n删除后不可恢复，玩家侧同时消失。')) return;
    setMsg('正在删除…');
    api('/api/v1/admin/notices/delete', {id: it.id}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('删除失败：' + errText(j), 'err'); return; }
      setMsg('已删除公告 ' + it.id, 'ok');
      if (editingId === it.id) resetForm();
      load();
    });
  }

  function toggleOne(it){
    if (!it) return;
    if (!token) { setMsg('尚未登录管理台，无法切换状态', 'err'); return; }
    var next = !it.enabled;
    api('/api/v1/admin/notices/toggle', {id: it.id, enabled: next}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg('切换失败：' + errText(j), 'err'); return; }
      setMsg('公告 ' + it.id + (next ? ' 已启用（玩家可见）' : ' 已停用（玩家不可见）'), 'ok');
      load();
    });
  }

  /* ---------------- 事件绑定 ---------------- */

  fBody.oninput = function(){
    setText('f-count', String((fBody.value || '').length) + ' / 2000');
  };
  btnSave.onclick = save;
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
        var act = t.getAttribute('data-act');
        var it = findItem(t.getAttribute('data-id'));
        if (!it) return;
        if (act === 'edit') fillForm(it);
        else if (act === 'toggle') toggleOne(it);
        else if (act === 'del') delOne(it);
        return;
      }
      t = t.parentNode;
    }
  };

  if (token) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    render();
    wrap.classList.add('hidden');
    empty.classList.remove('hidden');
    empty.textContent = '未登录管理台，无法读取公告列表';
  }
})();
""";
}
