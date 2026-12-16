// FeatureTrash.cs —— 面板功能：删号前自动快照 + 单用户恢复（唯一新增文件，不改任何既有文件）
//
// 背景：删用户是整个面板里**唯一不可恢复**的操作 —— 账号 UUID 由用户名决定并绑定了存档身份，
//       账号一旦从 users.json 里消失，密码哈希与创建时间就真的没了。
//       本功能在删除**发生之前**自动把整份账号库复制一份，并支持把**单个用户**从某份快照里捞回来。
//
// 页面与接口：
//   GET  /admin/trash                     页面（统计 + 快照列表 + 恢复区 + 手动快照）
//   GET  /api/v1/admin/trash              快照清单 {count,totalBytes,items:[{name,bytes,createdAt,userCount}]}
//   POST /api/v1/admin/trash/snapshot     立即手动快照
//   POST /api/v1/admin/trash/users        列出某快照里的用户名（不含哈希）
//   POST /api/v1/admin/trash/restore      从快照恢复单个用户（confirm 必须为 RESTORE）
//   POST /api/v1/admin/trash/delete       删除一份快照文件
//
// 目录：<AppContext.BaseDirectory>/trash/ —— 刻意与 FeatureBackup 的 backups/ 分开，两边各自的
//       保留策略（本功能 50 份、备份功能 30 份）只裁自己的那批，互不误删。
//
// 前置钩子（自动快照）的四条铁律：
//   1) 只按"方法 + 路径"判断，**绝不读请求体**：请求体是一次性流，读走之后后面的
//      Program/FeatureUsers 处理器就读不到 delete 的 confirm 字段了，会直接把正常删除打成 400；
//   2) 永不写响应、永远 return false：本钩子只做"留证据"，不参与放行/拦截决策，
//      哪怕快照失败也必须让删除按原流程继续（fail-open）；
//   3) 只读 Authorization 头做一次廉价的管理员判定，跳过注定被 401 的无关请求，
//      免得有人刷这两个路径把 50 份快照额度冲掉；判断不了就照常快照（宁多存一份）；
//   4) 整段 try/catch：框架虽然会 catch 钩子异常，但那会打 ERROR 且状态不明，
//      自己兜住并记清楚"本次删除没有快照"更有用。
//
// 安全约定：
//   1) 所有接口第一行 Program.RequireAdmin；页面 HTML 不含任何账号数据；
//   2) 所有涉及文件名的入口过同一个白名单 ^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$
//      + 字符级排除 + Path.GetFullPath 父目录比对，双重防路径穿越；
//   3) 恢复只做"合并写回"：不覆盖同名账号、不整体替换账号库，写回前自检结构；
//   4) 页面动态文本一律 Shell.Esc / textContent，前端不拼 innerHTML。
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Xyl;

/// <summary>删号快照与单用户恢复（反射装配，无参构造）。</summary>
internal sealed class FeatureTrash : IFeature
{
    private const string PagePath = "/admin/trash";
    private const string ApiPath = "/api/v1/admin/trash";
    private const string SnapshotPath = "/api/v1/admin/trash/snapshot";
    private const string UsersPath = "/api/v1/admin/trash/users";
    private const string RestorePath = "/api/v1/admin/trash/restore";
    private const string DeletePath = "/api/v1/admin/trash/delete";

    /// <summary>钩子关心的两个会被删号的路径（batch 可能是 kick，仍先快照，宁可多存一份）。</summary>
    private const string UsersDeletePath = "/api/v1/admin/users/delete";
    private const string UsersBatchPath = "/api/v1/admin/users/batch";

    /// <summary>恢复操作的确认字面量（大小写敏感，必须手打）。</summary>
    private const string ConfirmWord = "RESTORE";

    /// <summary>快照保留上限：超出后删最旧的。</summary>
    private const int MaxSnapshots = 50;

    /// <summary>单个快照的解析上限：超过就不解析（只显示大小），避免把大文件读进内存。</summary>
    private const long MaxSnapshotBytes = 8L * 1024 * 1024;

    /// <summary>
    /// 快照文件名严格白名单：
    ///   users-yyyyMMdd-HHmmss.json       —— 首次快照
    ///   users-yyyyMMdd-HHmmss-2.json     —— 同一秒内的第 2、3… 次快照
    /// </summary>
    private static readonly Regex SnapshotNamePattern =
        new(@"^users-[0-9]{8}-[0-9]{6}(-[0-9]+)?\.json$", RegexOptions.CultureInvariant);

    /// <summary>路径分隔与 Windows 非法文件名字符；出现任何一个都直接拒绝。</summary>
    private static readonly char[] BadNameChars = ['/', '\\', ':', '"', '<', '>', '|', '?', '*'];

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public string Id => "trash";

    public string Title => "删号快照";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("删号快照", PagePath, Body, Head, Script));
        r.Get(ApiPath, ApiState);
        r.Post(SnapshotPath, ApiSnapshot);
        r.Post(UsersPath, ApiUsers);
        r.Post(RestorePath, ApiRestore);
        r.Post(DeletePath, ApiDelete);

        // 前置钩子：删号前自动留一份快照。永不短路、永不读 body。
        r.Pre(Hook);
    }

    // ------------------------------ 前置钩子 ------------------------------

    /// <summary>
    /// 删号前自动快照。返回 true 表示"已写完响应"——本功能永远返回 false。
    /// 注意这里刻意不是 async：不 await 任何东西，也就不存在"顺手读一下 body"的机会。
    /// </summary>
    private static Task<bool> Hook(HttpContext ctx, AppCtx app)
    {
        try
        {
            // 1) 只看方法与路径，别的一概不碰（在判断之前不要读 ctx.Request.Body）
            if (!string.Equals(ctx.Request.Method, "POST", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(false);

            var path = (ctx.Request.Path.Value ?? "").TrimEnd('/');
            if (!string.Equals(path, UsersDeletePath, StringComparison.Ordinal)
                && !string.Equals(path, UsersBatchPath, StringComparison.Ordinal))
                return Task.FromResult(false);

            // 2) 只给"确实带有效管理员令牌"的请求留快照。
            //    未授权的删除请求本来就会在处理器里被 RequireAdmin 401 掉、不会真的删号；
            //    若不加这道闸，任何人反复 POST 这两个路径就能用无意义快照把 50 份额度冲掉。
            //    只读 Authorization 头（不碰请求体）；判断失败时按"未知"处理 → 照常快照，宁多存一份。
            var token = Resp.Bearer(ctx);
            var notAdmin = token is null;
            if (!notAdmin)
            {
                try
                {
                    notAdmin = !app.Admin.Validate(token!);
                }
                catch
                {
                    notAdmin = false;
                }
            }
            if (notAdmin) return Task.FromResult(false);

            // 3) 只做这一件事：复制整份 users.json。失败只 WARN，绝不阻止删除。
            var name = TrySnapshot(app, out var bytes, out var pruned, out var error);
            if (name is null)
            {
                Log.Warn($"删号前自动快照失败（本次删除没有快照，删除流程照常继续）：{error}");
            }
            else
            {
                var extra = pruned > 0 ? $"，已清理 {pruned} 个最旧快照" : "";
                Log.Info($"删号前自动快照: {name}（{bytes} 字节）{extra}");
            }
        }
        catch (Exception ex)
        {
            // 兜底：快照自身出任何问题都不能连带影响删号
            Log.Warn($"删号前自动快照钩子异常（本次删除没有快照）：{ex.Message}");
        }
        return Task.FromResult(false);
    }

    // ------------------------------ 目录与文件名 ------------------------------

    /// <summary>快照目录（绝对路径，仅服务端内部使用，绝不出现在响应里）。</summary>
    private static string TrashDir => Path.Combine(AppContext.BaseDirectory, "trash");

    /// <summary>
    /// 文件名白名单：字符级排除 + 正则锚定整串 + GetFullPath 父目录比对。
    /// 这样 "..%2f.." 之类的编码串、绝对路径、多余扩展名都落不到目录外。
    /// </summary>
    private static bool IsSafeName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Length > 64) return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(BadNameChars) >= 0) return false;
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i])) return false;
        }
        return SnapshotNamePattern.IsMatch(name);
    }

    /// <summary>把白名单文件名解析成 trash/ 下的绝对路径；不合法或越界返回 false。</summary>
    private static bool TryResolve(string? rawName, out string fullPath)
    {
        fullPath = "";
        if (rawName is null) return false;
        var name = rawName.Trim();
        if (!IsSafeName(name)) return false;

        var dir = Path.GetFullPath(TrashDir);
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(dir, name));
        }
        catch
        {
            return false;   // 非法路径字符 / 过长
        }
        var parent = Path.GetDirectoryName(candidate);
        if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFileName(candidate), name, StringComparison.Ordinal)) return false;
        fullPath = candidate;
        return true;
    }

    // ------------------------------ 快照清单 ------------------------------

    /// <summary>一条快照；UserCount = -1 表示解析失败/过大，页面显示 "-"。</summary>
    private sealed record SnapshotEntry(string Name, long Bytes, long CreatedAt, int UserCount);

    /// <summary>列出 trash/ 下符合命名规则的快照（新 → 旧）。withCounts=false 时跳过 JSON 解析。</summary>
    private static List<SnapshotEntry> ListSnapshots(bool withCounts)
    {
        var list = new List<SnapshotEntry>();
        var dir = TrashDir;
        try
        {
            if (!Directory.Exists(dir)) return list;
            foreach (var path in Directory.EnumerateFiles(dir, "users-*.json"))
            {
                var name = Path.GetFileName(path) ?? "";
                if (!SnapshotNamePattern.IsMatch(name)) continue;   // 目录里放的其他文件一律忽略
                long bytes;
                long created;
                try
                {
                    var fi = new FileInfo(path);
                    bytes = fi.Length;
                    created = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                }
                catch
                {
                    continue;   // 列目录期间被删/被占用，跳过即可
                }
                var count = withCounts ? CountUsers(path, bytes) : -1;
                list.Add(new SnapshotEntry(name, bytes, created, count));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取快照目录失败: {ex.Message}");
            return list;
        }
        // 先按时间（相同则按名字）倒序：最新的排最前，裁剪时从尾部删
        list.Sort((a, b) =>
        {
            var c = b.CreatedAt.CompareTo(a.CreatedAt);
            return c != 0 ? c : string.CompareOrdinal(b.Name, a.Name);
        });
        return list;
    }

    /// <summary>数一份快照里的账号数；读不出/结构不对/过大都返回 -1。</summary>
    private static int CountUsers(string path, long bytes)
    {
        if (bytes > MaxSnapshotBytes) return -1;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return -1;
            if (!doc.RootElement.TryGetProperty("users", out var users)) return -1;
            if (users.ValueKind != JsonValueKind.Object) return -1;
            var n = 0;
            foreach (var u in users.EnumerateObject())
            {
                if (u.Value.ValueKind == JsonValueKind.Object) n++;
            }
            return n;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------ 快照 / 清理 ------------------------------

    /// <summary>
    /// 把当前 users.json 整份复制进 trash/，成功后执行保留策略。
    /// 成功返回文件名；失败返回 null 并给出可直接展示的中文原因。
    /// </summary>
    private static string? TrySnapshot(AppCtx app, out long bytes, out int pruned, out string error)
    {
        bytes = 0;
        pruned = 0;
        error = "";

        var live = app.Accounts.FilePath;
        if (!File.Exists(live))
        {
            error = "账号库文件不存在（服务尚未落盘任何账号），无需快照";
            return null;
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(live);
        }
        catch (Exception ex)
        {
            error = "读取账号库失败：" + ex.Message;
            return null;
        }

        var dir = TrashDir;
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            error = "无法创建快照目录：" + ex.Message;
            return null;
        }

        // 同一秒内重复快照：主名被占用就加 -2 / -3 … 后缀（格式仍符合白名单）
        var baseName = "users-" +
                       DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string? name = null;
        var candidate = baseName + ".json";
        if (!File.Exists(Path.Combine(dir, candidate)))
        {
            name = candidate;
        }
        else
        {
            for (var i = 2; i <= 99; i++)
            {
                candidate = baseName + "-" + i.ToString(CultureInfo.InvariantCulture) + ".json";
                if (!File.Exists(Path.Combine(dir, candidate)))
                {
                    name = candidate;
                    break;
                }
            }
        }
        if (name is null)
        {
            error = "无法分配快照文件名（同一秒内快照过于频繁）";
            return null;
        }

        var dest = Path.Combine(dir, name);
        try
        {
            var tmp = dest + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (Exception ex)
        {
            error = "写入快照文件失败：" + ex.Message;
            return null;
        }

        bytes = data.LongLength;
        pruned = PruneOldSnapshots();   // 只在创建成功之后清理，失败不误删历史
        return name;
    }

    /// <summary>保留策略：只留最新 MaxSnapshots 份，返回实际删除数量（只删本目录里匹配的）。</summary>
    private static int PruneOldSnapshots()
    {
        var list = ListSnapshots(false);
        if (list.Count <= MaxSnapshots) return 0;

        var removed = 0;
        foreach (var old in list.Skip(MaxSnapshots))
        {
            try
            {
                File.Delete(Path.Combine(TrashDir, old.Name));
                removed++;
            }
            catch (Exception ex)
            {
                Log.Warn($"清理旧快照失败 {old.Name}: {ex.Message}");
            }
        }
        if (removed > 0)
            Log.Info($"快照保留策略：超出 {MaxSnapshots} 份上限，已删除最旧的 {removed} 份");
        return removed;
    }

    // ------------------------------ 快照读取 ------------------------------

    /// <summary>快照里的一条账号记录（只读 salt/hash，绝不回显给前端）。</summary>
    private sealed record SnapshotUser(string Salt, string Hash, long CreatedAt);

    /// <summary>读一份快照并解析成用户名 → 记录。结构不合法返回 false。</summary>
    private static bool TryReadSnapshot(string path, out Dictionary<string, SnapshotUser> users,
        out string error)
    {
        users = new Dictionary<string, SnapshotUser>(StringComparer.Ordinal);
        error = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "快照文件不存在";
                return false;
            }
            if (info.Length > MaxSnapshotBytes)
            {
                error = $"快照文件过大（{info.Length} 字节，上限 {MaxSnapshotBytes} 字节）";
                return false;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "根节点必须是 JSON 对象";
                return false;
            }
            if (!doc.RootElement.TryGetProperty("users", out var node) ||
                node.ValueKind != JsonValueKind.Object)
            {
                error = "缺少 users 对象";
                return false;
            }

            foreach (var u in node.EnumerateObject())
            {
                if (u.Value.ValueKind != JsonValueKind.Object) continue;
                var salt = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString() ?? ""
                    : "";
                var hash = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String
                    ? h.GetString() ?? ""
                    : "";
                long createdAt = u.Value.TryGetProperty("createdAt", out var c) &&
                                 c.ValueKind == JsonValueKind.Number
                    ? c.GetInt64()
                    : 0;
                users[u.Name] = new SnapshotUser(salt, hash, createdAt);
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = "不是合法 JSON（" + ex.Message + "）";
            return false;
        }
        catch (Exception ex)
        {
            error = "读取快照失败：" + ex.Message;
            return false;
        }
    }

    // ------------------------------ 恢复：合并与写回 ------------------------------

    /// <summary>
    /// 把一条账号记录合并进当前账号库文本，输出新的账号库全文。
    /// 只"加一个用户"，不动任何现有记录（其余条目按 GetRawText 原样搬运，字段不丢失）。
    /// 输出前自检：整串能被解析、含 users 对象、目标用户已就位。
    /// </summary>
    private static bool TryMergeUser(string liveText, string username, SnapshotUser acc,
        out string merged, out string error)
    {
        merged = "";
        error = "";

        var sb = new StringBuilder("{\"version\":1,\"users\":{");
        var first = true;

        if (liveText.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(liveText);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "当前账号库根节点不是 JSON 对象";
                    return false;
                }
                if (doc.RootElement.TryGetProperty("users", out var node))
                {
                    if (node.ValueKind != JsonValueKind.Object)
                    {
                        error = "当前账号库的 users 不是 JSON 对象";
                        return false;
                    }
                    foreach (var u in node.EnumerateObject())
                    {
                        // 防御性跳过同名（理论上调用方已保证不存在）
                        if (string.Equals(u.Name, username, StringComparison.Ordinal)) continue;
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(Json.Serialize(u.Name)).Append(':').Append(u.Value.GetRawText());
                    }
                }
            }
            catch (JsonException ex)
            {
                error = "当前账号库不是合法 JSON（" + ex.Message + "）";
                return false;
            }
        }

        if (!first) sb.Append(',');
        sb.Append(Json.Serialize(username))
          .Append(":{\"salt\":").Append(Json.Serialize(acc.Salt))
          .Append(",\"hash\":").Append(Json.Serialize(acc.Hash))
          .Append(",\"createdAt\":").Append(acc.CreatedAt)
          // 三个右花括号：关闭该用户对象、关闭 users 对象、关闭根对象
          .Append("}}}");

        var text = sb.ToString();

        // 写回前的最后一道自检：结构必须仍是 {"version":1,"users":{...}} 且目标用户在内
        try
        {
            using var check = JsonDocument.Parse(text);
            if (check.RootElement.ValueKind != JsonValueKind.Object ||
                !check.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object ||
                !users.TryGetProperty(username, out var me) ||
                me.ValueKind != JsonValueKind.Object)
            {
                error = "合并结果自检失败（结构不符合账号库格式）";
                return false;
            }
        }
        catch (JsonException)
        {
            error = "合并结果不是合法 JSON";
            return false;
        }

        merged = text;
        return true;
    }

    /// <summary>
    /// 原子写：先写临时文件再 rename 覆盖，避免中途失败留下半截文件。
    /// 临时文件名刻意与 Accounts.Save 的 "users.json.tmp" 区分开，
    /// 免得两个写者同时用同一个临时名把对方的半成品 rename 走。
    /// </summary>
    private static void WriteAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".restore-tmp";
        File.WriteAllText(tmp, text, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/trash —— 快照清单与统计。</summary>
    private static async Task ApiState(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var items = ListSnapshots(true);
        long totalBytes = 0;
        foreach (var s in items) totalBytes += s.Bytes;

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            count = items.Count,
            totalBytes,
            items = items.Select(s => new
            {
                name = s.Name,
                bytes = s.Bytes,
                createdAt = s.CreatedAt,
                userCount = s.UserCount,
            }),
        }));
    }

    /// <summary>POST /api/v1/admin/trash/snapshot —— 立即手动快照（不等钩子）。</summary>
    private static async Task ApiSnapshot(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var name = TrySnapshot(app, out var bytes, out var pruned, out var error);
        if (name is null)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", error));
            return;
        }

        Log.Info($"管理台手动创建删号快照: {name}（{bytes} 字节）");
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            created = true,
            name,
            bytes,
            pruned,
        }));
    }

    /// <summary>POST /api/v1/admin/trash/users —— 体 {"name":"users-20261216-203600.json"}。</summary>
    private static async Task ApiUsers(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "name", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 name");
            return;
        }
        if (!TryResolve(rawName, out var path))
        {
            await BadRequest(ctx, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "快照不存在：" + Path.GetFileName(path)));
            return;
        }

        // 只回用户名，salt/hash 一律不出这个进程
        if (!TryReadSnapshot(path, out var users, out var error))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "快照无法解析：" + error));
            return;
        }

        var names = users.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            name = Path.GetFileName(path),
            users = names,
        }));
    }

    /// <summary>
    /// POST /api/v1/admin/trash/restore
    /// 体：{"name":"users-20261216-203600.json","username":"Steve","confirm":"RESTORE"}
    /// 流程：确认串 → 文件名白名单 → 读快照 → 校验目标用户 → 判重（不覆盖现有账号）
    ///       → 与当前 users.json 合并 → 原子写回 → ReloadFromDisk。
    /// </summary>
    private static async Task ApiRestore(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "恢复操作必须传 {\"confirm\":\"RESTORE\"}（大小写敏感）"));
            return;
        }

        if (!Program.TryString(root, "name", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 name");
            return;
        }
        if (!Program.TryString(root, "username", out var rawUser))
        {
            await BadRequest(ctx, "缺少字符串字段 username");
            return;
        }

        if (!TryResolve(rawName, out var path))
        {
            await BadRequest(ctx, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "快照不存在：" + Path.GetFileName(path)));
            return;
        }

        // 1) 快照必须能解析成合法账号库
        if (!TryReadSnapshot(path, out var users, out var parseError))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "快照不是合法账号库：" + parseError));
            return;
        }

        // 2) 目标用户名合法且确实在这份快照里
        var username = rawUser.Trim();
        if (!Accounts.IsValidUsername(username))
        {
            await Resp.Json(ctx, 400,
                Json.Error("BAD_REQUEST", "用户名需为 3-16 位，仅允许字母、数字和下划线"));
            return;
        }
        if (!users.TryGetValue(username, out var acc))
        {
            await Resp.Json(ctx, 404,
                Json.Error("NOT_FOUND", $"该快照里没有用户：{username}"));
            return;
        }

        // 3) 记录本身必须完整（salt/hash 非空字符串）
        if (string.IsNullOrWhiteSpace(acc.Salt) || string.IsNullOrWhiteSpace(acc.Hash))
        {
            await Resp.Json(ctx, 400,
                Json.Error("BAD_REQUEST", $"快照中该用户的记录不完整（salt/hash 缺失）：{username}"));
            return;
        }

        // 4) 绝不覆盖现有账号
        if (app.Accounts.UserExists(username))
        {
            await Resp.Json(ctx, 400,
                Json.Error("ALREADY_EXISTS", $"当前账号库已存在同名用户 {username}，不覆盖现有账号"));
            return;
        }

        // 5) 与当前账号库合并（只加一条，不动其他记录）
        var live = app.Accounts.FilePath;
        string liveText = "";
        try
        {
            if (File.Exists(live)) liveText = File.ReadAllText(live);
        }
        catch (Exception ex)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "读取当前账号库失败：" + ex.Message));
            return;
        }

        if (!TryMergeUser(liveText, username, acc, out var merged, out var mergeError))
        {
            await Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", "合并失败：" + mergeError));
            return;
        }

        try
        {
            WriteAtomic(live, merged);
        }
        catch (Exception ex)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "写入账号库失败：" + ex.Message));
            return;
        }

        // 6) 让内核重新加载（会清空全部用户令牌，管理员令牌不受影响）
        app.Accounts.ReloadFromDisk();
        Log.Warn($"管理台从删号快照恢复了用户 {username}（快照 {Path.GetFileName(path)}）；" +
                 "全部用户令牌已失效");

        await Resp.Json(ctx, 200, Json.Ok(new
        {
            restored = true,
            username,
            name = Path.GetFileName(path),
        }));
    }

    /// <summary>POST /api/v1/admin/trash/delete —— 体 {"name":"users-20261216-203600.json"}。</summary>
    private static async Task ApiDelete(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var (ok, root) = await ReadJsonObject(ctx);
        if (!ok) return;

        if (!Program.TryString(root, "name", out var rawName))
        {
            await BadRequest(ctx, "缺少字符串字段 name");
            return;
        }
        if (!TryResolve(rawName, out var path))
        {
            await BadRequest(ctx, "文件名非法：只允许 users-<yyyyMMdd-HHmmss>.json");
            return;
        }
        if (!File.Exists(path))
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", "快照不存在：" + Path.GetFileName(path)));
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "删除快照失败：" + ex.Message));
            return;
        }

        Log.Info($"管理台删除删号快照: {Path.GetFileName(path)}");
        await Resp.Json(ctx, 200, Json.Ok(new { deleted = true }));
    }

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

    // ------------------------------ 页面骨架 ------------------------------
    // 注意：这里只有占位符 "-"，所有真实数字与条目都由脚本经鉴权接口取回后写入。

    private const string Head =
        "<style>" +
        "#selSnapshot{min-width:260px}" +
        "#inpUser{width:170px}" +
        "#rows .fn{overflow-wrap:anywhere}" +
        "#viewerUsers{display:flex;flex-wrap:wrap;gap:6px}" +
        "#viewerUsers button{font-size:12px}" +
        "</style>";

    private const string Body = """
<div class="card">
  <h1>删号快照与单用户恢复</h1>
  <p class="muted small">删除用户是面板里唯一不可恢复的操作。本功能会在删除发生之前，把整份
    <span class="mono">users.json</span> 复制到服务端程序目录下的 <span class="mono">trash/</span>，
    文件名形如 <span class="mono">users-20261216-203600.json</span>；最多保留 50 份，超出时删除最旧的。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">快照份数</div>
      <div class="v" id="s-count">-</div>
      <div class="sub">trash/ 下的快照（上限 50）</div>
    </div>
    <div class="stat">
      <div class="k">总占用</div>
      <div class="v" id="s-bytes">-</div>
      <div class="sub">全部快照文件字节合计</div>
    </div>
    <div class="stat">
      <div class="k">最近快照时间</div>
      <div class="v" id="s-last">-</div>
      <div class="sub">服务器本地时区</div>
    </div>
    <div class="stat">
      <div class="k">当前账号数</div>
      <div class="v" id="s-users">-</div>
      <div class="sub">内存中的账号库</div>
    </div>
  </div>
</div>

<div class="card">
  <h2>手动快照</h2>
  <div class="toolbar">
    <button id="btnSnapshot" type="button" class="primary">立即手动快照</button>
    <button id="btnRefresh" type="button">刷新</button>
    <span class="grow"></span>
    <span class="small muted" id="hookInfo">删号（含批量）前会自动快照，无需手动操作</span>
  </div>
  <div id="msg" class="msg"></div>
  <p class="muted small mt">自动快照挂在前置钩子上：<span class="mono">POST /api/v1/admin/users/delete</span> 与
    <span class="mono">POST /api/v1/admin/users/batch</span> 都会先留一份。
    钩子只复制文件、不读请求体、不写响应：快照失败时删除仍会照常进行（并记 WARN「本次删除没有快照」）。</p>
</div>

<div class="card">
  <h2>快照列表</h2>
  <div class="table-wrap" id="wrap">
    <table class="zebra">
      <thead><tr><th>文件名</th><th>大小</th><th>时间</th><th>账号数</th><th class="right">操作</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="empty hidden" id="empty">暂无快照</div>
  <div class="small mt muted">「查看用户列表」只读该快照里的用户名（不含密码哈希）；
    「删除」只删这一份快照文件，不影响当前账号库。</div>
</div>

<div class="card">
  <h2>从快照恢复单个用户</h2>
  <p class="muted small">选择一份快照、填入用户名，提交时需要手打 <span class="mono">RESTORE</span> 二次确认。</p>
  <div class="kv mt">
    <div class="k">能恢复什么</div>
    <div>账号名、密码哈希（含盐）、创建时间 —— 恢复后<b>用原密码即可登录</b>；UUID 由用户名决定，与删除前一致。</div>
    <div class="k">不能恢复什么</div>
    <div>该用户的令牌（需重新登录）、皮肤、背包、进度等存档数据 —— 它们不在 users.json 里，删号时已随存档一起消失。</div>
    <div class="k">同名冲突</div>
    <div>当前账号库已存在同名用户时<b>拒绝恢复</b>（不覆盖现有账号）。</div>
  </div>
  <div class="toolbar mt">
    <select id="selSnapshot"><option value="">（选择快照）</option></select>
    <input id="inpUser" type="text" placeholder="用户名" autocomplete="off" spellcheck="false">
    <button id="btnRestore" type="button" class="danger">恢复该用户</button>
  </div>
  <div id="restoreMsg" class="msg"></div>
</div>

<div class="card hidden" id="viewerCard">
  <h2>快照内的用户</h2>
  <div class="toolbar">
    <span class="small muted" id="viewerTitle">-</span>
    <span class="grow"></span>
    <button id="btnCloseViewer" type="button">关闭</button>
  </div>
  <div id="viewerUsers" class="mt"></div>
  <div class="small muted mt">点用户名可填入上方的恢复输入框。</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msg = document.getElementById('msg');
  var restoreMsg = document.getElementById('restoreMsg');
  var wrap = document.getElementById('wrap');
  var rowsEl = document.getElementById('rows');
  var empty = document.getElementById('empty');
  var sel = document.getElementById('selSnapshot');
  var inpUser = document.getElementById('inpUser');
  var snBtn = document.getElementById('btnSnapshot');
  var restoreBtn = document.getElementById('btnRestore');
  var viewerCard = document.getElementById('viewerCard');
  var viewerUsers = document.getElementById('viewerUsers');

  var snapshots = [];   // 最近一次接口返回：{name, bytes, createdAt, userCount}

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(el, text, cls){
    el.className = 'msg' + (cls ? ' ' + cls : '');
    el.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text;
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(ts * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  function one(x){ return String(Math.round(x * 10) / 10); }
  function two(x){ return String(Math.round(x * 100) / 100); }

  /* 与 Shell.Bytes 同格式：B / KB / MB / GB */
  function fmtBytes(b){
    var v = Number(b);
    if (!isFinite(v) || v < 0) v = 0;
    if (v < 1024) return v + ' B';
    if (v < 1048576) return one(v / 1024) + ' KB';
    if (v < 1073741824) return one(v / 1048576) + ' MB';
    return two(v / 1073741824) + ' GB';
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg(msg, '管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一请求：401 就地提示并清掉本地令牌；解析失败返回 null */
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
      setMsg(msg, '网络错误：无法连接服务端', 'err');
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

  function actionBtn(td, label, act, name, danger){
    var btn = document.createElement('button');
    btn.type = 'button';
    btn.className = danger ? 'danger' : '';
    btn.textContent = label;
    btn.setAttribute('data-act', act);
    btn.setAttribute('data-name', name);
    td.appendChild(btn);
    td.appendChild(document.createTextNode(' '));
  }

  /* 一行快照：查看用户列表 / 删除，全部走事件委托 */
  function rowOf(s){
    var tr = document.createElement('tr');
    cell(tr, s.name, 'mono fn');
    cell(tr, fmtBytes(s.bytes), 'mono nowrap');
    cell(tr, fmtTime(s.createdAt), 'nowrap');
    cell(tr, s.userCount >= 0 ? String(s.userCount) : '-', 'mono nowrap');
    var td = cell(tr, '', 'right nowrap');
    actionBtn(td, '查看用户列表', 'users', s.name, false);
    actionBtn(td, '删除', 'del', s.name, true);
    return tr;
  }

  function fillSelect(){
    var keep = sel.value;
    while (sel.options.length > 1) sel.removeChild(sel.options[1]);
    for (var i = 0; i < snapshots.length; i++) {
      var o = document.createElement('option');
      o.value = snapshots[i].name;
      o.textContent = snapshots[i].name + '（' +
        (snapshots[i].userCount >= 0 ? snapshots[i].userCount + ' 个账号' : '账号数未知') + '）';
      sel.appendChild(o);
    }
    var still = false;
    for (var j = 0; j < snapshots.length; j++) {
      if (snapshots[j].name === keep) { still = true; break; }
    }
    sel.value = still ? keep : '';
  }

  function render(){
    rowsEl.textContent = '';
    for (var i = 0; i < snapshots.length; i++) rowsEl.appendChild(rowOf(snapshots[i]));
    if (snapshots.length) {
      wrap.classList.remove('hidden');
      empty.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      empty.classList.remove('hidden');
      empty.textContent = '暂无快照：删号前会自动生成，也可用上方「立即手动快照」';
    }
    fillSelect();
  }

  function load(){
    return api('/api/v1/admin/trash').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var list = d.items || [];
      snapshots = [];
      for (var i = 0; i < list.length; i++) {
        snapshots.push({
          name: String(list[i].name || ''),
          bytes: Number(list[i].bytes) || 0,
          createdAt: Number(list[i].createdAt) || 0,
          userCount: (list[i].userCount === null || list[i].userCount === undefined)
            ? -1 : Number(list[i].userCount)
        });
      }

      setText('s-count', String(Number(d.count) || 0));
      setText('s-bytes', fmtBytes(d.totalBytes));
      setText('s-last', snapshots.length ? fmtTime(snapshots[0].createdAt) : '尚无快照');

      render();
      setMsg(msg, '共 ' + snapshots.length + ' 份快照');
    });
  }

  /* 当前账号数单独取自用户列表接口（保持本功能接口面最小，不重复实现统计） */
  function loadUserCount(){
    api('/api/v1/admin/users/list?size=1&page=1').then(function(j){
      if (!j || !j.ok) { setText('s-users', '-'); return; }
      var d = j.data || {};
      setText('s-users', String(Number(d.total) || 0));
    });
  }

  function doSnapshot(){
    if (!atoken) { setMsg(msg, '尚未登录管理台，无法快照', 'err'); return; }
    snBtn.disabled = true;
    setMsg(msg, '正在快照…');
    api('/api/v1/admin/trash/snapshot', {}).then(function(j){
      snBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg(msg, '快照失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var extra = (Number(d.pruned) || 0) > 0 ? ('，已清理 ' + d.pruned + ' 份最旧快照') : '';
      setMsg(msg, '已创建快照 ' + String(d.name || '') + '（' + fmtBytes(d.bytes) + '）' + extra, 'ok');
      load();
    });
  }

  function viewUsers(name){
    if (!atoken) { setMsg(msg, '尚未登录管理台，无法读取快照', 'err'); return; }
    setMsg(msg, '正在读取 ' + name + ' 的用户列表…');
    api('/api/v1/admin/trash/users', {name: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '读取失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var users = d.users || [];
      setText('viewerTitle', String(d.name || name) + ' 里共有 ' + users.length + ' 个用户（只显示用户名）');
      viewerUsers.textContent = '';
      if (!users.length) {
        var none = document.createElement('span');
        none.className = 'muted small';
        none.textContent = '该快照里没有用户';
        viewerUsers.appendChild(none);
      }
      for (var i = 0; i < users.length; i++) {
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'mono';
        b.textContent = String(users[i]);
        b.setAttribute('data-user', String(users[i]));
        b.setAttribute('data-snap', String(d.name || name));
        viewerUsers.appendChild(b);
      }
      viewerCard.classList.remove('hidden');
      setMsg(msg, '已读取 ' + String(d.name || name) + ' 的用户列表', 'ok');
    });
  }

  function doRestore(){
    if (!atoken) { setMsg(restoreMsg, '尚未登录管理台，无法恢复', 'err'); return; }
    var name = sel.value;
    if (!name) { setMsg(restoreMsg, '请先选择一份快照', 'err'); return; }
    var username = String(inpUser.value || '').replace(/^\s+|\s+$/g, '');
    if (!username) { setMsg(restoreMsg, '请先填入要恢复的用户名', 'err'); return; }

    var answer = window.prompt('将从快照 ' + name + ' 恢复用户 ' + username + '。\n' +
      '能恢复：账号名、密码哈希（含盐）、创建时间（用原密码即可登录）。\n' +
      '不能恢复：该用户的令牌、皮肤、背包等存档数据。\n' +
      '当前账号库若已有同名用户则会被拒绝。确认请输入 RESTORE（全大写）：', '');
    if (answer === null) return;
    if (answer !== 'RESTORE') { setMsg(restoreMsg, '未执行恢复：输入不是 RESTORE', 'err'); return; }

    restoreBtn.disabled = true;
    setMsg(restoreMsg, '正在恢复…');
    api('/api/v1/admin/trash/restore',
      {name: name, username: username, confirm: 'RESTORE'}).then(function(j){
      restoreBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg(restoreMsg, '恢复失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      setMsg(restoreMsg, '已从 ' + String(d.name || name) + ' 恢复用户 ' + String(d.username || username) +
        '。全部用户令牌已失效，请让该用户重新登录；管理员令牌不受影响，当前管理台仍可用。', 'ok');
      inpUser.value = '';
      load();
      loadUserCount();
    });
  }

  function delSnapshot(name){
    if (!atoken) { setMsg(msg, '尚未登录管理台，无法删除', 'err'); return; }
    if (!window.confirm('确认删除快照 ' + name + ' ？此操作不可撤销（当前账号库不受影响）。')) return;
    api('/api/v1/admin/trash/delete', {name: name}).then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '删除失败：' + errText(j), 'err'); return; }
      setMsg(msg, '已删除快照 ' + name, 'ok');
      load();
    });
  }

  /* ---------------- 事件绑定 ---------------- */

  snBtn.onclick = doSnapshot;
  document.getElementById('btnRefresh').onclick = function(){ load(); loadUserCount(); };
  restoreBtn.onclick = doRestore;
  document.getElementById('btnCloseViewer').onclick = function(){
    viewerCard.classList.add('hidden');
    viewerUsers.textContent = '';
  };

  /* 快照行内按钮走事件委托：重绘后无需重新绑定 */
  rowsEl.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== rowsEl) {
      if (t.getAttribute) {
        var act = t.getAttribute('data-act');
        if (act) {
          var name = t.getAttribute('data-name') || '';
          if (act === 'users') viewUsers(name);
          else if (act === 'del') delSnapshot(name);
          return;
        }
      }
      t = t.parentNode;
    }
  };

  /* 用户名按钮：填入恢复输入框并顺带选中同一份快照 */
  viewerUsers.onclick = function(ev){
    var t = ev.target || ev.srcElement;
    while (t && t !== viewerUsers) {
      if (t.getAttribute && t.getAttribute('data-user')) {
        inpUser.value = t.getAttribute('data-user');
        var sn = t.getAttribute('data-snap') || '';
        if (sn) sel.value = sn;
        setMsg(restoreMsg, '已填入用户名 ' + inpUser.value + '，请点「恢复该用户」', 'ok');
        return;
      }
      t = t.parentNode;
    }
  };

  if (atoken) {
    load();
    loadUserCount();
  } else {
    setMsg(msg, '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    wrap.classList.add('hidden');
    empty.classList.remove('hidden');
    empty.textContent = '未登录管理台，无法读取快照清单';
  }
})();
""";
}
