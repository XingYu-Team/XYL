// FeatureDoctor.cs —— 面板功能：数据体检（只报告，附可选修复）
//
// 页面：GET  /admin/doctor
// 接口：GET  /api/v1/admin/doctor                    只读体检报告
//       POST /api/v1/admin/doctor/fix-orphan-skins  删除孤儿皮肤（需 confirm:"FIX"）
//
// 为什么需要它：
//   Accounts.Load 对"半坏记录"（缺 salt/hash、非对象）只 Log.Warn 后跳过，不报错；
//   手工编辑或恢复旧库之后，会出现"皮肤指向已删用户""封禁封着不存在的名字"
//   "私信发给不存在的人"这类不一致，而所有既有面板都只显示自己那一摊，从不汇总报错。
//   删号之前，管理员也看不到该号到底被多少处引用。
//
// 安全边界（重要）：
//   1) 默认**只读**：GET 接口只读内存快照与本地文件，不写任何东西；
//   2) 唯一的写操作是"删除孤儿皮肤"，它是独立 POST 接口，必须显式传 confirm:"FIX"，
//      前端还额外弹 confirm() 二次确认；
//   3) 账号库为空时**拒绝执行**孤儿皮肤清理（否则会把全部皮肤当孤儿删掉），
//      与 FeatureSchedule 的 prune-skins 同样的保护思路；
//   4) 删除前逐个复查 Accounts.UserExists，避免与"体检结论→点击修复"之间新建的账号撞车；
//   5) 封禁表的修复接口**刻意不提供**：bans.json 由 BanStore 的内存态绝对拥有，
//      绕过它直接改文件会让内存与磁盘分叉（下一次 TryAdd/TryLift 会把旧状态整体写回），
//      风险高于收益，所以只在报告里给手工修复提示；
//   6) 页面 HTML 里**不含任何业务数据**（只有占位符 "-"），所有数字与条目都由前端带
//      管理员 Bearer 调 /api/v1/admin/doctor 取回 —— 页面本身不鉴权，接口才鉴权。
//
// 与 /admin/schedule 的分工（页面上也写明）：
//   那边是定时任务 "prune-skins"，到点就**直接删**孤儿皮肤，不需要人看着；
//   本功能**只报告**，什么都不自动改，修复仅在管理员显式点击并确认时执行一次。
using System.Diagnostics;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureDoctor : IFeature
{
    private const string PagePath = "/admin/doctor";
    private const string ApiPath = "/api/v1/admin/doctor";
    private const string FixSkinsPath = "/api/v1/admin/doctor/fix-orphan-skins";

    /// <summary>修复动作的确认字面量（大小写敏感）。</summary>
    private const string ConfirmWord = "FIX";

    /// <summary>单个检查项最多列出的条目数，超出只报总数。</summary>
    private const int MaxItemsPerCheck = 10;

    /// <summary>只读解析文件的上限：超过就当"无法解析"，绝不为一个畸形大文件吃掉内存。</summary>
    private const long MaxReadBytes = 16L * 1024 * 1024;

    public string Id => "doctor";

    public string Title => "数据体检";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, app => Shell.Admin("数据体检", PagePath, Body(app), Head, Script));
        r.Get(ApiPath, ApiCheck);
        r.Post(FixSkinsPath, ApiFixOrphanSkins);
    }

    // ------------------------------ 结果模型 ------------------------------

    /// <summary>一个检查项。Severity 取 ok / warn / err；Items 已按上限截断。</summary>
    private sealed record CheckResult(
        string Id, string Title, string Severity, string Detail, int Count, List<string> Items);

    // ------------------------------ 接口：体检 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/doctor —— 全量只读体检。
    /// 八项检查各自独立 try/catch（在各自的收集函数里），单项失败不会让整份报告 500。
    /// </summary>
    private static async Task ApiCheck(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var sw = Stopwatch.StartNew();
        var users = app.Accounts.ListUsers();
        var names = new HashSet<string>(users.Select(u => u.Username), StringComparer.Ordinal);

        var checks = new List<CheckResult>
        {
            CheckOrphanSkins(names),
            CheckOrphanTokens(app, names),
            CheckOrphanBans(names),
            CheckOrphanMessages(names),
            CheckSnapshots(),
            CheckAccountFile(app),
            CheckCacheOrphans(app),
            CheckSkinFiles(),
        };

        var errors = checks.Count(c => c.Severity == "err");
        var warnings = checks.Count(c => c.Severity == "warn");

        var body = Json.Ok(new
        {
            total = errors + warnings,
            errors,
            warnings,
            stats = new
            {
                accounts = app.Accounts.UserCount,
                skins = SafeSkinCount(),
                tokens = app.Accounts.ActiveTokenCount,
            },
            checks = checks.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                severity = c.Severity,
                ok = c.Severity == "ok",
                detail = c.Detail,
                count = c.Count,
                items = c.Items,
            }),
            elapsedMs = sw.ElapsedMilliseconds,
        });
        await Resp.Json(ctx, 200, body);
    }

    // ------------------------------ 检查 1 / 8：皮肤 ------------------------------

    /// <summary>检查 1：孤儿皮肤 —— skins.json 里有、账号库里已没有这个用户名。</summary>
    private static CheckResult CheckOrphanSkins(HashSet<string> names)
    {
        const string id = "orphan-skins";
        const string title = "孤儿皮肤";
        List<SkinEntry> skins;
        try
        {
            skins = SkinStore.List();
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"读取皮肤库失败：{ex.Message}", 0, new List<string>());
        }

        var bad = new List<string>();
        foreach (var s in skins)
        {
            if (names.Contains(s.Username)) continue;
            bad.Add($"{s.Username}（{s.Model}，{Shell.Bytes(s.Bytes)}，更新于 {Shell.Time(s.UpdatedAt)}）");
        }

        var detail = skins.Count == 0
            ? "皮肤库为空，无需检查"
            : $"皮肤 {skins.Count} 个，其中 {bad.Count} 个的用户名已不在账号库。" +
              "这类皮肤不会被任何角色用到，纹理接口也查不到人。定时任务页的 prune-skins 会按期直接删除，本页只报告。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    /// <summary>
    /// 检查 8：皮肤文件缺失 —— skins.json 有条目，但 skins/&lt;uuid&gt;.png 读不到。
    /// 注意：ReadBytesByUuid 会把整张图读进内存（单张上限 256KB），皮肤只有人工上传的那几张，
    /// 逐个读一遍是可接受的代价；也没有别的公开接口能只问"文件在不在"。
    /// </summary>
    private static CheckResult CheckSkinFiles()
    {
        const string id = "skin-files";
        const string title = "皮肤文件缺失";
        List<SkinEntry> skins;
        try
        {
            skins = SkinStore.List();
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"读取皮肤库失败：{ex.Message}", 0, new List<string>());
        }

        var bad = new List<string>();
        foreach (var s in skins)
        {
            byte[]? bytes;
            try
            {
                bytes = SkinStore.ReadBytesByUuid(s.Uuid);
            }
            catch (Exception ex)
            {
                bad.Add($"{s.Username}：读取异常（{ex.Message}）");
                continue;
            }
            if (bytes is null || bytes.Length == 0)
                bad.Add($"{s.Username}（应有 skins/{Accounts.StripDashes(s.Uuid)}.png，{Shell.Bytes(s.Bytes)}）");
        }

        var detail = skins.Count == 0
            ? "皮肤库为空，无需检查"
            : $"皮肤 {skins.Count} 个，其中 {bad.Count} 个的元数据在、PNG 文件缺失或为空（纹理请求会 404）。" +
              "修复方式：让该玩家重新上传皮肤（SkinStore.Set 会重建文件），或删掉这条元数据。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查 2：令牌 ------------------------------

    /// <summary>检查 2：孤儿令牌 —— 内存令牌表的持有人已不在账号库（正常不可能发生）。</summary>
    private static CheckResult CheckOrphanTokens(AppCtx app, HashSet<string> names)
    {
        const string id = "orphan-tokens";
        const string title = "孤儿令牌";
        List<Accounts.TokenView> tokens;
        try
        {
            tokens = app.Accounts.ListTokens();
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"读取令牌表失败：{ex.Message}", 0, new List<string>());
        }

        var bad = new List<string>();
        foreach (var t in tokens)
        {
            if (names.Contains(t.Username)) continue;
            bad.Add($"{t.Username}（签发于 {Shell.Time(t.IssuedAt)}，令牌 {Mask(t.Token)}，uuid {t.Uuid}）");
        }

        // 令牌只在内存里，重启即失效；但它说明删除账号时漏掉了吊销，属于一致性缺陷。
        var detail = tokens.Count == 0
            ? "当前没有活跃令牌"
            : $"活跃令牌 {tokens.Count} 个，其中 {bad.Count} 个的持有者已不在账号库。" +
              "正常情况下删号会连带吊销令牌，出现即说明有路径绕过了 Accounts.DeleteUser；重启进程即可清空。";
        return Make(id, title, bad.Count, "err", detail, bad);
    }

    // ------------------------------ 检查 3：封禁 ------------------------------

    /// <summary>检查 3：封禁指向不存在账号。只读调用 BanStore.Snapshot，不写 bans.json。</summary>
    private static CheckResult CheckOrphanBans(HashSet<string> names)
    {
        const string id = "orphan-bans";
        const string title = "封禁指向不存在账号";
        List<BanStore.BanEntry> bans;
        try
        {
            bans = BanStore.Snapshot(out _);
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"读取封禁表失败：{ex.Message}", 0, new List<string>());
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bad = new List<string>();
        foreach (var b in bans)
        {
            if (names.Contains(b.Username)) continue;
            var remain = b.ExpiresAt <= 0 ? "永久" : $"{Shell.Time(b.ExpiresAt)}（{Shell.Duration(Math.Max(0, b.ExpiresAt - now))}后到期）";
            bad.Add($"{b.Username}（原因：{Clip(b.Reason, 40)}；{remain}）");
        }

        var detail = bans.Count == 0
            ? "封禁表为空"
            : $"封禁 {bans.Count} 条，其中 {bad.Count} 条指向不存在的账号（多半是删号后没解封）。" +
              "本页不提供修复接口：bans.json 由封禁功能的内存态独占，外部直接改文件会让下一次写入把旧状态整体覆盖回去。" +
              "手工修复：在封禁页对同名条目解封后重新封禁目标，或停服后编辑 bans.json 再启动。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查 4：私信 ------------------------------

    /// <summary>
    /// 检查 4：私信指向不存在账号。FeatureMessages 没有公开读接口，这里**只读解析**
    /// messages.json 文件（结构与 FeatureMessages.Load 一致：{"version":1,"items":[...]}）。
    /// 解析失败只标 warn，绝不抛异常。
    /// </summary>
    private static CheckResult CheckOrphanMessages(HashSet<string> names)
    {
        const string id = "orphan-messages";
        const string title = "私信指向不存在账号";
        var path = Path.Combine(AppContext.BaseDirectory, "messages.json");

        var bad = new List<string>();
        var total = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new CheckResult(id, title, "ok", "messages.json 不存在（还没有人收发过私信）", 0,
                    new List<string>());
            }
            if (info.Length > MaxReadBytes)
            {
                return new CheckResult(id, title, "warn",
                    $"messages.json 体积 {Shell.Bytes(info.Length)}，超过 {Shell.Bytes(MaxReadBytes)} 上限，本次跳过解析", 0,
                    new List<string>());
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new CheckResult(id, title, "warn", "messages.json 根节点不是 JSON 对象，无法解析收件人", 0,
                    new List<string>());
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new CheckResult(id, title, "warn", "messages.json 缺少 items 数组，无法解析收件人", 0,
                    new List<string>());

            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                total++;
                var to = el.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.String
                    ? (t.GetString() ?? "").Trim()
                    : "";
                if (to.Length == 0)
                {
                    bad.Add($"第 {total} 条：缺少收件人字段（本功能与私信页在读取时都会丢弃该条）");
                    continue;
                }
                if (names.Contains(to)) continue;
                var title2 = el.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String
                    ? (ti.GetString() ?? "").Trim()
                    : "";
                bad.Add($"第 {total} 条 → {to}（标题：{Clip(title2, 30)}）");
            }
        }
        catch (JsonException ex)
        {
            return new CheckResult(id, title, "warn",
                $"messages.json 不是合法 JSON（{ex.Message}）；私信页读取时会把整份文件当空列表处理", 0,
                new List<string>());
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "warn", $"读取 messages.json 失败：{ex.Message}", 0, new List<string>());
        }

        var detail = total == 0
            ? "messages.json 里没有条目"
            : $"解析到 {total} 条私信，其中 {bad.Count} 条的收件人已不在账号库。" +
              "这些信永远不会被投递成功，收件箱也看不到归属人；可选做法是让私信页清理，或直接从 messages.json 删除。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查 5：快照 / 备份 ------------------------------

    /// <summary>
    /// 检查 5：trash/ 与 backups/ 里无法解析成"合法账号库"的 JSON 文件数。
    /// 合法 = JSON 对象 + 有 users 对象 + 每条记录都有非空 salt/hash（与 Accounts.Load 的判据一致）。
    /// 逐个 try，坏文件只计数不抛。
    /// </summary>
    private static CheckResult CheckSnapshots()
    {
        const string id = "snapshots";
        const string title = "快照 / 备份可用性";
        var dirs = new (string Label, string Path)[]
        {
            ("trash", Path.Combine(AppContext.BaseDirectory, "trash")),
            ("backups", Path.Combine(AppContext.BaseDirectory, "backups")),
        };

        var bad = new List<string>();
        var total = 0;
        foreach (var (label, dir) in dirs)
        {
            string[] files;
            try
            {
                if (!Directory.Exists(dir)) continue;
                files = Directory.GetFiles(dir, "*.json");
            }
            catch (Exception ex)
            {
                bad.Add($"{label}/：目录读取失败（{ex.Message}）");
                continue;
            }

            foreach (var file in files)
            {
                total++;
                var name = Path.GetFileName(file);
                var (ok, error, records, broken) = InspectAccountFile(file);
                if (!ok)
                    bad.Add($"{label}/{name}：{error}");
                else if (broken > 0)
                    bad.Add($"{label}/{name}：{records} 条记录里 {broken} 条缺少 salt/hash");
            }
        }

        var detail = total == 0
            ? "trash/ 与 backups/ 下没有 JSON 文件（还未产生快照或备份）"
            : $"扫描 {total} 份快照/备份，其中 {bad.Count} 份无法当作合法账号库使用。" +
              "这类文件恢复后会让部分账号凭空消失（Accounts.Load 只 Warn 后跳过），恢复前务必先核对。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 检查 6：账号库结构 ------------------------------

    /// <summary>
    /// 检查 6：users.json 解析出的账号数 vs Accounts.UserCount；以及缺失 salt/hash 的记录数。
    /// 两者不一致 = 有记录在加载时被跳过（或有外部进程改过文件）。
    /// </summary>
    private static CheckResult CheckAccountFile(AppCtx app)
    {
        const string id = "account-file";
        const string title = "账号库结构";
        var live = app.Accounts.UserCount;
        var path = app.Accounts.FilePath;

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            var sev = live == 0 ? "ok" : "err";
            var why = live == 0
                ? "users.json 不存在，账号库为空（正常：还没有人登录过）"
                : $"users.json 不存在，但内存里有 {live} 个账号（文件可能被外部移动或删除）";
            return new CheckResult(id, title, sev, why, 0, new List<string>());
        }

        var (ok, error, records, broken) = InspectAccountFile(path);
        if (!ok)
        {
            return new CheckResult(id, title, "err",
                $"users.json 解析失败：{error}。Accounts.Load 遇到这种情况会按空库处理" +
                (live > 0 ? $"（当前内存仍有 {live} 个账号，因为启动后没有重新加载）" : ""),
                0, new List<string>());
        }

        var items = new List<string>();
        var count = broken;
        if (records != live)
        {
            count += Math.Abs(records - live);
            items.Add($"users.json 记录 {records} 条，内存账号 {live} 个，差 {records - live} 条：" +
                      "有记录在加载时被跳过，或文件被外部改动过");
        }
        if (broken > 0)
        {
            items.Add($"缺失 salt/hash 的记录 {broken} 条：这些账号无法登录，需要手工补字段或删除");
        }

        var severity = records != live ? "err" : (broken > 0 ? "warn" : "ok");
        var detail = $"users.json 记录 {records} 条，内存账号 {live} 个，缺失 salt/hash {broken} 条";
        return new CheckResult(id, title, severity, detail, count, items);
    }

    // ------------------------------ 检查 7：版本缓存 ------------------------------

    /// <summary>
    /// 检查 7：缓存孤儿 —— ListCachedVersions 里 Bytes == 0 的条目。
    /// ListCachedVersions 是枚举"现存文件"得到的，所以"文件已不存在"在它这里表现为
    /// FileInfo 取大小失败 → Bytes 保持 0；两类问题共用同一个判据。
    /// </summary>
    private static CheckResult CheckCacheOrphans(AppCtx app)
    {
        const string id = "cache-orphans";
        const string title = "版本缓存空文件";
        List<Meta.CacheEntry> entries;
        try
        {
            entries = app.Meta.ListCachedVersions();
        }
        catch (Exception ex)
        {
            return new CheckResult(id, title, "err", $"读取版本缓存失败：{ex.Message}", 0, new List<string>());
        }

        var bad = new List<string>();
        foreach (var e in entries)
        {
            if (e.Bytes > 0) continue;
            bad.Add($"{e.Id}（0 字节或不可读，缓存于 {Shell.Time(e.MtimeUnix)}）");
        }

        var detail = entries.Count == 0
            ? "没有已缓存的版本元数据"
            : $"已缓存 {entries.Count} 个版本，其中 {bad.Count} 个是 0 字节或不可读。" +
              "这类条目请求时会当作未命中并回源重建，也可以在版本缓存页删掉。";
        return Make(id, title, bad.Count, "warn", detail, bad);
    }

    // ------------------------------ 接口：修复孤儿皮肤 ------------------------------

    /// <summary>
    /// POST /api/v1/admin/doctor/fix-orphan-skins —— 体 {"confirm":"FIX"}。
    /// 只做一件事：删掉"用户名已不在账号库"的皮肤（skins.json 条目 + skins/&lt;uuid&gt;.png）。
    /// 可逆性：皮肤是玩家上传的展示资源，删掉后重新上传即可恢复；不动账号、令牌、封禁、私信。
    /// </summary>
    private static async Task ApiFixOrphanSkins(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象（示例：{\"confirm\":\"FIX\"}）");
            return;
        }
        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
        {
            await BadRequest(ctx, $"缺少确认字段：必须传 {{\"confirm\":\"{ConfirmWord}\"}}（大小写敏感）");
            return;
        }

        var users = app.Accounts.ListUsers();
        if (users.Count == 0)
        {
            // 账号库为空时，"所有皮肤都是孤儿"这个结论是可推导但不可接受的：宁可失败也不动手。
            await BadRequest(ctx, "账号库为空，拒绝执行（否则会把全部皮肤当成孤儿删掉）");
            return;
        }
        var names = new HashSet<string>(users.Select(u => u.Username), StringComparer.Ordinal);

        var deleted = 0;
        var failed = 0;
        var skipped = 0;
        var errors = new List<string>();
        foreach (var s in SkinStore.List())
        {
            if (names.Contains(s.Username)) continue;
            // 复核一次：从体检到点击之间可能刚建好同名账号
            if (app.Accounts.UserExists(s.Username))
            {
                skipped++;
                continue;
            }
            bool ok;
            try
            {
                ok = SkinStore.Delete(s.Username);
            }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < MaxItemsPerCheck) errors.Add($"{s.Username}：{ex.Message}");
                continue;
            }
            if (ok) deleted++;
            else
            {
                failed++;
                if (errors.Count < MaxItemsPerCheck) errors.Add($"{s.Username}：删除失败（条目可能已被并发删除）");
            }
        }

        Log.Info($"数据体检：删除孤儿皮肤 {deleted} 个（失败 {failed}，跳过 {skipped}）");
        await Resp.Json(ctx, 200, Json.Ok(new
        {
            deleted,
            failed,
            skipped,
            errors,
            note = "只删除了用户名不在账号库的皮肤条目与 PNG；账号、令牌、封禁、私信均未改动。" +
                   "玩家重新上传皮肤即可恢复。",
        }));
    }

    // ------------------------------ 只读解析工具 ------------------------------

    /// <summary>
    /// 把一份 JSON 当作"账号库"解析（users.json / trash/*.json / backups/*.json 通用）。
    /// 返回 Records = users 对象里的记录总数，Broken = 缺 salt/hash 或非对象的记录数。
    /// Ok=false 表示这份文件根本不是一个合法账号库（含读取异常）。
    /// </summary>
    private static (bool Ok, string Error, int Records, int Broken) InspectAccountFile(string path)
    {
        var records = 0;
        var broken = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (false, "文件不存在", 0, 0);
            if (info.Length > MaxReadBytes)
                return (false, $"文件过大（{Shell.Bytes(info.Length)}，上限 {Shell.Bytes(MaxReadBytes)}）", 0, 0);
            if (info.Length == 0) return (false, "文件为空", 0, 0);

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, "根节点不是 JSON 对象", 0, 0);
            if (!doc.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object)
                return (false, "缺少 users 对象", 0, 0);

            foreach (var u in users.EnumerateObject())
            {
                records++;
                if (u.Value.ValueKind != JsonValueKind.Object)
                {
                    broken++;
                    continue;
                }
                var salt = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                var hash = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String
                    ? h.GetString()
                    : null;
                if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(hash)) broken++;
            }
            return (true, "", records, broken);
        }
        catch (JsonException ex)
        {
            return (false, "不是合法 JSON（" + ex.Message + "）", records, broken);
        }
        catch (Exception ex)
        {
            return (false, "读取失败：" + ex.Message, records, broken);
        }
    }

    // ------------------------------ 小工具 ------------------------------

    /// <summary>按 Severity 与条目数组装结果；条目超过上限时补一行"还有 N 条"。</summary>
    private static CheckResult Make(string id, string title, int badCount, string severityWhenBad,
        string detail, List<string> allItems)
    {
        var severity = badCount == 0 ? "ok" : severityWhenBad;
        var items = new List<string>();
        for (var i = 0; i < allItems.Count && i < MaxItemsPerCheck; i++) items.Add(allItems[i]);
        if (allItems.Count > MaxItemsPerCheck)
            items.Add($"还有 {allItems.Count - MaxItemsPerCheck} 条未列出");
        return new CheckResult(id, title, severity, detail, badCount, items);
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    /// <summary>皮肤计数：只用于页面统计，读失败按 0 计，不影响体检结论。</summary>
    private static int SafeSkinCount()
    {
        try { return SkinStore.Count; }
        catch { return 0; }
    }

    /// <summary>令牌脱敏：报表里只露前 8 位，够定位是哪条，不够拿来冒用。</summary>
    private static string Mask(string token) =>
        string.IsNullOrEmpty(token) ? "-" : (token.Length <= 8 ? token : token[..8] + "...");

    private static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "...";
    }

    // ------------------------------ 页面样式（只放本页，不改 panel.css） ------------------------------

    private const string Head =
        "<style>" +
        "#checks .check{border-top:1px solid #eaeef2;padding:12px 0}" +
        "#checks .check:first-child{border-top:0;padding-top:0}" +
        "#checks .items{margin:6px 0 0 20px;padding:0;list-style:disc}" +
        "#checks .items li{margin:2px 0;overflow-wrap:anywhere}" +
        "#checks .ctitle{margin-left:8px}" +
        "</style>";

    // ------------------------------ 页面骨架 ------------------------------
    // 这里只有占位符 "-"：所有真实数字与条目都由脚本经鉴权接口取回后写入，
    // 因此页面源码不泄露账号/皮肤/私信清单。

    private static string Body(AppCtx app)
    {
        var usersPath = string.IsNullOrEmpty(app.Accounts.FilePath) ? "(未配置)" : app.Accounts.FilePath;
        var baseDir = AppContext.BaseDirectory;
        return $"""
<div class="card">
  <h1>数据体检</h1>
  <p class="muted small">只检查、不改数据：核对账号库与令牌、皮肤、封禁、私信、快照/备份之间是否自洽。每一项给出「正常 / 警告 / 异常」与涉及的条目。</p>
  <div class="grid">
    <div class="stat"><div class="k">账号数</div><div class="v" id="s-accounts">-</div><div class="sub">账号库已加载的用户</div></div>
    <div class="stat"><div class="k">皮肤数</div><div class="v" id="s-skins">-</div><div class="sub">skins.json 里的条目</div></div>
    <div class="stat"><div class="k">活跃令牌</div><div class="v" id="s-tokens">-</div><div class="sub">内存令牌表（重启清空）</div></div>
    <div class="stat"><div class="k">问题总数</div><div class="v" id="s-issues">-</div><div class="sub">异常 + 警告</div></div>
  </div>
  <div class="toolbar mt">
    <button id="btnRecheck" type="button">重新体检</button>
    <button id="btnFixSkins" type="button" class="danger">一键修复孤儿皮肤</button>
    <span class="grow"></span>
    <span class="small muted" id="stamp">未体检</span>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>检查项</h2>
  <div id="checks"></div>
  <div class="empty hidden" id="empty">还没有体检结果</div>
  <p class="muted small mt">每项最多列出 10 条涉及条目，更多的只报总数。私信一项没有调用私信功能的内存态，而是只读解析 messages.json。</p>
</div>

<div class="card">
  <h2>能修什么 / 不能修什么</h2>
  <p class="small"><span class="badge ok">可以修</span> 孤儿皮肤：删除用户名已不在账号库的 skin 条目与 PNG（可逆：玩家重新上传即可恢复）。</p>
  <p class="small"><span class="badge warn">只报告</span> 孤儿令牌、封禁指向不存在账号、私信指向不存在账号、快照/备份损坏、账号库结构与缓存空文件。</p>
  <p class="muted small">封禁项刻意不提供修复接口：bans.json 由封禁功能的内存态独占，外部改写文件会在它下一次落盘时被整体覆盖，造成内存与磁盘不一致。请用封禁页操作，或停服后编辑文件再启动。</p>
  <p class="muted small">与「<a href="/admin/schedule">定时任务</a>」页的分工：那边的 prune-skins 是<b>定时自动直接删</b>孤儿皮肤，不需要人看着；本页<b>只报告</b>，任何修复都必须由管理员显式点击并二次确认，且每次都只做这一次。</p>
  <div class="kv mt">
    <span class="k">账号库</span><span class="mono">{Shell.Esc(usersPath)}</span>
    <span class="k">运行目录</span><span class="mono">{Shell.Esc(baseDir)}</span>
    <span class="k">私信文件</span><span class="mono">{Shell.Esc(Path.Combine(baseDir, "messages.json"))}</span>
    <span class="k">快照 / 备份</span><span class="mono">{Shell.Esc(Path.Combine(baseDir, "trash"))} 与 {Shell.Esc(Path.Combine(baseDir, "backups"))}</span>
  </div>
</div>
""";
    }

    // ------------------------------ 前端脚本（ES5，全部 createElement + textContent） ------------------------------

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var msgEl = document.getElementById('msg');
  var checksEl = document.getElementById('checks');
  var emptyEl = document.getElementById('empty');
  var recheckBtn = document.getElementById('btnRecheck');
  var fixBtn = document.getElementById('btnFixSkins');
  var stampEl = document.getElementById('stamp');

  var SEV = { ok: ['ok', '正常'], warn: ['warn', '警告'], err: ['err', '异常'] };

  function hdr(){ return { 'Authorization': 'Bearer ' + atoken }; }

  function setMsg(text, cls){
    msgEl.className = 'msg' + (cls ? ' ' + cls : '');
    msgEl.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text;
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

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  /* 与 Shell.Time 同格式：yyyy-MM-dd HH:mm:ss（浏览器本地时区） */
  function fmtTime(ts){
    if (!ts) return '-';
    var d = new Date(ts * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + ' ' +
      pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
  }

  function ce(tag, cls){
    var el = document.createElement(tag);
    if (cls) el.className = cls;
    return el;
  }

  /* 一个检查项：徽标 + 标题 + 涉及条数 + 说明 + 条目列表（最多 10 条 + "还有 N 条"） */
  function renderCheck(c){
    var box = ce('div', 'check');

    var head = ce('div', 'flex');
    var sev = SEV[c.severity] || ['info', String(c.severity || '')];
    var badge = ce('span', 'badge ' + sev[0]);
    badge.textContent = sev[1];
    head.appendChild(badge);

    var title = ce('strong', 'ctitle');
    title.textContent = String(c.title || c.id || '');
    head.appendChild(title);

    head.appendChild(ce('span', 'grow'));

    var n = Number(c.count) || 0;
    var cnt = ce('span', 'small muted');
    /* 有些问题按条数统计不出来（如解析失败），此时按严重度提示，不写成"无问题" */
    cnt.textContent = c.severity === 'ok' ? '无问题'
      : (n > 0 ? ('涉及 ' + n + ' 条') : '详见说明');
    head.appendChild(cnt);
    box.appendChild(head);

    var det = ce('p', 'small muted');
    det.textContent = String(c.detail || '');
    box.appendChild(det);

    var items = c.items || [];
    if (items.length) {
      var ul = ce('ul', 'items');
      for (var i = 0; i < items.length; i++) {
        var li = ce('li', 'mono small');
        li.textContent = String(items[i]);
        ul.appendChild(li);
      }
      box.appendChild(ul);
    }
    return box;
  }

  function apply(d){
    var st = d.stats || {};
    var errs = Number(d.errors) || 0;
    var warns = Number(d.warnings) || 0;
    var total = Number(d.total) || 0;

    setText('s-accounts', String(Number(st.accounts) || 0));
    setText('s-skins', String(Number(st.skins) || 0));
    setText('s-tokens', String(Number(st.tokens) || 0));
    setText('s-issues', String(total));

    var issuesEl = document.getElementById('s-issues');
    if (issuesEl) issuesEl.style.color = errs ? '#b42318' : (warns ? '#b54708' : '#067647');

    var list = d.checks || [];
    checksEl.textContent = '';
    for (var i = 0; i < list.length; i++) checksEl.appendChild(renderCheck(list[i]));

    if (list.length) {
      emptyEl.className = 'empty hidden';
    } else {
      emptyEl.className = 'empty';
      emptyEl.textContent = '没有检查结果';
    }

    var ms = Number(d.elapsedMs) || 0;
    stampEl.textContent = '体检于 ' + fmtTime(Math.floor(Date.now() / 1000)) + '（耗时 ' + ms + 'ms）';
    setMsg(total ? ('发现 ' + total + ' 个问题：异常 ' + errs + '，警告 ' + warns)
                 : '未发现问题', total ? 'warn' : 'ok');
  }

  function load(){
    if (!atoken) { setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err'); return; }
    recheckBtn.disabled = true;
    setMsg('体检中…');
    fetch('/api/v1/admin/doctor', { headers: hdr(), cache: 'no-store' }).then(function(r){
      if (r.status === 401) { fail401(); recheckBtn.disabled = false; return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      recheckBtn.disabled = false;
      return null;
    }).then(function(j){
      recheckBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('体检失败：' + errText(j), 'err'); return; }
      apply(j.data || {});
    });
  }

  /* 唯一的写操作：删孤儿皮肤。POST + confirm:"FIX" + 浏览器 confirm 二次确认。 */
  function fixSkins(){
    if (!atoken) { setMsg('尚未登录管理台，无法修复', 'err'); return; }
    var yes = window.confirm('将删除"用户名已不在账号库"的皮肤条目及其 PNG 文件。\n' +
      '不会删除账号、令牌、封禁、私信，也不动正常用户的皮肤。\n' +
      '玩家重新上传皮肤即可恢复。确认执行？');
    if (!yes) { setMsg('已取消，未改动任何数据'); return; }

    fixBtn.disabled = true;
    fetch('/api/v1/admin/doctor/fix-orphan-skins', {
      method: 'POST',
      headers: { 'Authorization': 'Bearer ' + atoken, 'Content-Type': 'application/json' },
      body: JSON.stringify({ confirm: 'FIX' })
    }).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    }).then(function(j){
      fixBtn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('修复失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var deleted = Number(d.deleted) || 0;
      var failed = Number(d.failed) || 0;
      setMsg('已删除 ' + deleted + ' 个孤儿皮肤' + (failed ? ('，' + failed + ' 个删除失败') : ''),
        failed ? 'err' : 'ok');
      load();
    });
  }

  recheckBtn.onclick = load;
  fixBtn.onclick = fixSkins;

  if (atoken) {
    load();
  } else {
    setMsg('尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    stampEl.textContent = '未登录';
    emptyEl.className = 'empty';
    emptyEl.textContent = '未登录管理台，无法体检';
  }
})();
""";
}
