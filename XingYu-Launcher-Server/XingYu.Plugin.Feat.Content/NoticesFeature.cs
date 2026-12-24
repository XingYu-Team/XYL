// NoticesFeature.cs —— 公告栏（notices）：公开公告页 + /api/v1/notice（A 级）+ 管理端增删改。
//
// 页面：GET  /notice                  公开公告页（服务端直出，无 JS 也能看）
//       GET  /admin/notices           管理台：列表 + 新建/编辑表单（模板 notices.html）
// 接口：GET  /api/v1/notice           公开只读，只返回启用中的公告（A 级，免鉴权）
//       GET  /api/v1/admin/notices    管理端全量（含停用）
//       POST /api/v1/admin/notices/save | /delete | /toggle
//
// 存储：notices.json（经 IStore allow-list 读写，原子写由 Store 保证）。格式与旧版一致：
//   {"version":1,"items":[{"id","title","body","level","enabled","createdAt","updatedAt"}]}
//   时间一律 unix 秒；读入后统一按 createdAt 新 → 旧排序；读侧同样清洗与截断（防手改脏数据）。
// 安全边界：正文纯文本（入库剥离控制字符/格式字符、\r 丢弃、\n 保留、\t 换空格）；
//   页面输出全部 HTML 转义；管理页脚本只用 createElement + textContent；长度/条数硬上限沿用旧值。
using System.Globalization;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Content;

internal sealed class NoticesFeature
{
    private const string PublicPagePath = "/notice";
    private const string PublicApiPath = "/api/v1/notice";
    private const string AdminPagePath = "/admin/notices";
    private const string AdminListPath = "/api/v1/admin/notices";
    private const string AdminSavePath = "/api/v1/admin/notices/save";
    private const string AdminDeletePath = "/api/v1/admin/notices/delete";
    private const string AdminTogglePath = "/api/v1/admin/notices/toggle";

    private const string StoreFile = "notices.json";

    private const int MaxTitleLength = 100;
    private const int MaxBodyLength = 2000;
    private const int MaxNotices = 20;
    private const int MaxBodyBytes = 64 * 1024;

    private const string LevelInfo = "info";
    private const string LevelWarn = "warn";
    private const string LevelMaintenance = "maintenance";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly IPluginContext _ctx;
    private readonly IStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private List<Notice> _items = new();
    private bool _loaded;

    internal NoticesFeature(IPluginContext ctx)
    {
        _ctx = ctx;
        _store = ctx.Store;
    }

    /// <summary>一条公告（不可变；修改用 with 生成新对象后整体替换列表）。</summary>
    private sealed record Notice(string Id, string Title, string Body, string Level, bool Enabled, long CreatedAt, long UpdatedAt);

    internal void Register()
    {
        _ctx.Nav("内容与皮肤", AdminPagePath, "公告栏");
        _ctx.Feature("notices", "公告栏", AdminPagePath);

        _ctx.Route("GET", PublicPagePath, PublicPage);
        _ctx.Route("GET", PublicApiPath, PublicApi);

        _ctx.Page(AdminPagePath, "notices");
        _ctx.Route("GET", AdminListPath, AdminList);
        _ctx.Route("POST", AdminSavePath, AdminSave);
        _ctx.Route("POST", AdminDeletePath, AdminDelete);
        _ctx.Route("POST", AdminTogglePath, AdminToggle);
    }

    // ------------------------------ 公开接口（A 级） ------------------------------

    /// <summary>GET /api/v1/notice —— 公开只读，无鉴权；只返回 enabled=true 的公告（新 → 旧）。</summary>
    private async Task PublicApi(ReqCtx req)
    {
        var items = await SnapshotAsync(enabledOnly: true);
        await req.WriteOkAsync(new
        {
            count = items.Count,
            items = items.Select(n => new
            {
                id = n.Id,
                title = n.Title,
                body = n.Body,
                level = n.Level,
                createdAt = n.CreatedAt,
                updatedAt = n.UpdatedAt,
            }).ToArray(),
        });
    }

    // ------------------------------ 管理接口 ------------------------------

    /// <summary>GET /api/v1/admin/notices —— 全量（含停用），按创建时间新 → 旧。</summary>
    private async Task AdminList(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var items = await SnapshotAsync(enabledOnly: false);
        await req.WriteOkAsync(new
        {
            count = items.Count,
            limit = MaxNotices,
            active = items.Count(n => n.Enabled),
            items = items.Select(AdminDto).ToArray(),
        });
    }

    /// <summary>POST /api/v1/admin/notices/save —— 体 {id?,title,body,level,enabled}。校验顺序与旧版一致。</summary>
    private async Task AdminSave(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var root = await ReadJsonObjectAsync(req);
        if (root is null) return;
        var obj = root.Value;

        if (!ContentCommon.TryString(obj, "title", out var rawTitle))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 title");
            return;
        }
        if (!ContentCommon.TryString(obj, "body", out var rawBody))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 body（无正文时传空串）");
            return;
        }

        var title = Clean(rawTitle, keepNewlines: false).Trim();
        if (title.Length == 0)
        {
            await ContentCommon.BadRequestAsync(req, "标题不能为空");
            return;
        }
        if (title.Length > MaxTitleLength)
        {
            await ContentCommon.BadRequestAsync(req, $"标题最多 {MaxTitleLength} 字（当前 {title.Length} 字）");
            return;
        }

        var body = Clean(rawBody, keepNewlines: true).Trim();
        if (body.Length > MaxBodyLength)
        {
            await ContentCommon.BadRequestAsync(req, $"正文最多 {MaxBodyLength} 字（当前 {body.Length} 字）");
            return;
        }

        string level;
        if (ContentCommon.TryString(obj, "level", out var rawLevel))
        {
            level = (rawLevel ?? "").Trim().ToLowerInvariant();
            if (level != LevelInfo && level != LevelWarn && level != LevelMaintenance)
            {
                await ContentCommon.BadRequestAsync(req, "level 只能是 info / warn / maintenance");
                return;
            }
        }
        else
        {
            level = LevelInfo;
        }

        var enabled = true;
        if (obj.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabled = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabled = false;
            else
            {
                await ContentCommon.BadRequestAsync(req, "enabled 必须是布尔值");
                return;
            }
        }

        var id = ContentCommon.TryString(obj, "id", out var rawId) ? (rawId ?? "").Trim() : "";
        if (id.Length > 64)
        {
            await ContentCommon.BadRequestAsync(req, "id 过长");
            return;
        }

        var now = ContentCommon.Now();
        Notice saved = null;
        var failCode = "";
        var failMessage = "";

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedLockedAsync();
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
                    var created = new Notice(ContentCommon.NewNoticeId(), title, body, level, enabled, now, now);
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

            if (failCode.Length == 0)
            {
                var (commitOk, storeError) = await CommitLockedAsync(next);
                if (!commitOk)
                {
                    failCode = "STORE_FAILED";
                    failMessage = $"公告写入失败: {storeError}";
                    saved = null;
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (failCode.Length > 0)
        {
            var status = failCode == "NOT_FOUND" ? 404 : (failCode == "LIMIT_REACHED" ? 400 : 500);
            await req.WriteErrorAsync(failCode, failMessage, status);
            return;
        }

        // 审计只记 id 与动作，绝不把标题/正文写进日志（防换行注入日志）
        _ctx.Log?.Info($"管理台保存公告: {saved!.Id}（{(id.Length == 0 ? "新建" : "更新")}，enabled={saved.Enabled}）");
        await req.WriteOkAsync(AdminDto(saved));
    }

    /// <summary>POST /api/v1/admin/notices/delete —— 体 {id}。不存在 404，成功 {deleted:true}。</summary>
    private async Task AdminDelete(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var root = await ReadJsonObjectAsync(req);
        if (root is null) return;
        var obj = root.Value;

        if (!ContentCommon.TryString(obj, "id", out var rawId) || (rawId ?? "").Trim().Length == 0)
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 id");
            return;
        }
        var id = (rawId ?? string.Empty).Trim();

        var failCode = "";
        var failMessage = "";

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedLockedAsync();
            var next = _items.Where(n => !string.Equals(n.Id, id, StringComparison.Ordinal)).ToList();
            if (next.Count == _items.Count)
            {
                failCode = "NOT_FOUND";
                failMessage = $"公告不存在: {id}";
            }
            else
            {
                var (commitOk, storeError) = await CommitLockedAsync(next);
                if (!commitOk)
                {
                    failCode = "STORE_FAILED";
                    failMessage = $"公告写入失败: {storeError}";
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (failCode.Length > 0)
        {
            await req.WriteErrorAsync(failCode, failMessage, failCode == "NOT_FOUND" ? 404 : 500);
            return;
        }

        _ctx.Log?.Info($"管理台删除公告: {id}");
        await req.WriteOkAsync(new { deleted = true });
    }

    /// <summary>POST /api/v1/admin/notices/toggle —— 体 {id,enabled}，返回更新后的对象。</summary>
    private async Task AdminToggle(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var root = await ReadJsonObjectAsync(req);
        if (root is null) return;
        var obj = root.Value;

        if (!ContentCommon.TryString(obj, "id", out var rawId) || (rawId ?? "").Trim().Length == 0)
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 id");
            return;
        }
        var id = (rawId ?? string.Empty).Trim();

        if (!obj.TryGetProperty("enabled", out var enabledEl) ||
            (enabledEl.ValueKind != JsonValueKind.True && enabledEl.ValueKind != JsonValueKind.False))
        {
            await ContentCommon.BadRequestAsync(req, "缺少布尔字段 enabled");
            return;
        }
        var enabled = enabledEl.ValueKind == JsonValueKind.True;
        var now = ContentCommon.Now();

        Notice saved = null;
        var failCode = "";
        var failMessage = "";

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedLockedAsync();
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
                var (commitOk, storeError) = await CommitLockedAsync(next);
                if (commitOk) saved = updated;
                else
                {
                    failCode = "STORE_FAILED";
                    failMessage = $"公告写入失败: {storeError}";
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (failCode.Length > 0)
        {
            await req.WriteErrorAsync(failCode, failMessage, failCode == "NOT_FOUND" ? 404 : 500);
            return;
        }

        _ctx.Log?.Info($"管理台切换公告状态: {id} → enabled={enabled}");
        await req.WriteOkAsync(AdminDto(saved!));
    }

    // ------------------------------ 公开页面 ------------------------------

    /// <summary>GET /notice —— 服务端直出的公开公告页（不依赖 JS，也没有任何接口调用），整页 HTML 由本方法直出。</summary>
    private async Task PublicPage(ReqCtx req)
    {
        var items = await SnapshotAsync(enabledOnly: true);
        var sb = new StringBuilder(8192);

        sb.Append("<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n");
        sb.Append("<title>公告</title>\n");
        sb.Append("<link rel=\"stylesheet\" href=\"/panel/asset/wwwroot/panel.css\">\n");
        sb.Append("<style>.nt-head{display:flex;gap:8px;align-items:center;flex-wrap:wrap}");
        sb.Append(".nt-body{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.7;margin-top:10px;");
        sb.Append("padding-top:10px;border-top:1px solid #eaeef2}</style>\n");
        sb.Append("</head>\n<body>\n");
        sb.Append("<header><span class=\"brand\">XYL</span><nav><a href=\"/notice\" class=\"active\">公告</a>");
        sb.Append("<a href=\"/status\">服务状态</a></nav></header>\n<main>\n");
        sb.Append("<div class=\"card\">\n");
        sb.Append("  <h1>公告</h1>\n");
        sb.Append("  <p class=\"muted small\">本页公开访问、无需登录，只展示已启用的公告。");
        sb.Append("公告内容为纯文本，保留原有换行，不包含任何脚本、链接或样式。</p>\n");
        sb.Append("</div>\n");

        if (items.Count == 0)
        {
            sb.Append("<div class=\"card\">\n  <div class=\"empty\">暂无公告</div>\n</div>\n");
        }
        else
        {
            foreach (var notice in items)
            {
                sb.Append("<div class=\"card\">\n");
                sb.Append("  <div class=\"nt-head\">");
                sb.Append("<span class=\"badge ").Append(LevelClass(notice.Level)).Append("\">")
                  .Append(Esc(LevelLabel(notice.Level))).Append("</span>");
                sb.Append("<strong>").Append(Esc(notice.Title)).Append("</strong>");
                sb.Append("<span class=\"grow\"></span>");
                sb.Append("<span class=\"muted small nowrap\">").Append(Esc(Time(notice.CreatedAt)))
                  .Append("</span>");
                sb.Append("</div>\n");
                if (notice.Body.Length > 0)
                {
                    // 正文是纯文本：转义后放进 pre-wrap 容器，换行靠 CSS 还原，绝不注入标记
                    sb.Append("  <div class=\"nt-body\">").Append(Esc(notice.Body)).Append("</div>\n");
                }
                sb.Append("</div>\n");
            }
        }

        sb.Append("</main>\n</body>\n</html>\n");
        await req.WriteHtmlAsync(sb.ToString());
    }

    // ------------------------------ 存储 ------------------------------

    private async Task EnsureLoadedLockedAsync()
    {
        if (_loaded) return;
        _items = await LoadAsync();
        _loaded = true;
    }

    private async Task<List<Notice>> LoadAsync()
    {
        var list = new List<Notice>();
        try
        {
            var text = await _store.ReadTextAsync(StoreFile);
            if (string.IsNullOrWhiteSpace(text)) return list;

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;

                var id = ContentCommon.ReadString(el, "id").Trim();
                if (id.Length == 0 || id.Length > 64) continue;
                if (!seen.Add(id)) continue;

                var title = ContentCommon.Clip(Clean(ContentCommon.ReadString(el, "title"), keepNewlines: false).Trim(), MaxTitleLength);
                if (title.Length == 0) continue; // 没有标题的条目无法展示，直接丢弃

                var body = ContentCommon.Clip(Clean(ContentCommon.ReadString(el, "body"), keepNewlines: true).Trim(), MaxBodyLength);
                var level = NormalizeLevel(ContentCommon.ReadString(el, "level"));
                var enabled = el.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                var createdAt = ContentCommon.ReadNumber(el, "createdAt");
                var updatedAt = ContentCommon.ReadNumber(el, "updatedAt");
                if (updatedAt <= 0) updatedAt = createdAt;

                list.Add(new Notice(id, title, body, level, enabled, createdAt, updatedAt));
                if (list.Count >= MaxNotices) break; // 手改出来的超额条目，超限部分直接忽略
            }
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error($"notices.json 读取失败（按空公告处理）: {ex.Message}");
            list.Clear();
        }
        SortDescending(list);
        return list;
    }

    /// <summary>落盘并替换内存状态（调用方必须已持有 _gate）。落盘失败时内存状态保持原样。</summary>
    private async Task<(bool Ok, string Error)> CommitLockedAsync(List<Notice> next)
    {
        var error = "";
        SortDescending(next);
        try
        {
            var arr = next.Select(n => new
            {
                id = n.Id,
                title = n.Title,
                body = n.Body,
                level = n.Level,
                enabled = n.Enabled,
                createdAt = n.CreatedAt,
                updatedAt = n.UpdatedAt,
            }).ToArray();
            var json = JsonSerializer.Serialize(new { version = 1, items = arr }, JsonOpts);
            await _store.WriteTextAsync(StoreFile, json);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _ctx.Log?.Error($"写入 notices.json 失败: {ex.Message}");
            return (false, error);
        }
        _items = next;
        return (true, "");
    }

    private async Task<List<Notice>> SnapshotAsync(bool enabledOnly)
    {
        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedLockedAsync();
            return enabledOnly
                ? _items.Where(n => n.Enabled).ToList()
                : new List<Notice>(_items);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>统一排序：创建时间新 → 旧；同一秒内用 id 兜底保证稳定。</summary>
    private static void SortDescending(List<Notice> list) =>
        list.Sort((a, b) =>
        {
            var byTime = b.CreatedAt.CompareTo(a.CreatedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });

    // ------------------------------ 清洗与校验 ------------------------------

    /// <summary>纯文本化：\r 丢弃（\n 保留）、\t 换空格、其余控制字符与 Unicode Format 字符一律剥离。</summary>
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

    /// <summary>级别归一：只认三个值，其余一律按 info。</summary>
    private static string NormalizeLevel(string raw)
    {
        var value = (raw ?? "").Trim().ToLowerInvariant();
        return value == LevelWarn || value == LevelMaintenance ? value : LevelInfo;
    }

    /// <summary>级别 → badge 配色：maintenance 用 err（最高优先级的视觉提示）。</summary>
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

    /// <summary>与旧 Shell.Esc 同口径的 HTML 转义。</summary>
    private static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
    }

    /// <summary>unix 秒 → 本地时间串（服务器本地时区），与旧 Shell.Time 一致。</summary>
    private static string Time(long unix) =>
        unix <= 0 ? "-" : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    // ------------------------------ DTO ------------------------------

    /// <summary>公开 DTO：只含对外可见字段（没有 enabled —— 出去的必然都是启用中的）。</summary>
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

    /// <summary>读并解析 JSON 对象请求体；失败时已写好 400 响应，返回 null。</summary>
    private async Task<JsonElement?> ReadJsonObjectAsync(ReqCtx req)
    {
        var body = req.BodyText ?? "";
        if (body.Length > MaxBodyBytes)
        {
            await ContentCommon.BadRequestAsync(req, "请求体超过 64KB 上限");
            return null;
        }
        var obj = ContentCommon.ParseObject(body);
        if (obj is null)
        {
            await ContentCommon.BadRequestAsync(req, "请求体不是合法 JSON 对象");
            return null;
        }
        return obj;
    }
}
